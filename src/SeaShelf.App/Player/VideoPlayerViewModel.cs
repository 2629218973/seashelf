using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.App.Player;

public enum PlayerShortcut { PlayPause, SeekBackward, SeekForward, FullScreen, Subtitle, Audio, Escape }

public enum TrackMenu { None, Subtitles, Audio }

public sealed record PlayerTrack(string Name, string? Id, ExternalSubtitle? ExternalSubtitle, bool IsSelected);

public sealed partial class VideoPlayerViewModel : PlaybackViewModel
{
    private static readonly TimeSpan HideDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Disabled = Timeout.InfiniteTimeSpan;
    private readonly TimeProvider time;
    private readonly ITimer hideTimer;
    private long lastActivity;
    private long trackMenuVersion;
    private string? selectedExternalPath;

    [ObservableProperty]
    private bool controlsVisible;

    [ObservableProperty]
    private bool isFullScreen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrackMenu))]
    private TrackMenu openMenu;

    [ObservableProperty]
    private IReadOnlyList<PlayerTrack> tracks = [];

    public VideoPlayerViewModel(IPlaybackService playback, IUiDispatcher dispatcher, IDialogService dialogs,
        TimeProvider time) : base(PlaybackChannel.Video, playback, dispatcher, dialogs)
    {
        this.time = time;
        hideTimer = time.CreateTimer(_ => _ = DispatchAsync(HideControlsIfIdle), null, Disabled, Disabled);
    }

    public bool HasTrackMenu => OpenMenu != TrackMenu.None;
    public double Rate => Snapshot?.Rate ?? 1;
    public IReadOnlyList<double> Rates { get; } = Array.AsReadOnly(new[] { 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0 });

    public void ShowControls()
    {
        if (!HasMedia || Lifetime.IsCancellationRequested)
            return;

        ControlsVisible = true;
        lastActivity = time.GetTimestamp();
        hideTimer.Change(HideDelay, Disabled);
    }

    public Task HandleShortcutAsync(PlayerShortcut shortcut)
    {
        if (!HasMedia)
            return Task.CompletedTask;

        ShowControls();
        switch (shortcut)
        {
            case PlayerShortcut.PlayPause:
                return TogglePlaybackAsync();
            case PlayerShortcut.SeekBackward:
                return SeekAsync(Position - 10_000d);
            case PlayerShortcut.SeekForward:
                return SeekAsync(Position + 10_000d);
            case PlayerShortcut.FullScreen:
                ToggleFullScreen();
                break;
            case PlayerShortcut.Subtitle:
                return ToggleTracksAsync(TrackMenu.Subtitles);
            case PlayerShortcut.Audio:
                return ToggleTracksAsync(TrackMenu.Audio);
            case PlayerShortcut.Escape:
                if (HasTrackMenu)
                    CloseMenu();
                else
                    IsFullScreen = false;
                break;
        }
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void ToggleFullScreen()
    {
        IsFullScreen = !IsFullScreen;
        ShowControls();
    }

    [RelayCommand]
    private Task CloseAsync() => RunCommandAsync(() => Playback.StopAsync(PlaybackChannel.Video));

    [RelayCommand]
    private Task ToggleSubtitleMenuAsync() => ToggleTracksAsync(TrackMenu.Subtitles);

    [RelayCommand]
    private Task ToggleAudioMenuAsync() => ToggleTracksAsync(TrackMenu.Audio);

    [RelayCommand]
    private Task SelectTrackAsync(PlayerTrack? track) => track is null ? Task.CompletedTask : RunCommandAsync(async () =>
    {
        var menu = OpenMenu;
        CloseMenu();
        if (track.ExternalSubtitle is { } external)
        {
            await Playback.SelectExternalSubtitleAsync(external, Lifetime);
            selectedExternalPath = external.Path;
        }
        else if (menu == TrackMenu.Subtitles)
        {
            await Playback.SelectSubtitleAsync(track.Id);
            selectedExternalPath = null;
        }
        else if (menu == TrackMenu.Audio && track.Id is { } id)
        {
            await Playback.SelectAudioTrackAsync(id);
        }
    });

    public Task ChangeRateAsync(double rate) => Rates.Contains(rate)
        ? RunCommandAsync(() => Playback.SetRateAsync(PlaybackChannel.Video, rate))
        : Task.CompletedTask;

    public void CloseMenu()
    {
        trackMenuVersion++;
        OpenMenu = TrackMenu.None;
        Tracks = [];
        ShowControls();
    }

    protected override async Task<PlaybackSnapshot?> ReadSnapshotAsync() => (await Playback.GetVideoStateAsync())?.Snapshot;

    protected override void OnSnapshotChanged(PlaybackSnapshot? previous, bool stateChanged, int? currentLine)
    {
        if (previous?.Rate != Snapshot?.Rate)
            OnPropertyChanged(nameof(Rate));
        if (previous?.ItemId != Snapshot?.ItemId)
        {
            selectedExternalPath = null;
            CloseMenu();
            if (!HasMedia)
            {
                IsFullScreen = false;
                ControlsVisible = false;
                hideTimer.Change(Disabled, Disabled);
            }
        }
    }

    protected override void DisposeCore() => hideTimer.Dispose();

    private async Task ToggleTracksAsync(TrackMenu menu)
    {
        if (OpenMenu == menu)
        {
            CloseMenu();
            return;
        }

        ShowControls();
        OpenMenu = menu;
        Tracks = [];
        var version = ++trackMenuVersion;
        await RunCommandAsync(async () =>
        {
            var tracks = await LoadTracksAsync(menu);
            if (version == trackMenuVersion)
                Tracks = tracks;
        }, "无法读取播放轨道");
    }

    private async Task<IReadOnlyList<PlayerTrack>> LoadTracksAsync(TrackMenu menu)
    {
        if (menu == TrackMenu.Audio)
        {
            var audio = await Playback.GetAudioTracksAsync();
            return audio.Select(track => Track(track, Snapshot?.AudioTrackId)).ToArray();
        }

        var subtitles = await Playback.GetSubtitleTracksAsync();
        var external = await Playback.GetExternalSubtitlesAsync();
        var current = Snapshot?.SubtitleTrackId;
        var options = new List<PlayerTrack> { new("关闭字幕", null, null, current is null) };
        options.AddRange(subtitles.Select(track => Track(track, current)));
        options.AddRange(external.Select(subtitle => new PlayerTrack(
            WithLanguage(System.IO.Path.GetFileName(subtitle.Path), subtitle.Language), null, subtitle,
            subtitle.Path == selectedExternalPath || current == subtitle.Path)));
        return options;
    }

    private static PlayerTrack Track(TrackOption option, string? current) =>
        new(WithLanguage(option.Name, option.Language), option.Id, null, option.Id == current);

    private static string WithLanguage(string name, string? language) => string.IsNullOrWhiteSpace(language)
        ? name : $"{name} · {language}";

    private void HideControlsIfIdle()
    {
        if (!HasMedia || HasTrackMenu || Lifetime.IsCancellationRequested)
            return;

        var remaining = HideDelay - time.GetElapsedTime(lastActivity);
        if (remaining <= TimeSpan.Zero)
            ControlsVisible = false;
        else
            hideTimer.Change(remaining, Disabled);
    }
}
