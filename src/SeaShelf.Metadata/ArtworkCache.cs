using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.Metadata;

public sealed class ArtworkCache : IArtworkCache, IDisposable
{
    private const int MaximumBytes = 24 * 1024 * 1024;
    private static readonly string[] Extensions = [".jpg", ".png", ".gif", ".bmp"];
    private readonly IProviderHttp http;
    private readonly IFileSystem fileSystem;
    private readonly string cacheRoot;
    private readonly SemaphoreSlim requests;

    public ArtworkCache(IProviderHttp http, IFileSystem fileSystem, string cacheDirectory, int concurrency = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(concurrency);
        this.http = http;
        this.fileSystem = fileSystem;
        cacheRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDirectory));
        requests = new SemaphoreSlim(concurrency);
    }

    public async Task<string?> DownloadAsync(string remotePath, ArtworkKind kind, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var uri = ResolveRemote(remotePath, kind);
        if (uri is null)
            return null;

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri))).ToLowerInvariant();
        var name = Path.Combine("artwork", hash[..2], hash + "-" + kind.ToString().ToLowerInvariant());
        var existing = FindCached(name);
        if (existing is not null)
            return existing;

        await requests.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return FindCached(name) ?? await DownloadFileAsync(uri, name, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        finally
        {
            requests.Release();
        }
    }

    public string? ResolveLocal(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return null;

        try
        {
            var path = Path.GetFullPath(Path.Combine(cacheRoot, relativePath));
            var fromRoot = Path.GetRelativePath(cacheRoot, path);
            if (fromRoot is "." or ".." || Path.IsPathRooted(fromRoot)
                || fromRoot.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return null;

            var stamp = fileSystem.GetFileStamp(path);
            if (stamp.SizeBytes is < 4 or > MaximumBytes)
                return null;

            using var input = fileSystem.OpenRead(path);
            var bytes = new byte[(int)stamp.SizeBytes];
            int count = input.ReadAtLeast(bytes, bytes.Length, false);
            return count == bytes.Length && DetectImageFormat(bytes) is not null ? path : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (ArgumentException) { return null; }
    }

    private string? FindCached(string name)
    {
        foreach (var extension in Extensions)
        {
            var relativePath = name + extension;
            if (ResolveLocal(relativePath) is not null)
                return relativePath;
        }

        return null;
    }

    private async Task<string?> DownloadFileAsync(Uri uri, string name, CancellationToken ct)
    {
        var result = await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, uri), ct)
            .ConfigureAwait(false);
        using var response = result.Value;
        if (!result.IsSuccess || response is null || response.Content.Headers.ContentLength > MaximumBytes)
            return null;

        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var image = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (image.Length + count > MaximumBytes)
                return null;
            await image.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
        }

        var data = image.GetBuffer().AsMemory(0, (int)image.Length);
        var extension = DetectImageFormat(data.Span);
        if (extension is null)
            return null;

        var relativePath = name + extension;
        var output = Path.Combine(cacheRoot, relativePath);
        fileSystem.CreateDirectory(Path.GetDirectoryName(output)!);
        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = fileSystem.CreateFile(temporary))
                await stream.WriteAsync(data, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            fileSystem.MoveFile(temporary, output, overwrite: true);
            return relativePath;
        }
        finally
        {
            try { fileSystem.DeleteFile(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string? DetectImageFormat(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 16 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF
            && data[^2] == 0xFF && data[^1] == 0xD9 && data.IndexOf(new byte[] { 0xFF, 0xDA }) >= 0)
            return ".jpg";
        if (data.Length >= 57 && data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            && data.Slice(12, 4).SequenceEqual("IHDR"u8) && data[^8..^4].SequenceEqual("IEND"u8)
            && data.IndexOf("IDAT"u8) >= 0)
            return ".png";
        if (data.Length >= 25 && (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) && data[^1] == 0x3B)
            return ".gif";
        if (data.Length >= 26 && data.StartsWith("BM"u8)
            && BinaryPrimitives.ReadUInt32LittleEndian(data[2..]) == data.Length)
            return ".bmp";
        return null;
    }

    private static Uri? ResolveRemote(string remotePath, ArtworkKind kind)
    {
        if (string.IsNullOrWhiteSpace(remotePath))
            return null;

        if (Uri.TryCreate(remotePath, UriKind.Absolute, out var absolute) && absolute.Scheme is "https" or "http")
            return string.IsNullOrEmpty(absolute.UserInfo) ? absolute : null;

        if (!remotePath.StartsWith('/') || remotePath.StartsWith("//", StringComparison.Ordinal)
            || remotePath.Contains('\\') || remotePath.Contains("..", StringComparison.Ordinal))
            return null;

        var size = kind switch { ArtworkKind.Backdrop => "w1280", ArtworkKind.Still => "w780", _ => "w500" };
        return Uri.TryCreate($"https://image.tmdb.org/t/p/{size}{remotePath}", UriKind.Absolute, out var tmdb)
            ? tmdb : null;
    }

    public void Dispose() => requests.Dispose();
}
