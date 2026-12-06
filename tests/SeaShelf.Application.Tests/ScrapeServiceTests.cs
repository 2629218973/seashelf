using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.Application.Tests;

public sealed class ScrapeServiceTests
{
    [Fact]
    public async Task QueueIsIdempotentAndClaimedByPriorityThenId()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var retry = await store.CreateMatchedAsync(library, "10");
        var first = await store.CreateMatchedAsync(library, "20");
        var second = await store.CreateMatchedAsync(library, "30");
        await SetConcurrencyAsync(store, 1);
        await using var service = store.ScrapeService();
        await service.EnqueueAsync([retry], ScrapeReason.Retry);
        await service.EnqueueAsync([first, second], ScrapeReason.NewItem);
        await service.EnqueueAsync([first, first], ScrapeReason.Manual);
        Assert.Equal(3, (await service.GetStatusAsync()).Pending);
        Assert.Equal(3L, await store.SqlAsync("SELECT count(*) FROM scrape_queue;"));

        var summary = await service.RunNowAsync();
        Assert.Equal(new ScrapeRunSummary(3, 0, 0, false), summary);
        Assert.Equal(new[] { "20", "30", "10" }, store.Provider.DetailRequests.Select(request => request.Id));
        Assert.Equal(3, (await service.GetStatusAsync()).Done);
    }

    [Fact]
    public async Task ManualRunsShareOneSchedulerAndNeverExceedConfiguredConcurrency()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var ids = new List<long>();
        for (var index = 1; index <= 5; index++)
            ids.Add(await store.CreateMatchedAsync(library, index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        await SetConcurrencyAsync(store, 2);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var twoRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var started = 0;
        store.Provider.Movie = async (id, ct) =>
        {
            Assert.InRange(Interlocked.Increment(ref active), 1, 2);
            if (Interlocked.Increment(ref started) == 2)
                twoRunning.TrySetResult();
            try
            {
                await release.Task.WaitAsync(ct);
                return CoreTestProvider.MovieResult(id);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        };
        await using var service = store.ScrapeService();
        await service.EnqueueAsync(ids, ScrapeReason.NewItem);
        var running = service.RunNowAsync();
        var another = service.RunNowAsync();
        try
        {
            await twoRunning.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, (await service.GetStatusAsync()).Running);
            Assert.Equal(2, Volatile.Read(ref started));
            Assert.False(another.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(5, (await running).Succeeded);
        Assert.Equal(0, (await another).Succeeded);
        Assert.Equal(5, Volatile.Read(ref started));
    }

    [Fact]
    public async Task BackoffStartsAtSixtySecondsAndFifthFailureCanBeRetriedManually()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var item = await store.CreateMatchedAsync(library, "1");
        store.Provider.Movie = (_, _) => Task.FromResult(new OperationResult<MovieMetadata>(OperationStatus.Failed, null, "test error"));
        await using var service = store.ScrapeService();
        await service.EnqueueAsync([item], ScrapeReason.NewItem);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            Assert.Equal(1, (await service.RunNowAsync()).Failed);
            Assert.Equal((long)attempt, await store.SqlAsync("SELECT attempts FROM scrape_queue;"));
            Assert.Equal(0, (await service.RunNowAsync()).Failed);
            if (attempt < 5)
            {
                Assert.Equal(1, (await service.GetStatusAsync()).Pending);
                var delay = TimeSpan.FromSeconds(30 * (1 << attempt));
                store.Clock.Advance(delay - TimeSpan.FromSeconds(1));
                Assert.Equal(0, (await service.RunNowAsync()).Failed);
                store.Clock.Advance(TimeSpan.FromSeconds(1));
            }
        }

        Assert.Equal(1, (await service.GetStatusAsync()).Failed);
        Assert.Equal("test error", (await service.GetStatusAsync()).LastError);
        Assert.Equal(5, store.Provider.DetailRequests.Count);
        await service.RetryFailedAsync();
        Assert.Equal(0L, await store.SqlAsync("SELECT attempts FROM scrape_queue;"));
        store.Provider.Movie = null;
        Assert.Equal(1, (await service.RunNowAsync()).Succeeded);
    }

    [Fact]
    public async Task OfflinePausedAndUnconfiguredReturnPendingWithoutAttemptsAndOnlineWakesBackground()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var item = await store.CreateMatchedAsync(library, "1");
        await using var service = store.ScrapeService();
        await service.EnqueueAsync([item], ScrapeReason.NewItem);

        service.Pause();
        Assert.Equal(new ScrapeRunSummary(0, 0, 1, false), await service.RunNowAsync());
        Assert.True((await service.GetStatusAsync()).IsPaused);
        service.Resume();
        var settings = store.Settings.Current;
        await store.Settings.SaveAsync(settings with { Metadata = settings.Metadata with { TmdbApiKey = null } });
        Assert.Equal(new ScrapeRunSummary(0, 0, 1, false), await service.RunNowAsync());
        Assert.Empty(store.Provider.DetailRequests);
        await store.Settings.SaveAsync(settings);

        store.Provider.Movie = (_, _) => Task.FromResult(new OperationResult<MovieMetadata>(OperationStatus.Offline, null));
        Assert.Equal(new ScrapeRunSummary(0, 0, 1, true), await service.RunNowAsync());
        Assert.Equal(0L, await store.SqlAsync("SELECT attempts FROM scrape_queue;"));
        store.Provider.DetailRequests.Clear();
        store.Provider.Movie = null;
        store.Network.SetOnline(false);
        var offline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ProgressChanged += (_, args) =>
        {
            if (!args.Message.Status.IsOnline && args.Message.Status.Pending == 1)
                offline.TrySetResult();
            if (args.Message.Status.Done == 1)
                completed.TrySetResult();
        };
        service.Start();
        await offline.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(store.Provider.DetailRequests);
        store.Network.SetOnline(true);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(store.Provider.DetailRequests);
        Assert.Equal(0L, await store.SqlAsync("SELECT attempts FROM scrape_queue;"));
    }

    [Fact]
    public async Task RestartRecoversRunningAndCancellationReturnsClaimedWorkToPending()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var item = await store.CreateMatchedAsync(library, "1");
        await store.Scrapes.EnqueueAsync([item], "tmdb", 100, store.Clock.GetUtcNow());
        Assert.NotNull(await store.Scrapes.ClaimNextAsync(store.Clock.GetUtcNow()));
        var request = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Provider.Movie = async (id, ct) =>
        {
            request.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return CoreTestProvider.MovieResult(id);
        };
        await using var service = store.ScrapeService();
        using var cancellation = new CancellationTokenSource();
        var run = service.RunNowAsync(cancellation.Token);
        await request.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(1, (await service.GetStatusAsync()).Pending);
        Assert.Equal(0, (await service.GetStatusAsync()).Running);
        Assert.Equal(0L, await store.SqlAsync("SELECT attempts FROM scrape_queue;"));
        store.Provider.Movie = null;
        Assert.Equal(1, (await service.RunNowAsync()).Succeeded);
    }

    [Fact]
    public async Task StaleVersionRereadsPosterLockAndArtworkFailureDoesNotFailMetadata()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var item = await store.CreateMatchedAsync(library, "1");
        store.Artwork.OnDownload = async (path, kind, _) =>
        {
            if (kind == ArtworkKind.Poster)
            {
                Assert.True(await store.Scrapes.SetManualCoverAsync(item, "custom.png", store.Clock.GetUtcNow()));
                return path;
            }
            throw new IOException("test artwork failure");
        };
        await using var service = store.ScrapeService();
        await service.EnqueueAsync([item], ScrapeReason.NewItem);
        Assert.Equal(1, (await service.RunNowAsync()).Succeeded);
        var detail = await store.Items.GetItemAsync(item);
        Assert.Equal("custom.png", detail?.PosterPath);
        Assert.True(detail?.PosterLocked);
        Assert.Equal("电影简介", detail?.Overview);
        Assert.Null(detail?.BackdropPath);

        await service.RestoreAutomaticCoverAsync(item);
        Assert.Equal("custom.png", (await store.Items.GetItemAsync(item))?.PosterPath);
        Assert.False((await store.Items.GetItemAsync(item))?.PosterLocked);
        store.Artwork.OnDownload = null;
        Assert.Equal(1, (await service.RunNowAsync()).Succeeded);
        Assert.Equal("cache/poster.jpg", (await store.Items.GetItemAsync(item))?.PosterPath);
    }

    [Fact]
    public async Task RecognitionProviderChangeDiscardsOldMetadata()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var item = await store.CreateMatchedAsync(library, "1");
        store.Provider.Movie = async (id, _) =>
        {
            var plan = new RecognitionPlan(item, ItemType.Movie, "重新确认", 2025, "tmdb", "2", 1, MatchState.ManualMatched);
            Assert.True(await store.Recognition.ApplyRecognitionAsync(item, plan));
            return CoreTestProvider.MovieResult(id);
        };
        await using var service = store.ScrapeService();
        await service.EnqueueAsync([item], ScrapeReason.NewItem);
        Assert.Equal(new ScrapeRunSummary(0, 0, 0, false), await service.RunNowAsync());
        var latest = await store.Scrapes.GetItemAsync(item);
        Assert.Equal("2", latest?.ProviderId);
        Assert.Null(latest?.PosterPath);
        Assert.Equal("重新确认", (await store.Items.GetItemAsync(item))?.Title);
        Assert.Null((await store.Items.GetItemAsync(item))?.Overview);
    }

    [Fact]
    public async Task SeriesPrecedesEpisodesAndMissingStillUsesSeriesPoster()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var file = Path.Combine(library.RootPath, "Silo.2023.S01E01.1080p.mkv");
        store.FileSystem.AddFile(file);
        store.Provider.Search = (_, _, _, _) => new(OperationStatus.Success, [new("100", "Silo", null, 2023, null)]);
        Assert.Equal(1, (await store.ScanService().ScanAsync(new ScanScope())).Added);
        var episode = Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Episode]))).Items);
        await using var service = store.ScrapeService();
        await service.EnqueueAsync([episode.Id], ScrapeReason.Manual);
        Assert.Equal(2, (await service.RunNowAsync()).Succeeded);
        Assert.Equal(new[] { ItemType.Series, ItemType.Episode }, store.Provider.DetailRequests.Select(request => request.Type));
        Assert.Equal("cache/series.jpg", (await store.Items.GetItemAsync(episode.Id))?.PosterPath);
    }

    private static Task SetConcurrencyAsync(CoreAppTestStore store, int concurrency) => store.Settings.SaveAsync(
        store.Settings.Current with { Metadata = store.Settings.Current.Metadata with { Concurrency = concurrency } });
}
