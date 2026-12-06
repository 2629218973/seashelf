using System.Drawing;
using System.Globalization;
using LibVLCSharp.Shared;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media;

public sealed class VlcHost : IMediaEngine, IDisposable
{
    private readonly object gate = new();
    private readonly IVlcFactory factory;
    private readonly string? libraryDirectory;
    private readonly string[] arguments;
    private readonly IAppLogger? logger;
    private readonly VideoSession video;
    private readonly AudioSession audio;
    private OperationResult<IVlcInstance>? initialization;
    private bool disposed;

    public VlcHost(IVlcFactory factory, string? libraryDirectory, PlaybackSettings settings,
        LoggingSettings? logging = null, IAppLogger? logger = null)
    {
        this.factory = factory;
        this.libraryDirectory = libraryDirectory;
        this.logger = logger;
        arguments = GetArguments(settings, logging);
        video = new VideoSession(this, settings.DefaultVolume);
        audio = new AudioSession(this, settings.DefaultVolume);
    }

    public IVideoSession Video => video;
    public IAudioSession Audio => audio;

    internal OperationResult<IVlcPlayer> CreatePlayer(bool videoEnabled)
    {
        lock (gate)
        {
            if (disposed)
                return new(OperationStatus.Failed, null, "播放器已关闭。");
            initialization ??= Initialize();
            if (initialization.Value is not { } instance)
                return new(initialization.Status, null, initialization.Error);

            try
            {
                return new(OperationStatus.Success, instance.CreatePlayer(videoEnabled));
            }
            catch (Exception ex) when (IsPlayerFailure(ex))
            {
                logger?.Error(ex, "无法创建 VLC 播放会话");
                return new(OperationStatus.Failed, null, "无法创建播放会话。");
            }
        }
    }

    private OperationResult<IVlcInstance> Initialize()
    {
        try
        {
            return new(OperationStatus.Success, factory.Create(libraryDirectory, Array.AsReadOnly(arguments)));
        }
        catch (Exception ex) when (IsPlayerFailure(ex))
        {
            logger?.Error(ex, "无法初始化 VLC");
            return new(OperationStatus.Failed, null, "播放器不可用，无法加载 VLC 组件。");
        }
    }

    internal static bool IsPlayerFailure(Exception error) =>
        error is VLCException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
            or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException
        || error is TypeInitializationException { InnerException: { } inner } && IsPlayerFailure(inner);

    internal void ReportEventFailure(Exception error) => logger?.Error(error, "处理播放器状态通知时出错");

    internal void ReportPlaybackFailure(Exception? error = null)
    {
        if (error is null)
            logger?.Warn("VLC 无法播放媒体文件");
        else
            logger?.Error(error, "VLC 无法播放媒体文件");
    }

    private static string[] GetArguments(PlaybackSettings settings, LoggingSettings? logging)
    {
        var subtitle = settings.Subtitle;
        var color = Color.FromName(subtitle.Color);
        if (subtitle.Color.StartsWith('#') && int.TryParse(subtitle.Color.AsSpan(1),
            NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
            color = Color.FromArgb(hex | unchecked((int)0xFF000000));
        var rgb = color.IsKnownColor || !color.IsNamedColor ? color.ToArgb() & 0x00FFFFFF : 0xFFFFFF;
        var verbosity = logging?.MinimumLevel switch { "Verbose" or "Debug" => 2, "Warning" => 1, _ => 0 };

        return
        [
            "--no-metadata-network-access", "--no-sub-autodetect-file", "--no-repeat", "--no-video-title-show",
            settings.HardwareDecoding ? "--avcodec-hw=any" : "--avcodec-hw=none",
            "--sub-language=" + subtitle.PreferredLanguage,
            FormattableString.Invariant($"--freetype-fontsize={Math.Clamp(subtitle.FontSize, 8, 120)}"),
            FormattableString.Invariant($"--freetype-color={rgb}"),
            FormattableString.Invariant($"--verbose={verbosity}")
        ];
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
        }

        try { video.Close(); }
        finally
        {
            try { audio.Close(); }
            finally { initialization?.Value?.Dispose(); }
        }
    }
}
