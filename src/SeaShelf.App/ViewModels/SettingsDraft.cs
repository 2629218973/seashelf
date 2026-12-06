using System.Globalization;
using SeaShelf.Domain;

namespace SeaShelf.App.ViewModels;

public sealed class SettingsDraft(AppSettings source)
{
    public string DefaultVolume { get; set; } = Text(source.Playback.DefaultVolume);
    public bool AutoResume { get; set; } = source.Playback.AutoResume;
    public bool HardwareDecoding { get; set; } = source.Playback.HardwareDecoding;
    public string SubtitleLanguage { get; set; } = source.Playback.Subtitle.PreferredLanguage;
    public string SubtitleSize { get; set; } = Text(source.Playback.Subtitle.FontSize);
    public string SubtitleColor { get; set; } = source.Playback.Subtitle.Color;
    public string TmdbApiKey { get; set; } = source.Metadata.TmdbApiKey ?? "";
    public string MetadataLanguage { get; set; } = source.Metadata.Language;
    public string FallbackLanguage { get; set; } = source.Metadata.FallbackLanguage;
    public bool ProxyEnabled { get; set; } = source.Metadata.Proxy.Enabled;
    public string ProxyUrl { get; set; } = source.Metadata.Proxy.Url;
    public string MetadataConcurrency { get; set; } = Text(source.Metadata.Concurrency);
    public bool AutoScan { get; set; } = source.Scan.AutoIncrementalOnStartup;
    public string ProbeConcurrency { get; set; } = Text(source.Scan.ProbeConcurrency);
    public string SteamRoot { get; set; } = source.Games.SteamRoot ?? "";
    public string SteamGridDbKey { get; set; } = source.Games.SteamGridDbKey ?? "";
    public string GamePollInterval { get; set; } = Text(source.Games.PollIntervalSeconds);

    public AppSettings ToSettings() => source with
    {
        Playback = source.Playback with
        {
            DefaultVolume = Number(DefaultVolume, "默认音量"),
            AutoResume = AutoResume,
            HardwareDecoding = HardwareDecoding,
            Subtitle = source.Playback.Subtitle with
            {
                PreferredLanguage = SubtitleLanguage.Trim(),
                FontSize = Number(SubtitleSize, "字幕字号"),
                Color = SubtitleColor.Trim()
            }
        },
        Metadata = source.Metadata with
        {
            TmdbApiKey = Optional(TmdbApiKey),
            Language = MetadataLanguage.Trim(),
            FallbackLanguage = FallbackLanguage.Trim(),
            Proxy = source.Metadata.Proxy with { Enabled = ProxyEnabled, Url = ProxyUrl.Trim() },
            Concurrency = Number(MetadataConcurrency, "刮削并发数")
        },
        Scan = source.Scan with
        {
            AutoIncrementalOnStartup = AutoScan,
            ProbeConcurrency = Number(ProbeConcurrency, "探测并发数")
        },
        Games = source.Games with
        {
            SteamRoot = Optional(SteamRoot),
            SteamGridDbKey = Optional(SteamGridDbKey),
            PollIntervalSeconds = Number(GamePollInterval, "进程轮询秒数")
        }
    };

    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);
    private static string? Optional(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static int Number(string value, string name) => int.TryParse(value, out var number)
        ? number : throw new ArgumentException($"{name}需要填写整数。");
}
