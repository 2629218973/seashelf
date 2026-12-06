using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Application;

public sealed class PlaybackService : IPlaybackService, ILifecycleParticipant
{
    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(5);
    private readonly IVideoSession video;
    private readonly IAudioSession audio;
    private readonly IItemReader items;
    private readonly IProgressRepository progress;
    private readonly ISubtitleLoader subtitles;
    private readonly ILyricsParser lyrics;
    private readonly IFileSystem files;
    private readonly ISettingsService settings;
    private readonly IAppMessenger messenger;
    private readonly TimeProvider clock;
    private readonly IAppLogger logger;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object callbackGate = new();
    private Task callbacks = Task.CompletedTask;
    private ActiveMedia? activeVideo;
    private ActiveMedia? activeAudio;
    private IReadOnlyList<AlbumTrack> playlist = [];
    private int trackIndex;
    private long sessionId;
    private int? videoVolume;
    private int? audioVolume;
    private int defaultVolume;
    private bool stopped;

    public PlaybackService(IVideoSession video, IAudioSession audio, IItemReader items,
        IProgressRepository progress, ISubtitleLoader subtitles, ILyricsParser lyrics, IFileSystem files,
        ISettingsService settings, IAppMessenger messenger, TimeProvider clock, IAppLogger logger)
    {
        this.video = video;
        this.audio = audio;
        this.items = items;
        this.progress = progress;
        this.subtitles = subtitles;
        this.lyrics = lyrics;
        this.files = files;
        this.settings = settings;
        this.messenger = messenger;
        this.clock = clock;
        this.logger = logger;
        defaultVolume = settings.Current.Playback.DefaultVolume;

        video.StateChanged += SessionStateChanged;
        video.PositionChanged += SessionPositionChanged;
        video.Ended += SessionEnded;
        audio.StateChanged += SessionStateChanged;
        audio.PositionChanged += SessionPositionChanged;
        audio.Ended += SessionEnded;
        messenger.Subscribe<PlaybackService, PlaybackStateChangedMessage>(this,
            static (self, message) => self.StateChanged?.Invoke(self, new PlaybackStateChangedEventArgs(message)));
        messenger.Subscribe<PlaybackService, PlaybackProgressMessage>(this,
            static (self, message) => self.ProgressTick?.Invoke(self, new PlaybackProgressEventArgs(message)));
        messenger.Subscribe<PlaybackService, SettingsChangedMessage>(this,
            static (self, _) => self.QueueCallback(self.ApplyVolumeSettingsAsync));
    }

    public event EventHandler<PlaybackStateChangedEventArgs>? StateChanged;
    public event EventHandler<PlaybackProgressEventArgs>? ProgressTick;

    public Task PlayVideoAsync(long itemId, long? fileId = null, CancellationToken ct = default) => RunAsync(async () =>
    {
        var item = await items.GetItemAsync(itemId, ct).ConfigureAwait(false);
        if (item is null || item.Type is not (ItemType.Movie or ItemType.Episode))
            throw new InvalidOperationException("找不到可播放的影视条目。");

        var previous = await progress.GetAsync(itemId, ct).ConfigureAwait(false);
        var sameItem = activeVideo?.ItemId == itemId;
        var lastUsed = sameItem ? activeVideo!.File.Id : previous?.LastFileId;
        var file = SelectFile(item.Files, fileId, lastUsed);
        var discovered = await subtitles.DiscoverAsync(file.Path, ct).ConfigureAwait(false);
        var preferred = discovered.FirstOrDefault(x =>
            string.Equals(x.Language, settings.Current.Playback.Subtitle.PreferredLanguage, StringComparison.OrdinalIgnoreCase))
            ?? discovered.FirstOrDefault();
        var prepared = preferred is null ? null : await subtitles.PrepareAsync(preferred, ct).ConfigureAwait(false);
        await PauseCoreAsync(PlaybackChannel.Audio).ConfigureAwait(false);
        await StopCoreAsync(PlaybackChannel.Video).ConfigureAwait(false);
        if (sameItem)
            previous = await progress.GetAsync(itemId, ct).ConfigureAwait(false);

        var media = new ActiveMedia(++sessionId, itemId, item.Title, file, previous?.PlayCount ?? 0)
        {
            ExternalSubtitles = Array.AsReadOnly(discovered.ToArray())
        };
        await StartAsync(PlaybackChannel.Video, media, previous, prepared, ct).ConfigureAwait(false);
    }, ct);

    public Task PlayAlbumAsync(long albumId, int startTrackIndex = 0, CancellationToken ct = default) => RunAsync(async () =>
    {
        var tracks = (await items.GetAlbumTracksAsync(albumId, ct).ConfigureAwait(false))
            .OrderBy(x => x.DiscNumber is null).ThenBy(x => x.DiscNumber)
            .ThenBy(x => x.TrackNumber is null).ThenBy(x => x.TrackNumber)
            .ThenBy(x => x.Title, StringComparer.Ordinal).ThenBy(x => x.File.Id).ToArray();
        if (tracks.Length == 0)
            throw new InvalidOperationException("该专辑没有可播放的曲目。");

        ArgumentOutOfRangeException.ThrowIfNegative(startTrackIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(startTrackIndex, tracks.Length);
        await PlayTrackCoreAsync(tracks[startTrackIndex], ct).ConfigureAwait(false);
        playlist = tracks;
        trackIndex = startTrackIndex;
    }, ct);

    public Task PlayTrackAsync(long trackId, CancellationToken ct = default) => RunAsync(async () =>
    {
        var item = await items.GetItemAsync(trackId, ct).ConfigureAwait(false);
        if (item is null || item.Type != ItemType.Track)
            throw new InvalidOperationException("找不到该曲目。");

        var track = new AlbumTrack(trackId, SelectFile(item.Files, null, null), item.Title, item.Artist, null, null);
        await PlayTrackCoreAsync(track, ct).ConfigureAwait(false);
        playlist = [track];
        trackIndex = 0;
    }, ct);

    public Task PauseAsync(PlaybackChannel channel) => RunAsync(() => PauseCoreAsync(channel, force: true));

    public Task ResumeAsync(PlaybackChannel channel) => RunAsync(async () =>
    {
        if (GetActive(channel) is not { } media || GetSession(channel).State.IsPlaying)
            return;

        await PauseCoreAsync(channel == PlaybackChannel.Video ? PlaybackChannel.Audio : PlaybackChannel.Video)
            .ConfigureAwait(false);
        RequireSuccess(await GetSession(channel).PlayAsync().ConfigureAwait(false));
        NotifyState(channel, media, GetSession(channel).State);
    });

    public Task SeekAsync(PlaybackChannel channel, long positionMs) => RunAsync(async () =>
    {
        if (GetActive(channel) is not { } media)
            return;

        var session = GetSession(channel);
        var duration = Duration(media, session.State);
        var target = Math.Clamp(positionMs, 0, duration ?? long.MaxValue);
        await session.SeekAsync(target).ConfigureAwait(false);
        await PositionChangedAsync(channel, media, session.State).ConfigureAwait(false);
    });

    public Task SetVolumeAsync(PlaybackChannel channel, int volume0To100) => RunAsync(async () =>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(volume0To100);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(volume0To100, 100);
        await GetSession(channel).SetVolumeAsync(volume0To100).ConfigureAwait(false);
        if (channel == PlaybackChannel.Video)
            videoVolume = volume0To100;
        else
            audioVolume = volume0To100;
        if (GetActive(channel) is { } media)
            NotifyState(channel, media, GetSession(channel).State);
    });

    public Task SetRateAsync(PlaybackChannel channel, double rate) => RunAsync(async () =>
    {
        if (!double.IsFinite(rate) || rate <= 0)
            throw new ArgumentOutOfRangeException(nameof(rate));
        await GetSession(channel).SetRateAsync(rate).ConfigureAwait(false);
        if (GetActive(channel) is { } media)
            NotifyState(channel, media, GetSession(channel).State);
    });

    public Task StopAsync(PlaybackChannel channel) => RunAsync(async () =>
    {
        await StopCoreAsync(channel).ConfigureAwait(false);
        if (channel == PlaybackChannel.Audio)
            playlist = [];
    });

    public Task PreviousTrackAsync(CancellationToken ct = default) => RunAsync(async () =>
    {
        if (trackIndex > 0 && trackIndex - 1 < playlist.Count)
            await ChangeTrackAsync(trackIndex - 1, ct).ConfigureAwait(false);
    }, ct);

    public Task NextTrackAsync(CancellationToken ct = default) => RunAsync(() => NextTrackCoreAsync(ct), ct);

    public Task<VideoPlaybackState?> GetVideoStateAsync() => ReadAsync(() => activeVideo is { } media
        ? new VideoPlaybackState(Snapshot(PlaybackChannel.Video, media, video.State)) : null);

    public Task<AudioPlaybackState?> GetAudioStateAsync() => ReadAsync(() => activeAudio is { } media
        ? new AudioPlaybackState(Snapshot(PlaybackChannel.Audio, media, audio.State), media.Lyrics,
            FindLyricsLine(media.Lyrics, audio.State.PositionMs)) : null);

    public Task<IReadOnlyList<TrackOption>> GetSubtitleTracksAsync() =>
        ReadAsync<IReadOnlyList<TrackOption>>(() => activeVideo is null ? [] : video.GetSubtitleTracks());

    public Task<IReadOnlyList<TrackOption>> GetAudioTracksAsync() =>
        ReadAsync<IReadOnlyList<TrackOption>>(() => activeVideo is null ? [] : video.GetAudioTracks());

    public Task<IReadOnlyList<ExternalSubtitle>> GetExternalSubtitlesAsync() =>
        ReadAsync<IReadOnlyList<ExternalSubtitle>>(() => activeVideo?.ExternalSubtitles ?? []);

    public Task SelectSubtitleAsync(string? trackId) => RunAsync(() =>
    {
        var media = RequireVideo();
        RequireSuccess(video.SelectSubtitle(trackId));
        media.SubtitleTrackId = trackId;
        NotifyState(PlaybackChannel.Video, media, video.State);
        return Task.CompletedTask;
    });

    public Task SelectAudioTrackAsync(string trackId) => RunAsync(() =>
    {
        var media = RequireVideo();
        RequireSuccess(video.SelectAudioTrack(trackId));
        media.AudioTrackId = trackId;
        NotifyState(PlaybackChannel.Video, media, video.State);
        return Task.CompletedTask;
    });

    public Task SelectExternalSubtitleAsync(ExternalSubtitle subtitle, CancellationToken ct = default) => RunAsync(async () =>
    {
        var media = RequireVideo();
        var prepared = await subtitles.PrepareAsync(subtitle, ct).ConfigureAwait(false);
        RequireSuccess(video.AttachExternalSubtitle(prepared));
        media.SubtitleTrackId = subtitle.Path;
        NotifyState(PlaybackChannel.Video, media, video.State);
    }, ct);

    async Task ILifecycleParticipant.StopAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (stopped)
                return;

            stopped = true;
            video.StateChanged -= SessionStateChanged;
            video.PositionChanged -= SessionPositionChanged;
            video.Ended -= SessionEnded;
            audio.StateChanged -= SessionStateChanged;
            audio.PositionChanged -= SessionPositionChanged;
            audio.Ended -= SessionEnded;
            messenger.Unsubscribe<SettingsChangedMessage>(this);
            try
            {
                await StopCoreAsync(PlaybackChannel.Video).ConfigureAwait(false);
            }
            finally
            {
                await StopCoreAsync(PlaybackChannel.Audio).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task PlayTrackCoreAsync(AlbumTrack track, CancellationToken ct)
    {
        if (!IsAvailable(track.File))
            throw new FileNotFoundException("曲目文件不存在。", track.File.Path);

        var parsed = await lyrics.LoadAsync(track.File.Path, ct).ConfigureAwait(false);
        await PauseCoreAsync(PlaybackChannel.Video).ConfigureAwait(false);
        await StopCoreAsync(PlaybackChannel.Audio).ConfigureAwait(false);
        var previous = await progress.GetAsync(track.ItemId, ct).ConfigureAwait(false);
        var media = new ActiveMedia(++sessionId, track.ItemId, track.Title, track.File, previous?.PlayCount ?? 0)
        {
            Lyrics = parsed
        };
        await StartAsync(PlaybackChannel.Audio, media, previous, null, ct).ConfigureAwait(false);
    }

    private async Task StartAsync(PlaybackChannel channel, ActiveMedia media, PlaybackProgress? previous,
        string? externalSubtitle, CancellationToken ct)
    {
        var session = GetSession(channel);
        try
        {
            RequireSuccess(await session.OpenAsync(media.SessionId, media.File.Path, ct).ConfigureAwait(false));
            if (externalSubtitle is not null)
            {
                RequireSuccess(video.AttachExternalSubtitle(externalSubtitle));
                media.SubtitleTrackId = externalSubtitle;
            }

            await session.SetVolumeAsync(GetVolume(channel), ct).ConfigureAwait(false);

            RequireSuccess(await session.PlayAsync(ct).ConfigureAwait(false));
            ct.ThrowIfCancellationRequested();
            var state = session.State;
            if (channel == PlaybackChannel.Video && settings.Current.Playback.AutoResume
                && previous is { Completed: false } && (previous.LastFileId is null || previous.LastFileId == media.File.Id)
                && (Duration(media, state) ?? previous.DurationMs) is > 0 and var duration
                && previous.PositionMs >= duration * 0.05 && previous.PositionMs < duration * 0.95)
            {
                await session.SeekAsync(previous.PositionMs, ct).ConfigureAwait(false);
                state = session.State with { PositionMs = previous.PositionMs };
            }
            else
            {
                state = state with { PositionMs = 0 };
            }

            media.PlayCount++;
            await SaveAsync(channel, media, state, force: true, ct: ct).ConfigureAwait(false);
            SetActive(channel, media);
            NotifyState(channel, media, state);
        }
        catch
        {
            SetActive(channel, null);
            try { await session.StopAsync().ConfigureAwait(false); }
            catch (Exception ex) { logger.Error(ex, "清理未成功打开的播放器失败"); }
            throw;
        }
    }

    private MediaFileInfo SelectFile(IReadOnlyList<MediaFileInfo> candidates, long? specified, long? recent)
    {
        if (specified is not null)
        {
            var requested = candidates.FirstOrDefault(x => x.Id == specified);
            return requested is not null && IsAvailable(requested) ? requested
                : throw new FileNotFoundException("指定的媒体版本不可用。", requested?.Path);
        }

        var available = candidates.FirstOrDefault(x => x.Id == recent && IsAvailable(x))
            ?? candidates.OrderByDescending(x => (long)x.Width.GetValueOrDefault() * x.Height.GetValueOrDefault())
                .ThenByDescending(x => x.SizeBytes).ThenBy(x => x.Id).FirstOrDefault(IsAvailable);
        return available ?? throw new FileNotFoundException("没有找到可播放的媒体文件。");
    }

    private bool IsAvailable(MediaFileInfo file) => !file.Missing && files.FileExists(file.Path);

    private async Task PauseCoreAsync(PlaybackChannel channel, bool force = false)
    {
        if (GetActive(channel) is not { } media)
            return;

        var session = GetSession(channel);
        if (!session.State.IsPlaying && !force)
            return;

        await session.PauseAsync().ConfigureAwait(false);
        var state = session.State;
        await SaveAsync(channel, media, state, force: true).ConfigureAwait(false);
        NotifyState(channel, media, state);
    }

    private async Task StopCoreAsync(PlaybackChannel channel)
    {
        if (GetActive(channel) is not { } media)
            return;

        var session = GetSession(channel);
        try
        {
            await SaveAsync(channel, media, session.State, force: true).ConfigureAwait(false);
        }
        finally
        {
            SetActive(channel, null);
            await session.StopAsync().ConfigureAwait(false);
            var state = session.State;
            messenger.Publish(new PlaybackStateChangedMessage(channel, new PlaybackSnapshot(channel, null, null,
                false, 0, 0, state.Volume, state.Rate, null, null)));
        }
    }

    private async Task ChangeTrackAsync(int index, CancellationToken ct)
    {
        await PlayTrackCoreAsync(playlist[index], ct).ConfigureAwait(false);
        trackIndex = index;
    }

    private Task NextTrackCoreAsync(CancellationToken ct) => trackIndex + 1 < playlist.Count
        ? ChangeTrackAsync(trackIndex + 1, ct)
        : StopCoreAsync(PlaybackChannel.Audio);

    private void SessionStateChanged(object? sender, MediaSessionStateEventArgs e) => QueueCallback(() =>
    {
        var channel = ReferenceEquals(sender, video) ? PlaybackChannel.Video : PlaybackChannel.Audio;
        if (GetActive(channel) is { } media && media.SessionId == e.MediaId)
            NotifyState(channel, media, GetSession(channel).State);
        return Task.CompletedTask;
    });

    private void SessionPositionChanged(object? sender, MediaSessionStateEventArgs e) => QueueCallback(() =>
    {
        var channel = ReferenceEquals(sender, video) ? PlaybackChannel.Video : PlaybackChannel.Audio;
        return GetActive(channel) is { } media && media.SessionId == e.MediaId
            ? PositionChangedAsync(channel, media, e.State) : Task.CompletedTask;
    });

    private void SessionEnded(object? sender, MediaSessionStateEventArgs e) => QueueCallback(async () =>
    {
        var channel = ReferenceEquals(sender, video) ? PlaybackChannel.Video : PlaybackChannel.Audio;
        if (GetActive(channel) is not { } media || media.SessionId != e.MediaId)
            return;

        var state = e.State with { IsPlaying = false };
        if (channel == PlaybackChannel.Video)
        {
            var endingPosition = Math.Max(state.PositionMs, media.LastPosition);
            await SaveAsync(channel, media, state with { PositionMs = endingPosition },
                force: true, ended: true).ConfigureAwait(false);
            NotifyState(channel, media, state);
        }
        else
        {
            try { await NextTrackCoreAsync(CancellationToken.None).ConfigureAwait(false); }
            catch
            {
                await StopCoreAsync(channel).ConfigureAwait(false);
                throw;
            }
        }
    });

    private async Task PositionChangedAsync(PlaybackChannel channel, ActiveMedia media, MediaSessionState state)
    {
        media.LastPosition = state.PositionMs;
        if (channel == PlaybackChannel.Video)
            await SaveAsync(channel, media, state, force: false).ConfigureAwait(false);

        var snapshot = Snapshot(channel, media, state);
        var line = FindLyricsLine(media.Lyrics, state.PositionMs);
        var message = new PlaybackProgressMessage(channel, snapshot, line);
        if (message != media.LastProgressNotification)
        {
            media.LastProgressNotification = message;
            messenger.Publish(message);
        }
    }

    private async Task SaveAsync(PlaybackChannel channel, ActiveMedia media, MediaSessionState state,
        bool force, bool ended = false, CancellationToken ct = default)
    {
        var duration = Duration(media, state);
        var position = Math.Clamp(state.PositionMs, 0, duration ?? long.MaxValue);
        var complete = channel == PlaybackChannel.Video && (media.Completed
            || (duration is > 0 ? position >= duration * 0.95 : ended));
        if (complete)
            position = 0;

        var tick = clock.GetTimestamp();
        if (!force && complete == media.Completed &&
            (clock.GetElapsedTime(media.LastWrite, tick) < SaveInterval || Math.Abs(position - media.SavedPosition) < 1000))
            return;

        await progress.SaveAsync(new PlaybackProgress(media.ItemId, position, duration, media.PlayCount, complete,
            clock.GetUtcNow(), media.File.Id), ct).ConfigureAwait(false);
        media.LastWrite = tick;
        media.Completed = complete;
        media.SavedPosition = position;
        messenger.Publish(new PlaybackProgressSavedMessage(media.ItemId));
    }

    private void NotifyState(PlaybackChannel channel, ActiveMedia media, MediaSessionState state)
    {
        var snapshot = Snapshot(channel, media, state);
        if (media.LastStateNotification is { } previous &&
            previous with { PositionMs = snapshot.PositionMs } == snapshot)
            return;

        media.LastStateNotification = snapshot;
        messenger.Publish(new PlaybackStateChangedMessage(channel, snapshot));
    }

    private static PlaybackSnapshot Snapshot(PlaybackChannel channel, ActiveMedia media, MediaSessionState state) =>
        new(channel, media.ItemId, media.Title, state.IsPlaying, state.PositionMs,
            Duration(media, state) ?? 0, state.Volume, state.Rate, media.SubtitleTrackId, media.AudioTrackId);

    private static long? Duration(ActiveMedia media, MediaSessionState state) =>
        state.DurationMs is > 0 ? state.DurationMs : media.File.DurationMs is > 0 ? media.File.DurationMs : null;

    private static int? FindLyricsLine(Lyrics? lyrics, long positionMs)
    {
        if (lyrics is null)
            return null;

        var low = 0;
        var high = lyrics.Lines.Count;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            if (lyrics.Lines[mid].At.TotalMilliseconds <= positionMs)
                low = mid + 1;
            else
                high = mid;
        }

        return low == 0 ? null : low - 1;
    }

    private ActiveMedia RequireVideo() => activeVideo ?? throw new InvalidOperationException("当前没有打开的视频。");

    private ActiveMedia? GetActive(PlaybackChannel channel) => channel switch
    {
        PlaybackChannel.Video => activeVideo,
        PlaybackChannel.Audio => activeAudio,
        _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };

    private IPlaybackSession GetSession(PlaybackChannel channel) => channel switch
    {
        PlaybackChannel.Video => video,
        PlaybackChannel.Audio => audio,
        _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };

    private void SetActive(PlaybackChannel channel, ActiveMedia? media)
    {
        if (channel == PlaybackChannel.Video)
            activeVideo = media;
        else
            activeAudio = media;
    }

    private static void RequireSuccess(OperationResult<bool> result)
    {
        if (result is not { IsSuccess: true, Value: true })
            throw new InvalidOperationException(result.Error ?? "媒体播放失败。");
    }

    private int GetVolume(PlaybackChannel channel) =>
        (channel == PlaybackChannel.Video ? videoVolume : audioVolume) ?? settings.Current.Playback.DefaultVolume;

    private async Task ApplyVolumeSettingsAsync()
    {
        var volume = settings.Current.Playback.DefaultVolume;
        if (volume == defaultVolume)
            return;

        defaultVolume = volume;
        videoVolume = null;
        audioVolume = null;
        foreach (var channel in Enum.GetValues<PlaybackChannel>())
        {
            var session = GetSession(channel);
            await session.SetVolumeAsync(volume).ConfigureAwait(false);
            if (GetActive(channel) is { } media)
                NotifyState(channel, media, session.State);
        }
    }

    private void QueueCallback(Func<Task> action)
    {
        lock (callbackGate)
            callbacks = callbacks.ContinueWith(_ => ObserveCallbackAsync(action), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    private async Task ObserveCallbackAsync(Func<Task> action)
    {
        try { await RunAsync(action).ConfigureAwait(false); }
        catch (Exception ex) { logger.Error(ex, "处理播放器事件失败"); }
    }

    private async Task RunAsync(Func<Task> action, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!stopped)
                await action().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<T> ReadAsync<T>(Func<T> read)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { return read(); }
        finally { gate.Release(); }
    }

    private sealed class ActiveMedia(long sessionId, long itemId, string title, MediaFileInfo file, int playCount)
    {
        public long SessionId { get; } = sessionId;
        public long ItemId { get; } = itemId;
        public string Title { get; } = title;
        public MediaFileInfo File { get; } = file;
        public int PlayCount { get; set; } = playCount;
        public bool Completed { get; set; }
        public long LastWrite { get; set; }
        public long SavedPosition { get; set; }
        public long LastPosition { get; set; }
        public string? SubtitleTrackId { get; set; }
        public string? AudioTrackId { get; set; }
        public Lyrics? Lyrics { get; init; }
        public IReadOnlyList<ExternalSubtitle> ExternalSubtitles { get; init; } = [];
        public PlaybackSnapshot? LastStateNotification { get; set; }
        public PlaybackProgressMessage? LastProgressNotification { get; set; }
    }
}
