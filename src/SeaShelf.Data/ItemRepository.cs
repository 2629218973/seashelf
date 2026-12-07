using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data;

public sealed class ItemRepository(IDbContextFactory<SeaShelfDbContext> factory) : IItemReader
{
    internal static readonly Expression<Func<ItemRow, MediaItemSummary>> Summary = item => new MediaItemSummary(
        item.Id, item.Type, item.Title, item.OriginalTitle, item.Year, item.PosterPath, item.MatchState,
        (item.Files.Any() || item.Children.Any(child => child.Files.Any() || child.Children.Any(episode => episode.Files.Any())))
        && !item.Files.Any(file => !file.Missing)
        && !item.Children.Any(child => child.Files.Any(file => !file.Missing)
            || child.Children.Any(episode => episode.Files.Any(file => !file.Missing))));

    internal static readonly Expression<Func<FileRow, MediaFileInfo>> FileInfo = file => new MediaFileInfo(
        file.Id, file.Path, file.SizeBytes, file.DurationMs, file.Width, file.Height, file.VideoCodec, file.Missing);

    public async Task<PagedResult<MediaItemSummary>> QueryItemsAsync(ItemQuery query, CancellationToken ct = default)
    {
        var offset = ItemValues.PageOffset(query.Page, query.PageSize);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var items = db.Items.AsNoTracking();
        if (query.Types.Count != 0)
            items = items.Where(x => query.Types.Contains(x.Type));

        if (query.IsAnimation is { } animation)
        {
            var animated = items.Where(x => x.Genres != null &&
                (EF.Functions.Like(x.Genres, "%动画%") || EF.Functions.Like(x.Genres, "%动漫%") ||
                 EF.Functions.Like(x.Genres, "%Animation%") || EF.Functions.Like(x.Genres, "%Anime%")));
            items = animation ? animated : items.Where(x => x.Genres == null ||
                !(EF.Functions.Like(x.Genres, "%动画%") || EF.Functions.Like(x.Genres, "%动漫%") ||
                  EF.Functions.Like(x.Genres, "%Animation%") || EF.Functions.Like(x.Genres, "%Anime%")));
        }

        items = ItemValues.FilterKeyword(items, query.Keyword);
        var total = await items.CountAsync(ct).ConfigureAwait(false);
        var sorted = query.Sort switch
        {
            ItemSort.Title => Order(items, x => x.Title, query.Descending),
            ItemSort.Year => Order(items, x => x.Year, query.Descending),
            ItemSort.Artist => Order(items, x => x.Artist, query.Descending),
            ItemSort.LastPlayed => Order(items, x => x.Progress == null ? (DateTimeOffset?)null : x.Progress.UpdatedAt, query.Descending),
            _ => Order(items, x => x.CreatedAt, query.Descending)
        };
        var results = await sorted.ThenBy(x => x.Id).Skip(offset).Take(query.PageSize)
            .Select(Summary).ToArrayAsync(ct).ConfigureAwait(false);
        return new PagedResult<MediaItemSummary>(results, total, query.Page, query.PageSize);
    }

    public async Task<MediaItemDetail?> GetItemAsync(long itemId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var item = await db.Items.AsNoTracking().SingleOrDefaultAsync(x => x.Id == itemId, ct).ConfigureAwait(false);
        if (item == null)
            return null;

        var files = await ReadFilesAsync(db, itemId, ct).ConfigureAwait(false);
        var seasons = item.Type == ItemType.Series ? await ReadSeasonsAsync(db, itemId, ct).ConfigureAwait(false) : [];
        return new MediaItemDetail(item.Id, item.Type, item.Title, item.OriginalTitle, item.Year, item.Overview,
            item.Genres, item.PosterPath, item.BackdropPath, item.SeasonNumber, item.EpisodeNumber, item.Artist,
            item.MatchState, files, seasons, item.RecognitionDismissed, item.PosterLocked, item.ParentId);
    }

    public async Task<IReadOnlyList<MediaItemSummary>> GetSummariesAsync(IReadOnlyList<long> itemIds, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await ReadSummariesAsync(db, itemIds, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MediaFileInfo>> GetFilesAsync(long itemId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await ReadFilesAsync(db, itemId, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SeasonInfo>> GetSeasonsAsync(long seriesId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await ReadSeasonsAsync(db, seriesId, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<EpisodeInfo>> GetEpisodesAsync(long seasonId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Items.AsNoTracking().Where(x => x.ParentId == seasonId && x.Type == ItemType.Episode)
            .OrderBy(x => x.EpisodeNumber).ThenBy(x => x.Id)
            .Select(x => new EpisodeInfo(x.Id, x.EpisodeNumber ?? 0, x.Title,
                (x.Progress != null ? x.Progress.DurationMs : null) ?? x.Files.Where(f => f.DurationMs != null)
                    .OrderBy(f => f.Missing).ThenBy(f => f.Id).Select(f => f.DurationMs).FirstOrDefault() ?? 0,
                x.Progress != null && x.Progress.Completed, x.PosterPath, x.Progress == null ? 0 : x.Progress.PositionMs,
                x.Files.Any() && !x.Files.Any(f => !f.Missing)))
            .ToArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AlbumTrack>> GetAlbumTracksAsync(long albumId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Files.AsNoTracking().Where(f => f.Item.ParentId == albumId && f.Item.Type == ItemType.Track)
            .OrderBy(f => f.Item.DiscNumber == null).ThenBy(f => f.Item.DiscNumber)
            .ThenBy(f => f.Item.TrackNumber == null).ThenBy(f => f.Item.TrackNumber)
            .ThenBy(f => f.Item.Title).ThenBy(f => f.Id)
            .Select(f => new AlbumTrack(f.ItemId,
                new MediaFileInfo(f.Id, f.Path, f.SizeBytes, f.DurationMs, f.Width, f.Height, f.VideoCodec, f.Missing),
                f.Item.Title, f.Item.Artist, f.Item.DiscNumber, f.Item.TrackNumber))
            .ToArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MediaItemSummary>> GetPendingItemsAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Items.AsNoTracking().Where(x => !x.RecognitionDismissed
                && (x.Type == ItemType.Movie || x.Type == ItemType.Series || x.Type == ItemType.Episode)
                && (x.MatchState == MatchState.Unmatched || x.MatchState == MatchState.Suggested || x.MatchState == MatchState.Failed))
            .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).Select(Summary).ToArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MediaItemSummary>> GetRecentlyAddedAsync(int limit, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Items.AsNoTracking().Where(x => x.Type != ItemType.Season && x.Type != ItemType.Episode)
            .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).Take(limit).Select(Summary).ToArrayAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<MediaItemSummary[]> ReadSummariesAsync(SeaShelfDbContext db, IReadOnlyList<long> itemIds, CancellationToken ct)
    {
        var summaries = await db.Items.AsNoTracking().Where(x => itemIds.Contains(x.Id)).Select(Summary)
            .ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
        return itemIds.Where(summaries.ContainsKey).Select(id => summaries[id]).ToArray();
    }

    private static Task<MediaFileInfo[]> ReadFilesAsync(SeaShelfDbContext db, long id, CancellationToken ct) =>
        db.Files.AsNoTracking().Where(x => x.ItemId == id).OrderBy(x => x.Id).Select(FileInfo).ToArrayAsync(ct);

    private static Task<SeasonInfo[]> ReadSeasonsAsync(SeaShelfDbContext db, long id, CancellationToken ct) =>
        db.Items.AsNoTracking().Where(x => x.ParentId == id && x.Type == ItemType.Season)
            .OrderBy(x => x.SeasonNumber == null).ThenBy(x => x.SeasonNumber).ThenBy(x => x.Id)
            .Select(x => new SeasonInfo(x.Id, x.SeasonNumber, x.Title, x.Children.Count(y => y.Type == ItemType.Episode)))
            .ToArrayAsync(ct);

    private static IOrderedQueryable<ItemRow> Order<T>(IQueryable<ItemRow> items,
        Expression<Func<ItemRow, T>> key, bool descending) => descending ? items.OrderByDescending(key) : items.OrderBy(key);
}
