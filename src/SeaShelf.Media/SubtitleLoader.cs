using System.Text;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media;

public sealed class SubtitleLoader(IFileSystem fileSystem, IMediaTextEncoding encoding, string cacheDirectory)
    : ISubtitleLoader
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".srt", ".ass", ".ssa", ".vtt" };
    private static readonly HashSet<string> Languages = new(StringComparer.OrdinalIgnoreCase)
        { "zh", "chs", "cht", "en" };

    public Task<IReadOnlyList<ExternalSubtitle>> DiscoverAsync(string videoPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(Path.GetFullPath(videoPath))!;
        var videoName = Path.GetFileNameWithoutExtension(videoPath);
        var results = new List<ExternalSubtitle>();
        try
        {
            foreach (var entry in fileSystem.EnumerateEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (entry.IsDirectory || !Extensions.Contains(Path.GetExtension(entry.Path)))
                    continue;

                var subtitleName = Path.GetFileNameWithoutExtension(entry.Path);
                if (subtitleName.Equals(videoName, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new ExternalSubtitle(entry.Path, null));
                    continue;
                }

                if (subtitleName.StartsWith(videoName + ".", StringComparison.OrdinalIgnoreCase))
                {
                    var language = subtitleName[(videoName.Length + 1)..];
                    if (Languages.Contains(language))
                        results.Add(new ExternalSubtitle(entry.Path, language.ToLowerInvariant()));
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return Task.FromResult<IReadOnlyList<ExternalSubtitle>>(
            results.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public async Task<string> PrepareAsync(ExternalSubtitle subtitle, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var stamp = fileSystem.GetFileStamp(subtitle.Path);
        var prefix = new byte[4096];
        int prefixLength;
        using (var input = fileSystem.OpenRead(subtitle.Path))
            prefixLength = await input.ReadAtLeastAsync(prefix, prefix.Length, false, ct).ConfigureAwait(false);

        var sourceEncoding = encoding.Detect(prefix.AsSpan(0, prefixLength), stamp.SizeBytes <= prefixLength);
        if (sourceEncoding.CodePage == Encoding.UTF8.CodePage)
            return subtitle.Path;

        var outputPath = MediaCache.GetVersionedPath(cacheDirectory, subtitle.Path, stamp,
            Path.GetExtension(subtitle.Path).ToLowerInvariant());
        if (fileSystem.FileExists(outputPath) && fileSystem.GetFileStamp(outputPath).SizeBytes > 0)
            return outputPath;

        fileSystem.CreateDirectory(cacheDirectory);
        var temporaryPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var source = fileSystem.OpenRead(subtitle.Path))
            using (var reader = new StreamReader(source, sourceEncoding, detectEncodingFromByteOrderMarks: false))
            using (var target = fileSystem.CreateFile(temporaryPath))
            using (var writer = new StreamWriter(target, new UTF8Encoding(false)))
            {
                var chars = new char[4096];
                int count;
                while ((count = await reader.ReadAsync(chars.AsMemory(), ct).ConfigureAwait(false)) > 0)
                    await writer.WriteAsync(chars.AsMemory(0, count), ct).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            fileSystem.MoveFile(temporaryPath, outputPath, overwrite: true);
            return outputPath;
        }
        finally
        {
            MediaCache.DeleteTemporary(fileSystem, temporaryPath);
        }
    }
}
