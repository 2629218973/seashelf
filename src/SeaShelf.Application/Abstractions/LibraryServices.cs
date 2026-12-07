using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Application.Abstractions;

public sealed record ScanScope(IReadOnlyList<long>? LibraryIds = null, bool Full = false)
{
    public IReadOnlyList<long>? LibraryIds { get; } = LibraryIds is null ? null : Array.AsReadOnly(LibraryIds.ToArray());
}

public sealed record ScanProgress(
    int Discovered, int Parsed, int Matched, int Pending, int Failed, string? CurrentPath);

public sealed record ScanSummary(
    int Added, int Updated, int Skipped, int Pending, int Failed, TimeSpan Elapsed);

public sealed record ManualItemInput(
    long LibraryId, ItemType Type, string Title, int? Year, string? OriginalTitle, long? ParentId);

public sealed record RecognitionCandidate(
    string Provider, string ProviderId, string Title, string? OriginalTitle,
    int? Year, double Confidence, string? PosterRemotePath);

public sealed record SearchResult(
    IReadOnlyList<MediaItemSummary> Video,
    IReadOnlyList<MediaItemSummary> Music,
    IReadOnlyList<MediaItemSummary> Games,
    int VideoTotal, int MusicTotal, int GameTotal)
{
    public IReadOnlyList<MediaItemSummary> Video { get; } = Array.AsReadOnly(Video.ToArray());

    public IReadOnlyList<MediaItemSummary> Music { get; } = Array.AsReadOnly(Music.ToArray());

    public IReadOnlyList<MediaItemSummary> Games { get; } = Array.AsReadOnly(Games.ToArray());
}

public interface ILibraryService
{
    Task<IReadOnlyList<Library>> GetLibrariesAsync(CancellationToken ct = default);
    Task<Library> AddLibraryAsync(LibraryType type, string rootPath, CancellationToken ct = default);
    Task RemoveLibraryAsync(long libraryId, CancellationToken ct = default);

    Task<PagedResult<MediaItemSummary>> QueryItemsAsync(ItemQuery query, CancellationToken ct = default);
    Task<MediaItemDetail?> GetItemAsync(long itemId, CancellationToken ct = default);
    Task<IReadOnlyList<MediaFileInfo>> GetFilesAsync(long itemId, CancellationToken ct = default);
    Task<IReadOnlyList<SeasonInfo>> GetSeasonsAsync(long seriesId, CancellationToken ct = default);
    Task<IReadOnlyList<EpisodeInfo>> GetEpisodesAsync(long seasonId, CancellationToken ct = default);
    Task<IReadOnlyList<AlbumTrack>> GetAlbumTracksAsync(long albumId, CancellationToken ct = default);
    Task<IReadOnlyList<MediaItemSummary>> GetPendingItemsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<MediaItemSummary>> GetRecentlyAddedAsync(int limit, CancellationToken ct = default);

    event EventHandler<LibraryChangedEventArgs>? Changed;
}

public interface IScanService
{
    bool IsRunning { get; }
    Task<ScanSummary> ScanAsync(ScanScope scope, IProgress<ScanProgress>? progress = null, CancellationToken ct = default);
    event EventHandler<ScanCompletedEventArgs>? Completed;
}

public interface IRecognitionPlanner
{
    /// <summary>Produces the item and binding changes that a scan may commit with the observed file.</summary>
    Task<RecognitionPlan> PlanAsync(Library library, FileObservation file, CancellationToken ct = default);
}

public interface IRecognitionService
{
    Task<IReadOnlyList<RecognitionCandidate>> SearchCandidatesAsync(
        ItemType type, string query, int? year, CancellationToken ct = default);

    Task AcceptCandidateAsync(long itemId, RecognitionCandidate candidate, CancellationToken ct = default);
    Task<long> CreateManualItemAsync(ManualItemInput input, CancellationToken ct = default);
    Task UpdateManualItemAsync(long itemId, ManualItemInput input, CancellationToken ct = default);
    /// <summary>Assigns the season number to a local season selected directly or through one of its episodes.</summary>
    Task SetSeasonNumberAsync(long itemId, int seasonNumber, CancellationToken ct = default);
    Task DismissPendingAsync(long itemId, CancellationToken ct = default);
    Task RecheckAsync(long itemId, CancellationToken ct = default);
}

public interface IRecognitionCandidateSearch
{
    Task<OperationResult<IReadOnlyList<RecognitionCandidate>>> SearchWithStatusAsync(
        ItemType type, string query, int? year, CancellationToken ct = default);
}

public interface ISearchService
{
    Task<SearchResult> SearchAsync(string keyword, int limitPerGroup = 8, CancellationToken ct = default);
}

public interface IHomeService
{
    Task<HomeDashboard> GetDashboardAsync(CancellationToken ct = default);
}
