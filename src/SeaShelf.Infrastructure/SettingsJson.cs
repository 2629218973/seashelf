using System.Text.Json;
using SeaShelf.Domain;

namespace SeaShelf.Infrastructure;

internal static class SettingsJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    internal const int CurrentVersion = 1;

    internal static SettingsFile Read(Stream source)
    {
        SettingsFile? data;
        try
        {
            data = JsonSerializer.Deserialize<SettingsFile>(source, Options);
        }
        catch (ArgumentNullException)
        {
            throw new JsonException("配置包含无效的空字段。");
        }

        if (data is null || data.Version is null or < 0 or > CurrentVersion ||
            data.Playback?.Subtitle is null || data.Metadata?.Proxy is null ||
            data.Scan is null || data.Games is null || data.Ui is null || data.Logging is null)
        {
            throw new JsonException("配置结构或版本无效。");
        }

        return data.Version == CurrentVersion ? data : data with { Version = CurrentVersion };
    }

    internal static void Write(Stream destination, SettingsFile data) =>
        JsonSerializer.Serialize(destination, data, Options);

    internal sealed record SettingsFile
    {
        public int? Version { get; init; }
        public PlaybackSettings Playback { get; init; } = new();
        public MetadataFile Metadata { get; init; } = new();
        public ScanSettings Scan { get; init; } = new();
        public GameFile Games { get; init; } = new();
        public UiSettings Ui { get; init; } = new();
        public LoggingSettings Logging { get; init; } = new();
    }

    internal sealed record MetadataFile
    {
        public string? TmdbApiKeyEnc { get; init; }
        public string Language { get; init; } = "zh-CN";
        public string FallbackLanguage { get; init; } = "en-US";
        public ProxySettings Proxy { get; init; } = new();
        public int Concurrency { get; init; } = 2;
    }

    internal sealed record GameFile
    {
        public string? SteamRoot { get; init; }
        public string? SteamGridDbKeyEnc { get; init; }
        public int PollIntervalSeconds { get; init; } = 3;
    }
}
