using Microsoft.EntityFrameworkCore;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data;

public sealed class HomeQueries(IDbContextFactory<SeaShelfDbContext> factory) : IHomeQueries
{
    public async Task<IReadOnlyList<ContinueWatchingItem>> GetContinueWatchingAsync(int limit, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var candidates = await db.Progress.AsNoTracking()
            .Where(x => !x.Completed && (x.Item.Type == ItemType.Movie || x.Item.Type == ItemType.Episode)
                && x.DurationMs > 0 && x.PositionMs >= x.DurationMs * 0.05
                && x.PositionMs < x.DurationMs * 0.95 && x.Item.Files.Any(f => !f.Missing))
            .OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.ItemId)
            .Select(x => new
            {
                x.ItemId,
                x.PositionMs,
                x.DurationMs,
                x.Item.SeasonNumber,
                x.Item.EpisodeNumber,
                SeriesId = x.Item.Parent == null ? null : x.Item.Parent.ParentId,
                SeriesTitle = x.Item.Parent == null || x.Item.Parent.Parent == null ? null : x.Item.Parent.Parent.Title
            }).ToArrayAsync(ct).ConfigureAwait(false);
        var selected = candidates.DistinctBy(x => x.SeriesId ?? x.ItemId).Take(limit).ToArray();
        var summaries = await ItemRepository.ReadSummariesAsync(db, selected.Select(x => x.ItemId).ToArray(), ct).ConfigureAwait(false);
        var byId = summaries.ToDictionary(x => x.Id);
        return selected.Where(x => byId.ContainsKey(x.ItemId)).Select(x => new ContinueWatchingItem(byId[x.ItemId], x.PositionMs,
            x.DurationMs.GetValueOrDefault(), x.SeriesTitle, x.SeasonNumber, x.EpisodeNumber)).ToArray();
    }

    public async Task<IReadOnlyList<MediaItemSummary>> GetRecentMusicAsync(int limit, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var ids = await db.Progress.AsNoTracking().Where(x => x.Item.Type == ItemType.Track || x.Item.Type == ItemType.Album)
            .GroupBy(x => x.Item.ParentId ?? x.ItemId)
            .Select(x => new { AlbumId = x.Key, Played = x.Max(y => y.UpdatedAt) })
            .OrderByDescending(x => x.Played).ThenBy(x => x.AlbumId).Take(limit)
            .Select(x => x.AlbumId).ToArrayAsync(ct).ConfigureAwait(false);
        return await ItemRepository.ReadSummariesAsync(db, ids, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameCard>> GetRecentGamesAsync(int limit, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Games.AsNoTracking().Where(x => x.LastPlayedAt != null)
            .OrderByDescending(x => x.LastPlayedAt).ThenBy(x => x.ItemId).Take(limit)
            .Select(GameRepository.Card).ToArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<LibraryType, int>> GetCountsAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var counts = await db.Items.AsNoTracking().GroupBy(x => x.Type)
            .Select(x => new { Type = x.Key, Count = x.Count() })
            .ToDictionaryAsync(x => x.Type, x => x.Count, ct).ConfigureAwait(false);
        return new Dictionary<LibraryType, int>
        {
            [LibraryType.Video] = counts.GetValueOrDefault(ItemType.Movie) + counts.GetValueOrDefault(ItemType.Series),
            [LibraryType.Music] = counts.GetValueOrDefault(ItemType.Album),
            [LibraryType.Game] = counts.GetValueOrDefault(ItemType.Game)
        };
    }
}
