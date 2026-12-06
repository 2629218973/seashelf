using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media;

public sealed class AudioSession : PlaybackSession, IAudioSession
{
    internal AudioSession(VlcHost host, int volume) : base(host, false, volume) { }
}
