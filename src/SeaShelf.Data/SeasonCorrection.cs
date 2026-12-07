using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data;

internal static class SeasonCorrection
{
    internal static async Task<bool> ApplyAsync(SeaShelfDbContext db, long itemId, int seasonNumber,
        DateTimeOffset now, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seasonNumber);
        var selected = await db.Items.FindAsync([itemId], ct).ConfigureAwait(false);
        var season = selected?.Type switch
        {
            ItemType.Season => selected,
            ItemType.Episode when selected.ParentId is { } seasonId =>
                await db.Items.FindAsync([seasonId], ct).ConfigureAwait(false),
            _ => null
        };
        if (season is not { Type: ItemType.Season, ParentId: { } seriesId } || season.LibraryId != selected?.LibraryId)
            throw new InvalidOperationException("此条目没有可调整的剧季。");

        var series = await db.Items.Include(x => x.Library).SingleOrDefaultAsync(x => x.Id == seriesId
            && x.LibraryId == season.LibraryId && x.Type == ItemType.Series, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("找不到此剧季所属的剧集。");
        if (await db.Items.AnyAsync(x => x.Id != season.Id && x.LibraryId == season.LibraryId &&
            x.ParentId == seriesId && x.Type == ItemType.Season && x.SeasonNumber == seasonNumber, ct).ConfigureAwait(false))
            throw new InvalidOperationException("这部剧已有目标季号，请选用其他季号。");

        var episodes = await db.Items.Where(x => x.LibraryId == season.LibraryId && x.Type == ItemType.Episode
                && x.ParentId == season.Id).Include(x => x.Files).ToArrayAsync(ct).ConfigureAwait(false);
        var files = episodes.SelectMany(x => x.Files);
        var directories = files.Select(x => Path.GetDirectoryName(x.Path)?.ToUpperInvariant()).Distinct().Take(2).ToArray();
        if (season.GroupingKey == null && directories is [string directory])
            season.GroupingKey = "directory:" + directory;

        if (season.SeasonNumber != seasonNumber)
        {
            season.SeasonNumber = seasonNumber;
            season.Title = seasonNumber == 0 ? "特别篇" : string.Create(CultureInfo.InvariantCulture, $"第 {seasonNumber} 季");
            season.SortTitle = ItemValues.TitleKey(season.Title);
        }

        season.MatchState = MatchState.ManualMatched;
        season.MatchConfidence = 1;
        ItemValues.Touch(season, now);
        foreach (var episode in episodes)
        {
            await UpdateEpisodeAsync(db, series, episode, seasonNumber, now, ct).ConfigureAwait(false);
        }

        return true;
    }

    private static async Task UpdateEpisodeAsync(SeaShelfDbContext db, ItemRow series, ItemRow episode, int seasonNumber,
        DateTimeOffset now, CancellationToken ct)
    {
        var id = series is { Provider: not null, ProviderId: { } seriesId } && episode.EpisodeNumber is { } number
            ? ItemValues.EpisodeProviderId(seriesId, seasonNumber, number) : null;
        var provider = id == null ? null : series.Provider;
        var changed = (episode.SeasonNumber, episode.Provider, episode.ProviderId) != (seasonNumber, provider, id);
        if (changed)
        {
            if (episode.ProviderId != null)
            {
                episode.Overview = null;
                episode.BackdropPath = null;
                if (!episode.PosterLocked)
                    episode.PosterPath = null;
            }

            if (episode.EpisodeNumber is { } episodeNumber)
            {
                var placeholder = string.Create(CultureInfo.InvariantCulture, $"第 {episodeNumber} 集");
                if (episode.MatchState != MatchState.ManualMatched || episode.Title == placeholder)
                {
                    episode.Title = placeholder;
                    episode.SortTitle = ItemValues.TitleKey(placeholder);
                    episode.MatchState = id == null ? MatchState.Unmatched : MatchState.AutoMatched;
                    episode.MatchConfidence = id == null ? 0 : series.MatchConfidence;
                }
            }

            episode.SeasonNumber = seasonNumber;
            episode.Provider = provider;
            episode.ProviderId = id;
            ItemValues.Touch(episode, now);
            await db.Queue.Where(x => x.ItemId == episode.Id && (provider == null || x.Provider != provider))
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        if (provider != null)
            await ScrapeRepository.EnqueueItemAsync(db, episode, provider, 100, now, ct, resetCompleted: changed)
                .ConfigureAwait(false);

        var binding = new RecognitionPlan(episode.Id, episode.Type, episode.Title, episode.Year, provider, id,
            episode.MatchConfidence ?? 0, MatchState.ManualMatched);
        foreach (var file in episode.Files)
            await RecognitionRepository.SaveBindingAsync(db, episode, Path.GetRelativePath(series.Library.RootPath, file.Path),
                file.SizeBytes, binding, now, ct).ConfigureAwait(false);
    }
}
