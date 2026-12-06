using SeaShelf.Domain;

namespace SeaShelf.Media.Abstractions;

public sealed record ExternalSubtitle(string Path, string? Language);

public sealed record TrackOption(string Id, string Name, string? Language);

public sealed record LyricsLine(TimeSpan At, string Text);

public sealed record Lyrics(IReadOnlyList<LyricsLine> Lines)
{
    public IReadOnlyList<LyricsLine> Lines { get; } = Array.AsReadOnly(Lines.ToArray());
}

public sealed record MusicTag(
    string? Title, string? Artist, string? Album,
    string? AlbumArtist, int? Year, int? Disc, int? Track, long? DurationMs,
    byte[]? EmbeddedCover, string? EmbeddedLyrics)
{
    private readonly byte[]? embeddedCover = EmbeddedCover?.ToArray();

    public byte[]? EmbeddedCover => embeddedCover?.ToArray();
}

public sealed record MediaProbeResult(
    long? DurationMs, int? Width, int? Height,
    string? Container, string? VideoCodec, string? AudioCodec,
    IReadOnlyList<string> AudioTracks, IReadOnlyList<string> SubtitleTracks)
{
    public IReadOnlyList<string> AudioTracks { get; } = Array.AsReadOnly(AudioTracks.ToArray());

    public IReadOnlyList<string> SubtitleTracks { get; } = Array.AsReadOnly(SubtitleTracks.ToArray());
}

public interface IMediaProbe
{
    Task<MediaProbeResult> ProbeAsync(string filePath, CancellationToken ct = default);
}

public interface IThumbnailExtractor
{
    Task<string?> ExtractAsync(string filePath, long atMilliseconds, CancellationToken ct = default);
}

public interface IMusicTagReader
{
    Task<MusicTag?> ReadAsync(string filePath, CancellationToken ct = default);
}

public interface ILyricsParser
{
    /// <summary>Reads same-name LRC first, then embedded lyrics when available.</summary>
    Task<Lyrics?> LoadAsync(string audioFilePath, CancellationToken ct = default);
}

public interface ISubtitleLoader
{
    Task<IReadOnlyList<ExternalSubtitle>> DiscoverAsync(string videoPath, CancellationToken ct = default);
    Task<string> PrepareAsync(ExternalSubtitle subtitle, CancellationToken ct = default);
}

public sealed record MediaSessionState(
    bool IsPlaying, long PositionMs, long? DurationMs, int Volume, double Rate);

public sealed class MediaSessionStateEventArgs(long mediaId, MediaSessionState state) : EventArgs
{
    public long MediaId { get; } = mediaId;
    public MediaSessionState State { get; } = state;
}

public interface IPlaybackSession
{
    MediaSessionState State { get; }

    /// <summary>Associate callbacks from this load with the supplied application session ID.</summary>
    Task<OperationResult<bool>> OpenAsync(long mediaId, string path, CancellationToken ct = default);
    Task<OperationResult<bool>> PlayAsync(CancellationToken ct = default);
    Task PauseAsync(CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
    Task SeekAsync(long positionMs, CancellationToken ct = default);
    Task SetVolumeAsync(int volume0To100, CancellationToken ct = default);
    Task SetRateAsync(double rate, CancellationToken ct = default);

    event EventHandler<MediaSessionStateEventArgs>? StateChanged;
    event EventHandler<MediaSessionStateEventArgs>? PositionChanged;
    event EventHandler<MediaSessionStateEventArgs>? Ended;
}

public interface IVideoSession : IPlaybackSession
{
    IReadOnlyList<TrackOption> GetSubtitleTracks();
    IReadOnlyList<TrackOption> GetAudioTracks();
    OperationResult<bool> SelectSubtitle(string? trackId);
    OperationResult<bool> SelectAudioTrack(string trackId);
    OperationResult<bool> AttachExternalSubtitle(string playablePath);
    void SetRenderWindow(nint windowHandle);
}

public interface IAudioSession : IPlaybackSession
{
}

public interface IMediaEngine
{
    IVideoSession Video { get; }
    IAudioSession Audio { get; }
}
