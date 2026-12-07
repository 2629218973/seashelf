using SeaShelf.Domain;

namespace SeaShelf.Data.Abstractions;

public interface IDbWriteGate
{
    Task<IDisposable> EnterAsync(CancellationToken ct = default);
}

public interface ILibraryRepository
{
    Task<IReadOnlyList<Library>> GetLibrariesAsync(CancellationToken ct = default);
    Task<Library> AddLibraryAsync(LibraryType type, string rootPath, CancellationToken ct = default);
    Task<bool> RemoveLibraryAsync(long libraryId, CancellationToken ct = default);
}

public interface IItemReader
{
    Task<PagedResult<MediaItemSummary>> QueryItemsAsync(ItemQuery query, CancellationToken ct = default);
    Task<MediaItemDetail?> GetItemAsync(long itemId, CancellationToken ct = default);
    Task<IReadOnlyList<MediaItemSummary>> GetSummariesAsync(
        IReadOnlyList<long> itemIds, CancellationToken ct = default);
    Task<IReadOnlyList<MediaFileInfo>> GetFilesAsync(long itemId, CancellationToken ct = default);
    Task<IReadOnlyList<SeasonInfo>> GetSeasonsAsync(long seriesId, CancellationToken ct = default);
    Task<IReadOnlyList<EpisodeInfo>> GetEpisodesAsync(long seasonId, CancellationToken ct = default);
    Task<IReadOnlyList<AlbumTrack>> GetAlbumTracksAsync(long albumId, CancellationToken ct = default);
    Task<IReadOnlyList<MediaItemSummary>> GetPendingItemsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<MediaItemSummary>> GetRecentlyAddedAsync(int limit, CancellationToken ct = default);
}

public sealed record ItemRecognitionInfo(
    long ItemId, long LibraryId, ItemType Type, string Title, string? OriginalTitle, int? Year,
    string? Provider, string? ProviderId, MatchState State, double? Confidence, long? ParentId,
    int? SeasonNumber, int? EpisodeNumber);

public interface IRecognitionReader
{
    Task<ItemRecognitionInfo?> GetRecognitionInfoAsync(long itemId, CancellationToken ct = default);
    Task<ItemRecognitionInfo?> FindBindingAsync(
        long libraryId, string relativePath, long sizeBytes, CancellationToken ct = default);
    Task<IReadOnlyList<ItemRecognitionInfo>> FindCandidatesAsync(
        long libraryId, ItemType type, string normalizedTitle, int? year, string? provider,
        string? providerId, CancellationToken ct = default);
}

public interface IRecognitionWriter
{
    Task<long> CreateItemAsync(
        long libraryId, ItemType type, string title, int? year, string? originalTitle, long? parentId,
        CancellationToken ct = default);
    Task<bool> ApplyRecognitionAsync(long itemId, RecognitionPlan plan, CancellationToken ct = default);
    Task SetSeasonNumberAsync(long itemId, int seasonNumber, CancellationToken ct = default);
    Task<bool> SetDismissedAsync(long itemId, bool dismissed, CancellationToken ct = default);
}

public sealed record PlaybackProgress(
    long ItemId, long PositionMs, long? DurationMs, int PlayCount, bool Completed,
    DateTimeOffset UpdatedAtUtc, long? LastFileId);

public interface IProgressRepository
{
    Task<PlaybackProgress?> GetAsync(long itemId, CancellationToken ct = default);
    Task SaveAsync(PlaybackProgress progress, CancellationToken ct = default);
}

public interface IHomeQueries
{
    Task<IReadOnlyList<ContinueWatchingItem>> GetContinueWatchingAsync(int limit, CancellationToken ct = default);
    Task<IReadOnlyList<MediaItemSummary>> GetRecentMusicAsync(int limit, CancellationToken ct = default);
    Task<IReadOnlyList<GameCard>> GetRecentGamesAsync(int limit, CancellationToken ct = default);
    Task<IReadOnlyDictionary<LibraryType, int>> GetCountsAsync(CancellationToken ct = default);
}

public sealed record DatabaseSnapshot(int SchemaVersion, int ItemCount);

public interface IDatabaseMaintenance
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<DatabaseSnapshot> CreateSnapshotAsync(string destinationPath, CancellationToken ct = default);
}
