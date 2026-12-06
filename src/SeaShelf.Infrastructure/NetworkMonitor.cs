using System.Net;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Infrastructure;

public interface INetworkProbe
{
    Task ProbeAsync(ProxySettings proxy, CancellationToken ct);
}

public sealed class TmdbConnectivityProbe : INetworkProbe
{
    private static readonly Uri Endpoint = new("https://api.themoviedb.org/");
    private readonly Func<ProxySettings, HttpMessageHandler> createHandler;

    public TmdbConnectivityProbe(Func<ProxySettings, HttpMessageHandler>? createHandler = null)
    {
        this.createHandler = createHandler ?? CreateHandler;
    }

    public async Task ProbeAsync(ProxySettings proxy, CancellationToken ct)
    {
        using var handler = createHandler(proxy);
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Head, Endpoint);
        // An HTTP response (including authentication or rate-limit failures) proves reachability only.
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
        {
            throw new HttpRequestException("代理需要身份验证。");
        }
    }

    private static HttpMessageHandler CreateHandler(ProxySettings proxy) => new HttpClientHandler
    {
        UseProxy = proxy.Enabled,
        Proxy = proxy.Enabled ? new WebProxy(new Uri(proxy.Url, UriKind.Absolute)) : null,
        AllowAutoRedirect = false
    };
}

public sealed class NetworkMonitor(
    INetworkProbe probe, Func<ProxySettings> getProxy, TimeProvider clock) : INetworkMonitor, IConnectivityFailureReporter
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TimeoutPerProbe = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private bool isOnline;

    public bool IsOnline => Volatile.Read(ref isOnline);
    public event EventHandler<bool>? OnlineChanged;

    public Task RefreshAsync(CancellationToken ct = default) => RefreshCoreAsync(communicationFailed: false, ct);

    public Task ReportConnectivityFailureAsync(CancellationToken ct = default) =>
        RefreshCoreAsync(communicationFailed: true, ct);

    public async Task RunAsync(CancellationToken ct = default)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            await RefreshAsync(ct).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private async Task RefreshCoreAsync(bool communicationFailed, CancellationToken ct)
    {
        await refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (communicationFailed)
            {
                SetOnline(false);
            }

            var proxy = getProxy();
            var online = await TryProbeAsync(proxy, ct).ConfigureAwait(false) ||
                await TryProbeAsync(proxy, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            SetOnline(online);
        }
        finally
        {
            refreshGate.Release();
        }
    }

    private async Task<bool> TryProbeAsync(ProxySettings proxy, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = new CancellationTokenSource(TimeoutPerProbe, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            await probe.ProbeAsync(proxy, linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or UriFormatException)
        {
            return false;
        }
    }

    private void SetOnline(bool online)
    {
        if (online == IsOnline)
        {
            return;
        }

        Volatile.Write(ref isOnline, online);
        OnlineChanged?.Invoke(this, online);
    }
}
