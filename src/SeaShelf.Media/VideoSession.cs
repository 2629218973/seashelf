using SeaShelf.Domain;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media;

public sealed class VideoSession : PlaybackSession, IVideoSession
{
    private TrackController? tracks;
    private nint windowHandle;

    internal VideoSession(VlcHost host, int volume) : base(host, true, volume) { }

    public IReadOnlyList<TrackOption> GetSubtitleTracks()
    {
        lock (Gate) return tracks?.GetSubtitles() ?? [];
    }

    public IReadOnlyList<TrackOption> GetAudioTracks()
    {
        lock (Gate) return tracks?.GetAudioTracks() ?? [];
    }

    public OperationResult<bool> SelectSubtitle(string? trackId)
    {
        lock (Gate) return tracks?.SelectSubtitle(trackId) ?? NoVideo();
    }

    public OperationResult<bool> SelectAudioTrack(string trackId)
    {
        lock (Gate) return tracks?.SelectAudio(trackId) ?? NoVideo();
    }

    public OperationResult<bool> AttachExternalSubtitle(string playablePath)
    {
        lock (Gate)
        {
            try { return tracks?.AttachSubtitle(playablePath) ?? NoVideo(); }
            catch (Exception ex) when (VlcHost.IsPlayerFailure(ex))
            {
                return new(OperationStatus.Failed, false, "无法打开外挂字幕文件。");
            }
        }
    }

    public void SetRenderWindow(nint windowHandle)
    {
        lock (Gate)
        {
            this.windowHandle = windowHandle;
            Player?.VideoOutput?.SetWindow(windowHandle);
        }
    }

    private protected override void OnOpened(IVlcPlayer player)
    {
        player.VideoOutput?.SetWindow(windowHandle);
        tracks = player.Tracks is { } adapter ? new TrackController(adapter) : null;
    }

    private protected override void OnReleased() => tracks = null;

    private static OperationResult<bool> NoVideo() => new(OperationStatus.NotFound, false, "当前没有打开的视频。");
}
