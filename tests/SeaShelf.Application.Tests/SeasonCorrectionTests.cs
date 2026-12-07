using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.Application.Tests;

public sealed class SeasonCorrectionTests
{
    [Fact]
    public async Task CorrectSeasonPreservesEpisodeFilesAndRequeuesAllCorrectedProviderRequests()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var directory = Path.Combine(library.RootPath, "剑来");
        store.FileSystem.AddDirectory(directory);
        var series = new RecognitionPlan(null, ItemType.Series, "剑来", 2024, "tmdb", "259537", 1,
            MatchState.ManualMatched, EnqueueScrape: true, GroupingKey: "directory:" + directory.ToUpperInvariant());
        var wrongSeason = Season(series, 1);
        var writes = Enumerable.Range(1, 27).Select(number =>
        {
            var path = Path.Combine(directory, $"{number:D2} 4K.mp4");
            store.FileSystem.AddFile(path);
            return EpisodeWrite(library, path, wrongSeason, number);
        }).ToArray();
        var old = await store.Scans.CommitAsync(library.Id, writes);
        var first = (await store.Recognition.GetRecognitionInfoAsync(old[0].ItemId))!;
        var seasonId = first.ParentId!.Value;
        var progress = new PlaybackProgress(first.ItemId, 120_000, 600_000, 3, false, store.Clock.GetUtcNow(), old[0].FileId);
        await store.Progress.SaveAsync(progress);
        Assert.True(await store.Scrapes.SetManualCoverAsync(old[0].ItemId, "custom.jpg", store.Clock.GetUtcNow()));
        var manualTitle = (await store.Recognition.GetRecognitionInfoAsync(old[2].ItemId))!;
        await store.RecognitionService().UpdateManualItemAsync(manualTitle.ItemId,
            new ManualItemInput(library.Id, ItemType.Episode, "个人标题", null, null, manualTitle.ParentId));

        var scraper = store.ScrapeService();
        Assert.Equal(28, (await scraper.RunNowAsync()).Succeeded);
        await store.Scrapes.EnqueueAsync([old[3].ItemId, old[4].ItemId], "tmdb", 100, store.Clock.GetUtcNow());
        var retry = (await store.Scrapes.ClaimNextAsync(store.Clock.GetUtcNow()))!;
        await store.Scrapes.SetOutcomeAsync(retry.QueueId, retry.Generation, ScrapeEntryState.Pending,
            2, store.Clock.GetUtcNow().AddHours(1), "旧季不存在", store.Clock.GetUtcNow());
        var running = (await store.Scrapes.ClaimNextAsync(store.Clock.GetUtcNow()))!;
        var stalePlan = await store.RecognitionService().PlanAsync(library, writes[0].File with { FullScan = true });

        await store.Recognition.SetSeasonNumberAsync(seasonId, 2);
        await store.Scans.CommitAsync(library.Id, [new ScanWrite(writes[0].File, stalePlan)]);
        await store.Scrapes.SetOutcomeAsync(running.QueueId, running.Generation, ScrapeEntryState.Failed,
            3, null, "旧季不存在", store.Clock.GetUtcNow());

        var seriesItem = Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Series]))).Items);
        var season = Assert.Single(await store.Items.GetSeasonsAsync(seriesItem.Id));
        Assert.Equal(seasonId, season.Id);
        Assert.Equal(2, season.Number);
        Assert.Equal("第 2 季", season.Title);
        Assert.Equal(progress, await store.Progress.GetAsync(first.ItemId));
        var locked = (await store.Items.GetItemAsync(first.ItemId))!;
        Assert.True(locked.PosterLocked);
        Assert.Equal("custom.jpg", locked.PosterPath);
        var cleared = (await store.Items.GetItemAsync(old[1].ItemId))!;
        Assert.Null(cleared.PosterPath);
        Assert.Null(cleared.Overview);
        Assert.Equal(27, (await store.Scrapes.GetCountsAsync()).Pending);
        Assert.Null((await store.Scrapes.GetCountsAsync()).LastError);
        for (var index = 0; index < old.Count; index++)
        {
            var file = (await store.Scans.FindAsync(library.Id, writes[index].File.Path))!;
            Assert.Equal((old[index].ItemId, old[index].FileId), (file.ItemId, file.FileId));
            var info = (await store.Recognition.GetRecognitionInfoAsync(file.ItemId))!;
            Assert.Equal((2, $"259537:2:{index + 1}"), (info.SeasonNumber, info.ProviderId));
        }

        await store.ScanService().ScanAsync(new ScanScope(Full: true));
        Assert.Single(await store.Items.GetSeasonsAsync(seriesItem.Id));
        store.Provider.Episode = (id, number, episode, _) => Task.FromResult(
            id == "259537" && number == 2
                ? new OperationResult<EpisodeMetadata>(OperationStatus.Success, new(number, episode, $"正确标题 {episode}", "季 2 简介", null))
                : new OperationResult<EpisodeMetadata>(OperationStatus.NotFound, null));
        Assert.Equal(27, (await scraper.RunNowAsync()).Succeeded);
        Assert.Equal(28, (await store.Scrapes.GetCountsAsync()).Done);
        Assert.Equal("正确标题 1", (await store.Items.GetItemAsync(old[0].ItemId))?.Title);
        Assert.Equal("个人标题", (await store.Items.GetItemAsync(old[2].ItemId))?.Title);
    }

    [Fact]
    public async Task CorrectSeasonRejectsAnOccupiedNumberWithoutChangingEpisodes()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var series = new RecognitionPlan(null, ItemType.Series, "示例剧", 2023, "tmdb", "42", 1,
            MatchState.ManualMatched);
        var writes = new[] { 1, 2 }.Select(number => EpisodeWrite(library,
            Path.Combine(library.RootPath, $"S{number:D2}E01.mkv"), Season(series, number), 1)).ToArray();
        var items = await store.Scans.CommitAsync(library.Id, writes);
        var existing = (await store.Recognition.GetRecognitionInfoAsync(items[0].ItemId))!;

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.Recognition.SetSeasonNumberAsync(existing.ItemId, 2));
        Assert.Equal(existing, await store.Recognition.GetRecognitionInfoAsync(existing.ItemId));
        Assert.Equal(2, (await store.Scrapes.GetCountsAsync()).Pending);
    }

    [Fact]
    public async Task ConfirmingSeriesFromAnEarlierEpisodePlanKeepsTheCorrectedSeason()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var series = new RecognitionPlan(null, ItemType.Series, "示例剧", 2023, "tmdb", "42", 1, MatchState.ManualMatched);
        var write = EpisodeWrite(library, Path.Combine(library.RootPath, "S01E01.mkv"), Season(series, 1), 1);
        var episode = Assert.Single(await store.Scans.CommitAsync(library.Id, [write]));
        var seriesItem = Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Series]))).Items);
        var season = Assert.Single(await store.Items.GetSeasonsAsync(seriesItem.Id));
        var staleSeries = series with { ExistingItemId = seriesItem.Id };
        var staleSeason = Season(staleSeries, 1) with { ExistingItemId = season.Id };
        var stalePlan = write.Recognition with { ExistingItemId = episode.ItemId, Parent = staleSeason };

        await store.Recognition.SetSeasonNumberAsync(season.Id, 2);
        Assert.True(await store.Recognition.ApplyRecognitionAsync(episode.ItemId, stalePlan));

        Assert.Equal(2, Assert.Single(await store.Items.GetSeasonsAsync(seriesItem.Id)).Number);
        var info = (await store.Recognition.GetRecognitionInfoAsync(episode.ItemId))!;
        Assert.Equal((2, "42:2:1"), (info.SeasonNumber, info.ProviderId));
    }

    [Fact]
    public async Task CorrectSeasonAttachesNewBareNumberedFilesToTheSameSeason()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var directory = Path.Combine(library.RootPath, "示例剧 (2023)");
        store.FileSystem.AddDirectory(directory);
        foreach (var number in Enumerable.Range(1, 3))
            store.FileSystem.AddFile(Path.Combine(directory, $"{number:D2} 4K.mp4"));
        store.Provider.Search = (type, _, _, _) => type == ItemType.Series
            ? new(OperationStatus.Success, [new("42", "示例剧", null, 2023, null)])
            : new(OperationStatus.NotFound, null);
        var scan = store.ScanService();
        await scan.ScanAsync(new ScanScope());
        var series = Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Series]))).Items);
        var season = Assert.Single(await store.Items.GetSeasonsAsync(series.Id));
        await store.Recognition.SetSeasonNumberAsync(season.Id, 2);

        store.Network.SetOnline(false);
        var newPath = Path.Combine(directory, "04 4K.mp4");
        store.FileSystem.AddFile(newPath);
        await scan.ScanAsync(new ScanScope());

        Assert.Equal(season.Id, Assert.Single(await store.Items.GetSeasonsAsync(series.Id)).Id);
        var file = (await store.Scans.FindAsync(library.Id, newPath))!;
        var info = (await store.Recognition.GetRecognitionInfoAsync(file.ItemId))!;
        Assert.Equal((season.Id, 2, "42:2:4"), (info.ParentId, info.SeasonNumber, info.ProviderId));
        Assert.Equal(5, (await store.Scrapes.GetCountsAsync()).Pending);
    }

    private static RecognitionPlan Season(RecognitionPlan series, int number) =>
        new(null, ItemType.Season, $"第 {number} 季", null, null, null, 1, series.MatchState,
            SeasonNumber: number, Parent: series);

    private static ScanWrite EpisodeWrite(Library library, string path, RecognitionPlan season, int number) =>
        new(new FileObservation(path, Path.GetRelativePath(library.RootPath, path), 100, DateTimeOffset.UnixEpoch),
            new RecognitionPlan(null, ItemType.Episode, $"第 {number} 集", null, "tmdb",
                $"{season.Parent!.ProviderId}:{season.SeasonNumber}:{number}", 1, season.MatchState,
                SeasonNumber: season.SeasonNumber, EpisodeNumber: number, Parent: season, SaveBinding: true, EnqueueScrape: true));
}
