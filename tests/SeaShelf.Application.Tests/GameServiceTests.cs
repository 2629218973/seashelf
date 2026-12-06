using SeaShelf.Application.Abstractions;
using SeaShelf.Data;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Games;
using SeaShelf.Games.Abstractions;
using SeaShelf.Infrastructure;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Application.Tests;

public sealed class GameServiceTests
{
    [Fact]
    public async Task SteamImportUpsertsByApplicationIdAndAutomaticCoverKeepsManualSelection()
    {
        await using var f = await GameFixture.CreateAsync();
        var steamRoot = Directory.CreateDirectory(f.Store.Root("Steam")).FullName;
        f.Steam.Root = steamRoot;
        var app = new SteamApp("1234", "Game title", Path.Combine(steamRoot, "installed"));
        f.Steam.Apps = [app, app];
        f.SteamCovers.Wait = new(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = await f.Service.ImportFromSteamAsync();
        Assert.Equal(new SteamImportSummary(1, 0, 0), first);
        var card = Assert.Single(await f.Service.GetGamesAsync(new GameQuery()));
        var candidate = new CoverCandidate("remote", "https://images.example/preview.jpg", "https://images.example/cover.jpg");
        var cover = await f.Service.SetRemoteCoverAsync(card.Id, candidate);
        Assert.True(cover.IsSuccess);
        f.SteamCovers.Wait.SetResult();

        f.Steam.Apps = [app with { Name = "Renamed" }];
        Assert.Equal(new SteamImportSummary(0, 1, 0), await f.Service.ImportFromSteamAsync());
        Assert.Equal(card.Id, Assert.Single(await f.Service.GetGamesAsync(new GameQuery())).Id);
        await f.Service.StopAsync();
        var saved = Assert.IsType<StoredGame>(await f.Repository.GetAsync(card.Id));
        Assert.Equal("Renamed", saved.Title);
        Assert.True(saved.PosterLocked);
        Assert.Equal(cover.Value, saved.CoverPath);
    }

    [Fact]
    public async Task RegistersUniqueDirectoryCandidateAndUsesUserChoiceForMultipleExecutables()
    {
        await using var f = await GameFixture.CreateAsync();
        var root = Directory.CreateDirectory(f.Store.Root("Games")).FullName;
        var one = f.AddExe(root, "One", "bin", "single.exe");
        f.AddExe(root, "Multiple", "first.exe");
        var picked = f.AddExe(root, "Multiple", "second.exe");
        Directory.CreateDirectory(Path.Combine(root, "Empty"));
        f.AddExe(root, "_CommonRedist", "prereq.exe");
        var library = await f.Store.Libraries.AddLibraryAsync(LibraryType.Game, root);
        var candidates = await f.Service.ScanLibraryAsync(library);
        Assert.Equal([0, 2, 1], candidates.Select(x => x.Executables.Count));
        var automatic = Assert.Single(await f.Repository.QueryAsync(null, 1, 10));
        Assert.Equal("One", automatic.Title);
        Assert.Equal(one, (await f.Service.GetGameAsync(automatic.Id))?.LaunchTarget);
        Assert.True((await f.Service.AddManualGameAsync(one, "Custom title")).IsSuccess);
        await f.Service.ScanLibraryAsync(library);
        Assert.Equal("Custom title", (await f.Service.GetGameAsync(automatic.Id))?.Title);

        var manual = await f.Service.AddManualGameAsync(picked, "Chosen");
        Assert.True(manual.IsSuccess);
        Assert.Equal("Chosen", manual.Value!.Title);
        Assert.Equal(Path.Combine(root, "Multiple"), manual.Value.InstalledDirectory);
        var image = f.Store.Root("manual.jpg");
        await File.WriteAllBytesAsync(image, [0xff, 0xd8, 0xff, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xff, 0xd9]);
        await f.Service.SetCoverAsync(manual.Value.ItemId, image);
        var record = (await f.Repository.GetAsync(manual.Value.ItemId))!;
        Assert.True(record.PosterLocked);
        Assert.True(File.Exists(Path.Combine(f.Store.Paths.CacheDirectory, record.CoverPath!)));
    }

    [Fact]
    public async Task LaunchUsesExecutableWorkingDirectoryTracksObservedTimeAndRejectsDuplicate()
    {
        await using var f = await GameFixture.CreateAsync();
        var path = f.AddExe(f.Store.Root("manual"), "nested", "game.exe");
        var game = (await f.Service.AddManualGameAsync(path, "Local game")).Value!;
        var start = f.Clock.GetUtcNow();
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Tracker.Track = async (handle, observer, token) =>
        {
            Assert.Equal(game.InstalledDirectory, handle.InstallDirectory);
            await observer.OnObservedAsync(handle.ItemId, new(start, start), token);
            await observer.OnObservedAsync(handle.ItemId, new(start, start.AddSeconds(12)), token);
            observed.SetResult();
            await exit.Task.WaitAsync(token);
            return new GameSessionResult(TimeSpan.FromSeconds(12), true, null);
        };

        var ended = f.SessionEndedAsync();
        Assert.True((await f.Service.LaunchAsync(game.ItemId)).Started);
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Path.GetDirectoryName(path), f.Launcher.WorkingDirectory);
        Assert.Equal(start, (await f.Service.GetRunningSessionAsync(game.ItemId))?.StartedAtUtc);
        Assert.Equal(start.AddSeconds(12), (await f.Repository.GetAsync(game.ItemId))?.SessionHeartbeatUtc);
        Assert.False((await f.Service.LaunchAsync(game.ItemId)).Started);
        exit.SetResult();
        Assert.Equal(TimeSpan.FromSeconds(12), (await ended).Duration);
        var record = (await f.Repository.GetAsync(game.ItemId))!;
        Assert.Null(record.RunningSinceUtc);
        Assert.Null(record.SessionHeartbeatUtc);
        Assert.Equal(12, record.PlaytimeSeconds);
        Assert.Equal(start.AddSeconds(12), record.LastPlayedAt);
    }

    [Fact]
    public async Task TrackerTimeoutAndLaunchFailureLeaveNoUnconfirmedSession()
    {
        await using var f = await GameFixture.CreateAsync();
        var game = (await f.Service.AddManualGameAsync(f.AddExe(f.Store.Root("game"), "game.exe"), null)).Value!;
        f.Launcher.Result = new LaunchResult(false, "Unable to launch");
        Assert.False((await f.Service.LaunchAsync(game.ItemId)).Started);
        Assert.Equal(0, f.Tracker.CallCount);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Service.LaunchAsync(game.ItemId, cancellation.Token));

        f.Launcher.Result = new LaunchResult(true, null);
        var ended = f.SessionEndedAsync();
        Assert.True((await f.Service.LaunchAsync(game.ItemId)).Started);
        var result = await ended;
        Assert.Equal("No process", result.Error);
        Assert.Equal(TimeSpan.Zero, result.Duration);
        Assert.Null(await f.Service.GetRunningSessionAsync(game.ItemId));
        Assert.Equal(0, (await f.Service.GetGameAsync(game.ItemId))?.PlaytimeSeconds);
    }

    [Fact]
    public async Task ShutdownAndRestartSettleOnlyConfirmedHeartbeatAndCapRecoveryAtTwentyFourHours()
    {
        await using var f = await GameFixture.CreateAsync();
        var path = f.AddExe(f.Store.Root("manual"), "game.exe");
        var game = (await f.Service.AddManualGameAsync(path, "Local game")).Value!;
        var start = f.Clock.GetUtcNow();
        Assert.True(await f.Repository.TryStartSessionAsync(game.ItemId, start));
        Assert.True(await f.Repository.SetHeartbeatAsync(game.ItemId, start, start.AddDays(2)));
        await f.Service.RecoverSessionsAsync();
        var recovered = (await f.Repository.GetAsync(game.ItemId))!;
        Assert.Equal(86400, recovered.PlaytimeSeconds);
        Assert.Null(recovered.RunningSinceUtc);

        Assert.True(await f.Repository.TryStartSessionAsync(game.ItemId, start));
        await f.Service.RecoverSessionsAsync();
        Assert.Equal(86400, (await f.Repository.GetAsync(game.ItemId))?.PlaytimeSeconds);

        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Tracker.Track = async (handle, observer, token) =>
        {
            await observer.OnObservedAsync(handle.ItemId, new(start, start.AddSeconds(9)), token);
            observed.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        };
        Assert.True((await f.Service.LaunchAsync(game.ItemId)).Started);
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await f.Service.StopAsync();
        Assert.Equal(86409, (await f.Repository.GetAsync(game.ItemId))?.PlaytimeSeconds);
        Assert.Null(await f.Service.GetRunningSessionAsync(game.ItemId));
    }

    private sealed class GameFixture : IAsyncDisposable
    {
        private readonly DbWriteGate gate = new();

        private GameFixture(CoreAppTestStore store)
        {
            Store = store;
            Repository = new GameRepository(new SqliteDbContextFactory(Store.DatabasePath), gate, Clock);
            Service = new GameService(Repository, Store.Libraries, Steam, new ExeScanner(new PhysicalFileSystem()),
                Launcher, Tracker, SteamCovers, new FakeCoverProvider(), Store.Artwork, Store.Settings, Store.Paths,
                new PhysicalFileSystem(), Store.Messenger, Clock, CoreTestLogger.Instance);
        }

        public CoreAppTestStore Store { get; }
        public ServiceTestClock Clock { get; } = new();
        public GameRepository Repository { get; }
        public GameService Service { get; }
        public FakeSteam Steam { get; } = new();
        public FakeLauncher Launcher { get; } = new();
        public FakeTracker Tracker { get; } = new();
        public FakeSteamCovers SteamCovers { get; } = new();

        public static async Task<GameFixture> CreateAsync() => new(await CoreAppTestStore.CreateAsync());

        public string AddExe(string root, params string[] parts)
        {
            var path = Path.Combine(new[] { root }.Concat(parts).ToArray());
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "test executable");
            return path;
        }

        public async Task<GameSessionEndedMessage> SessionEndedAsync()
        {
            var completion = new TaskCompletionSource<GameSessionEndedMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnEnded(object? sender, GameSessionEndedEventArgs args) => completion.TrySetResult(args.Message);
            Service.SessionEnded += OnEnded;
            try { return await completion.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { Service.SessionEnded -= OnEnded; }
        }

        public async ValueTask DisposeAsync()
        {
            await Service.StopAsync();
            Service.Dispose();
            gate.Dispose();
            Store.Dispose();
        }
    }

    private sealed class FakeSteam : ISteamLibraryReader
    {
        public string? Root { get; set; }
        public IReadOnlyList<SteamApp> Apps { get; set; } = [];
        public Task<string?> DetectSteamRootAsync(CancellationToken ct = default) => Task.FromResult(Root);
        public Task<IReadOnlyList<SteamApp>> ReadInstalledAppsAsync(string steamRoot, CancellationToken ct = default) => Task.FromResult(Apps);
    }

    private sealed class FakeLauncher : IGameLauncher
    {
        public string? WorkingDirectory { get; private set; }
        public LaunchResult Result { get; set; } = new(true, null);
        public Task<LaunchResult> LaunchAsync(GameSource source, string target, string? workingDirectory, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            WorkingDirectory = workingDirectory;
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeTracker : IGameProcessTracker
    {
        public Func<GameLaunchHandle, IGameSessionObserver, CancellationToken, Task<GameSessionResult>>? Track { get; set; }
        public int CallCount { get; private set; }
        public Task<GameSessionResult> TrackAsync(GameLaunchHandle handle, TimeSpan interval, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GameSessionResult> TrackAsync(GameLaunchHandle handle, TimeSpan interval, IGameSessionObserver observer, CancellationToken ct = default)
        {
            CallCount++;
            return Track?.Invoke(handle, observer, ct) ?? Task.FromResult(new GameSessionResult(TimeSpan.Zero, false, "No process"));
        }
    }

    private sealed class FakeSteamCovers : ISteamCoverProvider
    {
        public TaskCompletionSource? Wait { get; set; }
        public async Task<OperationResult<string>> DownloadAsync(string appId, CancellationToken ct = default)
        {
            if (Wait is not null)
                await Wait.Task.WaitAsync(ct);
            return new(OperationStatus.Success, "steam/automatic.jpg");
        }
    }

    private sealed class FakeCoverProvider : ICoverProvider
    {
        public Task<OperationResult<IReadOnlyList<CoverCandidate>>> SearchAsync(string name, CancellationToken ct = default) =>
            Task.FromResult(new OperationResult<IReadOnlyList<CoverCandidate>>(OperationStatus.NotConfigured, null));
    }
}
