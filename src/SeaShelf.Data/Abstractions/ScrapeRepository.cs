using SeaShelf.Domain;

namespace SeaShelf.Data.Abstractions;

public enum ScrapeEntryState { Pending, Running, Done, Failed }

public sealed record ScrapeWorkItem(
    long QueueId, long ItemId, string Provider, ScrapeEntryState State,
    int Priority, int Attempts, DateTimeOffset? NextAttemptAt, string? LastError, long Generation);

public sealed record ScrapeItem(
    long ItemId, ItemType Type, string Title, string? Provider, string? ProviderId, bool PosterLocked,
    DateTimeOffset UpdatedAtUtc, string? PosterPath, int? SeasonNumber, int? EpisodeNumber,
    long? ParentId, string? SeriesProviderId);

public sealed record ScrapeMetadataUpdate(
    string? OriginalTitle, int? Year, string? Overview, string? Genres,
    string? PosterPath, string? BackdropPath, string? Title = null);

public sealed record ScrapeCounts(int Pending, int Running, int Done, int Failed, string? LastError);

public interface IScrapeRepository
{
    Task EnqueueAsync(
        IReadOnlyCollection<long> itemIds, string provider, int priority, DateTimeOffset now,
        CancellationToken ct = default);
    Task<ScrapeCounts> GetCountsAsync(CancellationToken ct = default);
    Task<ScrapeWorkItem?> ClaimNextAsync(DateTimeOffset now, CancellationToken ct = default);
    Task<ScrapeItem?> GetItemAsync(long itemId, CancellationToken ct = default);
    Task<bool> TryApplyMetadataAsync(
        long itemId, string provider, string providerId, DateTimeOffset expectedUpdatedAtUtc,
        ScrapeMetadataUpdate update, DateTimeOffset now, CancellationToken ct = default);
    Task SetOutcomeAsync(
        long queueId, long generation, ScrapeEntryState state, int attempts, DateTimeOffset? nextAttemptAt,
        string? error, DateTimeOffset now, CancellationToken ct = default);
    Task RecoverRunningAsync(DateTimeOffset now, CancellationToken ct = default);
    Task RequeueFailedAsync(DateTimeOffset now, CancellationToken ct = default);
    Task<bool> SetManualCoverAsync(
        long itemId, string localPosterPath, DateTimeOffset now, CancellationToken ct = default);
    Task<bool> RestoreAutomaticCoverAsync(
        long itemId, string provider, DateTimeOffset now, CancellationToken ct = default);
}
