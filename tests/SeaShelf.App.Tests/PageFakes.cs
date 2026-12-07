using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Games.Abstractions;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.App.Tests;

internal sealed class PageTestDispatcher : IUiDispatcher
{
    public Task InvokeAsync(Action action, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        action();
        return Task.CompletedTask;
    }
}

internal sealed class PageTestNavigation : INavigationService
{
    public PageKey? Page { get; private set; }
    public object? Parameter { get; private set; }
    public bool CanGoBack => false;
    public void GoBack() { }
    public void NavigateTo(PageKey key, object? parameter = null) => (Page, Parameter) = (key, parameter);
}

internal sealed class PageTestDialogs : IDialogService
{
    public bool Confirm { get; set; }
    public string? Message { get; private set; }
    public string? Folder { get; set; }
    public string? File { get; set; }
    public Task<bool> ConfirmAsync(string title, string message)
    {
        Message = message;
        return Task.FromResult(Confirm);
    }
    public Task<string?> PickFileAsync(string filter) => Task.FromResult(File);
    public Task<string?> PickFolderAsync() => Task.FromResult(Folder);
    public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;
}

internal sealed class PageTestLibrary : ILibraryService
{
    public List<Library> Libraries { get; } = [];
    public Func<ItemQuery, CancellationToken, Task<PagedResult<MediaItemSummary>>> Query { get; set; } =
        (query, _) => Task.FromResult(new PagedResult<MediaItemSummary>([], 0, query.Page, query.PageSize));
    public IReadOnlyList<MediaItemSummary> Pending { get; set; } = [];
    public MediaItemDetail? Item { get; set; }
    public IReadOnlyList<AlbumTrack> Tracks { get; set; } = [];
    public int RemoveCalls { get; private set; }
    public event EventHandler<LibraryChangedEventArgs>? Changed { add { } remove { } }

    public Task<IReadOnlyList<Library>> GetLibrariesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Library>>(Libraries.ToArray());
    public Task<Library> AddLibraryAsync(LibraryType type, string rootPath, CancellationToken ct = default)
    {
        var library = new Library(Libraries.Count + 1, type, rootPath, true);
        Libraries.Add(library);
        return Task.FromResult(library);
    }
    public Task RemoveLibraryAsync(long libraryId, CancellationToken ct = default)
    {
        RemoveCalls++;
        Libraries.RemoveAll(library => library.Id == libraryId);
        return Task.CompletedTask;
    }
    public Task<PagedResult<MediaItemSummary>> QueryItemsAsync(ItemQuery query, CancellationToken ct = default) => Query(query, ct);
    public Task<MediaItemDetail?> GetItemAsync(long itemId, CancellationToken ct = default) => Task.FromResult(Item);
    public Task<IReadOnlyList<MediaFileInfo>> GetFilesAsync(long itemId, CancellationToken ct = default) => Task.FromResult(Item?.Files ?? []);
    public Task<IReadOnlyList<SeasonInfo>> GetSeasonsAsync(long seriesId, CancellationToken ct = default) => Task.FromResult(Item?.Seasons ?? []);
    public Task<IReadOnlyList<EpisodeInfo>> GetEpisodesAsync(long seasonId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<EpisodeInfo>>([]);
    public Task<IReadOnlyList<AlbumTrack>> GetAlbumTracksAsync(long albumId, CancellationToken ct = default) => Task.FromResult(Tracks);
    public Task<IReadOnlyList<MediaItemSummary>> GetPendingItemsAsync(CancellationToken ct = default) => Task.FromResult(Pending);
    public Task<IReadOnlyList<MediaItemSummary>> GetRecentlyAddedAsync(int limit, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<MediaItemSummary>>([]);
}

internal sealed class PageTestRecognition(PageTestLibrary library) : IRecognitionService, IRecognitionCandidateSearch
{
    public long? Accepted { get; private set; }
    public long? Dismissed { get; private set; }
    public long? Rechecked { get; private set; }
    public Func<long, CancellationToken, Task> RecheckAction { get; set; } = (_, _) => Task.CompletedTask;
    public Func<long, RecognitionCandidate, Task> AcceptAction { get; set; } = (_, _) => Task.CompletedTask;
    public Func<long, int, Task> SetSeasonAction { get; set; } = (_, _) => Task.CompletedTask;
    public (long ItemId, int Number)? CorrectedSeason { get; private set; }
    public (long Id, ManualItemInput Input)? ManuallyUpdated { get; private set; }
    public IReadOnlyList<RecognitionCandidate> Candidates { get; set; } = [];
    public Task<IReadOnlyList<RecognitionCandidate>> SearchCandidatesAsync(ItemType type, string query, int? year, CancellationToken ct = default) =>
        Task.FromResult(Candidates);
    public Task<OperationResult<IReadOnlyList<RecognitionCandidate>>> SearchWithStatusAsync(ItemType type, string query, int? year,
        CancellationToken ct = default) => Task.FromResult(new OperationResult<IReadOnlyList<RecognitionCandidate>>(OperationStatus.Success, Candidates));
    public async Task AcceptCandidateAsync(long itemId, RecognitionCandidate candidate, CancellationToken ct = default)
    {
        await AcceptAction(itemId, candidate);
        Accepted = itemId;
        await RemoveAsync(itemId);
    }
    public async Task SetSeasonNumberAsync(long itemId, int seasonNumber, CancellationToken ct = default)
    {
        await SetSeasonAction(itemId, seasonNumber);
        CorrectedSeason = (itemId, seasonNumber);
    }
    public Task DismissPendingAsync(long itemId, CancellationToken ct = default)
    {
        Dismissed = itemId;
        return RemoveAsync(itemId);
    }
    public Task RecheckAsync(long itemId, CancellationToken ct = default)
    {
        Rechecked = itemId;
        return RecheckAction(itemId, ct);
    }
    public Task<long> CreateManualItemAsync(ManualItemInput input, CancellationToken ct = default) => throw new NotSupportedException();
    public Task UpdateManualItemAsync(long itemId, ManualItemInput input, CancellationToken ct = default)
    {
        ManuallyUpdated = (itemId, input);
        return RemoveAsync(itemId);
    }
    private Task RemoveAsync(long itemId)
    {
        library.Pending = library.Pending.Where(item => item.Id != itemId).ToArray();
        return Task.CompletedTask;
    }
}

internal sealed class PageTestPlayback : IPlaybackService
{
    public AudioPlaybackState? Audio { get; set; }
    public (long Item, long? File)? PlayedVideo { get; private set; }
    public (long Album, int Index)? PlayedAlbum { get; private set; }
    public event EventHandler<PlaybackStateChangedEventArgs>? StateChanged { add { } remove { } }
    public event EventHandler<PlaybackProgressEventArgs>? ProgressTick { add { } remove { } }
    public Task PlayVideoAsync(long itemId, long? fileId = null, CancellationToken ct = default)
    {
        PlayedVideo = (itemId, fileId);
        return Task.CompletedTask;
    }
    public Task PlayAlbumAsync(long albumId, int startTrackIndex = 0, CancellationToken ct = default)
    {
        PlayedAlbum = (albumId, startTrackIndex);
        return Task.CompletedTask;
    }
    public Task PlayTrackAsync(long trackId, CancellationToken ct = default) => Task.CompletedTask;
    public Task PauseAsync(PlaybackChannel channel) => Task.CompletedTask;
    public Task ResumeAsync(PlaybackChannel channel) => Task.CompletedTask;
    public Task SeekAsync(PlaybackChannel channel, long positionMs) => Task.CompletedTask;
    public Task SetVolumeAsync(PlaybackChannel channel, int volume0To100) => Task.CompletedTask;
    public Task SetRateAsync(PlaybackChannel channel, double rate) => Task.CompletedTask;
    public Task StopAsync(PlaybackChannel channel) => Task.CompletedTask;
    public Task PreviousTrackAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task NextTrackAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task<VideoPlaybackState?> GetVideoStateAsync() => Task.FromResult<VideoPlaybackState?>(null);
    public Task<AudioPlaybackState?> GetAudioStateAsync() => Task.FromResult(Audio);
    public Task<IReadOnlyList<TrackOption>> GetSubtitleTracksAsync() => Task.FromResult<IReadOnlyList<TrackOption>>([]);
    public Task<IReadOnlyList<TrackOption>> GetAudioTracksAsync() => Task.FromResult<IReadOnlyList<TrackOption>>([]);
    public Task<IReadOnlyList<ExternalSubtitle>> GetExternalSubtitlesAsync() => Task.FromResult<IReadOnlyList<ExternalSubtitle>>([]);
    public Task SelectSubtitleAsync(string? trackId) => Task.CompletedTask;
    public Task SelectAudioTrackAsync(string trackId) => Task.CompletedTask;
    public Task SelectExternalSubtitleAsync(ExternalSubtitle subtitle, CancellationToken ct = default) => Task.CompletedTask;
}

internal sealed class PageTestMaintenance : ISettingsService, IScanService, IScrapeService, IBackupService, ILogExporter, INetworkMonitor
{
    public AppSettings Current { get; private set; } = new();
    public bool IsRunning { get; set; }
    public ScrapeQueueStatus Status { get; set; } = new(0, 0, 0, 0, false, false, null);
    public ScanScope? Scope { get; private set; }
    public Func<CancellationToken, Task<ScanSummary>> Scan { get; set; } = _ => Task.FromResult(new ScanSummary(1, 0, 0, 0, 0, TimeSpan.Zero));
    public int RestoreCalls { get; private set; }
    public int ScrapeCalls { get; private set; }
    public bool IsOnline => Status.IsOnline;
    public ProxySettings? ProbedProxy { get; private set; }
    public event EventHandler<SettingsChangedEventArgs>? Changed { add { } remove { } }
    public event EventHandler<ScanCompletedEventArgs>? Completed { add { } remove { } }
    public event EventHandler<ScrapeProgressEventArgs>? ProgressChanged { add { } remove { } }
    public event EventHandler<bool>? OnlineChanged { add { } remove { } }
    public Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        if (settings.Playback.DefaultVolume > 100)
            throw new ArgumentOutOfRangeException(nameof(settings), "音量必须在 0 至 100 之间。");
        Current = settings;
        return Task.CompletedTask;
    }
    public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task<ScanSummary> ScanAsync(ScanScope scope, IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        Scope = scope;
        return Scan(ct);
    }
    public Task EnqueueAsync(IReadOnlyCollection<long> itemIds, ScrapeReason reason, CancellationToken ct = default) => Task.CompletedTask;
    public Task<ScrapeQueueStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(Status);
    public Task<ScrapeRunSummary> RunNowAsync(CancellationToken ct = default)
    {
        ScrapeCalls++;
        return Task.FromResult(new ScrapeRunSummary(0, 0, 0, !Status.IsOnline));
    }
    public Task RefreshAsync(CancellationToken ct = default)
    {
        ProbedProxy = Current.Metadata.Proxy;
        return Task.CompletedTask;
    }
    public void Pause() => Status = Status with { IsPaused = true };
    public void Resume() => Status = Status with { IsPaused = false };
    public Task RetryFailedAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task SetManualCoverAsync(long itemId, string localImagePath, CancellationToken ct = default) => Task.CompletedTask;
    public Task RestoreAutomaticCoverAsync(long itemId, CancellationToken ct = default) => Task.CompletedTask;
    public Task<BackupResult> CreateAsync(string targetDirectory, CancellationToken ct = default) => CreateAsync(targetDirectory, true, ct);
    public Task<BackupResult> CreateAsync(string targetDirectory, bool includeArtwork, CancellationToken ct = default) =>
        Task.FromResult(new BackupResult(true, "backup.zip", null));
    public Task<OperationResult<string>> RestoreAsync(string backupFilePath, CancellationToken ct = default)
    {
        RestoreCalls++;
        return Task.FromResult(new OperationResult<string>(OperationStatus.Success, backupFilePath));
    }
    public Task<OperationResult<string>> ExportAsync(string destinationDirectory, bool hideUserName, CancellationToken ct = default) =>
        Task.FromResult(new OperationResult<string>(OperationStatus.Success, destinationDirectory));
}

internal sealed class PageTestGames : IGameService
{
    public GameDetail Game { get; set; } = new(1, "游戏", GameSource.Manual, "Game.exe", null, 0, null, false, null);
    public IReadOnlyList<CoverCandidate> Covers { get; set; } = [];
    public LaunchResult LaunchResult { get; set; } = new(true, null);
    public string? CoverSet { get; private set; }
    public event EventHandler<GameSessionEndedEventArgs>? SessionEnded { add { } remove { } }
    public Task<IReadOnlyList<GameCard>> GetGamesAsync(GameQuery query, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<GameCard>>([]);
    public Task<GameDetail?> GetGameAsync(long itemId, CancellationToken ct = default) => Task.FromResult<GameDetail?>(Game);
    public Task<SteamImportSummary> ImportFromSteamAsync(CancellationToken ct = default) =>
        Task.FromResult(new SteamImportSummary(0, 0, 0, OperationStatus.NotFound, "未检测到 Steam"));
    public Task<OperationResult<GameDetail>> AddManualGameAsync(string exePath, string? displayName, CancellationToken ct = default) =>
        Task.FromResult(new OperationResult<GameDetail>(OperationStatus.Success, Game));
    public Task<LaunchResult> LaunchAsync(long itemId, CancellationToken ct = default) => Task.FromResult(LaunchResult);
    public Task<GameSession?> GetRunningSessionAsync(long itemId) => Task.FromResult<GameSession?>(null);
    public Task SetPlaytimeAsync(long itemId, TimeSpan total, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetCoverAsync(long itemId, string? localImagePath, CancellationToken ct = default)
    {
        CoverSet = localImagePath;
        Game = Game with { CoverPath = localImagePath };
        return Task.CompletedTask;
    }
    public Task<OperationResult<IReadOnlyList<CoverCandidate>>> SearchCoversAsync(long itemId, CancellationToken ct = default) =>
        Task.FromResult(new OperationResult<IReadOnlyList<CoverCandidate>>(OperationStatus.Success, Covers));
    public async Task<OperationResult<string>> SetRemoteCoverAsync(long itemId, CoverCandidate candidate, CancellationToken ct = default)
    {
        await SetCoverAsync(itemId, candidate.ImageUrl, ct);
        return new(OperationStatus.Success, candidate.ImageUrl);
    }
    public Task<IReadOnlyList<GameDirectoryCandidate>> FindDirectoryCandidatesAsync(long libraryId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<GameDirectoryCandidate>>([new(@"C:\Games", [@"C:\Games\Game.exe"])]);
}
