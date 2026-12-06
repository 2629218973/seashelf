using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Application.Tests;

internal sealed class ServiceTestClock : TimeProvider
{
    private long elapsed;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref elapsed);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());
    public void Advance(TimeSpan duration) => Interlocked.Add(ref elapsed, duration.Ticks);
}

internal sealed class ServiceTestItems : IItemReader
{
    public Dictionary<long, MediaItemDetail> Details { get; } = [];
    public Dictionary<long, MediaItemSummary> Summaries { get; } = [];
    public IReadOnlyList<AlbumTrack> Tracks { get; set; } = [];
    public List<int> RecentLimits { get; } = [];

    public Task<MediaItemDetail?> GetItemAsync(long itemId, CancellationToken ct = default) =>
        Task.FromResult(Details.GetValueOrDefault(itemId));
    public Task<IReadOnlyList<AlbumTrack>> GetAlbumTracksAsync(long albumId, CancellationToken ct = default) =>
        Task.FromResult(Tracks);
    public Task<IReadOnlyList<MediaItemSummary>> GetSummariesAsync(IReadOnlyList<long> ids, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<MediaItemSummary>>(Summaries.Values.Where(x => ids.Contains(x.Id)).OrderByDescending(x => x.Id).ToArray());
    public Task<IReadOnlyList<MediaItemSummary>> GetRecentlyAddedAsync(int limit, CancellationToken ct = default)
    {
        RecentLimits.Add(limit);
        return Task.FromResult<IReadOnlyList<MediaItemSummary>>(Summaries.Values.Take(limit).ToArray());
    }

    public Task<PagedResult<MediaItemSummary>> QueryItemsAsync(ItemQuery query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<MediaFileInfo>> GetFilesAsync(long itemId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<SeasonInfo>> GetSeasonsAsync(long seriesId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<EpisodeInfo>> GetEpisodesAsync(long seasonId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<MediaItemSummary>> GetPendingItemsAsync(CancellationToken ct = default) => throw new NotSupportedException();
}
