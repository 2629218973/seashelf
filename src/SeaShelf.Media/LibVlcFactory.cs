using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;
using NativeMedia = LibVLCSharp.Shared.Media;

namespace SeaShelf.Media;

public sealed class LibVlcFactory : IVlcFactory
{
    public IVlcInstance Create(string? libraryDirectory, IReadOnlyList<string> arguments)
    {
        Core.Initialize(libraryDirectory);
        return new Instance(new LibVLC(arguments.ToArray()));
    }

    private sealed class Instance(LibVLC libVlc) : IVlcInstance
    {
        public IVlcPlayer CreatePlayer(bool videoEnabled) => new PlayerAdapter(libVlc, videoEnabled);
        public void Dispose() => libVlc.Dispose();
    }

    private sealed class PlayerAdapter : IVlcPlayer, IVlcVideoOutput, IVlcTrackAdapter
    {
        private readonly LibVLC libVlc;
        private readonly MediaPlayer player;
        private readonly bool videoEnabled;
        private NativeMedia? media;
        private bool playRequested;

        public PlayerAdapter(LibVLC libVlc, bool videoEnabled)
        {
            this.libVlc = libVlc;
            this.videoEnabled = videoEnabled;
            player = new MediaPlayer(libVlc) { EnableKeyInput = false, EnableMouseInput = false };
            player.Playing += (_, _) => Raise(VlcPlayerEvent.Playing);
            player.Paused += (_, _) => Raise(VlcPlayerEvent.Paused);
            player.TimeChanged += (_, args) => Raise(VlcPlayerEvent.Position, args.Time);
            player.LengthChanged += (_, args) => Raise(VlcPlayerEvent.Duration, args.Length);
            player.SeekableChanged += (_, args) => { if (args.Seekable != 0) Raise(VlcPlayerEvent.Seekable); };
            player.EndReached += (_, _) => Raise(VlcPlayerEvent.Ended);
            player.EncounteredError += (_, _) => Raise(VlcPlayerEvent.Failed);
        }

        public event EventHandler<VlcPlayerEventArgs>? Changed;

        public IVlcVideoOutput? VideoOutput => videoEnabled ? this : null;
        public IVlcTrackAdapter? Tracks => videoEnabled ? this : null;

        public void Open(string path)
        {
            var fullPath = Path.GetFullPath(path);
            if ((File.GetAttributes(fullPath) & FileAttributes.Directory) != 0)
                throw new IOException("The media path points to a directory.");

            media = new NativeMedia(libVlc, fullPath, FromType.FromPath);
            if (!videoEnabled)
                media.AddOption(":no-video");
            player.Media = media;
        }

        public bool Play()
        {
            playRequested = player.Play();
            return playRequested;
        }

        public void Pause() => player.SetPause(true);

        public bool Seek(long positionMs)
        {
            if (!player.IsSeekable)
                return false;
            player.Time = positionMs;
            return true;
        }

        public void SetVolume(int volume) => player.Volume = volume;
        public bool SetRate(double rate) => player.SetRate((float)rate) == 0;

        public void SetWindow(nint windowHandle)
        {
            if (OperatingSystem.IsWindows())
                player.Hwnd = windowHandle;
        }

        public IReadOnlyList<VlcTrack> GetSubtitles() => ReadTracks(player.SpuDescription, TrackType.Text);
        public IReadOnlyList<VlcTrack> GetAudioTracks() => ReadTracks(player.AudioTrackDescription, TrackType.Audio);
        public bool SelectSubtitle(int? id) => (id is null && player.Spu == -1) || player.SetSpu(id ?? -1);
        public bool SelectAudio(int id) => player.SetAudioTrack(id);

        public bool AttachSubtitle(string path)
        {
            var fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath) || media is null)
                return false;

            var uri = new Uri(fullPath);
            return playRequested
                ? player.AddSlave(MediaSlaveType.Subtitle, uri.AbsoluteUri, true)
                : media.AddSlave(MediaSlaveType.Subtitle, 4, uri);
        }

        private IReadOnlyList<VlcTrack> ReadTracks(TrackDescription[] descriptions, TrackType type)
        {
            var metadata = media?.Tracks ?? [];
            return descriptions.Select(track => new VlcTrack(track.Id, track.Name,
                metadata.FirstOrDefault(info => info.Id == track.Id && info.TrackType == type).Language)).ToArray();
        }

        private void Raise(VlcPlayerEvent kind, long value = 0) => Changed?.Invoke(this, new VlcPlayerEventArgs(kind, value));

        public void Dispose()
        {
            try
            {
                if (playRequested)
                    player.Stop();
            }
            finally
            {
                try { player.Dispose(); }
                finally { media?.Dispose(); }
            }
        }
    }
}
