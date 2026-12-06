namespace SeaShelf.Media;

public interface IVlcFactory
{
    IVlcInstance Create(string? libraryDirectory, IReadOnlyList<string> arguments);
}

public interface IVlcInstance : IDisposable
{
    IVlcPlayer CreatePlayer(bool videoEnabled);
}

public enum VlcPlayerEvent
{
    Playing,
    Paused,
    Position,
    Duration,
    Seekable,
    Ended,
    Failed
}

public sealed class VlcPlayerEventArgs(VlcPlayerEvent kind, long value = 0) : EventArgs
{
    public VlcPlayerEvent Kind { get; } = kind;
    public long Value { get; } = value;
}

public interface IVlcPlayer : IDisposable
{
    event EventHandler<VlcPlayerEventArgs>? Changed;
    void Open(string path);
    bool Play();
    void Pause();
    bool Seek(long positionMs);
    void SetVolume(int volume);
    bool SetRate(double rate);
    IVlcVideoOutput? VideoOutput { get; }
    IVlcTrackAdapter? Tracks { get; }
}

public interface IVlcVideoOutput
{
    void SetWindow(nint windowHandle);
}

public sealed record VlcTrack(int Id, string Name, string? Language);

public interface IVlcTrackAdapter
{
    IReadOnlyList<VlcTrack> GetSubtitles();
    IReadOnlyList<VlcTrack> GetAudioTracks();
    bool SelectSubtitle(int? id);
    bool SelectAudio(int id);
    bool AttachSubtitle(string path);
}
