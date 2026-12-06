using System.Net;
using SeaShelf.Domain;
using SeaShelf.Games.Abstractions;
using SeaShelf.Infrastructure;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Games.Tests;

public sealed class GameEngineTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("SeaShelf-games-").FullName;
    private readonly PhysicalFileSystem fileSystem = new();

    [Fact]
    public async Task SteamReadsModernAndLegacyLibrariesWithEscapesAndSkipsBadManifests()
    {
        var main = Path.Combine(root, "Steam");
        var modern = Path.Combine(root, "第二 个库");
        var legacy = Path.Combine(root, "Old Library");
        foreach (var folder in new[] { main, modern, legacy })
            Directory.CreateDirectory(Path.Combine(folder, "steamapps"));

        File.WriteAllText(Path.Combine(main, "steamapps", "libraryfolders.vdf"), $$"""
            // library folders
            "libraryfolders" {
                "0" { "path" "{{Escape(main)}}" "apps" { "10" "123" } }
                "1" { "path" "{{Escape(modern)}}" "apps" { "20" "123" } }
                "2" "{{Escape(legacy)}}"
                "3" { "path" "{{Escape(Path.Combine(root, "missing"))}}" }
            }
            """);
        WriteManifest(main, 10, "Game A", "Game A");
        WriteManifest(modern, 20, "Game \"B\"", "Game B");
        WriteManifest(legacy, 30, "Game C", "Game C");
        WriteManifest(legacy, 10, "Duplicate", "Duplicate");
        WriteManifest(legacy, 40, "Outside", "../Outside");
        File.WriteAllText(Path.Combine(modern, "steamapps", "appmanifest_50.acf"), "AppState { broken");

        var reader = new SteamLibraryReader(new Locator([Path.Combine(root, "missing"), main]), fileSystem);
        Assert.Equal(main, await reader.DetectSteamRootAsync());
        Assert.Equal(new[]
        {
            new SteamApp("10", "Game A", Path.Combine(main, "steamapps", "common", "Game A")),
            new SteamApp("20", "Game \"B\"", Path.Combine(modern, "steamapps", "common", "Game B")),
            new SteamApp("30", "Game C", Path.Combine(legacy, "steamapps", "common", "Game C"))
        }, await reader.ReadInstalledAppsAsync(main));
    }

    [Fact]
    public async Task SteamStillReadsPrimaryLibraryWhenLibraryListIsMissingOrMalformed()
    {
        var reader = new SteamLibraryReader(new Locator([]), fileSystem);
        Assert.Null(await reader.DetectSteamRootAsync());
        Assert.Empty(await reader.ReadInstalledAppsAsync(root));
        Directory.CreateDirectory(Path.Combine(root, "steamapps"));
        WriteManifest(root, 10, "Game", "Game");
        Assert.Single(await reader.ReadInstalledAppsAsync(root));
        File.WriteAllText(Path.Combine(root, "steamapps", "libraryfolders.vdf"), "libraryfolders { \"4\"");
        Assert.Single(await reader.ReadInstalledAppsAsync(root));
    }

    [Fact]
    public async Task ExeScanSkipsInstallersRedistributablesLinksAndUnreadableBranches()
    {
        var nested = Path.Combine(root, "bin");
        var denied = Path.Combine(root, "denied");
        var game = Path.Combine(root, "Game.exe");
        var extra = Path.Combine(nested, "Second.EXE");
        var fs = new EnumerationFileSystem(directory => directory == denied ? throw new UnauthorizedAccessException()
            : directory == nested ? [new(extra, false, false)]
            : new FileSystemEntry[]
            {
                new(game, false, false), new(Path.Combine(root, "unins000.exe"), false, false),
                new(Path.Combine(root, "uninstall-helper.exe"), false, false),
                new(Path.Combine(root, "setup.exe"), false, false), new(Path.Combine(root, "Launcher.exe"), false, false),
                new(Path.Combine(root, "vc_redist.x64.exe"), false, false),
                new(Path.Combine(root, "link.exe"), false, true), new(Path.Combine(root, "other.txt"), false, false),
                new(nested, true, false), new(denied, true, false),
                new(Path.Combine(root, "_CommonRedist"), true, false), new(Path.Combine(root, "linked"), true, true)
            });
        var scanner = new ExeScanner(fs);
        Assert.Equal(new[] { extra, game }, await scanner.FindExecutablesAsync(root));
        Assert.Empty(await scanner.FindExecutablesAsync(denied));
    }

    [Fact]
    public async Task LauncherUsesSteamProtocolOrLiteralExecutableWithWorkingDirectory()
    {
        var starter = new Launcher();
        var launcher = new GameLauncher(starter, fileSystem);
        var exe = Path.Combine(root, "Game & more.exe");
        File.WriteAllBytes(exe, []);
        Assert.True((await launcher.LaunchAsync(GameSource.Steam, "10", root)).Started);
        Assert.True((await launcher.LaunchAsync(GameSource.Steam, "steam://rungameid/20", null)).Started);
        Assert.True((await launcher.LaunchAsync(GameSource.Manual, exe, null)).Started);
        Assert.Equal(new[] { ("steam://rungameid/10", (string?)null, true),
            ("steam://rungameid/20", (string?)null, true), (exe, root, false) }, starter.Calls);

        Assert.False((await launcher.LaunchAsync(GameSource.Manual, exe, root + "missing")).Started);
        Assert.False((await launcher.LaunchAsync(GameSource.Manual, exe + "missing.exe", null)).Started);
        Assert.False((await launcher.LaunchAsync(GameSource.Steam, "10?bad", null)).Started);
        Assert.Equal(3, starter.Calls.Count);
        starter.Result = new(OperationStatus.Failed, false, "Start failed");
        Assert.Equal(new LaunchResult(false, "Start failed"), await launcher.LaunchAsync(GameSource.Manual, exe, root));
    }

    [Fact]
    public async Task TrackerUsesConfirmedPollsOnlyAndToleratesAProcessHandoff()
    {
        var clock = new AdvancingClock();
        var first = new RunningProcess(1, "Game", Path.Combine(root, "bin", "game.exe"));
        var second = new RunningProcess(2, "Game2", Path.Combine(root, "game2.exe"));
        var excluded = new RunningProcess(3, "steamwebhelper", Path.Combine(root, "steamwebhelper.exe"));
        var sibling = new RunningProcess(4, "Sibling", Path.Combine(root + "-sibling", "game.exe"));
        var unreadable = new RunningProcess(5, "Unreadable", null);
        IReadOnlyList<RunningProcess>[] polls = [[excluded, sibling, unreadable], [first, second], [], [second], [], []];
        var processes = new ProcessReader(poll => polls[poll]);
        var tracker = new ProcessSessionTracker(processes, clock);
        var observer = new Observer();
        var result = await tracker.TrackAsync(new GameLaunchHandle(7, root, clock.GetUtcNow()),
            TimeSpan.FromSeconds(3), observer);

        Assert.Equal(new GameSessionResult(TimeSpan.FromSeconds(6), true, null), result);
        Assert.Equal(6, processes.Polls);
        Assert.Equal(new[]
        {
            (7L, new GameSessionObservation(DateTimeOffset.UnixEpoch.AddSeconds(3), DateTimeOffset.UnixEpoch.AddSeconds(3))),
            (7L, new GameSessionObservation(DateTimeOffset.UnixEpoch.AddSeconds(3), DateTimeOffset.UnixEpoch.AddSeconds(9)))
        }, observer.Observations);
    }

    [Fact]
    public async Task TrackerTimesOutCleansCancellationAndRejectsDuplicateSessions()
    {
        var clock = new AdvancingClock();
        var absent = new ProcessReader(_ => [new RunningProcess(1, "Hidden", null)]);
        var tracker = new ProcessSessionTracker(absent, clock);
        var timeout = await tracker.TrackAsync(new GameLaunchHandle(1, root, clock.GetUtcNow()), TimeSpan.FromSeconds(3));
        Assert.False(timeout.Matched);
        Assert.Equal(TimeSpan.Zero, timeout.Duration);
        Assert.Equal(21, absent.Polls);

        using var cancel = new CancellationTokenSource();
        var present = new ProcessReader(_ => [new RunningProcess(1, "Visible", Path.Combine(root, "game.exe"))]);
        tracker = new ProcessSessionTracker(present, clock);
        var handle = new GameLaunchHandle(1, root, clock.GetUtcNow());
        var observer = new Observer(async () =>
        {
            var duplicate = await tracker.TrackAsync(handle, TimeSpan.FromSeconds(3));
            Assert.False(duplicate.Matched);
            Assert.Contains("已有", duplicate.Error);
            cancel.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tracker.TrackAsync(handle, TimeSpan.FromSeconds(3), observer, cancel.Token));
        Assert.Single(observer.Observations);
        var retried = new GameLaunchHandle(1, root, clock.GetUtcNow() - TimeSpan.FromSeconds(61));
        Assert.Contains("60 秒", (await tracker.TrackAsync(retried, TimeSpan.FromSeconds(3))).Error);
    }

    [Fact]
    public async Task SteamGridSearchAuthenticatesAndReturnsPortraitCandidates()
    {
        var calls = new List<string>();
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("private-key", request.Headers.Authorization?.Parameter);
            var url = request.RequestUri!.AbsoluteUri;
            calls.Add(url);
            return Task.FromResult(Json(url.Contains("/autocomplete/", StringComparison.Ordinal)
                ? """{"success":true,"data":[{"id":123,"name":"Name"}]}"""
                : """
                    {"success":true,"data":[{"id":7,"thumb":"https://img.invalid/preview.png","url":"https://img.invalid/7.png"},
                    {"id":9,"url":"javascript:invalid"}]}
                    """));
        }));
        var provider = new SteamGridDbProvider(client, () => "private-key", TimeProvider.System);
        var result = await provider.SearchAsync("A/B 测试");
        Assert.Equal(OperationStatus.Success, result.Status);
        Assert.Equal(new CoverCandidate("7", "https://img.invalid/preview.png", "https://img.invalid/7.png"),
            Assert.Single(result.Value!));
        Assert.Equal(new[] { "https://www.steamgriddb.com/api/v2/search/autocomplete/A%2FB%20%E6%B5%8B%E8%AF%95",
            "https://www.steamgriddb.com/api/v2/grids/game/123?dimensions=600x900" }, calls);
    }

    [Fact]
    public async Task SteamGridDistinguishesMissingKeyEmptySearchFailureAndCancellation()
    {
        string? key = null;
        var calls = 0;
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(++calls == 1
            ? Json("""{"success":true,"data":[]}""")
            : new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("private-key") })));
        var provider = new SteamGridDbProvider(client, () => key, TimeProvider.System);
        Assert.Equal(OperationStatus.NotConfigured, (await provider.SearchAsync("Game")).Status);
        Assert.Equal(0, calls);
        key = "private-key";
        Assert.Equal(OperationStatus.NotFound, (await provider.SearchAsync("Game")).Status);
        var failed = await provider.SearchAsync("Game");
        Assert.Equal(OperationStatus.Failed, failed.Status);
        Assert.DoesNotContain(key, failed.Error);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SearchAsync("Game", new CancellationToken(true)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task SteamCdnFallsBackToHeaderAndUsesSeparateLocalCache()
    {
        var paths = new List<string>();
        byte[] image = [0xFF, 0xD8, 0xFF, 0xE0, 0, 1, 2, 3, 4, 5, 0xFF, 0xDA, 6, 7, 0xFF, 0xD9];
        using var client = new HttpClient(new Handler((request, _) =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(paths.Count == 1 ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(image) });
        }));
        var provider = new SteamCoverProvider(client, fileSystem, root, TimeProvider.System);
        var result = await provider.DownloadAsync("123");
        Assert.Equal(OperationStatus.Success, result.Status);
        Assert.Equal(Path.Combine("steam", "123.jpg"), result.Value);
        Assert.Equal(new[] { "/steam/apps/123/library_600x900.jpg", "/steam/apps/123/header.jpg" }, paths);
        Assert.Equal(image, File.ReadAllBytes(Path.Combine(root, result.Value!)));
        Assert.Equal(result, await provider.DownloadAsync("123"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.DownloadAsync("123", new CancellationToken(true)));
        Assert.Equal(2, paths.Count);
        Assert.Single(Directory.GetFiles(Path.Combine(root, "steam")));
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static void WriteManifest(string folder, int id, string name, string installDir) =>
        File.WriteAllText(Path.Combine(folder, "steamapps", $"appmanifest_{id}.acf"), $$"""
            "AppState" { "appid" "{{id}}" "name" "{{Escape(name)}}" "installdir" "{{Escape(installDir)}}" }
            """);

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal);

    public void Dispose() => Directory.Delete(root, recursive: true);

    private sealed class Locator(IReadOnlyList<string> paths) : ISteamInstallLocator
    {
        public IReadOnlyList<string> GetInstallPaths() => paths;
    }

    private sealed class ProcessReader(Func<int, IReadOnlyList<RunningProcess>> get) : IProcessReader
    {
        public int Polls { get; private set; }
        public IReadOnlyList<RunningProcess> GetProcesses() => get(Polls++);
    }

    private sealed class Observer(Func<Task>? onObserved = null) : IGameSessionObserver
    {
        public List<(long, GameSessionObservation)> Observations { get; } = [];

        public Task OnObservedAsync(long itemId, GameSessionObservation observation, CancellationToken ct = default)
        {
            Observations.Add((itemId, observation));
            return onObserved?.Invoke() ?? Task.CompletedTask;
        }
    }

    private sealed class AdvancingClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Add(ref ticks, dueTime.Ticks);
            return System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private sealed class Launcher : IProcessLauncher
    {
        public List<(string, string?, bool)> Calls { get; } = [];
        public OperationResult<bool> Result { get; set; } = new(OperationStatus.Success, true);

        public OperationResult<bool> Start(string target, string? workingDirectory, bool useShell)
        {
            Calls.Add((target, workingDirectory, useShell));
            return Result;
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class EnumerationFileSystem(Func<string, IEnumerable<FileSystemEntry>> enumerate) : IFileSystem
    {
        public IEnumerable<FileSystemEntry> EnumerateEntries(string directory) => enumerate(directory);
        public bool FileExists(string path) => throw new NotSupportedException();
        public bool DirectoryExists(string path) => throw new NotSupportedException();
        public FileStamp GetFileStamp(string path) => throw new NotSupportedException();
        public Stream OpenRead(string path) => throw new NotSupportedException();
        public Stream CreateFile(string path) => throw new NotSupportedException();
        public void CreateDirectory(string path) => throw new NotSupportedException();
        public void MoveFile(string source, string destination, bool overwrite = false) => throw new NotSupportedException();
        public void ReplaceFile(string source, string destination, string? backupPath) => throw new NotSupportedException();
        public void DeleteFile(string path) => throw new NotSupportedException();
        public void DeleteDirectory(string directory, bool recursive = false) => throw new NotSupportedException();
    }
}
