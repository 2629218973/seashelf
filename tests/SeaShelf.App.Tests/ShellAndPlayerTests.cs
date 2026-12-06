using SeaShelf.App.Navigation;
using SeaShelf.App.Player;
using SeaShelf.App.Shell;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.App.Tests;

public sealed class ShellAndPlayerTests
{
    [Fact]
    public async Task ShellRoutesByIdAndKeepsTheSameAudioSessionAcrossPages()
    {
        using var fixture = new ShellFixture();
        var shell = fixture.Shell;
        var navigation = fixture.Navigation;
        var routeChanges = new List<NavigationEntry>();
        navigation.Changed += (_, entry) => routeChanges.Add(entry);
        var focusCount = 0;
        shell.SearchFocusRequested += (_, _) => focusCount++;

        var track = Snapshot(PlaybackChannel.Audio);
        fixture.Playback.Audio = new AudioPlaybackState(track, new Lyrics([new(TimeSpan.Zero, "歌词")]), 0);
        fixture.Library.Items.Add(14, Item(14, ItemType.Track, null, 6));
        fixture.Library.Items.Add(6, Item(6, ItemType.Album, "artwork/cover.jpg"));
        fixture.Playback.RaiseState(track);
        Assert.False(shell.Audio.HasMedia);
        fixture.Dispatcher.Drain();
        Assert.True(shell.Audio.HasMedia);
        Assert.Equal("歌手", shell.Audio.Artist);
        Assert.Equal("artwork/cover.jpg", shell.Audio.CoverPath);
        Assert.Single(shell.Audio.Lines);

        shell.OpenPageCommand.Execute(PageKey.Videos);
        navigation.NavigateTo(PageKey.VideoDetails, 10L);
        Assert.Throws<ArgumentException>(() => navigation.NavigateTo(PageKey.VideoDetails, new object()));
        Assert.Equal(new NavigationEntry(PageKey.VideoDetails, 10L), shell.Current);
        shell.GoBackCommand.Execute(null);
        Assert.Equal(PageKey.Videos, shell.Current.Key);
        Assert.Equal(track, shell.Audio.Snapshot);
        Assert.False(shell.Video.HasMedia);
        Assert.Empty(fixture.Playback.Commands);

        shell.RequestSearchFocusCommand.Execute(null);
        Assert.Equal(1, focusCount);
        shell.Search.Text = "电台";
        Assert.Equal(PageKey.Search, shell.Current.Key);
        Assert.Equal(4, routeChanges.Count);

        await shell.ToggleSidebarCommand.ExecuteAsync(null);
        Assert.False(shell.SidebarCollapsed);
        fixture.Dispatcher.Drain();
        Assert.True(shell.SidebarCollapsed);
        await fixture.Settings.SaveAsync(new AppSettings { Ui = new UiSettings { Theme = "light" } });
        fixture.Dispatcher.Drain();
        Assert.Equal("light", shell.Theme);
    }

    [Fact]
    public async Task VideoHidesAfterThreeSecondsAndShortcutsSelectTracksAndSaveOnClose()
    {
        using var fixture = new ShellFixture();
        var video = fixture.Shell.Video;
        var snapshot = Snapshot(PlaybackChannel.Video);
        fixture.Playback.RaiseState(snapshot);
        fixture.Dispatcher.Drain();
        Assert.True(video.ControlsVisible);
        Assert.Equal("00:15", video.PositionText);

        fixture.Clock.Advance(TimeSpan.FromMilliseconds(2999));
        fixture.Dispatcher.Drain();
        Assert.True(video.ControlsVisible);
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(1));
        fixture.Dispatcher.Drain();
        Assert.False(video.ControlsVisible);

        await video.HandleShortcutAsync(PlayerShortcut.PlayPause);
        Assert.True(video.ControlsVisible);
        Assert.Equal("pause Video", Assert.Single(fixture.Playback.Commands));
        await video.HandleShortcutAsync(PlayerShortcut.SeekBackward);
        await video.HandleShortcutAsync(PlayerShortcut.SeekForward);
        Assert.Contains("seek Video 5000", fixture.Playback.Commands);
        Assert.Contains("seek Video 25000", fixture.Playback.Commands);
        await video.HandleShortcutAsync(PlayerShortcut.FullScreen);
        Assert.True(video.IsFullScreen);

        await video.HandleShortcutAsync(PlayerShortcut.Subtitle);
        Assert.Equal(TrackMenu.Subtitles, video.OpenMenu);
        Assert.Equal("关闭字幕", video.Tracks[0].Name);
        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        fixture.Dispatcher.Drain();
        Assert.True(video.ControlsVisible);
        await video.SelectTrackCommand.ExecuteAsync(video.Tracks[0]);
        Assert.Contains("subtitle off", fixture.Playback.Commands);
        await video.HandleShortcutAsync(PlayerShortcut.Subtitle);
        await video.SelectTrackCommand.ExecuteAsync(video.Tracks.Single(track => track.ExternalSubtitle is not null));
        Assert.Contains("external clip.zh.ass", fixture.Playback.Commands);

        await video.HandleShortcutAsync(PlayerShortcut.Audio);
        var audio = Assert.Single(video.Tracks);
        Assert.Equal("国语 · zh", audio.Name);
        await video.SelectTrackCommand.ExecuteAsync(audio);
        Assert.Contains("audio 1", fixture.Playback.Commands);

        await video.ChangeVolumeAsync(200);
        await video.ChangeRateAsync(1.5);
        await video.CloseCommand.ExecuteAsync(null);
        fixture.Dispatcher.Drain();
        Assert.Equal(new[] { "volume Video 100", "rate Video 1.5", "stop Video" }, fixture.Playback.Commands.TakeLast(3));
        Assert.False(video.IsFullScreen);
        Assert.False(video.HasMedia);
        Assert.Empty(fixture.Dialogs.Errors);
    }

    [Fact]
    public void CompletingOnboardingDoesNotPutItInTheBackStack()
    {
        var navigation = new NavigationService();
        navigation.NavigateTo(PageKey.Onboarding);
        Assert.False(navigation.CanGoBack);
        navigation.NavigateTo(PageKey.Home);
        navigation.GoBack();
        Assert.Equal(PageKey.Home, navigation.Current.Key);
    }

    internal static PlaybackSnapshot Snapshot(PlaybackChannel channel) =>
        new(channel, 14, "正在播放", true, 15_000, 40_000, 64, 1, "s1", "1");

    private static MediaItemDetail Item(long id, ItemType type, string? cover, long? parent = null) =>
        new(id, type, "曲目", null, null, null, null, cover, null, null, null, "歌手",
            MatchState.AutoMatched, [], [], ParentId: parent);
}

internal sealed class ShellFixture : IDisposable
{
    public ShellFixture()
    {
        Shell = new ShellViewModel(Navigation, new AudioPlayerViewModel(Playback, Dispatcher, Dialogs, Library),
            new VideoPlayerViewModel(Playback, Dispatcher, Dialogs, Clock), Settings, Dispatcher, Dialogs, new SearchInputState());
    }

    public ManualClock Clock { get; } = new();
    public TestPlayback Playback { get; } = new();
    public NavigationService Navigation { get; } = new();
    public TestLibrary Library { get; } = new();
    public TestSettings Settings { get; } = new();
    public TestDialogs Dialogs { get; } = new();
    public QueuedDispatcher Dispatcher { get; } = new();
    public ShellViewModel Shell { get; }

    public void Dispose()
    {
        Shell.Dispose();
        Shell.Audio.Dispose();
        Shell.Video.Dispose();
    }
}

internal sealed class ManualClock : TimeProvider
{
    private readonly List<ManualTimer> timers = [];
    private long timestamp;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => timestamp;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan elapsed)
    {
        timestamp += elapsed.Ticks;
        foreach (var timer in timers.ToArray())
            timer.Tick();
    }

    private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        private long? due;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.timestamp + dueTime.Ticks;
            return true;
        }

        public void Tick()
        {
            if (due <= clock.timestamp)
            {
                due = null;
                callback(state);
            }
        }

        public void Dispose() => clock.timers.Remove(this);
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class QueuedDispatcher : IUiDispatcher
{
    private readonly Queue<Action> queue = new();

    public Task InvokeAsync(Action action, CancellationToken ct = default)
    {
        var completion = new TaskCompletionSource();
        queue.Enqueue(() =>
        {
            if (ct.IsCancellationRequested)
                completion.TrySetCanceled(ct);
            else
            {
                action();
                completion.TrySetResult();
            }
        });
        return completion.Task;
    }

    public void Drain()
    {
        while (queue.TryDequeue(out var action))
            action();
    }
}

internal sealed class TestPlayback : IPlaybackService
{
    public List<string> Commands { get; } = [];
    public AudioPlaybackState? Audio { get; set; }
    public event EventHandler<PlaybackStateChangedEventArgs>? StateChanged;
    public event EventHandler<PlaybackProgressEventArgs>? ProgressTick;

    public void RaiseState(PlaybackSnapshot snapshot) =>
        StateChanged?.Invoke(this, new(new PlaybackStateChangedMessage(snapshot.Channel, snapshot)));

    public void RaiseProgress(PlaybackSnapshot snapshot, int? line) =>
        ProgressTick?.Invoke(this, new(new PlaybackProgressMessage(snapshot.Channel, snapshot, line)));

    public Task<VideoPlaybackState?> GetVideoStateAsync() => Task.FromResult<VideoPlaybackState?>(null);
    public Task<AudioPlaybackState?> GetAudioStateAsync() => Task.FromResult(Audio);
    public Task<IReadOnlyList<TrackOption>> GetSubtitleTracksAsync() =>
        Task.FromResult<IReadOnlyList<TrackOption>>([new("s1", "简体", "zh")]);
    public Task<IReadOnlyList<TrackOption>> GetAudioTracksAsync() =>
        Task.FromResult<IReadOnlyList<TrackOption>>([new("1", "国语", "zh")]);
    public Task<IReadOnlyList<ExternalSubtitle>> GetExternalSubtitlesAsync() =>
        Task.FromResult<IReadOnlyList<ExternalSubtitle>>([new("clip.zh.ass", "zh")]);

    public Task PauseAsync(PlaybackChannel channel) => Log($"pause {channel}");
    public Task ResumeAsync(PlaybackChannel channel) => Log($"resume {channel}");
    public Task SeekAsync(PlaybackChannel channel, long positionMs) => Log($"seek {channel} {positionMs}");
    public Task SetVolumeAsync(PlaybackChannel channel, int volume0To100) => Log($"volume {channel} {volume0To100}");
    public Task SetRateAsync(PlaybackChannel channel, double rate) => Log(FormattableString.Invariant($"rate {channel} {rate}"));
    public Task StopAsync(PlaybackChannel channel)
    {
        RaiseState(new PlaybackSnapshot(channel, null, null, false, 0, 0, 64, 1, null, null));
        return Log($"stop {channel}");
    }
    public Task PreviousTrackAsync(CancellationToken ct = default) => Log("previous");
    public Task NextTrackAsync(CancellationToken ct = default) => Log("next");
    public Task SelectSubtitleAsync(string? trackId) => Log($"subtitle {trackId ?? "off"}");
    public Task SelectAudioTrackAsync(string trackId) => Log($"audio {trackId}");
    public Task SelectExternalSubtitleAsync(ExternalSubtitle subtitle, CancellationToken ct = default) => Log($"external {subtitle.Path}");
    public Task PlayVideoAsync(long itemId, long? fileId = null, CancellationToken ct = default) => throw new NotSupportedException();
    public Task PlayAlbumAsync(long albumId, int startTrackIndex = 0, CancellationToken ct = default) => throw new NotSupportedException();
    public Task PlayTrackAsync(long trackId, CancellationToken ct = default) => throw new NotSupportedException();

    private Task Log(string command)
    {
        Commands.Add(command);
        return Task.CompletedTask;
    }
}

internal sealed class TestLibrary : ILibraryService
{
    public Dictionary<long, MediaItemDetail> Items { get; } = new();
    public Task<MediaItemDetail?> GetItemAsync(long itemId, CancellationToken ct = default) =>
        Task.FromResult(Items.GetValueOrDefault(itemId));
    public event EventHandler<LibraryChangedEventArgs>? Changed { add { } remove { } }
    public Task<IReadOnlyList<Library>> GetLibrariesAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<Library> AddLibraryAsync(LibraryType type, string rootPath, CancellationToken ct = default) => throw new NotSupportedException();
    public Task RemoveLibraryAsync(long libraryId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<PagedResult<MediaItemSummary>> QueryItemsAsync(ItemQuery query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<MediaFileInfo>> GetFilesAsync(long itemId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<SeasonInfo>> GetSeasonsAsync(long seriesId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<EpisodeInfo>> GetEpisodesAsync(long seasonId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<AlbumTrack>> GetAlbumTracksAsync(long albumId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<MediaItemSummary>> GetPendingItemsAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<MediaItemSummary>> GetRecentlyAddedAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
}

internal sealed class TestSettings : ISettingsService
{
    public AppSettings Current { get; private set; } = new();
    public event EventHandler<SettingsChangedEventArgs>? Changed;
    public Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        Current = settings;
        Changed?.Invoke(this, new SettingsChangedEventArgs(new SettingsChangedMessage(settings)));
        return Task.CompletedTask;
    }
    public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
}

internal sealed class TestDialogs : IDialogService
{
    public List<string> Errors { get; } = [];
    public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
    public Task<string?> PickFileAsync(string filter) => Task.FromResult<string?>(null);
    public Task<string?> PickFolderAsync() => Task.FromResult<string?>(null);
    public Task ShowErrorAsync(string title, string message)
    {
        Errors.Add(message);
        return Task.CompletedTask;
    }
}
