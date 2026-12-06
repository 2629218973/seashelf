using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.App.Player;

public abstract partial class PlaybackViewModel : ObservableObject, IDisposable
{
    private readonly PlaybackChannel channel;
    private readonly IDialogService dialogs;
    private readonly CancellationTokenSource lifetime = new();
    private long eventVersion;

    protected PlaybackViewModel(PlaybackChannel channel, IPlaybackService playback,
        IUiDispatcher dispatcher, IDialogService dialogs)
    {
        this.channel = channel;
        this.dialogs = dialogs;
        Playback = playback;
        Dispatcher = dispatcher;
        Lifetime = lifetime.Token;
        playback.StateChanged += PlaybackStateChanged;
        playback.ProgressTick += PlaybackProgressTick;
    }

    protected IPlaybackService Playback { get; }
    protected IUiDispatcher Dispatcher { get; }
    protected CancellationToken Lifetime { get; }

    public PlaybackSnapshot? Snapshot { get; private set; }
    public bool HasMedia => Snapshot?.ItemId is not null;
    public string? Title => Snapshot?.Title;
    public bool IsPlaying => Snapshot?.IsPlaying is true;
    public string PlayLabel => IsPlaying ? "暂停" : "播放";
    public long Position => Snapshot?.PositionMs ?? 0;
    public long Duration => Snapshot?.DurationMs ?? 0;
    public int Volume => Snapshot?.Volume ?? 0;
    public string PositionText => FormatTime(Position);
    public string DurationText => Duration > 0 ? FormatTime(Duration) : "--:--";
    public bool CanSeek => Duration > 0;

    public async Task InitializeAsync()
    {
        var version = Interlocked.Read(ref eventVersion);
        var snapshot = await ReadSnapshotAsync();
        await DispatchAsync(() =>
        {
            if (Interlocked.Read(ref eventVersion) == version)
                ApplySnapshot(snapshot, stateChanged: true, null);
        });
    }

    [RelayCommand]
    public Task TogglePlaybackAsync() => RunCommandAsync(() => IsPlaying
        ? Playback.PauseAsync(channel)
        : Playback.ResumeAsync(channel));

    public Task SeekAsync(double position) => CanSeek && double.IsFinite(position)
        ? RunCommandAsync(() => Playback.SeekAsync(channel, (long)Math.Clamp(position, 0, Duration)))
        : Task.CompletedTask;

    public Task ChangeVolumeAsync(double volume) => double.IsFinite(volume)
        ? RunCommandAsync(() => Playback.SetVolumeAsync(channel, (int)Math.Round(Math.Clamp(volume, 0, 100))))
        : Task.CompletedTask;

    protected abstract Task<PlaybackSnapshot?> ReadSnapshotAsync();

    protected virtual void OnSnapshotChanged(PlaybackSnapshot? previous, bool stateChanged, int? currentLine) { }

    protected async Task RunCommandAsync(Func<Task> action, string title = "播放操作失败")
    {
        if (Lifetime.IsCancellationRequested)
            return;
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            await dialogs.ShowErrorAsync(title, error.Message);
        }
    }

    protected async Task DispatchAsync(Action action)
    {
        try
        {
            await Dispatcher.InvokeAsync(action, Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
    }

    protected virtual void DisposeCore() { }

    public void Dispose()
    {
        if (Lifetime.IsCancellationRequested)
            return;

        Playback.StateChanged -= PlaybackStateChanged;
        Playback.ProgressTick -= PlaybackProgressTick;
        lifetime.Cancel();
        DisposeCore();
        lifetime.Dispose();
        GC.SuppressFinalize(this);
    }

    private void PlaybackStateChanged(object? sender, PlaybackStateChangedEventArgs e)
    {
        if (e.Message.Channel == channel)
        {
            Interlocked.Increment(ref eventVersion);
            _ = DispatchAsync(() => ApplySnapshot(e.Message.Snapshot, stateChanged: true, null));
        }
    }

    private void PlaybackProgressTick(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Message.Channel == channel)
        {
            Interlocked.Increment(ref eventVersion);
            _ = DispatchAsync(() => ApplySnapshot(e.Message.Snapshot, stateChanged: false, e.Message.CurrentLyricsLine));
        }
    }

    private void ApplySnapshot(PlaybackSnapshot? snapshot, bool stateChanged, int? currentLine)
    {
        var previous = Snapshot;
        Snapshot = snapshot;
        if (previous != snapshot)
            OnPropertyChanged(nameof(Snapshot));
        if (previous?.ItemId != snapshot?.ItemId)
            OnPropertyChanged(nameof(HasMedia));
        if (previous?.Title != snapshot?.Title)
            OnPropertyChanged(nameof(Title));
        if (previous?.IsPlaying != snapshot?.IsPlaying)
        {
            OnPropertyChanged(nameof(IsPlaying));
            OnPropertyChanged(nameof(PlayLabel));
        }
        if (previous?.PositionMs != snapshot?.PositionMs)
        {
            OnPropertyChanged(nameof(Position));
            OnPropertyChanged(nameof(PositionText));
        }
        if (previous?.DurationMs != snapshot?.DurationMs)
        {
            OnPropertyChanged(nameof(Duration));
            OnPropertyChanged(nameof(DurationText));
            OnPropertyChanged(nameof(CanSeek));
        }
        if (previous?.Volume != snapshot?.Volume)
            OnPropertyChanged(nameof(Volume));
        OnSnapshotChanged(previous, stateChanged, currentLine);
    }

    private static string FormatTime(long milliseconds)
    {
        var seconds = Math.Max(0, milliseconds) / 1000;
        return seconds < 3600
            ? $"{seconds / 60:00}:{seconds % 60:00}"
            : $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";
    }
}
