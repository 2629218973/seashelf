using System.Text.Json.Serialization;

namespace SeaShelf.Domain;

public sealed record AppSettings
{
    public int Version { get; init; } = 1;
    public PlaybackSettings Playback { get; init; } = new();
    public MetadataSettings Metadata { get; init; } = new();
    public ScanSettings Scan { get; init; } = new();
    public GameSettings Games { get; init; } = new();
    public UiSettings Ui { get; init; } = new();
    public LoggingSettings Logging { get; init; } = new();
}

public sealed record PlaybackSettings
{
    public int DefaultVolume { get; init; } = 80;
    public bool AutoResume { get; init; } = true;
    public bool HardwareDecoding { get; init; } = true;
    public SubtitleSettings Subtitle { get; init; } = new();
}

public sealed record SubtitleSettings
{
    public string PreferredLanguage { get; init; } = "zh";
    public int FontSize { get; init; } = 36;
    public string Color { get; init; } = "White";
}

public sealed record MetadataSettings
{
    [JsonIgnore]
    public string? TmdbApiKey { get; init; }
    public string Language { get; init; } = "zh-CN";
    public string FallbackLanguage { get; init; } = "en-US";
    public ProxySettings Proxy { get; init; } = new();
    public int Concurrency { get; init; } = 2;

    public override string ToString() => nameof(MetadataSettings);
}

public sealed record ProxySettings
{
    public bool Enabled { get; init; }
    public string Url { get; init; } = "http://127.0.0.1:7890";
}

public sealed record ScanSettings
{
    private readonly IReadOnlyList<string> videoExtensions =
        Array.AsReadOnly(new[] { ".mkv", ".mp4", ".avi", ".mov", ".ts", ".m2ts", ".wmv" });
    private readonly IReadOnlyList<string> audioExtensions =
        Array.AsReadOnly(new[] { ".flac", ".ape", ".m4a", ".wav", ".mp3", ".aac", ".ogg" });

    public bool AutoIncrementalOnStartup { get; init; } = true;
    public int ProbeConcurrency { get; init; } = 4;

    public IReadOnlyList<string> VideoExtensions
    {
        get => videoExtensions;
        init => videoExtensions = Array.AsReadOnly(value.ToArray());
    }

    public IReadOnlyList<string> AudioExtensions
    {
        get => audioExtensions;
        init => audioExtensions = Array.AsReadOnly(value.ToArray());
    }
}

public sealed record GameSettings
{
    public string? SteamRoot { get; init; }

    [JsonIgnore]
    public string? SteamGridDbKey { get; init; }

    public int PollIntervalSeconds { get; init; } = 3;

    public override string ToString() => nameof(GameSettings);
}

public sealed record UiSettings
{
    public string Theme { get; init; } = "dark";
    public bool SidebarCollapsed { get; init; }
    public bool OnboardingCompleted { get; init; }
}

public sealed record LoggingSettings
{
    public string MinimumLevel { get; init; } = "Information";
    public int RetainDays { get; init; } = 30;
}
