using SeaShelf.Domain;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Application.Abstractions;

public sealed record VideoPlaybackState(PlaybackSnapshot Snapshot);

public sealed record AudioPlaybackState(PlaybackSnapshot Snapshot, Lyrics? Lyrics, int? CurrentLine);

public interface IPlaybackService
{
    Task PlayVideoAsync(long itemId, long? fileId = null, CancellationToken ct = default);
    Task PlayAlbumAsync(long albumId, int startTrackIndex = 0, CancellationToken ct = default);
    Task PlayTrackAsync(long trackId, CancellationToken ct = default);

    Task PauseAsync(PlaybackChannel channel);
    Task ResumeAsync(PlaybackChannel channel);
    Task SeekAsync(PlaybackChannel channel, long positionMs);
    Task SetVolumeAsync(PlaybackChannel channel, int volume0To100);
    Task SetRateAsync(PlaybackChannel channel, double rate);
    Task StopAsync(PlaybackChannel channel);
    Task PreviousTrackAsync(CancellationToken ct = default);
    Task NextTrackAsync(CancellationToken ct = default);

    Task<VideoPlaybackState?> GetVideoStateAsync();
    Task<AudioPlaybackState?> GetAudioStateAsync();

    Task<IReadOnlyList<TrackOption>> GetSubtitleTracksAsync();
    Task<IReadOnlyList<TrackOption>> GetAudioTracksAsync();
    Task<IReadOnlyList<ExternalSubtitle>> GetExternalSubtitlesAsync();
    Task SelectSubtitleAsync(string? trackId);
    Task SelectAudioTrackAsync(string trackId);
    Task SelectExternalSubtitleAsync(ExternalSubtitle subtitle, CancellationToken ct = default);

    event EventHandler<PlaybackStateChangedEventArgs>? StateChanged;
    event EventHandler<PlaybackProgressEventArgs>? ProgressTick;
}
