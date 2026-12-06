using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.Metadata;

public sealed class NfoReader(IFileSystem fileSystem) : INfoReader
{
    public async Task<NfoMetadata?> TryReadAsync(string mediaFilePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var mediaPath = Path.GetFullPath(mediaFilePath);
        var directory = Path.GetDirectoryName(mediaPath)!;
        foreach (var path in new[] { Path.ChangeExtension(mediaPath, ".nfo"),
            Path.Combine(directory, "movie.nfo"), Path.Combine(directory, "tvshow.nfo") }
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!fileSystem.FileExists(path))
                    continue;

                using var stream = fileSystem.OpenRead(path);
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    Async = true,
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = 2_000_000
                });
                var document = await XDocument.LoadAsync(reader, LoadOptions.None, ct).ConfigureAwait(false);
                if (document.Root is { } root && ReadMetadata(root) is { } metadata)
                    return metadata;
            }
            catch (XmlException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return null;
    }

    private static NfoMetadata? ReadMetadata(XElement root)
    {
        if (root.Name.LocalName is not ("movie" or "tvshow" or "episodedetails"))
            return null;

        var title = ReadText(root, "title");
        var yearText = ReadText(root, "year");
        var premiered = ReadText(root, "premiered");
        if (yearText is null && DateOnly.TryParseExact(premiered, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date))
            yearText = date.Year.ToString(CultureInfo.InvariantCulture);
        int? year = int.TryParse(yearText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedYear)
            && parsedYear is >= 1 and <= 9999 ? parsedYear : null;

        var ids = root.Elements().Where(element => element.Name.LocalName == "uniqueid"
            && !string.IsNullOrWhiteSpace((string?)element.Attribute("type"))
            && !string.IsNullOrWhiteSpace(element.Value)).ToArray();
        var idElement = ids.FirstOrDefault(element => ProviderName(element) == "tmdb")
            ?? ids.FirstOrDefault(element => string.Equals((string?)element.Attribute("default"), "true",
                StringComparison.OrdinalIgnoreCase))
            ?? ids.FirstOrDefault();
        var provider = idElement is null ? null : ProviderName(idElement);
        var providerId = idElement?.Value.Trim();
        if (ReadText(root, "tmdbid") is { } legacyTmdbId && provider != "tmdb")
        {
            provider = "tmdb";
            providerId = legacyTmdbId;
        }
        else if (providerId is null)
        {
            providerId = ReadText(root, "imdbid") ?? ReadText(root, "id");
            if (providerId?.StartsWith("tt", StringComparison.OrdinalIgnoreCase) == true)
                provider = "imdb";
        }

        return title is null && year is null && providerId is null
            ? null : new NfoMetadata(title, year, provider, providerId);
    }

    private static string? ProviderName(XElement element) =>
        ((string?)element.Attribute("type"))?.Trim().ToLowerInvariant();

    private static string? ReadText(XElement root, string name)
    {
        var value = root.Elements().FirstOrDefault(element => element.Name.LocalName == name)?.Value.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }
}
