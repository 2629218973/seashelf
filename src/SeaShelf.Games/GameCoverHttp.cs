using System.Net;
using SeaShelf.Domain;

namespace SeaShelf.Games;

internal static class GameCoverHttp
{
    internal static async Task<OperationResult<HttpResponseMessage>> SendAsync(HttpClient client,
        HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.UserAgent.ParseAdd("SeaShelf/1.0");
        try
        {
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return new(OperationStatus.Success, response);

            using (response)
            {
                var status = response.StatusCode == HttpStatusCode.NotFound ? OperationStatus.NotFound : OperationStatus.Failed;
                return new(status, null, $"封面服务返回 HTTP {(int)response.StatusCode}。");
            }
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError
            or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded)
        {
            ct.ThrowIfCancellationRequested();
            return new(OperationStatus.Offline, null, "暂时无法连接封面服务。");
        }
        catch (HttpRequestException)
        {
            ct.ThrowIfCancellationRequested();
            return new(OperationStatus.Failed, null, "封面请求失败。");
        }
    }

    internal static async Task<byte[]?> ReadBytesAsync(HttpContent content, int limit, CancellationToken ct)
    {
        if (content.Headers.ContentLength > limit)
            return null;

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[32 * 1024];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (bytes.Length + count > limit)
                return null;
            await bytes.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
        }

        return bytes.ToArray();
    }
}
