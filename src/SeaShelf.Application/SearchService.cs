using System.Text;
using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Application;

public sealed class SearchService(ISearchIndex index, IItemReader items) : ISearchService
{
    public async Task<SearchResult> SearchAsync(string keyword, int limitPerGroup = 8, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(keyword);
        ArgumentOutOfRangeException.ThrowIfNegative(limitPerGroup);
        ct.ThrowIfCancellationRequested();

        var term = keyword.Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant();
        if (term.Length == 0)
            return new SearchResult([], [], [], 0, 0, 0);

        var video = index.QueryAsync(term, ItemTypeMask.Movie | ItemTypeMask.Series, limitPerGroup, ct);
        var music = index.QueryAsync(term, ItemTypeMask.Album | ItemTypeMask.Track, limitPerGroup, ct);
        var games = index.QueryAsync(term, ItemTypeMask.Game, limitPerGroup, ct);
        await Task.WhenAll(video, music, games).ConfigureAwait(false);

        var videoPage = await video.ConfigureAwait(false);
        var musicPage = await music.ConfigureAwait(false);
        var gamesPage = await games.ConfigureAwait(false);
        var ids = videoPage.Hits.Concat(musicPage.Hits).Concat(gamesPage.Hits)
            .Select(x => x.ItemId).Distinct().ToArray();
        IReadOnlyList<MediaItemSummary> summaries = ids.Length == 0 ? []
            : await items.GetSummariesAsync(ids, ct).ConfigureAwait(false);
        var byId = summaries.ToDictionary(x => x.Id);

        MediaItemSummary[] Group(SearchPage page) => page.Hits.Take(limitPerGroup)
            .Where(hit => byId.ContainsKey(hit.ItemId)).Select(hit => byId[hit.ItemId]).ToArray();

        return new SearchResult(Group(videoPage), Group(musicPage), Group(gamesPage),
            videoPage.Total, musicPage.Total, gamesPage.Total);
    }
}
