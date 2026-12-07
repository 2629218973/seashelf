using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Application.Tests;

public sealed class RescanRepairTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullScanReclassifiesAutomaticallyBoundMoviesAndPreservesFilesAndProgress(bool repairOffline)
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var seriesDirectory = Path.Combine(library.RootPath, "示例剧 (2023)");
        var seasonDirectory = repairOffline ? seriesDirectory : Path.Combine(seriesDirectory, "Season 01");
        store.FileSystem.AddDirectory(seriesDirectory);
        store.FileSystem.AddDirectory(seasonDirectory);
        var names = Enumerable.Range(1, 27).Select(episode => repairOffline ? $"{episode:D2}.mkv" : $"示例剧.S01E{episode:D2}.mkv");
        var observed = names.Select(name => Observe(library, Path.Combine(seasonDirectory, name))).ToArray();
        var writes = observed.Select((file, index) => new ScanWrite(file,
            new RecognitionPlan(null, ItemType.Movie, $"旧影片 {index + 1}", 2023, "tmdb", $"{1000 + index}", 1,
                MatchState.AutoMatched, SaveBinding: true, EnqueueScrape: true))).ToArray();
        foreach (var file in observed)
            store.FileSystem.AddFile(file.Path, file.SizeBytes, file.ModifiedAtUtc);

        var old = await store.Scans.CommitAsync(library.Id, writes);
        await store.Progress.SaveAsync(new PlaybackProgress(old[0].ItemId, 12_000, 60_000, 2, false,
            store.Clock.GetUtcNow(), old[0].FileId));
        Assert.True(await store.Scrapes.SetManualCoverAsync(old[0].ItemId, "artwork/custom.jpg", store.Clock.GetUtcNow()));
        await store.RecognitionService().DismissPendingAsync(old[1].ItemId);
        store.Provider.Search = (type, _, _, _) => type == ItemType.Series
            ? new(OperationStatus.Success, [new("42", "示例剧", null, 2023, null)])
            : new(OperationStatus.NotFound, null);
        store.Network.SetOnline(!repairOffline);
        var scan = store.ScanService();

        Assert.Equal(27, (await scan.ScanAsync(new ScanScope())).Skipped);
        Assert.Equal(27, (await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Movie]))).Total);
        var complete = await scan.ScanAsync(new ScanScope(Full: true));
        Assert.Equal(0, complete.Failed);
        Assert.Equal(27, complete.Updated);
        Assert.Empty((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Movie]))).Items);
        var series = Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Series]))).Items);
        var season = Assert.Single(await store.Items.GetSeasonsAsync(series.Id));
        var episodes = await store.Items.GetEpisodesAsync(season.Id);
        Assert.Equal(Enumerable.Range(1, 27), episodes.Select(x => x.Number));
        Assert.Equal(12_000, episodes[0].PositionMs);
        var first = (await store.Items.GetItemAsync(episodes[0].Id))!;
        Assert.True(first.PosterLocked);
        Assert.Equal("artwork/custom.jpg", first.PosterPath);
        Assert.True((await store.Items.GetItemAsync(episodes[1].Id))?.RecognitionDismissed);
        if (repairOffline)
        {
            Assert.Equal(0, (await store.Scrapes.GetCountsAsync()).Pending);
            Assert.Empty(store.Provider.Searches);
            Assert.Null(await store.Recognition.FindBindingAsync(library.Id, observed[0].RelativePath, observed[0].SizeBytes));
            store.Network.SetOnline(true);
            await scan.ScanAsync(new ScanScope(Full: true));
            Assert.Equal(1, (await store.Scrapes.GetCountsAsync()).Pending);
            Assert.Null((await store.Items.GetSeasonsAsync(series.Id)).Single().Number);
            await store.RecognitionService().SetSeasonNumberAsync(season.Id, 1);
        }

        Assert.Equal(28, (await store.Scrapes.GetCountsAsync()).Pending);
        for (var index = 0; index < episodes.Count; index++)
        {
            var file = await store.Scans.FindAsync(library.Id, observed[index].Path);
            Assert.Equal(old[index].FileId, file!.FileId);
            Assert.Equal(episodes[index].Id, file.ItemId);
            var binding = await store.Recognition.FindBindingAsync(library.Id, observed[index].RelativePath, observed[index].SizeBytes);
            Assert.Equal($"42:1:{index + 1}", binding?.ProviderId);
        }

        await scan.ScanAsync(new ScanScope(Full: true));
        Assert.Equal(28, (await store.Scrapes.GetCountsAsync()).Pending);
        Assert.Equal(series.Id, Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Series]))).Items).Id);
        var scrape = store.ScrapeService();
        Assert.Equal(28, (await scrape.RunNowAsync()).Succeeded);
        await scan.ScanAsync(new ScanScope(Full: true));
        Assert.Equal(28, (await store.Scrapes.GetCountsAsync()).Done);
    }

    [Fact]
    public async Task ProgressFromActivePlaybackFollowsTheFileReclassifiedByFullScan()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var file = Observe(library, Path.Combine(library.RootPath, "示例剧.S01E01.mkv"));
        store.FileSystem.AddFile(file.Path, file.SizeBytes, file.ModifiedAtUtc);
        var old = Assert.Single(await store.Scans.CommitAsync(library.Id,
            [new ScanWrite(file, new RecognitionPlan(null, ItemType.Movie, "旧影片", 2023, "tmdb", "12", 1,
                MatchState.AutoMatched, SaveBinding: true, EnqueueScrape: true))]));
        var playback = new PlaybackProgress(old.ItemId, 12_000, 60_000, 2, false, store.Clock.GetUtcNow(), old.FileId);
        await store.Progress.SaveAsync(playback);
        await store.ScanService().ScanAsync(new ScanScope(Full: true));

        var moved = (await store.Scans.FindAsync(library.Id, file.Path))!;
        Assert.NotEqual(old.ItemId, moved.ItemId);
        var updated = playback with { PositionMs = 27_000, UpdatedAtUtc = playback.UpdatedAtUtc.AddSeconds(15) };
        await store.Progress.SaveAsync(updated);
        Assert.Equal(updated with { ItemId = moved.ItemId }, await store.Progress.GetAsync(moved.ItemId));
    }

    [Fact]
    public async Task FullScanKeepsUserMovieChoiceEvenWhenFilenameNowLooksEpisodic()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var file = Observe(library, Path.Combine(library.RootPath, "Special.Feature.S01E01.mkv"));
        store.FileSystem.AddFile(file.Path, file.SizeBytes, file.ModifiedAtUtc);
        var initial = Assert.Single(await store.Scans.CommitAsync(library.Id,
            [new ScanWrite(file, new RecognitionPlan(null, ItemType.Movie, "Manual Feature", 2024, "tmdb", "12", 1,
                MatchState.ManualMatched, SaveBinding: true, EnqueueScrape: true))]));
        await store.ScanService().ScanAsync(new ScanScope(Full: true));
        Assert.Equal(initial.ItemId, (await store.Scans.FindAsync(library.Id, file.Path))?.ItemId);
        Assert.Equal(ItemType.Movie, (await store.Recognition.GetRecognitionInfoAsync(initial.ItemId))?.Type);
        Assert.Empty(store.Provider.Searches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchingOneSeriesEnqueuesNumberedSiblingEpisodesButNotAnAmbiguousFile(bool chooseEpisode)
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var seriesDirectory = Path.Combine(library.RootPath, "示例剧 (2023)");
        var seasonDirectory = Path.Combine(seriesDirectory, "Season 01");
        store.FileSystem.AddDirectory(seriesDirectory);
        store.FileSystem.AddDirectory(seasonDirectory);
        foreach (var name in new[] { "S01E01.mkv", "S01E02.mkv", "S01E03-E04.mkv" })
            store.FileSystem.AddFile(Path.Combine(seasonDirectory, name));
        store.Network.SetOnline(false);
        var scan = store.ScanService();
        await scan.ScanAsync(new ScanScope());

        var series = Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Series]))).Items);
        var season = Assert.Single(await store.Items.GetSeasonsAsync(series.Id));
        var episodes = await store.Items.GetEpisodesAsync(season.Id);
        Assert.Equal(3, episodes.Count);
        Assert.Equal(0, (await store.Scrapes.GetCountsAsync()).Pending);
        var service = store.RecognitionService();
        var candidate = new RecognitionCandidate("tmdb", "42", "示例剧", null, 2023, 1, null);
        var selected = chooseEpisode ? episodes.Single(x => x.Number == 2).Id : series.Id;
        await service.AcceptCandidateAsync(selected, candidate);

        Assert.Equal(3, (await store.Scrapes.GetCountsAsync()).Pending);
        foreach (var episode in episodes)
        {
            var info = (await store.Recognition.GetRecognitionInfoAsync(episode.Id))!;
            if (episode.Number == 0)
            {
                Assert.Null(info.ProviderId);
                Assert.Contains(info.State, new[] { MatchState.Unmatched, MatchState.Suggested });
                continue;
            }

            Assert.Equal($"42:1:{episode.Number}", info.ProviderId);
            Assert.Equal(MatchState.ManualMatched, info.State);
        }

        await scan.ScanAsync(new ScanScope(Full: true));
        Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Series]))).Items);
        Assert.Equal(3, (await store.Scrapes.GetCountsAsync()).Pending);
    }

    private static FileObservation Observe(Library library, string fullPath) =>
        new(fullPath, Path.GetRelativePath(library.RootPath, fullPath), 100, DateTimeOffset.UnixEpoch);
}
