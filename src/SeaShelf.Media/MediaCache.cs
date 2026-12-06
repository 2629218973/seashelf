using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Media;

internal static class MediaCache
{
    internal static string GetVersionedPath(string directory, string source, FileStamp stamp,
        string extension, long? position = null)
    {
        var key = string.Create(CultureInfo.InvariantCulture,
            $"{Path.GetFullPath(source)}\n{stamp.SizeBytes}\n{stamp.ModifiedAtUtc.UtcTicks}\n{position}");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(directory, hash + extension);
    }

    internal static void DeleteTemporary(IFileSystem fileSystem, string path)
    {
        try
        {
            fileSystem.DeleteFile(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
