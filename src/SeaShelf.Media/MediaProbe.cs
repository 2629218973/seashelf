using System.Globalization;
using System.Text.Json;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media;

public enum MediaProbeFailure { ProcessExit, MalformedOutput }

public sealed class MediaProbeException(MediaProbeFailure failure, string message, Exception? innerException = null)
    : IOException(message, innerException)
{
    public MediaProbeFailure Failure { get; } = failure;
}

public sealed class MediaProbe(IProcessExecutor executor, string executablePath, TimeSpan? timeout = null) : IMediaProbe
{
    public async Task<MediaProbeResult> ProbeAsync(string filePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var request = new ProcessRequest(executablePath,
            ["-v", "error", "-show_format", "-show_streams", "-of", "json", "-i", Path.GetFullPath(filePath)]);
        var process = await executor.ExecuteAsync(request, timeout ?? TimeSpan.FromSeconds(30), ct)
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new MediaProbeException(MediaProbeFailure.ProcessExit, $"ffprobe 退出码为 {process.ExitCode}。");

        try
        {
            using var json = JsonDocument.Parse(process.StandardOutput);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException("Expected an ffprobe JSON object.");

            var format = ReadProperty(root, "format");
            var streams = ReadProperty(root, "streams");
            long? streamDuration = null;
            int? width = null;
            int? height = null;
            string? videoCodec = null;
            string? audioCodec = null;
            var audio = new List<string>();
            var subtitles = new List<string>();
            if (streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    var duration = ReadDuration(stream);
                    if (duration > streamDuration || streamDuration is null)
                        streamDuration = duration;

                    var codec = ReadString(stream, "codec_name");
                    switch (ReadString(stream, "codec_type"))
                    {
                        case "video" when ReadPositiveInt(ReadProperty(stream, "disposition"), "attached_pic") != 1:
                            width ??= ReadPositiveInt(stream, "width");
                            height ??= ReadPositiveInt(stream, "height");
                            videoCodec ??= codec;
                            break;
                        case "audio":
                            audioCodec ??= codec;
                            audio.Add(DescribeTrack(stream, codec));
                            break;
                        case "subtitle":
                            subtitles.Add(DescribeTrack(stream, codec));
                            break;
                    }
                }
            }

            return new MediaProbeResult(ReadDuration(format) ?? streamDuration, width, height,
                ReadString(format, "format_name"), videoCodec, audioCodec, audio, subtitles);
        }
        catch (JsonException ex)
        {
            throw new MediaProbeException(MediaProbeFailure.MalformedOutput, "ffprobe 返回了无效的 JSON。", ex);
        }
    }

    private static JsonElement ReadProperty(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

    private static string? ReadString(JsonElement parent, string name) => ReadProperty(parent, name) is
    { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static int? ReadPositiveInt(JsonElement parent, string name) => ReadProperty(parent, name) is
    { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) && number > 0 ? number : null;

    private static long? ReadDuration(JsonElement parent)
    {
        var value = ReadProperty(parent, "duration");
        var text = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : ReadString(parent, "duration");
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || seconds < 0 || seconds > long.MaxValue / 1000m)
            return null;

        return (long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);
    }

    private static string DescribeTrack(JsonElement stream, string? codec)
    {
        var tags = ReadProperty(stream, "tags");
        var index = ReadProperty(stream, "index");
        var fields = new[] { ReadString(tags, "title"), ReadString(tags, "language"), codec };
        var description = string.Join(" · ", fields.Where(field => !string.IsNullOrWhiteSpace(field)));
        return index.ValueKind == JsonValueKind.Number ? $"#{index.GetRawText()} {description}".TrimEnd() : description;
    }
}
