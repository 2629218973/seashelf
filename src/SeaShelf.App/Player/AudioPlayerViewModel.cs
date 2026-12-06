using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.App.Player;

public sealed partial class AudioPlayerViewModel(IPlaybackService playback, IUiDispatcher dispatcher,
    IDialogService dialogs, ILibraryService library)
    : PlaybackViewModel(PlaybackChannel.Audio, playback, dispatcher, dialogs)
{
    private long trackVersion;
    private long lyricsPositionVersion;

    [ObservableProperty]
    private string? artist;

    [ObservableProperty]
    private string? coverPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLyrics))]
    private IReadOnlyList<LyricsLine> lines = [];

    [ObservableProperty]
    private int currentLine = -1;

    [ObservableProperty]
    private bool lyricsVisible;

    public bool HasLyrics => Lines.Count > 0;

    [RelayCommand]
    private Task PreviousTrackAsync() => RunCommandAsync(() => Playback.PreviousTrackAsync(Lifetime));

    [RelayCommand]
    private Task NextTrackAsync() => RunCommandAsync(() => Playback.NextTrackAsync(Lifetime));

    [RelayCommand]
    private void ToggleLyrics() => LyricsVisible = !LyricsVisible;

    protected override async Task<PlaybackSnapshot?> ReadSnapshotAsync() => (await Playback.GetAudioStateAsync())?.Snapshot;

    protected override void OnSnapshotChanged(PlaybackSnapshot? previous, bool stateChanged, int? currentLine)
    {
        if (previous?.ItemId != Snapshot?.ItemId)
        {
            Artist = null;
            CoverPath = null;
            Lines = [];
            CurrentLine = -1;
            var version = ++trackVersion;
            if (Snapshot?.ItemId is { } id)
            {
                _ = LoadLyricsAsync(id, version, lyricsPositionVersion);
                _ = LoadTrackAsync(id, version);
            }
        }

        if (!stateChanged)
        {
            lyricsPositionVersion++;
            CurrentLine = currentLine ?? -1;
        }
    }

    private async Task LoadLyricsAsync(long id, long track, long position)
    {
        await RunCommandAsync(async () =>
        {
            var state = await Playback.GetAudioStateAsync();
            if (track != trackVersion || state?.Snapshot.ItemId != id)
                return;

            Lines = state.Lyrics?.Lines ?? [];
            if (position == lyricsPositionVersion)
                CurrentLine = state.CurrentLine ?? -1;
        }, "无法读取歌词");
    }

    private async Task LoadTrackAsync(long id, long version)
    {
        await RunCommandAsync(async () =>
        {
            var item = await library.GetItemAsync(id, Lifetime);
            var cover = item?.PosterPath;
            if (cover is null && item?.ParentId is { } albumId)
                cover = (await library.GetItemAsync(albumId, Lifetime))?.PosterPath;
            if (version == trackVersion)
            {
                Artist = item?.Artist;
                CoverPath = cover;
            }
        }, "无法读取曲目信息");
    }
}
