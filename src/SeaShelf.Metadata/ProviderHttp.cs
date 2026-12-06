using System.Net;
using SeaShelf.Domain;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.Metadata;

public interface IProviderHttpClientFactory
{
    HttpClient CreateClient(ProxySettings proxy);
}

public sealed class ProviderHttpClientFactory : IProviderHttpClientFactory
{
    public HttpClient CreateClient(ProxySettings proxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = proxy.Enabled,
            Proxy = proxy.Enabled ? new WebProxy(proxy.Url) : null,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 32 * 1024 * 1024
        };
    }
}

public sealed class ProviderHttp : IProviderHttp, IDisposable
{
    private readonly HttpClient client;
    private readonly TimeProvider clock;
    private readonly TimeSpan requestTimeout;
    private readonly TimeSpan minimumInterval;
    private readonly SemaphoreSlim rateGate = new(1);
    private long? lastRequestAt;

    public ProviderHttp(IProviderHttpClientFactory clientFactory, ProxySettings proxy, TimeProvider clock,
        TimeSpan? requestTimeout = null, TimeSpan? minimumInterval = null)
    {
        this.clock = clock;
        this.requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(15);
        this.minimumInterval = minimumInterval ?? TimeSpan.FromMilliseconds(250);
        if (this.requestTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        if (this.minimumInterval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(minimumInterval));
        client = clientFactory.CreateClient(proxy);
    }

    public async Task<OperationResult<HttpResponseMessage>> SendAsync(Func<HttpRequestMessage> createRequest,
        CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            await WaitForSlotAsync(ct).ConfigureAwait(false);
            using var request = createRequest();
            if (request.Headers.UserAgent.Count == 0)
                request.Headers.UserAgent.ParseAdd("SeaShelf/1.0");
            using var timeout = new CancellationTokenSource(requestTimeout, clock);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            try
            {
                var response = await client.SendAsync(request, cancellation.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                    return new OperationResult<HttpResponseMessage>(OperationStatus.Success, response);

                using (response)
                {
                    return response.StatusCode switch
                    {
                        HttpStatusCode.NotFound => Failure(OperationStatus.NotFound, "服务未找到所请求的资源。"),
                        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                            Failure(OperationStatus.Failed, "服务拒绝认证或访问。"),
                        HttpStatusCode.TooManyRequests =>
                            Failure(OperationStatus.Failed, "服务暂时限制请求频率。"),
                        _ => Failure(OperationStatus.Failed, $"服务返回 HTTP {(int)response.StatusCode}。")
                    };
                }
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError
                or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded)
            {
                ct.ThrowIfCancellationRequested();
                if (attempt == 0 && request.Method is { } method
                    && (method == HttpMethod.Get || method == HttpMethod.Head))
                    continue;
                return Failure(OperationStatus.Offline, "暂时无法连接服务。");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Failure(OperationStatus.Offline, "服务请求超时。");
            }
            catch (HttpRequestException)
            {
                ct.ThrowIfCancellationRequested();
                return Failure(OperationStatus.Failed, "服务请求失败。");
            }
        }
    }

    private async Task WaitForSlotAsync(CancellationToken ct)
    {
        await rateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (lastRequestAt is { } previous)
            {
                var delay = minimumInterval - clock.GetElapsedTime(previous);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, clock, ct).ConfigureAwait(false);
            }
            lastRequestAt = clock.GetTimestamp();
        }
        finally
        {
            rateGate.Release();
        }
    }

    private static OperationResult<HttpResponseMessage> Failure(OperationStatus status, string message) =>
        new(status, null, message);

    public void Dispose()
    {
        client.Dispose();
        rateGate.Dispose();
    }
}
