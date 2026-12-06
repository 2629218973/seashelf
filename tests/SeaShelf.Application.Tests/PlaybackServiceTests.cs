using System.Collections.Concurrent;
using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Application.Tests;

public sealed class PlaybackServiceTests
{
    [Fact]
    public async Task SavesProgressAtBothThrottleThresholdsAndClearsPositionOnCompletion()
    {
        var f = new PlaybackFixture();
        f.AddItem(1, ItemType.Movie, File(4, 1080));
        await f.Service.PlayVideoAsync(1);
        Assert.Single(f.Progress.Saves);

        await f.PositionAsync(f.Video, 1500);
        Assert.Single(f.Progress.Saves);
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        await f.PositionAsync(f.Video, 999);
        Assert.Single(f.Progress.Saves);
        await f.PositionAsync(f.Video, 1000);
        Assert.Equal(1000, f.Progress.Saves.Last().PositionMs);
        await f.PositionAsync(f.Video, 95_000);
        Assert.True(f.Progress.Saves.Last().Completed);
        Assert.Equal(0, f.Progress.Saves.Last().PositionMs);
        f.Video.End();
        await f.WaitForSaveCountAsync(4);
        Assert.Equal(0, f.Progress.Saves.Last().PositionMs);

        f.Video.AllowPlay = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.PlayVideoAsync(1));
        Assert.True(f.Progress.Values[1].Completed);
        f.Video.AllowPlay = true;
        await f.Service.PlayVideoAsync(1);
        Assert.False(f.Progress.Values[1].Completed);
        Assert.Equal(0, f.Progress.Values[1].PositionMs);
        Assert.Empty(f.Video.Seeks);
    }

    [Theory]
    [InlineData(4999, false)]
    [InlineData(5000, true)]
    [InlineData(94999, true)]
    [InlineData(95000, false)]
    public async Task VideoResumeUsesTheFiveToNinetyFivePercentWindow(long position, bool shouldResume)
    {
        var f = new PlaybackFixture();
        f.AddItem(1, ItemType.Movie, File(4, 1080));
        f.Progress.Values[1] = new PlaybackProgress(1, position, 100_000, 5, false, f.Clock.GetUtcNow(), 4);
        await f.Service.PlayVideoAsync(1);
        Assert.Equal(shouldResume ? new[] { position } : [], f.Video.Seeks);
    }

    [Fact]
    public async Task SelectsVersionsInOrderAndKeepsCompletionForCanceledOrUnavailableAttempts()
    {
        var f = new PlaybackFixture();
        var recent = File(1, 720);
        var small = File(2, 2160, size: 20);
        var large = File(3, 2160, size: 30);
        var tied = File(4, 2160, size: 30);
        var missing = File(5, 4320) with { Missing = true };
        f.AddItem(10, ItemType.Movie, tied, large, missing, small, recent);
        f.Progress.Values[10] = new PlaybackProgress(10, 0, 100_000, 1, true, f.Clock.GetUtcNow(), recent.Id);

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Service.PlayVideoAsync(10, ct: cancel.Token));
        await Assert.ThrowsAsync<FileNotFoundException>(() => f.Service.PlayVideoAsync(10, missing.Id));
        Assert.True(f.Progress.Values[10].Completed);
        Assert.Empty(f.Video.Opened);

        await f.Service.PlayVideoAsync(10);
        Assert.Equal(recent.Path, f.Video.Opened[^1]);
        await f.Service.StopAsync(PlaybackChannel.Video);
        f.Files.RemoveObservedFile(recent.Path);
        await f.Service.PlayVideoAsync(10);
        Assert.Equal(large.Path, f.Video.Opened[^1]);
        await f.Service.PlayVideoAsync(10, small.Id);
        Assert.Equal(small.Path, f.Video.Opened[^1]);
        Assert.Equal(small.Id, f.Progress.Values[10].LastFileId);
    }

    [Fact]
    public async Task UnknownDurationCompletesOnlyOnNormalEndAndClosingForcesLatestProgress()
    {
        var f = new PlaybackFixture();
        f.Video.Duration = null;
        f.AddItem(1, ItemType.Movie, File(4, 1080) with { DurationMs = null });
        await f.Service.PlayVideoAsync(1);
        await f.PositionAsync(f.Video, 200_000);
        await f.Service.PauseAsync(PlaybackChannel.Video);
        Assert.Null(f.Progress.Values[1].DurationMs);
        Assert.False(f.Progress.Values[1].Completed);
        Assert.Equal(200_000, f.Progress.Values[1].PositionMs);
        f.Video.End();
        await f.WaitForSaveCountAsync(3);
        Assert.True(f.Progress.Values[1].Completed);

        await f.Service.PlayVideoAsync(1);
        await f.PositionAsync(f.Video, 12_345);
        await ((ILifecycleParticipant)f.Service).StopAsync();
        Assert.Equal(12_345, f.Progress.Values[1].PositionMs);
        Assert.Null(await f.Service.GetVideoStateAsync());
    }

    [Fact]
    public async Task ChannelsPauseEachOtherAndLyricsFollowTheOrderedPlaylist()
    {
        var f = new PlaybackFixture();
        f.AddItem(1, ItemType.Movie, File(1, 1080));
        f.AddItem(2, ItemType.Track, File(2, null));
        f.AddItem(3, ItemType.Track, File(3, null));
        f.Items.Tracks = [new(3, f.Items.Details[3].Files[0], "Second", null, 1, null),
            new(2, f.Items.Details[2].Files[0], "First", null, 1, 2)];
        f.Progress.Values[2] = new PlaybackProgress(2, 10_000, 100_000, 2, false, f.Clock.GetUtcNow(), 2);
        f.Lyrics.Value = new Lyrics([new(TimeSpan.FromSeconds(1), "首行"), new(TimeSpan.FromSeconds(2), "次行")]);

        await f.Service.PlayVideoAsync(1);
        await f.PositionAsync(f.Video, 12_000);
        await f.Service.PlayAlbumAsync(100);
        Assert.False(f.Video.State.IsPlaying);
        Assert.Equal(12_000, f.Progress.Values[1].PositionMs);
        Assert.Equal(3, f.Progress.Values[2].PlayCount);
        Assert.Equal(0, f.Progress.Values[2].PositionMs);
        Assert.Empty(f.Audio.Seeks);

        await f.PositionAsync(f.Audio, 2000);
        Assert.Equal(1, (await f.Service.GetAudioStateAsync())?.CurrentLine);
        await f.Service.ResumeAsync(PlaybackChannel.Video);
        Assert.False(f.Audio.State.IsPlaying);
        Assert.Equal(2000, f.Progress.Values[2].PositionMs);
        await f.Service.ResumeAsync(PlaybackChannel.Audio);
        Assert.False(f.Video.State.IsPlaying);

        var next = f.WaitForStateAsync(x => x.Snapshot.ItemId == 3 && x.Snapshot.IsPlaying);
        f.Audio.End();
        Assert.Equal(3, (await next).Snapshot.ItemId);
        var finish = f.WaitForStateAsync(x => x.Channel == PlaybackChannel.Audio && x.Snapshot.ItemId is null);
        f.Audio.End();
        await finish;
        Assert.Null(await f.Service.GetAudioStateAsync());
    }

    [Fact]
    public async Task TracksAndStateEventsBridgeTheSameSinglePublishedMessage()
    {
        var f = new PlaybackFixture();
        f.AddItem(1, ItemType.Movie, File(4, 1080));
        f.Subtitles.Values = [new("english.srt", "en"), new("chinese.srt", "zh")];
        var captured = new ConcurrentQueue<PlaybackStateChangedMessage>();
        var events = new ConcurrentQueue<PlaybackStateChangedMessage>();
        f.Messenger.Subscribe<ConcurrentQueue<PlaybackStateChangedMessage>, PlaybackStateChangedMessage>(captured,
            static (target, message) => target.Enqueue(message));
        f.Service.StateChanged += (_, e) => events.Enqueue(e.Message);
        await f.Service.PlayVideoAsync(1);
        Assert.Equal("chinese.srt.utf8", f.Video.Attached);
        Assert.Equal("CC", Assert.Single(await f.Service.GetSubtitleTracksAsync()).Name);
        Assert.Equal("Stereo", Assert.Single(await f.Service.GetAudioTracksAsync()).Name);
        Assert.Equal(2, (await f.Service.GetExternalSubtitlesAsync()).Count);

        await f.Service.SelectSubtitleAsync(null);
        await f.Service.SelectAudioTrackAsync("audio");
        await f.Service.SelectExternalSubtitleAsync(f.Subtitles.Values[0]);
        Assert.Null(f.Video.SubtitleId);
        Assert.Equal("audio", f.Video.AudioId);
        Assert.Equal("english.srt.utf8", f.Video.Attached);
        Assert.Equal(4, captured.Count);
        Assert.Equal(captured.ToArray(), events.ToArray());
        Assert.Same(captured.Last(), events.Last());
    }

    private static MediaFileInfo File(long id, int? height, long size = 100) =>
        new(id, $"media-{id}", size, 100_000, height * 16 / 9, height, "h264");

    private sealed class PlaybackFixture
    {
        public PlaybackFixture() => Service = new PlaybackService(Video, Audio, Items, Progress, Subtitles,
            Lyrics, Files, new CoreTestSettings(), Messenger, Clock, CoreTestLogger.Instance);

        public FakePlaybackSession Video { get; } = new();
        public FakePlaybackSession Audio { get; } = new();
        public ServiceTestItems Items { get; } = new();
        public FakeProgress Progress { get; } = new();
        public FakeSubtitles Subtitles { get; } = new();
        public FakeLyrics Lyrics { get; } = new();
        public CoreTestFileSystem Files { get; } = new();
        public AppMessenger Messenger { get; } = new();
        public ServiceTestClock Clock { get; } = new();
        public PlaybackService Service { get; }

        public void AddItem(long id, ItemType type, params MediaFileInfo[] files)
        {
            Items.Details[id] = new MediaItemDetail(id, type, $"Item {id}", null, null, null,
                null, null, null, null, null, null, MatchState.ManualMatched, files, []);
            foreach (var file in files.Where(x => !x.Missing))
                Files.AddFile(file.Path);
        }

        public async Task PositionAsync(FakePlaybackSession session, long position)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handler(object? sender, PlaybackProgressEventArgs args)
            {
                if (args.Message.Channel == (ReferenceEquals(session, Video) ? PlaybackChannel.Video : PlaybackChannel.Audio)
                    && args.Message.Snapshot.PositionMs == position)
                    completion.TrySetResult();
            }

            Service.ProgressTick += Handler;
            try
            {
                session.At(position);
                await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { Service.ProgressTick -= Handler; }
        }

        public async Task<PlaybackStateChangedMessage> WaitForStateAsync(Func<PlaybackStateChangedMessage, bool> matches)
        {
            var completion = new TaskCompletionSource<PlaybackStateChangedMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handler(object? sender, PlaybackStateChangedEventArgs args)
            {
                if (matches(args.Message))
                    completion.TrySetResult(args.Message);
            }

            Service.StateChanged += Handler;
            try { return await completion.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { Service.StateChanged -= Handler; }
        }

        public async Task WaitForSaveCountAsync(int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (Progress.Saves.Count < count)
                await Task.Delay(5, timeout.Token);
        }
    }

    private sealed class FakePlaybackSession : IVideoSession, IAudioSession
    {
        private long id;
        public MediaSessionState State { get; private set; } = new(false, 0, 100_000, 80, 1);
        public long? Duration { get; set; } = 100_000;
        public bool AllowPlay { get; set; } = true;
        public List<string> Opened { get; } = [];
        public List<long> Seeks { get; } = [];
        public string? Attached { get; private set; }
        public string? SubtitleId { get; private set; }
        public string? AudioId { get; private set; }

        public event EventHandler<MediaSessionStateEventArgs>? StateChanged;
        public event EventHandler<MediaSessionStateEventArgs>? PositionChanged;
        public event EventHandler<MediaSessionStateEventArgs>? Ended;

        public Task<OperationResult<bool>> OpenAsync(long mediaId, string path, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            id = mediaId;
            Opened.Add(path);
            State = State with { IsPlaying = false, PositionMs = 0, DurationMs = Duration };
            return Task.FromResult(new OperationResult<bool>(OperationStatus.Success, true));
        }

        public Task<OperationResult<bool>> PlayAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (!AllowPlay)
                return Task.FromResult(new OperationResult<bool>(OperationStatus.Failed, false, "Decode failure"));

            UpdatePlaying(true);
            return Task.FromResult(new OperationResult<bool>(OperationStatus.Success, true));
        }

        public Task PauseAsync(CancellationToken ct = default)
        {
            UpdatePlaying(false);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            State = State with { PositionMs = 0 };
            UpdatePlaying(false);
            return Task.CompletedTask;
        }

        public Task SeekAsync(long positionMs, CancellationToken ct = default)
        {
            Seeks.Add(positionMs);
            At(positionMs);
            return Task.CompletedTask;
        }

        public Task SetVolumeAsync(int volume0To100, CancellationToken ct = default)
        {
            State = State with { Volume = volume0To100 };
            return Task.CompletedTask;
        }

        public Task SetRateAsync(double rate, CancellationToken ct = default)
        {
            State = State with { Rate = rate };
            return Task.CompletedTask;
        }

        public IReadOnlyList<TrackOption> GetSubtitleTracks() => [new("sub", "CC", "zh")];
        public IReadOnlyList<TrackOption> GetAudioTracks() => [new("audio", "Stereo", null)];
        public OperationResult<bool> SelectSubtitle(string? trackId) { SubtitleId = trackId; return new(OperationStatus.Success, true); }
        public OperationResult<bool> SelectAudioTrack(string trackId) { AudioId = trackId; return new(OperationStatus.Success, true); }
        public OperationResult<bool> AttachExternalSubtitle(string path) { Attached = path; return new(OperationStatus.Success, true); }
        public void SetRenderWindow(nint windowHandle) { }

        public void At(long position)
        {
            State = State with { PositionMs = position };
            PositionChanged?.Invoke(this, new MediaSessionStateEventArgs(id, State));
        }

        public void End()
        {
            State = State with { IsPlaying = false };
            Ended?.Invoke(this, new MediaSessionStateEventArgs(id, State));
        }

        private void UpdatePlaying(bool playing)
        {
            State = State with { IsPlaying = playing };
            StateChanged?.Invoke(this, new MediaSessionStateEventArgs(id, State));
        }
    }

    private sealed class FakeProgress : IProgressRepository
    {
        public ConcurrentDictionary<long, PlaybackProgress> Values { get; } = [];
        public ConcurrentQueue<PlaybackProgress> Saves { get; } = new();
        public Task<PlaybackProgress?> GetAsync(long itemId, CancellationToken ct = default) =>
            Task.FromResult(Values.GetValueOrDefault(itemId));
        public Task SaveAsync(PlaybackProgress value, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Values[value.ItemId] = value;
            Saves.Enqueue(value);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeLyrics : ILyricsParser
    {
        public Lyrics? Value { get; set; }
        public Task<Lyrics?> LoadAsync(string path, CancellationToken ct = default) => Task.FromResult(Value);
    }

    private sealed class FakeSubtitles : ISubtitleLoader
    {
        public IReadOnlyList<ExternalSubtitle> Values { get; set; } = [];
        public Task<IReadOnlyList<ExternalSubtitle>> DiscoverAsync(string path, CancellationToken ct = default) => Task.FromResult(Values);
        public Task<string> PrepareAsync(ExternalSubtitle subtitle, CancellationToken ct = default) => Task.FromResult(subtitle.Path + ".utf8");
    }
}
