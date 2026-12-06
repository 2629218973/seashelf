using System.Globalization;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media;

public sealed class ThumbnailExtractor(IProcessExecutor executor, IFileSystem fileSystem, string executablePath,
    string cacheDirectory, TimeSpan? timeout = null) : IThumbnailExtractor
{
    public async Task<string?> ExtractAsync(string filePath, long atMilliseconds, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(atMilliseconds);
        try
        {
            var stamp = fileSystem.GetFileStamp(filePath);
            var output = MediaCache.GetVersionedPath(cacheDirectory, filePath, stamp, ".jpg", atMilliseconds);
            if (HasContent(output))
                return output;

            fileSystem.CreateDirectory(cacheDirectory);
            var temporary = Path.Combine(cacheDirectory, Guid.NewGuid().ToString("N") + ".tmp.jpg");
            try
            {
                var position = (atMilliseconds / 1000m).ToString("0.###", CultureInfo.InvariantCulture);
                var request = new ProcessRequest(executablePath, ["-nostdin", "-hide_banner", "-loglevel", "error",
                    "-ss", position, "-i", Path.GetFullPath(filePath), "-map", "0:V:0", "-frames:v", "1",
                    "-vf", "scale=w=640:h=360:force_original_aspect_ratio=decrease", "-y", Path.GetFullPath(temporary)]);
                var process = await executor.ExecuteAsync(request, timeout ?? TimeSpan.FromSeconds(30), ct)
                    .ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (process.ExitCode != 0 || !HasContent(temporary))
                    return null;

                fileSystem.MoveFile(temporary, output, overwrite: true);
                return output;
            }
            finally
            {
                MediaCache.DeleteTemporary(fileSystem, temporary);
            }
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (TimeoutException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private bool HasContent(string path) => fileSystem.FileExists(path) && fileSystem.GetFileStamp(path).SizeBytes > 0;
}
