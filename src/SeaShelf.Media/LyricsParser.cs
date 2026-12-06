using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media;

public sealed partial class LyricsParser(IFileSystem fileSystem, IMediaTextEncoding encoding, IMusicTagReader tags)
    : ILyricsParser
{
    public async Task<Lyrics?> LoadAsync(string audioFilePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var lyricPath = Path.ChangeExtension(audioFilePath, ".lrc");
        try
        {
            if (fileSystem.FileExists(lyricPath))
            {
                using var stream = fileSystem.OpenRead(lyricPath);
                using var bytes = new MemoryStream();
                await stream.CopyToAsync(bytes, ct).ConfigureAwait(false);
                var data = bytes.ToArray();
                using var reader = new StreamReader(new MemoryStream(data), encoding.Detect(data, true), false);
                var parsed = Parse(await reader.ReadToEndAsync(ct).ConfigureAwait(false));
                if (parsed is not null)
                    return parsed;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (DecoderFallbackException) { }

        var tag = await tags.ReadAsync(audioFilePath, ct).ConfigureAwait(false);
        return Parse(tag?.EmbeddedLyrics);
    }

    public static Lyrics? Parse(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
            return null;

        var lines = new List<LyricsLine>();
        var offset = Offset().Match(source);
        _ = int.TryParse(offset.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
            out var offsetMilliseconds);
        using var reader = new StringReader(source.TrimStart('\uFEFF'));
        while (reader.ReadLine() is { } original)
        {
            var line = original.TrimStart();
            var timestamps = new List<TimeSpan>();
            var match = Timestamp().Match(line);
            var textIndex = 0;
            while (match.Success && match.Index == textIndex)
            {
                var minutes = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                var seconds = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                if (seconds < 60)
                {
                    var fraction = match.Groups[3].Value.PadRight(3, '0');
                    var milliseconds = int.Parse(fraction, CultureInfo.InvariantCulture);
                    var at = Math.Max(0, (minutes * 60L + seconds) * 1000 + milliseconds + offsetMilliseconds);
                    timestamps.Add(TimeSpan.FromMilliseconds(at));
                }

                textIndex += match.Length;
                match = match.NextMatch();
            }

            var text = line[textIndex..].Trim();
            lines.AddRange(timestamps.Select(at => new LyricsLine(at, text)));
        }

        return lines.Count == 0 ? null : new Lyrics(lines.OrderBy(line => line.At).ToArray());
    }

    public static int? FindLine(Lyrics lyrics, TimeSpan at)
    {
        var first = 0;
        var last = lyrics.Lines.Count;
        while (first < last)
        {
            var middle = first + (last - first) / 2;
            if (lyrics.Lines[middle].At <= at)
                first = middle + 1;
            else
                last = middle;
        }

        return first == 0 ? null : first - 1;
    }

    [GeneratedRegex(@"\[([0-9]{1,6}):([0-9]{2})(?:[.:]([0-9]{1,3}))?\]", RegexOptions.CultureInvariant)]
    private static partial Regex Timestamp();

    [GeneratedRegex(@"(?im)^\s*\[offset:\s*([+-]?[0-9]+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex Offset();
}
