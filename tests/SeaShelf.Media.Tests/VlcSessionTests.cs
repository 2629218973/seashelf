using SeaShelf.Domain;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media.Tests;

public sealed class VlcSessionTests
{
    [Fact]
    public async Task HostCreatesOneConfiguredRuntimeAndReleasesItAfterBothPlayers()
    {
        var factory = new FakeFactory();
        var host = new VlcHost(factory, "vlc native files", new PlaybackSettings
        {
            DefaultVolume = 35,
            HardwareDecoding = false,
            Subtitle = new SubtitleSettings { PreferredLanguage = "en", FontSize = 42, Color = "#123456" }
        }, new LoggingSettings { MinimumLevel = "Debug" });
        Assert.Equal(0, factory.Calls);

        await Task.WhenAll(Task.Run(() => host.Video.OpenAsync(10, "video.mkv")),
            Task.Run(() => host.Audio.OpenAsync(20, "audio.ogg")));

        Assert.Equal(1, factory.Calls);
        Assert.Equal("vlc native files", factory.LibraryDirectory);
        Assert.Contains("--avcodec-hw=none", factory.Arguments);
        Assert.Contains("--sub-language=en", factory.Arguments);
        Assert.Contains("--freetype-fontsize=42", factory.Arguments);
        Assert.Contains("--freetype-color=1193046", factory.Arguments);
        Assert.Contains("--verbose=2", factory.Arguments);
        Assert.Contains("--no-metadata-network-access", factory.Arguments);
        var video = Assert.Single(factory.Instance.Players, player => player.VideoEnabled);
        var audio = Assert.Single(factory.Instance.Players, player => !player.VideoEnabled);
        Assert.Equal(35, video.Volume);
        Assert.Equal(35, audio.Volume);

        host.Dispose();
        host.Dispose();
        Assert.Equal(1, video.DisposeCount);
        Assert.Equal(1, audio.DisposeCount);
        Assert.Equal(1, factory.Instance.DisposeCount);
        Assert.All(factory.Instance.Players, player => Assert.Equal(1, player.DisposeCount));
        Assert.Equal(OperationStatus.Failed, (await host.Audio.OpenAsync(21, "other.ogg")).Status);
    }

    [Fact]
    public async Task NativeInitializationFailureIsReturnedForBothChannelsAndOnlyAttemptedOnce()
    {
        var factory = new FakeFactory { Failure = new DllNotFoundException() };
        using var host = new VlcHost(factory, null, new PlaybackSettings());

        var video = await host.Video.OpenAsync(1, "movie.mkv");
        var audio = await host.Audio.OpenAsync(2, "track.flac");
        Assert.Equal(OperationStatus.Failed, video.Status);
        Assert.Contains("播放器不可用", video.Error);
        Assert.Equal(video, audio);
        Assert.Equal(1, factory.Calls);
        Assert.Empty(factory.Instance.Players);
    }

    [Fact]
    public async Task VideoOpensWithWindowAndDeliversPositionAndEndOffTheNativeCallbackThread()
    {
        var factory = new FakeFactory();
        using var host = new VlcHost(factory, null, new PlaybackSettings());
        host.Video.SetRenderWindow(135);
        Assert.True((await host.Video.OpenAsync(7, "film.mkv")).IsSuccess);
        var player = Assert.Single(factory.Instance.Players);
        Assert.Equal("film.mkv", player.Path);
        Assert.Equal(135, player.WindowHandle);
        host.Video.SetRenderWindow(246);
        Assert.Equal(246, player.WindowHandle);

        var position = new TaskCompletionSource<MediaSessionStateEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<MediaSessionStateEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        int callbackThread = 0;
        host.Video.PositionChanged += (_, args) =>
        {
            callbackThread = Environment.CurrentManagedThreadId;
            position.TrySetResult(args);
        };
        host.Video.Ended += (_, args) => ended.TrySetResult(args);

        var playing = host.Video.PlayAsync();
        Assert.False(playing.IsCompleted);
        player.Raise(VlcPlayerEvent.Playing);
        Assert.True((await WithDeadline(playing)).IsSuccess);
        Assert.True(host.Video.State.IsPlaying);

        int producerThread = 0;
        var producer = new Thread(() =>
        {
            producerThread = Environment.CurrentManagedThreadId;
            player.Raise(VlcPlayerEvent.Duration, 5000);
            player.Raise(VlcPlayerEvent.Position, 1234);
        });
        producer.Start();
        var tick = await WithDeadline(position.Task);
        Assert.Equal(7, tick.MediaId);
        Assert.Equal(1234, tick.State.PositionMs);
        Assert.Equal(5000, tick.State.DurationMs);
        Assert.NotEqual(producerThread, callbackThread);

        await host.Video.SeekAsync(9999);
        Assert.Equal(5000, player.SeekedPosition);
        await host.Video.SetVolumeAsync(105);
        await host.Video.SetRateAsync(1.5);
        Assert.Equal(100, player.Volume);
        Assert.Equal(1.5, player.Rate);

        player.Raise(VlcPlayerEvent.Ended);
        var end = await WithDeadline(ended.Task);
        Assert.Equal(7, end.MediaId);
        Assert.False(end.State.IsPlaying);
        Assert.Equal(5000, end.State.PositionMs);
        await host.Video.StopAsync();
        Assert.Equal(1, player.DisposeCount);
        Assert.Equal(0, host.Video.State.PositionMs);
        Assert.Equal(0, factory.Instance.DisposeCount);
    }

    [Fact]
    public async Task AudioStartsIndependentlyAndAppliesPendingSeekAtSeekableNotification()
    {
        var factory = new FakeFactory();
        using var host = new VlcHost(factory, null, new PlaybackSettings());
        Assert.True((await host.Audio.OpenAsync(12, "song.flac")).IsSuccess);
        var audio = Assert.Single(factory.Instance.Players);
        audio.Seekable = false;
        await host.Audio.SeekAsync(200);
        Assert.Null(audio.SeekedPosition);

        var playing = host.Audio.PlayAsync();
        audio.Raise(VlcPlayerEvent.Playing);
        Assert.True((await WithDeadline(playing)).IsSuccess);
        Assert.False(host.Video.State.IsPlaying);
        Assert.Null(audio.VideoOutput);
        Assert.Null(audio.Tracks);

        var position = new TaskCompletionSource<MediaSessionStateEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Audio.PositionChanged += (_, args) => position.TrySetResult(args);
        audio.Seekable = true;
        audio.Raise(VlcPlayerEvent.Seekable);
        Assert.Equal(200, (await WithDeadline(position.Task)).State.PositionMs);

        await host.Audio.PauseAsync();
        Assert.True(audio.PauseCalled);
        Assert.False(host.Audio.State.IsPlaying);
        await host.Audio.StopAsync();
        Assert.Equal(1, audio.DisposeCount);
    }

    [Fact]
    public async Task OpenAndDecodeFailuresReturnErrorsAndAReplacementIgnoresOldEvents()
    {
        var factory = new FakeFactory();
        using var host = new VlcHost(factory, null, new PlaybackSettings());
        factory.Instance.OpenFailure = new FileNotFoundException();
        Assert.Equal(OperationStatus.NotFound, (await host.Video.OpenAsync(1, "missing.mkv")).Status);
        Assert.Equal(1, Assert.Single(factory.Instance.Players).DisposeCount);

        factory.Instance.OpenFailure = null;
        Assert.True((await host.Video.OpenAsync(2, "broken.mkv")).IsSuccess);
        var broken = factory.Instance.Players[^1];
        var starting = host.Video.PlayAsync();
        broken.Raise(VlcPlayerEvent.Failed);
        Assert.Equal(OperationStatus.Failed, (await WithDeadline(starting)).Status);
        Assert.False(host.Video.State.IsPlaying);

        var stale = broken.Capture(VlcPlayerEvent.Position, 9999);
        Assert.True((await host.Video.OpenAsync(3, "working.mkv")).IsSuccess);
        Assert.Equal(1, broken.DisposeCount);
        var tick = new TaskCompletionSource<MediaSessionStateEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Video.PositionChanged += (_, args) => tick.TrySetResult(args);
        stale();
        factory.Instance.Players[^1].Raise(VlcPlayerEvent.Position, 5);
        Assert.Equal(3, (await WithDeadline(tick.Task)).MediaId);
        Assert.Equal(5, host.Video.State.PositionMs);
    }

    [Fact]
    public async Task CancelingTheStartReleasesItsPlayerAndAllowsOpeningAnotherMedia()
    {
        var factory = new FakeFactory();
        using var host = new VlcHost(factory, null, new PlaybackSettings());
        Assert.True((await host.Video.OpenAsync(1, "first.mkv")).IsSuccess);
        using var cancellation = new CancellationTokenSource();
        var starting = host.Video.PlayAsync(cancellation.Token);
        var player = Assert.Single(factory.Instance.Players);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WithDeadline(starting));
        Assert.Equal(1, player.DisposeCount);
        Assert.False(host.Video.State.IsPlaying);
        Assert.True((await host.Video.OpenAsync(2, "next.mkv")).IsSuccess);
        Assert.Equal(1, factory.Calls);
    }

    [Fact]
    public async Task TrackIdsAreScopedToTheLoadedVideoAndDynamicChangesAreHonored()
    {
        var factory = new FakeFactory();
        using var host = new VlcHost(factory, null, new PlaybackSettings());
        Assert.Empty(host.Video.GetAudioTracks());
        Assert.Empty(host.Video.GetSubtitleTracks());
        Assert.Equal(OperationStatus.NotFound, host.Video.SelectSubtitle(null).Status);
        Assert.True((await host.Video.OpenAsync(8, "film.mkv")).IsSuccess);
        var player = Assert.Single(factory.Instance.Players);
        Assert.Empty(host.Video.GetSubtitleTracks());

        player.Subtitles = [new(-1, "Disable", null), new(7, "简体中文", "zh")];
        player.Audio = [new(7, "English", "en")];
        var subtitle = Assert.Single(host.Video.GetSubtitleTracks());
        var audio = Assert.Single(host.Video.GetAudioTracks());
        Assert.Equal("zh", subtitle.Language);
        Assert.True(host.Video.SelectSubtitle(subtitle.Id).IsSuccess);
        Assert.Equal(7, player.SelectedSubtitle);
        Assert.True(host.Video.SelectAudioTrack(audio.Id).IsSuccess);
        Assert.Equal(7, player.SelectedAudio);
        Assert.Equal(OperationStatus.NotFound, host.Video.SelectAudioTrack(subtitle.Id).Status);
        Assert.True(host.Video.SelectSubtitle(null).IsSuccess);
        Assert.Null(player.SelectedSubtitle);
        Assert.True(host.Video.AttachExternalSubtitle("film.srt").IsSuccess);
        Assert.Equal("film.srt", player.ExternalSubtitle);

        player.Subtitles = [];
        Assert.Equal(OperationStatus.NotFound, host.Video.SelectSubtitle(subtitle.Id).Status);
        Assert.True((await host.Video.OpenAsync(9, "next.mkv")).IsSuccess);
        factory.Instance.Players[^1].Audio = [new(7, "English", "en")];
        Assert.Equal(OperationStatus.NotFound, host.Video.SelectAudioTrack(audio.Id).Status);
    }

    private static Task<T> WithDeadline<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(5));

    private sealed class FakeFactory : IVlcFactory
    {
        public Exception? Failure { get; init; }
        public int Calls { get; private set; }
        public string? LibraryDirectory { get; private set; }
        public IReadOnlyList<string> Arguments { get; private set; } = [];
        public FakeInstance Instance { get; } = new();

        public IVlcInstance Create(string? libraryDirectory, IReadOnlyList<string> arguments)
        {
            Calls++;
            LibraryDirectory = libraryDirectory;
            Arguments = arguments;
            if (Failure is not null)
                throw Failure;
            return Instance;
        }
    }

    private sealed class FakeInstance : IVlcInstance
    {
        public List<FakePlayer> Players { get; } = [];
        public Exception? OpenFailure { get; set; }
        public int DisposeCount { get; private set; }

        public IVlcPlayer CreatePlayer(bool videoEnabled)
        {
            var player = new FakePlayer(videoEnabled, OpenFailure);
            Players.Add(player);
            return player;
        }

        public void Dispose()
        {
            Assert.All(Players, player => Assert.Equal(1, player.DisposeCount));
            DisposeCount++;
        }
    }

    private sealed class FakePlayer(bool videoEnabled, Exception? openFailure) : IVlcPlayer, IVlcVideoOutput, IVlcTrackAdapter
    {
        public bool VideoEnabled { get; } = videoEnabled;
        public string? Path { get; private set; }
        public bool Seekable { get; set; } = true;
        public long? SeekedPosition { get; private set; }
        public bool PauseCalled { get; private set; }
        public nint WindowHandle { get; private set; }
        public int Volume { get; private set; }
        public double Rate { get; private set; }
        public int DisposeCount { get; private set; }
        public IReadOnlyList<VlcTrack> Subtitles { get; set; } = [];
        public IReadOnlyList<VlcTrack> Audio { get; set; } = [];
        public int? SelectedSubtitle { get; private set; }
        public int? SelectedAudio { get; private set; }
        public string? ExternalSubtitle { get; private set; }

        public event EventHandler<VlcPlayerEventArgs>? Changed;
        public IVlcVideoOutput? VideoOutput => VideoEnabled ? this : null;
        public IVlcTrackAdapter? Tracks => VideoEnabled ? this : null;

        public void Open(string path)
        {
            if (openFailure is not null)
                throw openFailure;
            Path = path;
        }

        public bool Play() => true;
        public void Pause() => PauseCalled = true;
        public bool Seek(long positionMs)
        {
            if (!Seekable)
                return false;
            SeekedPosition = positionMs;
            return true;
        }

        public void SetVolume(int volume) => Volume = volume;
        public bool SetRate(double rate)
        {
            Rate = rate;
            return true;
        }

        public void SetWindow(nint windowHandle) => WindowHandle = windowHandle;
        public IReadOnlyList<VlcTrack> GetSubtitles() => Subtitles;
        public IReadOnlyList<VlcTrack> GetAudioTracks() => Audio;
        public bool SelectSubtitle(int? id)
        {
            SelectedSubtitle = id;
            return true;
        }

        public bool SelectAudio(int id)
        {
            SelectedAudio = id;
            return true;
        }

        public bool AttachSubtitle(string path)
        {
            ExternalSubtitle = path;
            return true;
        }

        public void Raise(VlcPlayerEvent kind, long value = 0) => Changed?.Invoke(this, new(kind, value));
        public Action Capture(VlcPlayerEvent kind, long value)
        {
            var captured = Changed;
            return () => captured?.Invoke(this, new(kind, value));
        }

        public void Dispose() => DisposeCount++;
    }
}
