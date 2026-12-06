using System.Runtime.CompilerServices;
using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Application.Tests;

public sealed class QueryAndSettingsServiceTests
{
    [Fact]
    public async Task SearchNormalizesFullWidthAndGroupsTruncatesAndRetainsUnboundedTotals()
    {
        var index = new FakeIndex();
        var items = new ServiceTestItems();
        for (var id = 1; id <= 5; id++)
            items.Summaries[id] = new MediaItemSummary(id, ItemType.Movie, $"电影{id}", null, null, null, MatchState.AutoMatched);
        for (var id = 6; id <= 9; id++)
            items.Summaries[id] = new MediaItemSummary(id, ItemType.Track, $"歌曲{id}", null, null, null, MatchState.AutoMatched);
        items.Summaries[10] = new MediaItemSummary(10, ItemType.Game, "游戏", null, null, null, MatchState.ManualMatched);
        var service = new SearchService(index, items);

        var result = await service.SearchAsync(" ＡＢＣ ", 2);
        Assert.Equal(new[] { "abc", "abc", "abc" }, index.Keywords);
        Assert.Equal(new[] { ItemTypeMask.Movie | ItemTypeMask.Series, ItemTypeMask.Album | ItemTypeMask.Track, ItemTypeMask.Game }, index.Types);
        Assert.Equal([1L, 2L], result.Video.Select(x => x.Id));
        Assert.Equal([6L, 7L], result.Music.Select(x => x.Id));
        Assert.Equal([10L], result.Games.Select(x => x.Id));
        Assert.Equal((5, 4, 1), (result.VideoTotal, result.MusicTotal, result.GameTotal));

        var empty = await service.SearchAsync("  ");
        Assert.Empty(empty.Video);
        Assert.Equal(3, index.Keywords.Count);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SearchAsync("a", -1));
    }

    [Fact]
    public async Task HomeAggregatesConcurrentlyCachesThirtySecondsAndInvalidatesCommittedChanges()
    {
        var clock = new ServiceTestClock();
        var queries = new FakeHomeQueries();
        var items = new ServiceTestItems();
        var messenger = new AppMessenger();
        var service = new HomeService(queries, items, messenger, clock);
        var pending = service.GetDashboardAsync();
        Assert.False(pending.IsCompleted);
        Assert.Equal((1, 1, 1, 1), (queries.VideoLimits.Count, queries.MusicLimits.Count, queries.GameLimits.Count, queries.CountsCalls));
        Assert.Equal([12], items.RecentLimits);
        queries.Completion.SetResult();
        var first = await pending;
        Assert.Empty(first.ContinueWatching);
        Assert.Equal([12], items.RecentLimits);
        Assert.Equal((12, 8, 8, 1), (queries.VideoLimits[0], queries.MusicLimits[0], queries.GameLimits[0], queries.CountsCalls));

        await service.GetDashboardAsync();
        Assert.Single(queries.VideoLimits);
        clock.Advance(TimeSpan.FromSeconds(29));
        await service.GetDashboardAsync();
        Assert.Single(queries.VideoLimits);
        clock.Advance(TimeSpan.FromSeconds(1));
        await service.GetDashboardAsync();
        Assert.Equal(2, queries.VideoLimits.Count);

        messenger.Publish(new PlaybackProgressSavedMessage(8));
        await service.GetDashboardAsync();
        Assert.Equal(3, queries.VideoLimits.Count);
        messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.Removed, 8));
        await service.GetDashboardAsync();
        Assert.Equal(4, queries.VideoLimits.Count);
        messenger.Publish(new GameSessionEndedMessage(9, TimeSpan.FromSeconds(5)));
        await service.GetDashboardAsync();
        Assert.Equal(5, queries.VideoLimits.Count);
    }

    [Fact]
    public async Task SettingsValidationPrecedesPersistenceAndNotificationsUseOneMessengerEvent()
    {
        var store = new FakeConfigStore();
        var messenger = new AppMessenger();
        var service = new SettingsService(store, messenger);
        var subscribed = 0;
        var direct = 0;
        var recipient = new Counter(_ => subscribed++);
        messenger.Subscribe<Counter, SettingsChangedMessage>(recipient,
            static (target, _) => target.Increment());
        service.Changed += (_, _) => direct++;

        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveAsync(new AppSettings
        {
            Scan = new ScanSettings { ProbeConcurrency = 0 }
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveAsync(new AppSettings
        {
            Metadata = new MetadataSettings { Proxy = new ProxySettings { Enabled = true, Url = "file:///secret" } }
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveAsync(new AppSettings
        {
            Playback = new PlaybackSettings { DefaultVolume = 101 }
        }));
        Assert.Equal(0, store.Saves);
        Assert.Equal(0, direct);
        Assert.Equal(0, subscribed);

        var valid = new AppSettings { Metadata = new MetadataSettings { Concurrency = 3 } };
        await service.SaveAsync(valid);
        Assert.Equal(1, store.Saves);
        Assert.Same(valid, service.Current);
        Assert.Equal((1, 1), (direct, subscribed));

        store.OnLoad = () => new ConfigLoadDetails(new AppSettings(), [ConfigLoadWarning.TmdbKeyUnavailable]);
        await service.ReloadAsync();
        Assert.Contains(ConfigLoadWarning.TmdbKeyUnavailable, service.Warnings);
        Assert.Equal((2, 2), (direct, subscribed));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ReloadAsync(canceled.Token));
        GC.KeepAlive(recipient);
    }

    [Fact]
    public void MessengerPublishesSynchronouslyAndWeakRegistrationDoesNotKeepRecipientAlive()
    {
        var messenger = new AppMessenger();
        var order = new List<string>();
        var recipient = new Counter(_ => order.Add("message"));
        messenger.Subscribe<Counter, SearchResult>(recipient,
            static (target, _) => target.Increment());
        messenger.Publish(new SearchResult([], [], [], 0, 0, 0));
        order.Add("caller");
        Assert.Equal(new[] { "message", "caller" }, order);

        var weak = RegisterTemporary(messenger);
        ForceGarbageCollection();
        Assert.False(weak.IsAlive);
        messenger.Publish(new SearchResult([], [], [], 0, 0, 0));
        messenger.Unsubscribe<SearchResult>(recipient);
        messenger.Publish(new SearchResult([], [], [], 0, 0, 0));
        Assert.Equal(new[] { "message", "caller", "message" }, order);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RegisterTemporary(AppMessenger messenger)
    {
        var recipient = new Counter(_ => { });
        messenger.Subscribe<Counter, SearchResult>(recipient, static (target, _) => target.Increment());
        return new WeakReference(recipient);
    }

    private static void ForceGarbageCollection()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Thread.Sleep(10);
        }
    }

    private sealed class Counter(Action<Counter> onIncrement)
    {
        public void Increment() => onIncrement(this);
    }

    private sealed class FakeIndex : ISearchIndex
    {
        public List<string> Keywords { get; } = [];
        public List<ItemTypeMask> Types { get; } = [];
        public Task<SearchPage> QueryAsync(string keyword, ItemTypeMask types, int limit, CancellationToken ct = default)
        {
            Keywords.Add(keyword);
            Types.Add(types);
            var all = types switch
            {
                ItemTypeMask.Movie | ItemTypeMask.Series => Enumerable.Range(1, 5).Select(x => new SearchHit(x, ItemType.Movie)).ToArray(),
                ItemTypeMask.Album | ItemTypeMask.Track => Enumerable.Range(6, 4).Select(x => new SearchHit(x, ItemType.Track)).ToArray(),
                _ => [new SearchHit(10, ItemType.Game)]
            };
            return Task.FromResult(new SearchPage(all.Take(limit).ToArray(), all.Length));
        }
        public Task RebuildAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeHomeQueries : IHomeQueries
    {
        public List<int> VideoLimits { get; } = [];
        public List<int> MusicLimits { get; } = [];
        public List<int> GameLimits { get; } = [];
        public int CountsCalls { get; private set; }
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<ContinueWatchingItem>> GetContinueWatchingAsync(int limit, CancellationToken ct = default) =>
            Record<IReadOnlyList<ContinueWatchingItem>>(VideoLimits, limit, [], ct);
        public Task<IReadOnlyList<MediaItemSummary>> GetRecentMusicAsync(int limit, CancellationToken ct = default) =>
            Record<IReadOnlyList<MediaItemSummary>>(MusicLimits, limit, [], ct);
        public Task<IReadOnlyList<GameCard>> GetRecentGamesAsync(int limit, CancellationToken ct = default) =>
            Record<IReadOnlyList<GameCard>>(GameLimits, limit, [], ct);
        public Task<IReadOnlyDictionary<LibraryType, int>> GetCountsAsync(CancellationToken ct = default)
        {
            CountsCalls++;
            return Record<IReadOnlyDictionary<LibraryType, int>>([], 0, new Dictionary<LibraryType, int>(), ct);
        }

        private async Task<T> Record<T>(List<int> limits, int limit, T result, CancellationToken ct)
        {
            limits.Add(limit);
            await Completion.Task.WaitAsync(ct);
            return result;
        }
    }

    private sealed class FakeConfigStore : IConfigStore, IConfigRecovery
    {
        public int Saves { get; private set; }
        public Func<ConfigLoadDetails>? OnLoad { get; set; }
        public AppSettings Load() => LoadWithDetails().Settings;
        public ConfigLoadDetails LoadWithDetails() => OnLoad?.Invoke() ?? new(new AppSettings(), []);
        public AppSettings Reset() => new();
        public void Save(AppSettings settings) { Saves++; }
    }
}
