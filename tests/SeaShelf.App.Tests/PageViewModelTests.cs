using System.Collections.Concurrent;
using SeaShelf.App.Navigation;
using SeaShelf.App.ViewModels;
using SeaShelf.Application;
using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Games.Abstractions;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.App.Tests;

public sealed class PageViewModelTests
{
    [Fact]
    public async Task HomeRefreshPreservesLatestDashboardAndReportsEmptyAndError()
    {
        var first = Completion<HomeDashboard>();
        var second = Completion<HomeDashboard>();
        var home = new FakeHome(first.Task, second.Task, Task.FromException<HomeDashboard>(new InvalidOperationException("查询失败")));
        var navigation = new PageTestNavigation();
        var playback = new PageTestPlayback();
        var vm = new HomeViewModel(home, playback, navigation, new AppMessenger(), new PageTestDispatcher());
        var old = vm.ActivateAsync(null);
        Assert.True(vm.IsLoading);
        var recent = vm.RefreshAsync();
        second.SetResult(new HomeDashboard([], [], [], new Dictionary<LibraryType, int>(), []));
        await recent;
        Assert.True(vm.IsEmpty);
        first.SetResult(Dashboard(1));
        await old;
        Assert.True(vm.IsEmpty);

        await vm.RefreshAsync();
        Assert.Equal("查询失败", vm.Error);
        Assert.False(vm.IsLoading);

        home.Add(Dashboard(3));
        await vm.RefreshAsync();
        Assert.False(vm.IsEmpty);
        Assert.Equal(3, vm.Categories[0].Count);
        vm.Continue.Execute(Assert.Single(vm.ContinueWatching));
        Assert.Equal((7L, (long?)null), playback.PlayedVideo);
        vm.OpenCategory.Execute(vm.Categories[1]);
        Assert.Equal(PageKey.Music, navigation.Page);
    }

    [Fact]
    public async Task VideoCancelsOldFilterAndAppendsServerFilteredPages()
    {
        var library = new PageTestLibrary();
        var stale = Completion<PagedResult<MediaItemSummary>>();
        var calls = new List<(ItemQuery Query, CancellationToken Token)>();
        library.Query = (query, token) =>
        {
            calls.Add((query, token));
            if (query.IsAnimation == null)
                return stale.Task;
            return Task.FromResult(new PagedResult<MediaItemSummary>([Summary(query.Page, $"动画 {query.Page}")], 37,
                query.Page, query.PageSize));
        };
        var vm = new VideoViewModel(library, new PageTestNavigation(), new AppMessenger(), new PageTestDispatcher());
        var pending = vm.ActivateAsync(null);
        vm.SelectedFilter = vm.Filters[3];
        Assert.True(calls[0].Token.IsCancellationRequested);
        Assert.True(calls[1].Query.IsAnimation);
        Assert.Equal("动画 1", Assert.Single(vm.Items).Title);
        await vm.LoadMoreAsync();
        stale.SetResult(new PagedResult<MediaItemSummary>([Summary(81, "旧结果")], 1, 1, 36));
        await pending;
        Assert.Equal(new[] { "动画 1", "动画 2" }, vm.Items.Select(item => item.Title));
        Assert.False(vm.HasMore);
    }

    [Fact]
    public async Task VideoDetailAndPendingRouteUseFileVersionsAndOriginalIds()
    {
        var available = new MediaFileInfo(11, "v1.mkv", 100, 20_000, 1920, 1080, "h264");
        var missing = available with { Id = 12, Path = "v2.mkv", Missing = true };
        var library = new PageTestLibrary
        {
            Item = Detail(1, ItemType.Movie, [available, missing]),
            Pending = [Summary(1, "电影"), Summary(2, "第二部"), Summary(3, "第三部")]
        };
        var service = new PageTestRecognition(library);
        var playback = new PageTestPlayback();
        var navigation = new PageTestNavigation();
        var details = new VideoDetailsViewModel(library, service, playback, new PageTestMaintenance(), new PageTestDialogs(), navigation);
        await details.ActivateAsync(1L);
        Assert.True(details.HasVersions);
        details.SelectedFile = missing;
        await details.PlayAsync();
        Assert.Null(playback.PlayedVideo);
        details.SelectedFile = available;
        await details.PlayAsync();
        Assert.Equal((1L, (long?)11), playback.PlayedVideo);

        var candidate = new RecognitionCandidate("tmdb", "12", "我的电影", null, 2000, 0.75, null);
        service.Candidates = [candidate];
        var pending = new PendingRecognitionViewModel(library, service, service, navigation);
        await pending.ActivateAsync(null);
        await pending.SearchCandidatesAsync();
        pending.AcceptCandidate.Execute(Assert.Single(pending.Candidates));
        Assert.Equal(1, service.Accepted);
        pending.Ignore.Execute(null);
        Assert.Equal(2, service.Dismissed);
        pending.Recheck.Execute(null);
        Assert.Equal(3, service.Rechecked);
        pending.Title = "修正后的条目";
        pending.SaveManual.Execute(null);
        Assert.Equal(3, service.ManuallyUpdated?.Id);
        Assert.Equal("修正后的条目", service.ManuallyUpdated?.Input.Title);
        Assert.True(pending.IsEmpty);
    }

    [Fact]
    public async Task VideoDetailsShowsRecheckingProgressAndOutcome()
    {
        var library = new PageTestLibrary { Item = Detail(1, ItemType.Movie) };
        var pending = Completion<bool>();
        var service = new PageTestRecognition(library) { RecheckAction = (_, _) => pending.Task };
        var vm = new VideoDetailsViewModel(library, service, new PageTestPlayback(), new PageTestMaintenance(),
            new PageTestDialogs(), new PageTestNavigation());
        await vm.ActivateAsync(1L);
        var recheck = vm.RecheckAsync();
        Assert.False(vm.CanRecheck);
        Assert.Equal("正在重新识别…", vm.RecognitionNotice);

        library.Item = library.Item with { MatchState = MatchState.Suggested };
        pending.SetResult(true);
        await recheck;
        Assert.True(vm.CanRecheck);
        Assert.Contains("候选待确认", vm.RecognitionNotice);
        Assert.Contains("无法连接 TMDB", vm.RecognitionNotice);

        library.Item = library.Item with { MatchState = MatchState.AutoMatched, Title = "识别后的标题" };
        await vm.RecheckAsync();
        Assert.Equal("识别后的标题", vm.Detail?.Title);
        Assert.Contains("已更新", vm.RecognitionNotice);

        service.RecheckAction = (_, _) => Task.FromException(new InvalidOperationException("无法读取条目"));
        await vm.RecheckAsync();
        Assert.True(vm.CanRecheck);
        Assert.Contains("遇到错误", vm.RecognitionNotice);
        Assert.Equal("无法读取条目", vm.Error);
    }

    [Fact]
    public async Task PendingSeriesCanCorrectTheSelectedLocalSeasonBeforeConfirmingItsCandidate()
    {
        var series = Summary(1, "系列") with { Type = ItemType.Series };
        var seasons = new[] { new SeasonInfo(2, 1, "第一季", 7), new SeasonInfo(3, 3, "第三季", 10) };
        var library = new PageTestLibrary { Pending = [series], Item = Detail(1, ItemType.Series, seasons: seasons) };
        var candidate = new RecognitionCandidate("tmdb", "12", "系列", null, 2026, 0.8, null);
        var service = new PageTestRecognition(library) { Candidates = [candidate] };
        var vm = new PendingRecognitionViewModel(library, service, service, new PageTestNavigation());
        await vm.ActivateAsync(null);
        await vm.SearchCandidatesAsync();
        Assert.True(vm.IsSeriesCandidate);
        Assert.True(vm.ShowSeriesSeasonChoice);
        Assert.False(vm.CanChooseSeason);

        vm.SelectedLocalSeason = seasons[1];
        Assert.Equal("3", vm.SeasonNumber);
        vm.SeasonNumber = "1000";
        await vm.AcceptCandidateAsync(candidate);
        Assert.Contains("0 至 999", vm.Error);
        Assert.Null(service.CorrectedSeason);
        Assert.Null(service.Accepted);

        vm.SeasonNumber = "0";
        service.AcceptAction = (_, _) =>
        {
            Assert.Equal((3L, 0), service.CorrectedSeason);
            return Task.FromException(new InvalidOperationException("确认失败"));
        };
        await vm.AcceptCandidateAsync(candidate);
        Assert.Equal((3L, 0), service.CorrectedSeason);
        Assert.True(vm.HasSelection);
        Assert.Contains("已保存季号 0", vm.Notice);
        Assert.Equal("确认失败", vm.Error);

        service.AcceptAction = (_, _) => Task.CompletedTask;
        await vm.AcceptCandidateAsync(candidate);
        Assert.Equal(1, service.Accepted);
        Assert.True(vm.IsEmpty);
        Assert.Equal("已确认候选。", vm.Notice);
    }

    [Fact]
    public async Task DetailsCorrectsTheSelectedSeasonAndRefreshesItsSelection()
    {
        var seasons = new[] { new SeasonInfo(2, 1, "第一季", 7), new SeasonInfo(3, 3, "第三季", 10) };
        var library = new PageTestLibrary { Item = Detail(1, ItemType.Series, seasons: seasons) };
        var service = new PageTestRecognition(library)
        {
            SetSeasonAction = (_, number) =>
            {
                library.Item = Detail(1, ItemType.Series, seasons: [seasons[0], seasons[1] with { Number = number }]);
                return Task.CompletedTask;
            }
        };
        var vm = new VideoDetailsViewModel(library, service, new PageTestPlayback(), new PageTestMaintenance(),
            new PageTestDialogs(), new PageTestNavigation());
        await vm.ActivateAsync(1L);
        Assert.True(vm.ShowSeasonEditor);
        Assert.Equal("1", vm.SeasonNumber);
        vm.SelectedSeason = seasons[1];
        Assert.Equal("3", vm.SeasonNumber);
        vm.SeasonNumber = "2";
        await vm.SaveSeasonAsync();
        Assert.Equal((3L, 2), service.CorrectedSeason);
        Assert.Equal(2, vm.SelectedSeason?.Number);
        Assert.Contains("第 2 季", vm.SeasonNotice);
    }

    [Fact]
    public async Task AnUnknownLocalSeasonIsNotPresentedOrSavedAsSpecials()
    {
        var summary = Summary(1, "系列") with { Type = ItemType.Series };
        var season = new SeasonInfo(2, null, null, 7);
        var library = new PageTestLibrary { Pending = [summary], Item = Detail(1, ItemType.Series, seasons: [season]) };
        var candidate = new RecognitionCandidate("tmdb", "12", "系列", null, 2026, 0.8, null);
        var service = new PageTestRecognition(library) { Candidates = [candidate] };
        var navigation = new PageTestNavigation();
        var detail = new VideoDetailsViewModel(library, service, new PageTestPlayback(), new PageTestMaintenance(),
            new PageTestDialogs(), navigation);
        await detail.ActivateAsync(1L);
        Assert.True(detail.ShowSeasonEditor);
        Assert.Empty(detail.SeasonNumber);

        var vm = new PendingRecognitionViewModel(library, service, service, navigation);
        await vm.ActivateAsync(null);
        await vm.SearchCandidatesAsync();
        Assert.True(vm.CanChooseSeason);
        Assert.Empty(vm.SeasonNumber);
        await vm.AcceptCandidateAsync(candidate);
        Assert.Equal(1, service.Accepted);
        Assert.Null(service.CorrectedSeason);
    }

    [Fact]
    public async Task AlbumLoadsQueueAndKeepsListeningAcrossNavigation()
    {
        var playback = new PageTestPlayback();
        var bus = new AppMessenger();
        var album = new PageTestLibrary
        {
            Item = Detail(1, ItemType.Album),
            Tracks = [new AlbumTrack(2, new MediaFileInfo(10, "曲目.flac", 50, 5000, null, null, null), "曲目", "歌手", 1, 1)]
        };
        var vm = new AlbumDetailsViewModel(album, playback, new PageTestNavigation(), bus, new PageTestDispatcher());
        await vm.ActivateAsync(1L);
        Assert.Equal("暂无歌词", vm.LyricsNotice);
        await vm.PlayAsync(Assert.Single(vm.Tracks));
        Assert.Equal((1L, 0), playback.PlayedAlbum);
        vm.Deactivate();
        var snapshot = new PlaybackSnapshot(PlaybackChannel.Audio, 2, "正在播放", true, 2000, 5000, 90, 1, null, null);
        var lyrics = new Lyrics([new LyricsLine(TimeSpan.Zero, "首行"), new LyricsLine(TimeSpan.FromSeconds(3), "第二行")]);
        playback.Audio = new AudioPlaybackState(snapshot, lyrics, 0);
        await vm.ActivateAsync(1L);
        Assert.Equal(0, vm.LyricsIndex);
        bus.Publish(new PlaybackProgressMessage(PlaybackChannel.Audio, snapshot with { PositionMs = 4000 }, 1));
        Assert.Equal(1, vm.LyricsIndex);
        Assert.Equal("第二行", vm.Lyrics[vm.LyricsIndex].Text);
        Assert.Null(vm.LyricsNotice);
    }

    [Fact]
    public async Task GameHandlesNoSteamExecutableCandidatesTrackingNoticeAndCoverSelection()
    {
        var service = new PageTestGames { LaunchResult = new LaunchResult(true, "无法跟踪进程") };
        var dialogs = new PageTestDialogs { Confirm = true, Folder = @"C:\Games", File = @"C:\Games\Cover.jpg" };
        var bus = new AppMessenger();
        var navigation = new PageTestNavigation();
        var list = new GameViewModel(service, new PageTestLibrary(), dialogs, navigation, bus, new PageTestDispatcher());
        await list.ActivateAsync(null);
        await list.ImportAsync();
        Assert.Equal(OperationStatus.NotFound, list.ImportSummary?.Status);
        await list.ScanFolderAsync();
        list.ChooseCandidate.Execute(Assert.Single(list.Candidates));
        await list.AddGameAsync();
        Assert.Equal(PageKey.GameDetails, navigation.Page);

        var detail = new GameDetailsViewModel(service, dialogs, navigation, bus, new PageTestDispatcher());
        await detail.ActivateAsync(navigation.Parameter);
        await detail.LaunchAsync();
        Assert.Null(detail.Error);
        Assert.Equal("无法跟踪进程", detail.Notice);
        service.Game = service.Game with { PlaytimeSeconds = 3660 };
        bus.Publish(new GameSessionEndedMessage(1, TimeSpan.FromSeconds(3660)));
        Assert.Equal("1 小时 1 分钟", detail.Playtime);

        detail.ChooseCover.Execute(null);
        Assert.Equal(dialogs.File, service.CoverSet);
        service.Covers = [new CoverCandidate("17", "https://example.invalid/preview", "https://example.invalid/cover")];
        await detail.SearchCoversAsync();
        await detail.UseCoverAsync(Assert.Single(detail.Covers));
        Assert.Equal(service.Covers[0].ImageUrl, detail.Game?.CoverPath);
    }

    [Fact]
    public async Task SearchDebouncesAndRejectsOutOfOrderResultsAndKeepsOriginalKeyword()
    {
        var clock = new SearchClock();
        var input = new SearchInputState();
        var navigation = new PageTestNavigation();
        var library = new PageTestLibrary { Pending = [Summary(99, "待识别")] };
        var fake = new FakeSearch();
        var vm = new SearchViewModel(fake, library, new PageTestPlayback(), navigation, input, clock);
        var firstTask = vm.ActivateAsync("初始");
        clock.Advance(249);
        Assert.Empty(fake.Calls);
        clock.Advance(1);
        var first = await fake.ReadAsync();
        Assert.Equal("初始", first.Keyword);
        var latestTask = vm.ActivateAsync("  Chinese 中文42  ");
        Assert.True(first.Cancellation.IsCancellationRequested);
        clock.Advance(250);
        var latest = await fake.ReadAsync();
        Assert.Equal(8, latest.Limit);
        var matches = Enumerable.Range(1, 10).Select(id => Summary(id, $"符合 {id}")).ToArray();
        latest.Result.SetResult(new SearchResult(matches, matches, matches, 101, 72, 36));
        await latestTask;
        first.Result.SetResult(new SearchResult([], [], [], 0, 0, 0));
        await firstTask;
        Assert.Equal(new[] { 101, 72, 36 }, vm.Groups.Select(group => group.Total));
        Assert.All(vm.Groups, group => Assert.Equal(8, group.Items.Count));
        vm.ViewAll.Execute(vm.Groups[1]);
        Assert.Equal(PageKey.Music, navigation.Page);
        Assert.Equal(new SearchNavigation("  Chinese 中文42  ", ItemTypeMask.Album | ItemTypeMask.Track), navigation.Parameter);

        var emptyTask = vm.ActivateAsync("找不到");
        clock.Advance(250);
        (await fake.ReadAsync()).Result.SetResult(new SearchResult([], [], [], 0, 0, 0));
        await emptyTask;
        Assert.True(vm.ShowPending);
        vm.OpenPending.Execute(null);
        Assert.Equal(PageKey.PendingRecognition, navigation.Page);
    }

    [Fact]
    public async Task SettingsValidatesCopyAndRequiresConfirmationForRemovalAndRestore()
    {
        var library = new PageTestLibrary();
        var stored = await library.AddLibraryAsync(LibraryType.Video, @"C:\Videos");
        var maintenance = new PageTestMaintenance();
        var dialogs = new PageTestDialogs { Folder = @"C:\Backups", File = @"C:\Backups\old.zip" };
        var bus = new AppMessenger();
        var vm = new SettingsViewModel(maintenance, library, maintenance, maintenance, maintenance, maintenance, maintenance,
            dialogs, bus, new PageTestDispatcher());
        await vm.ActivateAsync(null);
        vm.Draft.DefaultVolume = "150";
        await vm.SaveAsync();
        Assert.Contains("0 至 100", vm.Error);
        Assert.Equal(80, maintenance.Current.Playback.DefaultVolume);

        await vm.RemoveLibraryAsync(stored);
        Assert.Contains("播放进度", dialogs.Message);
        Assert.Equal(0, library.RemoveCalls);
        dialogs.Confirm = true;
        await vm.RemoveLibraryAsync(stored);
        Assert.Empty(vm.Libraries);
        bus.Publish(new ScrapeProgressMessage(new ScrapeQueueStatus(2, 1, 3, 4, true, true, null)));
        Assert.Equal(2, vm.Queue?.Pending);
        Assert.Equal("恢复队列", vm.ScrapeToggleLabel);
        await vm.CreateBackupAsync();
        Assert.True(vm.BackupResult?.Success);
        dialogs.Confirm = false;
        await vm.RestoreBackupAsync();
        Assert.Equal(0, maintenance.RestoreCalls);
        dialogs.Confirm = true;
        await vm.RestoreBackupAsync();
        Assert.Equal(1, maintenance.RestoreCalls);
        Assert.Contains("下次启动", vm.Notice);
    }

    [Fact]
    public async Task SettingsDistinguishesEmptyQueueOfflineAndSavedProxy()
    {
        var maintenance = new PageTestMaintenance();
        var vm = new SettingsViewModel(maintenance, new PageTestLibrary(), maintenance, maintenance, maintenance, maintenance,
            maintenance, new PageTestDialogs(), new AppMessenger(), new PageTestDispatcher());
        await vm.ActivateAsync(null);
        vm.Draft.TmdbApiKey = "test-value";
        await vm.SaveAsync();
        Assert.Contains("已保存", vm.ApiKeyStatus);
        Assert.DoesNotContain("test-value", vm.ApiKeyStatus);
        Assert.Contains("未确认可连接 TMDB", vm.ConnectionStatus);
        Assert.Contains("直连", vm.ProxyStatus);

        await vm.ScrapeNowAsync();
        Assert.Equal("当前无待处理任务。", vm.ScrapeNotice);
        Assert.Equal(0, maintenance.ScrapeCalls);

        vm.Draft.ProxyEnabled = true;
        await vm.CheckConnectionAsync();
        Assert.False(maintenance.ProbedProxy?.Enabled);
        Assert.Contains("直连 TMDB 失败", vm.ScrapeNotice);
        await vm.SaveAsync();
        Assert.Contains("代理已启用", vm.ProxyStatus);
        await vm.CheckConnectionAsync();
        Assert.True(maintenance.ProbedProxy?.Enabled);
        Assert.Contains("地址和端口", vm.ScrapeNotice);

        maintenance.Status = maintenance.Status with { Pending = 2 };
        await vm.ScrapeNowAsync();
        Assert.Contains("待处理任务仍在队列中", vm.ScrapeNotice);
        Assert.Equal(0, maintenance.ScrapeCalls);

        maintenance.Status = maintenance.Status with { IsOnline = true };
        await vm.CheckConnectionAsync();
        Assert.Equal("TMDB 域名可达。", vm.ScrapeNotice);
        await vm.ScrapeNowAsync();
        Assert.Equal(1, maintenance.ScrapeCalls);
    }

    [Fact]
    public async Task OnboardingAllowsSkipAndOfflineScanCancellationThenRetry()
    {
        var service = new PageTestMaintenance();
        var library = new PageTestLibrary();
        var dialogs = new PageTestDialogs { Confirm = true, Folder = @"C:\Videos" };
        var nav = new PageTestNavigation();
        var vm = new OnboardingViewModel(library, service, service, service, dialogs, nav, new AppMessenger(), new PageTestDispatcher());
        await vm.ActivateAsync(null);
        await vm.StartScanAsync();
        Assert.Null(service.Scope);
        Assert.Contains("至少一个目录", vm.Notice);
        await vm.FinishAsync();
        Assert.True(service.Current.Ui.OnboardingCompleted);
        Assert.Equal(PageKey.Home, nav.Page);

        vm.Deactivate();
        await vm.ActivateAsync(null);
        vm.PickVideo.Execute(null);
        service.Scan = async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new ScanSummary(0, 0, 0, 0, 0, TimeSpan.Zero);
        };
        var scanning = vm.StartScanAsync();
        Assert.True(vm.IsScanning);
        vm.CancelScan.Execute(null);
        await scanning;
        Assert.Contains("已取消", vm.Notice);
        Assert.Single(library.Libraries);
        service.Scan = _ => Task.FromResult(new ScanSummary(7, 0, 0, 2, 0, TimeSpan.Zero));
        await vm.StartScanAsync();
        Assert.True(vm.IsReview);
        Assert.False(vm.CanDownload);
        Assert.Equal(7, vm.Summary?.Added);
        Assert.Single(library.Libraries);
    }

    private static TaskCompletionSource<T> Completion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static MediaItemSummary Summary(long id, string title) => new(id, ItemType.Movie, title, null, null, null, MatchState.Suggested);

    private static MediaItemDetail Detail(long id, ItemType type, IReadOnlyList<MediaFileInfo>? files = null,
        IReadOnlyList<SeasonInfo>? seasons = null) =>
        new(id, type, "本地条目", null, null, null, null, null, null, null, null, null, MatchState.Suggested, files ?? [], seasons ?? []);

    private static HomeDashboard Dashboard(int count) => new([new ContinueWatchingItem(Summary(7, "电影"), 500, 1000)],
        [], [], new Dictionary<LibraryType, int> { [LibraryType.Video] = count }, []);

    private sealed class FakeHome(params Task<HomeDashboard>[] results) : IHomeService
    {
        private readonly Queue<Task<HomeDashboard>> queue = new(results);
        public Task<HomeDashboard> GetDashboardAsync(CancellationToken ct = default) => queue.Dequeue();
        public void Add(HomeDashboard value) => queue.Enqueue(Task.FromResult(value));
    }

    private sealed class FakeSearch : ISearchService
    {
        private readonly SemaphoreSlim written = new(0);
        public ConcurrentQueue<SearchCall> Calls { get; } = new();
        public Task<SearchResult> SearchAsync(string keyword, int limitPerGroup = 8, CancellationToken ct = default)
        {
            var result = Completion<SearchResult>();
            Calls.Enqueue(new SearchCall(keyword, limitPerGroup, ct, result));
            written.Release();
            return result.Task;
        }

        public async Task<SearchCall> ReadAsync()
        {
            Assert.True(await written.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(Calls.TryDequeue(out var call));
            return call;
        }
    }

    private sealed record SearchCall(string Keyword, int Limit, CancellationToken Cancellation, TaskCompletionSource<SearchResult> Result);

    private sealed class SearchClock : TimeProvider
    {
        private readonly List<DelayTimer> timers = [];
        private long elapsed;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new DelayTimer(callback, state, elapsed + (long)dueTime.TotalMilliseconds);
            timers.Add(timer);
            return timer;
        }

        public void Advance(long milliseconds)
        {
            elapsed += milliseconds;
            var due = timers.Where(timer => timer.DueAt <= elapsed).ToArray();
            foreach (var timer in due)
            {
                timers.Remove(timer);
                timer.Fire();
            }
        }

        private sealed class DelayTimer(TimerCallback callback, object? state, long dueAt) : ITimer
        {
            public long DueAt => dueAt;
            private bool disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => disposed = true;
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
            public void Fire()
            {
                if (!disposed)
                    callback(state);
            }
        }
    }
}
