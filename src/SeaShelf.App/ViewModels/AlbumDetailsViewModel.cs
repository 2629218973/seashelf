using System.Windows.Input;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.App.ViewModels;

public sealed class AlbumDetailsViewModel : PageViewModel
{
    private readonly ILibraryService library;
    private readonly IPlaybackService playback;
    private long albumId;
    private MediaItemDetail? album;
    private IReadOnlyList<AlbumTrack> tracks = [];
    private AudioPlaybackState? audio;
    private long audioRequest;

    public AlbumDetailsViewModel(ILibraryService library, IPlaybackService playback, INavigationService navigation,
        IAppMessenger messenger, IUiDispatcher dispatcher)
    {
        this.library = library;
        this.playback = playback;
        Back = Command(navigation.GoBack);
        PlayAll = Command(() => PlayAsync(Tracks.FirstOrDefault(track => !track.File.Missing)));
        PlayTrack = Command<AlbumTrack>(PlayAsync);
        TogglePlay = Command(() => RunAsync(() => Audio?.Snapshot.IsPlaying == true
            ? playback.PauseAsync(PlaybackChannel.Audio) : playback.ResumeAsync(PlaybackChannel.Audio)));
        Previous = Command(() => RunAsync(() => playback.PreviousTrackAsync()));
        Next = Command(() => RunAsync(() => playback.NextTrackAsync()));

        messenger.Subscribe<AlbumDetailsViewModel, PlaybackStateChangedMessage>(this, (self, message) =>
        {
            if (message.Channel == PlaybackChannel.Audio)
                OnUi(dispatcher, self.RefreshAudioAsync);
        });
        messenger.Subscribe<AlbumDetailsViewModel, PlaybackProgressMessage>(this, (self, message) =>
        {
            if (message.Channel == PlaybackChannel.Audio)
                OnUi(dispatcher, () => self.ApplyProgressAsync(message));
        });
    }

    public MediaItemDetail? Album { get => album; private set => Set(ref album, value); }
    public IReadOnlyList<AlbumTrack> Tracks { get => tracks; private set => Set(ref tracks, value); }
    public bool CanPlay => Tracks.Any(track => !track.File.Missing);
    public string TotalDuration => TimeSpan.FromMilliseconds(Tracks.Sum(track => track.File.DurationMs ?? 0)).ToString(@"hh\:mm\:ss");
    public AudioPlaybackState? Audio => audio;
    public IReadOnlyList<LyricsLine> Lyrics => Audio?.Lyrics?.Lines ?? [];
    public int LyricsIndex => Audio?.CurrentLine ?? -1;
    public string? LyricsNotice => Lyrics.Count == 0 ? "暂无歌词" : null;
    public string PlaybackLabel => Audio?.Snapshot.IsPlaying == true ? "暂停" : "播放";
    public int Volume
    {
        get => Audio?.Snapshot.Volume ?? 80;
        set => _ = RunAsync(() => playback.SetVolumeAsync(PlaybackChannel.Audio, value));
    }

    public ICommand Back { get; }
    public ICommand PlayAll { get; }
    public ICommand PlayTrack { get; }
    public ICommand TogglePlay { get; }
    public ICommand Previous { get; }
    public ICommand Next { get; }

    protected override async Task OnActivateAsync(object? parameter)
    {
        albumId = parameter is long id ? id : 0;
        await Task.WhenAll(LoadAsync(async ct =>
        {
            Album = null;
            Tracks = [];
            var requestedItem = library.GetItemAsync(albumId, ct);
            var requestedTracks = library.GetAlbumTracksAsync(albumId, ct);
            await Task.WhenAll(requestedItem, requestedTracks);
            ct.ThrowIfCancellationRequested();
            Album = await requestedItem;
            Tracks = (await requestedTracks).OrderBy(track => track.DiscNumber is null).ThenBy(track => track.DiscNumber)
                .ThenBy(track => track.TrackNumber is null).ThenBy(track => track.TrackNumber)
                .ThenBy(track => track.Title, StringComparer.Ordinal).ThenBy(track => track.File.Id).ToArray();
            Changed(nameof(CanPlay));
            Changed(nameof(TotalDuration));
            if (Album is null)
                Error = "找不到此专辑。";
        }), RefreshAudioAsync());
    }

    public Task PlayAsync(AlbumTrack? track)
    {
        if (track == null || track.File.Missing)
            return Task.CompletedTask;
        var index = Array.FindIndex(Tracks.ToArray(), candidate => candidate.File.Id == track.File.Id);
        return index < 0 ? Task.CompletedTask : RunAsync(() => playback.PlayAlbumAsync(albumId, index));
    }

    private async Task RefreshAudioAsync()
    {
        if (!IsActive)
            return;
        var request = ++audioRequest;
        try
        {
            var state = await playback.GetAudioStateAsync();
            if (IsActive && request == audioRequest)
                SetAudio(state);
        }
        catch (Exception ex) when (IsActive && request == audioRequest)
        {
            Error = ex.Message;
        }
        catch (Exception)
        {
        }
    }

    private Task ApplyProgressAsync(PlaybackProgressMessage message)
    {
        if (IsActive && Audio is { } state && state.Snapshot.ItemId == message.Snapshot.ItemId)
            SetAudio(state with { Snapshot = message.Snapshot, CurrentLine = message.CurrentLyricsLine });
        return Task.CompletedTask;
    }

    private void SetAudio(AudioPlaybackState? state)
    {
        var previous = audio;
        if (!Set(ref audio, state, nameof(Audio)))
            return;
        Changed(nameof(PlaybackLabel));
        if (previous?.Snapshot.Volume != state?.Snapshot.Volume)
            Changed(nameof(Volume));
        if (previous?.Lyrics != state?.Lyrics)
        {
            Changed(nameof(Lyrics));
            Changed(nameof(LyricsNotice));
        }
        if (previous?.CurrentLine != state?.CurrentLine || previous?.Lyrics != state?.Lyrics)
            Changed(nameof(LyricsIndex));
    }
}
