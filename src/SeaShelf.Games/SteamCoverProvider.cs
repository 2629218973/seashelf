using SeaShelf.Domain;
using SeaShelf.Games.Abstractions;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Games;

public sealed class SteamCoverProvider(HttpClient client, IFileSystem fileSystem, string cacheDirectory,
    TimeProvider clock) : ISteamCoverProvider
{
    private const string CdnRoot = "https://cdn.akamai.steamstatic.com/steam/apps/";
    private const int MaximumBytes = 12 * 1024 * 1024;

    public async Task<OperationResult<string>> DownloadAsync(string appId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!SteamLibraryReader.IsAppId(appId))
            return new(OperationStatus.NotFound, null, "Steam 应用 ID 无效。");

        var relative = Path.Combine("steam", appId + ".jpg");
        var output = Path.Combine(cacheDirectory, relative);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20), clock);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var token = cancellation.Token;
        try
        {
            if (HasCachedCover(output))
                return new(OperationStatus.Success, relative);

            OperationResult<string> failure = new(OperationStatus.NotFound, null, "Steam 未找到游戏封面。");
            foreach (var imageName in new[] { "library_600x900.jpg", "header.jpg" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{CdnRoot}{appId}/{imageName}");
                var result = await GameCoverHttp.SendAsync(client, request, token).ConfigureAwait(false);
                using var response = result.Value;
                if (!result.IsSuccess || response is null)
                {
                    if (result.Status != OperationStatus.NotFound)
                        failure = new(result.Status, null, result.Error);
                    continue;
                }

                var data = await GameCoverHttp.ReadBytesAsync(response.Content, MaximumBytes, token).ConfigureAwait(false);
                if (data is null || !IsJpeg(data))
                {
                    failure = new(OperationStatus.Failed, null, "Steam 封面图片无效。");
                    continue;
                }

                await PublishAsync(output, data, token).ConfigureAwait(false);
                return new(OperationStatus.Success, relative);
            }

            return failure;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(OperationStatus.Offline, null, "Steam 封面请求超时。");
        }
        catch (IOException) { return new(OperationStatus.Failed, null, "无法读取或保存 Steam 封面。"); }
        catch (UnauthorizedAccessException) { return new(OperationStatus.Failed, null, "无法访问 Steam 封面缓存。"); }
        catch (HttpRequestException) { return new(OperationStatus.Failed, null, "Steam 封面请求失败。"); }
    }

    private bool HasCachedCover(string path)
    {
        if (!fileSystem.FileExists(path))
            return false;
        var stamp = fileSystem.GetFileStamp(path);
        if (stamp.SizeBytes is < 16 or > MaximumBytes)
            return false;

        using var stream = fileSystem.OpenRead(path);
        var data = new byte[(int)stamp.SizeBytes];
        return stream.ReadAtLeast(data, data.Length, false) == data.Length && IsJpeg(data);
    }

    private async Task PublishAsync(string path, byte[] data, CancellationToken ct)
    {
        fileSystem.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = fileSystem.CreateFile(temporary))
                await stream.WriteAsync(data, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            fileSystem.MoveFile(temporary, path, overwrite: true);
        }
        finally
        {
            try { fileSystem.DeleteFile(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsJpeg(ReadOnlySpan<byte> data) => data.Length >= 16
        && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF && data[^2] == 0xFF && data[^1] == 0xD9
        && data.IndexOf(new byte[] { 0xFF, 0xDA }) >= 0;
}
