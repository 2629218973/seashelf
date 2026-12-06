using System.Threading.Channels;
using SeaShelf.Domain;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media;

public abstract class PlaybackSession : IPlaybackSession
{
    private readonly VlcHost host;
    private readonly bool videoEnabled;
    private readonly Channel<Notification> notifications = Channel.CreateUnbounded<Notification>(
        new UnboundedChannelOptions { SingleReader = true });
    private MediaSessionState state;
    private Load? current;
    private long generation;
    private bool closed;

    private protected PlaybackSession(VlcHost host, bool videoEnabled, int volume)
    {
        this.host = host;
        this.videoEnabled = videoEnabled;
        state = new MediaSessionState(false, 0, null, Math.Clamp(volume, 0, 100), 1);
        _ = PublishAsync();
    }

    private protected object Gate { get; } = new();
    private protected IVlcPlayer? Player => current?.Player;

    public MediaSessionState State { get { lock (Gate) return state; } }

    public event EventHandler<MediaSessionStateEventArgs>? StateChanged;
    public event EventHandler<MediaSessionStateEventArgs>? PositionChanged;
    public event EventHandler<MediaSessionStateEventArgs>? Ended;

    public Task<OperationResult<bool>> OpenAsync(long mediaId, string path, CancellationToken ct = default) =>
        Task.Run(() => Open(mediaId, path, ct), ct);

    private OperationResult<bool> Open(long mediaId, string path, CancellationToken ct)
    {
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            if (closed)
                return Failed("播放器已关闭。");
            ReleasePlayer();
            var created = host.CreatePlayer(videoEnabled);
            if (created.Value is not { } player)
                return new OperationResult<bool>(created.Status, false, created.Error);

            var load = new Load(player, mediaId, generation);
            load.Handler = (_, args) => notifications.Writer.TryWrite(new Notification(load.Generation, mediaId, args));
            current = load;
            try
            {
                ct.ThrowIfCancellationRequested();
                player.Open(path);
                OnOpened(player);
                player.SetVolume(state.Volume);
                ct.ThrowIfCancellationRequested();
                player.Changed += load.Handler;
                QueueState(mediaId);
                return new OperationResult<bool>(OperationStatus.Success, true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ReleasePlayer();
                throw;
            }
            catch (Exception ex) when (VlcHost.IsPlayerFailure(ex))
            {
                host.ReportPlaybackFailure(ex);
                ReleasePlayer();
                return ex is FileNotFoundException or DirectoryNotFoundException
                    ? new OperationResult<bool>(OperationStatus.NotFound, false, "找不到媒体文件。")
                    : Failed("无法打开媒体文件。");
            }
        }
    }

    public async Task<OperationResult<bool>> PlayAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Load load;
        Task<OperationResult<bool>> starting;
        bool initiated;
        lock (Gate)
        {
            if (current is not { } active)
                return Failed("请先打开媒体文件。");
            if (state.IsPlaying)
                return new(OperationStatus.Success, true);

            load = active;
            initiated = load.Starting is null;
            if (initiated)
            {
                load.Starting = new(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    if (!load.Player.Play())
                    {
                        load.Starting = null;
                        host.ReportPlaybackFailure();
                        return Failed("无法播放媒体文件。");
                    }
                }
                catch (Exception ex) when (VlcHost.IsPlayerFailure(ex))
                {
                    load.Starting = null;
                    host.ReportPlaybackFailure(ex);
                    return Failed("无法播放媒体文件。");
                }
            }
            starting = load.Starting!.Task;
        }

        try
        {
            return await starting.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (!CancelStart(load, starting) && starting.IsCompletedSuccessfully)
                return await starting.ConfigureAwait(false);
            host.ReportPlaybackFailure();
            return Failed("播放器启动超时。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (initiated)
                CancelStart(load, starting);
            throw;
        }
    }

    public Task PauseAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (Gate)
        {
            if (current is { } load)
            {
                load.Player.Pause();
                CompleteStart(load, Failed("已暂停播放。"));
                state = state with { IsPlaying = false };
                QueueState(load.MediaId);
            }
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (Gate)
        {
            if (current is { } load)
            {
                ReleasePlayer();
                QueueState(load.MediaId);
            }
        }
        return Task.CompletedTask;
    }

    public Task SeekAsync(long positionMs, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (Gate)
        {
            if (current is { } load)
            {
                load.PendingSeek = Math.Clamp(positionMs, 0, state.DurationMs ?? long.MaxValue);
                if (ApplyPendingSeek(load))
                    QueueState(load.MediaId, position: true);
            }
        }
        return Task.CompletedTask;
    }

    public Task SetVolumeAsync(int volume0To100, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (Gate)
        {
            var volume = Math.Clamp(volume0To100, 0, 100);
            state = state with { Volume = volume };
            if (current is { } load)
            {
                load.Player.SetVolume(volume);
                QueueState(load.MediaId);
            }
        }
        return Task.CompletedTask;
    }

    public Task SetRateAsync(double rate, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!double.IsFinite(rate) || rate <= 0 || rate > float.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(rate));

        lock (Gate)
        {
            if (current is not { } load || !load.HasPlayed || load.Player.SetRate(rate))
                state = state with { Rate = rate };
            if (current is not null)
                QueueState(current.MediaId);
        }
        return Task.CompletedTask;
    }

    private protected virtual void OnOpened(IVlcPlayer player) { }
    private protected virtual void OnReleased() { }

    private bool CancelStart(Load load, Task<OperationResult<bool>> starting)
    {
        lock (Gate)
        {
            if (current != load || load.Starting?.Task != starting)
                return false;
            ReleasePlayer();
            QueueState(load.MediaId);
            return true;
        }
    }

    private void ReleasePlayer()
    {
        generation++;
        state = state with { IsPlaying = false, DurationMs = null, PositionMs = 0 };
        OnReleased();
        if (current is not { } load)
            return;

        current = null;
        CompleteStart(load, Failed("播放会话已关闭。"));
        load.Player.Changed -= load.Handler;
        load.Player.Dispose();
    }

    internal void Close()
    {
        lock (Gate)
        {
            closed = true;
            notifications.Writer.TryComplete();
            ReleasePlayer();
        }
    }

    private bool ApplyPendingSeek(Load load)
    {
        if (load.PendingSeek is not { } requested)
            return false;
        var position = Math.Min(requested, state.DurationMs ?? long.MaxValue);
        if (!load.Player.Seek(position))
            return false;

        load.PendingSeek = null;
        state = state with { PositionMs = position };
        return true;
    }

    private void QueueState(long mediaId, bool position = false) =>
        notifications.Writer.TryWrite(new Notification(generation, mediaId, null, state, position));

    private async Task PublishAsync()
    {
        await foreach (var notification in notifications.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            MediaSessionStateEventArgs snapshot;
            bool position;
            bool ended;
            lock (Gate)
            {
                if (closed || generation != notification.Generation)
                    continue;

                position = notification.Position;
                ended = false;
                if (notification.Event is { } native && current is { } load)
                {
                    try
                    {
                        if (!ApplyEvent(load, native, out position, out ended))
                            continue;
                    }
                    catch (Exception ex) when (VlcHost.IsPlayerFailure(ex))
                    {
                        ReceiveFailure(load, ex);
                    }
                }
                snapshot = new MediaSessionStateEventArgs(notification.MediaId, notification.State ?? state);
            }

            Invoke(position ? PositionChanged : StateChanged, snapshot);
            if (ended)
                Invoke(Ended, snapshot);
        }
    }

    private bool ApplyEvent(Load load, VlcPlayerEventArgs args, out bool position, out bool ended)
    {
        position = false;
        ended = false;
        switch (args.Kind)
        {
            case VlcPlayerEvent.Playing:
                load.HasPlayed = true;
                load.Player.SetVolume(state.Volume);
                load.Player.SetRate(state.Rate);
                ApplyPendingSeek(load);
                state = state with { IsPlaying = true };
                CompleteStart(load, new(OperationStatus.Success, true));
                break;
            case VlcPlayerEvent.Paused:
                state = state with { IsPlaying = false };
                break;
            case VlcPlayerEvent.Position:
                if (args.Value < 0)
                    return false;
                position = true;
                state = state with { PositionMs = args.Value };
                break;
            case VlcPlayerEvent.Duration:
                state = state with { DurationMs = args.Value > 0 ? args.Value : null };
                ApplyPendingSeek(load);
                break;
            case VlcPlayerEvent.Seekable:
                position = ApplyPendingSeek(load);
                return position;
            case VlcPlayerEvent.Ended:
                ended = true;
                state = state with { IsPlaying = false, PositionMs = state.DurationMs ?? state.PositionMs };
                CompleteStart(load, Failed("媒体已播放结束。"));
                break;
            case VlcPlayerEvent.Failed:
                ReceiveFailure(load);
                break;
        }
        return true;
    }

    private void ReceiveFailure(Load load, Exception? ex = null)
    {
        host.ReportPlaybackFailure(ex);
        state = state with { IsPlaying = false };
        CompleteStart(load, Failed("无法解码或播放媒体文件。"));
    }

    private void Invoke(EventHandler<MediaSessionStateEventArgs>? handlers, MediaSessionStateEventArgs args)
    {
        if (handlers is null)
            return;
        foreach (EventHandler<MediaSessionStateEventArgs> handler in handlers.GetInvocationList())
        {
            try { handler(this, args); }
            catch (Exception ex) { host.ReportEventFailure(ex); }
        }
    }

    private static void CompleteStart(Load load, OperationResult<bool> result)
    {
        load.Starting?.TrySetResult(result);
        load.Starting = null;
    }

    private static OperationResult<bool> Failed(string message) => new(OperationStatus.Failed, false, message);

    private sealed class Load(IVlcPlayer player, long mediaId, long generation)
    {
        public IVlcPlayer Player { get; } = player;
        public long MediaId { get; } = mediaId;
        public long Generation { get; } = generation;
        public EventHandler<VlcPlayerEventArgs>? Handler { get; set; }
        public TaskCompletionSource<OperationResult<bool>>? Starting { get; set; }
        public bool HasPlayed { get; set; }
        public long? PendingSeek { get; set; }
    }

    private sealed record Notification(long Generation, long MediaId, VlcPlayerEventArgs? Event,
        MediaSessionState? State = null, bool Position = false);
}
