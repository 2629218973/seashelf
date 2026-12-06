using System.Security.Cryptography;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Application;

internal static class LocalArtwork
{
    internal const int MaximumBytes = 24 * 1024 * 1024;

    internal static async Task<string?> CacheAsync(IFileSystem fileSystem, string directory,
        string name, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (data.Length > MaximumBytes || Extension(data.Span) is not { } extension)
            return null;

        var digest = Convert.ToHexString(SHA256.HashData(data.Span)).ToLowerInvariant();
        var target = Path.Combine(directory, name + "-" + digest + extension);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (fileSystem.FileExists(target))
                return target;

            fileSystem.CreateDirectory(directory);
            await using (var stream = fileSystem.CreateFile(temporary))
                await stream.WriteAsync(data, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            fileSystem.MoveFile(temporary, target, overwrite: true);
            return target;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        finally
        {
            try
            {
                if (fileSystem.FileExists(temporary))
                    fileSystem.DeleteFile(temporary);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string? Extension(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 16 && data.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }) && data[^2] == 0xFF && data[^1] == 0xD9)
            return ".jpg";
        if (data.Length >= 57 && data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) && data[^8..^4].SequenceEqual("IEND"u8))
            return ".png";
        if (data.Length >= 26 && data.StartsWith("BM"u8))
            return ".bmp";
        if (data.Length >= 25 && (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) && data[^1] == 0x3B)
            return ".gif";
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8))
            return ".webp";
        return null;
    }
}
