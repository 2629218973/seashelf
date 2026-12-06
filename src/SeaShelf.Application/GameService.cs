using System.Collections.Concurrent;
using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Games.Abstractions;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.Application;

public sealed class GameService : IGameService, IGameLibraryScanner, ILifecycleParticipant, IDisposable
{
    private static readonly TimeSpan MaximumRecoveryDuration = TimeSpan.FromHours(24);
    private static readonly HashSet<string> IgnoredGameFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "_CommonRedist", "CommonRedist", "Redist", "Redistributables", "Prerequisites",
        "DirectX", "Installers", "Installer", "CrashReporter"
    };
    private readonly IGameRepository games;
    private readonly ILibraryRepository libraries;
    private readonly ISteamLibraryReader steam;
    private readonly IExeScanner scanner;
    private readonly IGameLauncher launcher;
    private readonly IGameProcessTracker tracker;
    private readonly ISteamCoverProvider steamCovers;
    private readonly ICoverProvider covers;
    private readonly IArtworkCache artwork;
    private readonly ISettingsService settings;
    private readonly IAppPaths paths;
    private readonly IFileSystem files;
    private readonly IAppMessenger messenger;
    private readonly TimeProvider clock;
    private readonly IAppLogger logger;
    private readonly SemaphoreSlim launchGate = new(1, 1);
    private readonly SemaphoreSlim importGate = new(1, 1);
    private readonly SemaphoreSlim coverGate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object coverTasksGate = new();
    private readonly ConcurrentDictionary<long, Task> tracking = new();
    private readonly ConcurrentDictionary<long, Task> fetchingCovers = new();

    public GameService(IGameRepository games, ILibraryRepository libraries, ISteamLibraryReader steam,
        IExeScanner scanner, IGameLauncher launcher, IGameProcessTracker tracker, ISteamCoverProvider steamCovers,
        ICoverProvider covers, IArtworkCache artwork, ISettingsService settings, IAppPaths paths, IFileSystem files,
        IAppMessenger messenger, TimeProvider clock, IAppLogger logger)
    {
        this.games = games;
        this.libraries = libraries;
        this.steam = steam;
        this.scanner = scanner;
        this.launcher = launcher;
        this.tracker = tracker;
        this.steamCovers = steamCovers;
        this.covers = covers;
        this.artwork = artwork;
        this.settings = settings;
        this.paths = paths;
        this.files = files;
        this.messenger = messenger;
        this.clock = clock;
        this.logger = logger;
        messenger.Subscribe<GameService, GameSessionEndedMessage>(this,
            static (self, message) => self.SessionEnded?.Invoke(self, new GameSessionEndedEventArgs(message)));
    }

    public event EventHandler<GameSessionEndedEventArgs>? SessionEnded;

    public Task<IReadOnlyList<GameCard>> GetGamesAsync(GameQuery query, CancellationToken ct = default) =>
        games.QueryAsync(query.Keyword, query.Page, query.PageSize, ct);

    public async Task<GameDetail?> GetGameAsync(long itemId, CancellationToken ct = default) =>
        await games.GetAsync(itemId, ct).ConfigureAwait(false) is { } game ? ToDetail(game) : null;

    public async Task<SteamImportSummary> ImportFromSteamAsync(CancellationToken ct = default)
    {
        await importGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            var token = cancellation.Token;
            var root = settings.Current.Games.SteamRoot;
            root = string.IsNullOrWhiteSpace(root) ? await steam.DetectSteamRootAsync(token).ConfigureAwait(false) : root;
            if (string.IsNullOrWhiteSpace(root) || !files.DirectoryExists(root))
                return new SteamImportSummary(0, 0, 0, OperationStatus.NotFound, "找不到 Steam 安装目录。");

            var applications = await steam.ReadInstalledAppsAsync(root, token).ConfigureAwait(false);
            if (applications.Count == 0)
                return new SteamImportSummary(0, 0, 0);

            var importRoot = Path.Combine(paths.DataDirectory, "steam-imports");
            files.CreateDirectory(importRoot);
            var library = await GetOrAddLibraryAsync(importRoot, token).ConfigureAwait(false);
            var added = 0;
            var updated = 0;
            var failed = 0;
            foreach (var app in applications.DistinctBy(x => x.AppId))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var existing = await games.FindSteamAsync(library.Id, app.AppId, token).ConfigureAwait(false);
                    var game = await games.UpsertAsync(new GameRegistration(library.Id, app.Name, GameSource.Steam,
                        $"steam://rungameid/{app.AppId}", null, app.InstallDirectory, app.AppId), token)
                        .ConfigureAwait(false);
                    if (existing is not null)
                        updated++;
                    else
                        added++;
                    PublishChange(game.ItemId, library.Id);
                    StartCoverFetch(game);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    failed++;
                    logger.Error(ex, "Steam 游戏导入失败 {AppId}", app.AppId);
                }
            }

            return new SteamImportSummary(added, updated, failed);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            logger.Error(ex, "读取 Steam 游戏库失败");
            return new SteamImportSummary(0, 0, 0, OperationStatus.Failed, "无法读取 Steam 游戏库。");
        }
        finally
        {
            importGate.Release();
        }
    }

    public async Task<OperationResult<GameDetail>> AddManualGameAsync(string exePath, string? displayName,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (!Path.IsPathFullyQualified(exePath)
                || !Path.GetExtension(exePath).Equals(".exe", StringComparison.OrdinalIgnoreCase) || !files.FileExists(exePath))
                return new(OperationStatus.NotFound, null, "请选择现有的游戏可执行文件。");

            exePath = Path.GetFullPath(exePath);
            var work = Path.GetDirectoryName(exePath)!;
            var root = (await libraries.GetLibrariesAsync(ct).ConfigureAwait(false))
                .Where(x => x.Type == LibraryType.Game && x.Enabled && IsWithin(x.RootPath, exePath))
                .OrderByDescending(x => x.RootPath.Length).FirstOrDefault();
            root ??= await GetOrAddLibraryAsync(work, ct).ConfigureAwait(false);
            var relative = Path.GetRelativePath(root.RootPath, exePath);
            var folder = relative.Split(Path.DirectorySeparatorChar, 2);
            var install = folder.Length == 2 ? Path.Combine(root.RootPath, folder[0]) : work;
            var title = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileNameWithoutExtension(exePath) : displayName.Trim();
            var game = await RegisterManualAsync(root.Id, exePath, install, title, ct).ConfigureAwait(false);
            return new(OperationStatus.Success, ToDetail(game));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            logger.Error(ex, "添加独立游戏失败");
            return new(OperationStatus.Failed, null, "无法读取游戏文件。");
        }
    }

    public async Task<IReadOnlyList<GameDirectoryCandidate>> FindDirectoryCandidatesAsync(long libraryId,
        CancellationToken ct = default)
    {
        var library = (await libraries.GetLibrariesAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(x => x.Id == libraryId && x.Type == LibraryType.Game);
        return library is null ? [] : await FindCandidatesAsync(library.RootPath, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameDirectoryCandidate>> ScanLibraryAsync(Library library,
        CancellationToken ct = default)
    {
        if (library.Type != LibraryType.Game || !library.Enabled)
            return [];

        var candidates = await FindCandidatesAsync(library.RootPath, ct).ConfigureAwait(false);
        var existing = candidates.Any(x => x.Executables.Count == 1)
            ? await ReadManualTitlesAsync(ct).ConfigureAwait(false) : null;
        foreach (var candidate in candidates.Where(x => x.Executables.Count == 1))
        {
            var executable = candidate.Executables[0];
            var title = existing!.GetValueOrDefault(executable) ?? Path.GetFileName(candidate.Directory);
            await RegisterManualAsync(library.Id, executable, candidate.Directory, title, ct).ConfigureAwait(false);
        }

        return candidates;
    }

    public async Task<LaunchResult> LaunchAsync(long itemId, CancellationToken ct = default)
    {
        await launchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (lifetime.IsCancellationRequested)
                return new LaunchResult(false, "应用正在退出。");

            var game = await games.GetAsync(itemId, ct).ConfigureAwait(false);
            if (game is null)
                return new LaunchResult(false, "找不到该游戏。");
            if (tracking.ContainsKey(itemId) || game.RunningSinceUtc is not null)
                return new LaunchResult(false, "该游戏正在启动或运行。");

            var at = clock.GetUtcNow();
            var result = await launcher.LaunchAsync(game.Source, game.LaunchTarget, game.WorkingDirectory, ct)
                .ConfigureAwait(false);
            if (result.Started)
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var pollInterval = TimeSpan.FromSeconds(settings.Current.Games.PollIntervalSeconds);
                var handle = new GameLaunchHandle(itemId, game.InstalledDirectory ?? game.WorkingDirectory ?? "", at);
                tracking[itemId] = ObserveGameAsync(handle, pollInterval, started.Task);
                started.SetResult();
            }

            return result;
        }
        finally
        {
            launchGate.Release();
        }
    }

    public async Task<GameSession?> GetRunningSessionAsync(long itemId)
    {
        var game = await games.GetAsync(itemId).ConfigureAwait(false);
        return game?.RunningSinceUtc is { } start ? new GameSession(itemId, start) : null;
    }

    public async Task RecoverSessionsAsync(CancellationToken ct = default)
    {
        await launchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var game in await games.GetUnfinishedSessionsAsync(ct).ConfigureAwait(false))
            {
                if (tracking.ContainsKey(game.ItemId) || game.RunningSinceUtc is not { } start)
                    continue;

                var last = game.SessionHeartbeatUtc;
                var duration = last is { } heartbeat && heartbeat >= start ? heartbeat - start : TimeSpan.Zero;
                if (duration > MaximumRecoveryDuration)
                    duration = MaximumRecoveryDuration;

                if (await games.CompleteSessionAsync(game.ItemId, start, (long)duration.TotalSeconds,
                    last >= start ? last : null, ct).ConfigureAwait(false))
                    PublishEnded(game.ItemId, duration, null);
            }
        }
        finally
        {
            launchGate.Release();
        }
    }

    public async Task SetPlaytimeAsync(long itemId, TimeSpan total, CancellationToken ct = default)
    {
        if (total < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(total));

        await games.SetPlaytimeAsync(itemId, (long)total.TotalSeconds, ct).ConfigureAwait(false);
        PublishChange(itemId);
    }

    public async Task SetCoverAsync(long itemId, string? localImagePath, CancellationToken ct = default)
    {
        await coverGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var game = await games.GetAsync(itemId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("找不到该游戏。");
            if (localImagePath is null)
            {
                // A null path deliberately selects the placeholder and protects it from automatic updates.
                await games.SetCoverAsync(itemId, null, true, ct).ConfigureAwait(false);
            }
            else
            {
                var path = await CacheManualCoverAsync(itemId, localImagePath, ct).ConfigureAwait(false);
                await games.SetCoverAsync(itemId, path, true, ct).ConfigureAwait(false);
            }

            PublishChange(game.ItemId);
        }
        finally
        {
            coverGate.Release();
        }
    }

    public async Task<OperationResult<IReadOnlyList<CoverCandidate>>> SearchCoversAsync(long itemId,
        CancellationToken ct = default)
    {
        var game = await games.GetAsync(itemId, ct).ConfigureAwait(false);
        return game is null ? new(OperationStatus.NotFound, null, "找不到该游戏。")
            : await covers.SearchAsync(game.Title, ct).ConfigureAwait(false);
    }

    public async Task<OperationResult<string>> SetRemoteCoverAsync(long itemId, CoverCandidate candidate,
        CancellationToken ct = default)
    {
        var game = await games.GetAsync(itemId, ct).ConfigureAwait(false);
        if (game is null)
            return new(OperationStatus.NotFound, null, "找不到该游戏。");
        if (!Uri.TryCreate(candidate.ImageUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != "https" || !string.IsNullOrEmpty(uri.UserInfo))
            return new(OperationStatus.Failed, null, "游戏封面地址无效。");

        var path = await artwork.DownloadAsync(uri.AbsoluteUri, ArtworkKind.GameCover, ct).ConfigureAwait(false);
        if (path is null)
            return new(OperationStatus.Failed, null, "无法下载游戏封面。");

        await coverGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await games.SetCoverAsync(itemId, path, true, ct).ConfigureAwait(false);
            PublishChange(itemId);
            return new(OperationStatus.Success, path);
        }
        finally
        {
            coverGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await launchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (coverTasksGate)
                lifetime.Cancel();
        }
        finally { launchGate.Release(); }

        await importGate.WaitAsync(ct).ConfigureAwait(false);
        importGate.Release();
        await Task.WhenAll(tracking.Values.Concat(fetchingCovers.Values)).WaitAsync(ct).ConfigureAwait(false);
    }

    public void Dispose() => lifetime.Dispose();

    private async Task<StoredGame> RegisterManualAsync(long libraryId, string exePath, string install, string title,
        CancellationToken ct)
    {
        var game = await games.UpsertAsync(new GameRegistration(libraryId, title, GameSource.Manual, exePath,
            Path.GetDirectoryName(exePath), install, null), ct).ConfigureAwait(false);
        PublishChange(game.ItemId, libraryId);
        StartCoverFetch(game);
        return game;
    }

    private async Task<Library> GetOrAddLibraryAsync(string root, CancellationToken ct)
    {
        var existing = (await libraries.GetLibrariesAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(x => x.Type == LibraryType.Game && string.Equals(x.RootPath, root, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
            return existing;

        var library = await libraries.AddLibraryAsync(LibraryType.Game, root, ct).ConfigureAwait(false);
        messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.Added, null, library.Id));
        return library;
    }

    private async Task<Dictionary<string, string>> ReadManualTitlesAsync(CancellationToken ct)
    {
        const int pageSize = 100;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var page = 1; ; page++)
        {
            var cards = await games.QueryAsync(null, page, pageSize, ct).ConfigureAwait(false);
            foreach (var card in cards.Where(x => x.Source == GameSource.Manual))
            {
                if (await games.GetAsync(card.Id, ct).ConfigureAwait(false) is { } game)
                    result.TryAdd(game.LaunchTarget, game.Title);
            }

            if (cards.Count < pageSize)
                return result;
        }
    }

    private async Task<IReadOnlyList<GameDirectoryCandidate>> FindCandidatesAsync(string root, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!files.DirectoryExists(root))
            return [];

        var result = new List<GameDirectoryCandidate>();
        foreach (var entry in files.EnumerateEntries(root)
            .Where(x => x.IsDirectory && !x.IsReparsePoint && !IgnoredGameFolders.Contains(Path.GetFileName(x.Path)))
            .OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var executables = await scanner.FindExecutablesAsync(entry.Path, ct).ConfigureAwait(false);
            result.Add(new GameDirectoryCandidate(entry.Path, executables));
        }

        return result.AsReadOnly();
    }

    private async Task ObserveGameAsync(GameLaunchHandle handle, TimeSpan pollInterval, Task started)
    {
        await started.ConfigureAwait(false);
        var observer = new SessionObserver(games, messenger);
        var duration = TimeSpan.Zero;
        string? error = null;
        try
        {
            var result = await tracker.TrackAsync(handle, pollInterval, observer, lifetime.Token).ConfigureAwait(false);
            error = result.Error;
            duration = result.Duration;
            if (error is not null)
                logger.Warn("游戏会话结束 {GameId} {SessionError}", handle.ItemId, error);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            duration = observer.Duration;
        }
        catch (Exception ex)
        {
            duration = observer.Duration;
            error = "无法继续确认游戏进程。";
            logger.Error(ex, "跟踪游戏进程失败 {GameId}", handle.ItemId);
        }

        try
        {
            if (observer.Started is { } start)
                await games.CompleteSessionAsync(handle.ItemId, start, (long)Math.Max(0, duration.TotalSeconds),
                    observer.LastMatched, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Error(ex, "写入游戏会话结果失败 {GameId}", handle.ItemId);
            error = "游戏时长将在下次启动时恢复。";
        }
        try { PublishEnded(handle.ItemId, duration, error); }
        catch (Exception ex) { logger.Error(ex, "发布游戏会话结果失败 {GameId}", handle.ItemId); }
        finally { tracking.TryRemove(handle.ItemId, out _); }
    }

    private void StartCoverFetch(StoredGame game)
    {
        if (game.PosterLocked || game.CoverPath is not null
            || (game.Source == GameSource.Manual && string.IsNullOrWhiteSpace(settings.Current.Games.SteamGridDbKey)))
            return;

        lock (coverTasksGate)
        {
            if (lifetime.IsCancellationRequested)
                return;

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (fetchingCovers.TryAdd(game.ItemId, completion.Task))
                _ = Task.Run(() => FetchCoverAsync(game, completion));
        }
    }

    private async Task FetchCoverAsync(StoredGame game, TaskCompletionSource completion)
    {
        try
        {
            var ct = lifetime.Token;
            string? path = null;
            if (game.SteamAppId is { } appId)
            {
                var result = await steamCovers.DownloadAsync(appId, ct).ConfigureAwait(false);
                if (result.IsSuccess)
                    path = result.Value;
            }
            else
            {
                var result = await covers.SearchAsync(game.Title, ct).ConfigureAwait(false);
                if (result.IsSuccess && result.Value?.FirstOrDefault() is { } cover)
                    path = await artwork.DownloadAsync(cover.ImageUrl, ArtworkKind.GameCover, ct).ConfigureAwait(false);
            }

            if (path is null)
                return;

            await coverGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (await games.GetAsync(game.ItemId, ct).ConfigureAwait(false) is { PosterLocked: false, CoverPath: null })
                {
                    await games.SetCoverAsync(game.ItemId, path, false, ct).ConfigureAwait(false);
                    PublishChange(game.ItemId);
                }
            }
            finally
            {
                coverGate.Release();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { logger.Error(ex, "加载游戏封面失败 {GameId}", game.ItemId); }
        finally
        {
            fetchingCovers.TryRemove(game.ItemId, out _);
            completion.SetResult();
        }
    }

    private async Task<string> CacheManualCoverAsync(long itemId, string source, CancellationToken ct)
    {
        var length = files.GetFileStamp(source).SizeBytes;
        if (length is < 16 or > LocalArtwork.MaximumBytes)
            throw new InvalidDataException("游戏封面文件大小无效。");

        await using var input = files.OpenRead(source);
        var data = new byte[(int)length];
        await input.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        var additional = new byte[1];
        if (await input.ReadAsync(additional, ct).ConfigureAwait(false) != 0)
            throw new InvalidDataException("读取过程中游戏封面文件发生变化。");

        var destination = await LocalArtwork.CacheAsync(files, paths.GameCoverDirectory,
            FormattableString.Invariant($"{itemId}"), data, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("游戏封面图片无效或无法写入缓存。");
        return Path.GetRelativePath(paths.CacheDirectory, destination);
    }

    private static bool IsWithin(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    private static GameDetail ToDetail(StoredGame game) => new(game.ItemId, game.Title, game.Source, game.LaunchTarget,
        game.InstalledDirectory, game.PlaytimeSeconds, game.LastPlayedAt, game.RunningSinceUtc is not null, game.CoverPath);

    private void PublishChange(long id, long? libraryId = null) =>
        messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.GameChanged, id, libraryId));

    private void PublishEnded(long id, TimeSpan duration, string? error) =>
        messenger.Publish(new GameSessionEndedMessage(id, duration, error));

    private sealed class SessionObserver(IGameRepository games, IAppMessenger messenger) : IGameSessionObserver
    {
        public DateTimeOffset? Started { get; private set; }
        public DateTimeOffset? LastMatched { get; private set; }
        public TimeSpan Duration => LastMatched is { } last && Started is { } start ? last - start : TimeSpan.Zero;

        public async Task OnObservedAsync(long itemId, GameSessionObservation observation, CancellationToken ct = default)
        {
            var first = Started is null;
            if (first)
            {
                if (!await games.TryStartSessionAsync(itemId, observation.StartedAtUtc, ct).ConfigureAwait(false))
                    throw new InvalidOperationException("无法登记游戏会话。");

                Started = observation.StartedAtUtc;
            }

            if (!await games.SetHeartbeatAsync(itemId, observation.StartedAtUtc, observation.LastMatchedAtUtc, ct)
                .ConfigureAwait(false))
                throw new InvalidOperationException("无法保存游戏会话心跳。");

            LastMatched = observation.LastMatchedAtUtc;
            if (first)
                messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.GameChanged, itemId));
        }
    }
}
