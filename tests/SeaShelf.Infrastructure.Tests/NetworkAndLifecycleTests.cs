using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Infrastructure.Tests;

public sealed class NetworkAndLifecycleTests
{
    [Fact]
    public async Task ReachabilityUsesHeadWithCurrentProxyAndOnlyNotifiesChanges()
    {
        var requests = new List<ProxySettings>();
        var statuses = new Queue<HttpStatusCode>([HttpStatusCode.ProxyAuthenticationRequired,
            HttpStatusCode.ProxyAuthenticationRequired, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests]);
        var probe = new TmdbConnectivityProbe(proxy =>
        {
            requests.Add(proxy);
            return new TestHandler(request =>
            {
                Assert.Equal(HttpMethod.Head, request.Method);
                Assert.Equal("https://api.themoviedb.org/", request.RequestUri!.AbsoluteUri);
                Assert.Null(request.Headers.Authorization);
                return new HttpResponseMessage(statuses.Dequeue());
            });
        });
        var currentProxy = new ProxySettings();
        var monitor = new NetworkMonitor(probe, () => currentProxy, TimeProvider.System);
        var changes = new List<bool>();
        monitor.OnlineChanged += (_, online) => changes.Add(online);

        await monitor.RefreshAsync();
        Assert.False(monitor.IsOnline);
        Assert.Empty(changes);
        currentProxy = new ProxySettings { Enabled = true, Url = "http://127.0.0.1:39889" };
        await monitor.RefreshAsync();
        await monitor.RefreshAsync();

        Assert.True(monitor.IsOnline);
        Assert.Equal([true], changes);
        Assert.Equal(4, requests.Count);
        Assert.All(requests.Take(2), proxy => Assert.False(proxy.Enabled));
        Assert.All(requests.Skip(2), proxy => Assert.Equal(currentProxy, proxy));
    }

    [Fact]
    public async Task NativeHttpHandlerUsesConfiguredProxyForTmdb()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var proxyServer = new TcpListener(IPAddress.Loopback, 0);
        proxyServer.Start();
        try
        {
            var port = ((IPEndPoint)proxyServer.LocalEndpoint).Port;
            var settings = new ProxySettings { Enabled = true, Url = $"http://127.0.0.1:{port}" };
            var probe = new TmdbConnectivityProbe();
            var pending = probe.ProbeAsync(settings, timeout.Token);
            using var connection = await proxyServer.AcceptTcpClientAsync(timeout.Token);
            await using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);

            var request = await reader.ReadLineAsync(timeout.Token);
            Assert.StartsWith("CONNECT api.themoviedb.org:443 HTTP/", request, StringComparison.Ordinal);
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 })
            {
            }

            await stream.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), timeout.Token);
            await Assert.ThrowsAsync<HttpRequestException>(() => pending);
        }
        finally
        {
            proxyServer.Stop();
        }
    }

    [Fact]
    public async Task RechecksImmediatelyAfterBusinessFailureWithTwoFiveSecondAttempts()
    {
        var clock = new TestClock();
        var probe = new TestProbe();
        var monitor = new NetworkMonitor(probe, () => new ProxySettings(), clock);
        var changes = new List<bool>();
        monitor.OnlineChanged += (_, online) => changes.Add(online);
        await monitor.RefreshAsync();
        await clock.TakeTimerAsync();

        probe.Run = ct => Task.Delay(Timeout.InfiniteTimeSpan, ct);
        var refresh = monitor.ReportConnectivityFailureAsync();
        var firstAttempt = await clock.TakeTimerAsync();
        Assert.False(monitor.IsOnline);
        Assert.Equal(TimeSpan.FromSeconds(5), firstAttempt.DueTime);
        firstAttempt.Fire();
        var secondAttempt = await clock.TakeTimerAsync();
        Assert.Equal(TimeSpan.FromSeconds(5), secondAttempt.DueTime);
        secondAttempt.Fire();
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(monitor.IsOnline);
        Assert.Equal([true, false], changes);
        Assert.Equal(3, probe.Calls);
    }

    [Fact]
    public async Task PollingRefreshesOnThirtySecondTickAndPropagatesCancellation()
    {
        var clock = new TestClock();
        var probe = new TestProbe();
        using var cancellation = new CancellationTokenSource();
        var monitor = new NetworkMonitor(probe, () => new ProxySettings(), clock);
        var running = monitor.RunAsync(cancellation.Token);
        var periodic = await clock.TakeTimerAsync();
        await clock.TakeTimerAsync();
        Assert.Equal(TimeSpan.FromSeconds(30), periodic.DueTime);
        Assert.Equal(TimeSpan.FromSeconds(30), periodic.Period);

        probe.Run = ct => Task.Delay(Timeout.InfiniteTimeSpan, ct);
        periodic.Fire();
        await clock.TakeTimerAsync();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await running.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(2, probe.Calls);
        Assert.True(monitor.IsOnline);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void StartsOnlyForPrimaryAndLogsWindowActivationFailure(bool primary, bool failActivation)
    {
        var mutex = new TestMutex(primary);
        var window = new TestWindow(failActivation);
        var logger = new TestLogger();
        using var lifecycle = new AppLifecycle(logger, []);
        using (var instance = new SingleInstance(mutex, window))
        {
            Assert.Equal(primary, lifecycle.TryStart(instance));
            Assert.Equal(primary ? 0 : 1, window.Calls);
            Assert.Equal(failActivation ? 1 : 0, logger.Errors.Count);
        }
        Assert.True(mutex.Disposed);
    }

    [Fact]
    public async Task StopsInRegistrationOrderOnceAndContinuesAfterParticipantFailure()
    {
        var calls = new List<string>();
        var logger = new TestLogger();
        using var lifecycle = new AppLifecycle(logger,
            [new TestParticipant(() => calls.Add("scan")), new TestParticipant(() =>
            {
                calls.Add("queue");
                throw new InvalidOperationException("queue stop failed");
            }), new TestParticipant(() => calls.Add("playback")), new TestParticipant(() => calls.Add("engine"))]);

        await Task.WhenAll(lifecycle.StopAsync(), lifecycle.StopAsync());

        Assert.Equal(["scan", "queue", "playback", "engine"], calls);
        Assert.Single(logger.Errors);
        Assert.Contains("停止参与者", Assert.Single(logger.Messages), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public async Task WindowsNamedMutexExcludesOtherHandlesAndAllowsNewOwnerAfterRelease()
    {
        var name = $@"Global\SeaShelf.Test.{Guid.NewGuid():N}";
        using var owner = new NamedInstanceMutex(name);
        using var second = new NamedInstanceMutex(name);
        Assert.True(owner.TryAcquire());
        Assert.False(second.TryAcquire());
        if (OperatingSystem.IsWindows())
        {
            Assert.True(await OtherWindowsProcessSeesMutexAsync(name));
        }

        await Task.Run(owner.Dispose);
        if (OperatingSystem.IsWindows())
        {
            Assert.False(await OtherWindowsProcessSeesMutexAsync(name));
        }

        Assert.True(second.TryAcquire());
    }

    private static async Task<bool> OtherWindowsProcessSeesMutexAsync(string name)
    {
        var script = $"$mutex = $null; if ([Threading.Mutex]::TryOpenExisting('{name}', [ref] $mutex))" +
            " { $mutex.Dispose(); exit 42 }; exit 0";
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        using var child = Process.Start(start)!;
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Contains(child.ExitCode, new[] { 0, 42 });
        return child.ExitCode == 42;
    }

    private sealed class TestHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class TestProbe : INetworkProbe
    {
        public Func<CancellationToken, Task> Run { get; set; } = _ => Task.CompletedTask;
        public int Calls { get; private set; }

        public Task ProbeAsync(ProxySettings proxy, CancellationToken ct)
        {
            Calls++;
            return Run(ct);
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private readonly Channel<TestTimer> timers = Channel.CreateUnbounded<TestTimer>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TestTimer(callback, state, dueTime, period);
            timers.Writer.TryWrite(timer);
            return timer;
        }

        public Task<TestTimer> TakeTimerAsync() => timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class TestTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) : ITimer
    {
        public TimeSpan DueTime { get; private set; } = dueTime;
        public TimeSpan Period { get; private set; } = period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            DueTime = dueTime;
            Period = period;
            return true;
        }

        public void Fire() => callback(state);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestMutex(bool primary) : IInstanceMutex
    {
        public bool Disposed { get; private set; }
        public bool TryAcquire() => primary;
        public void Dispose() => Disposed = true;
    }

    private sealed class TestWindow(bool fail) : IWindowActivator
    {
        public int Calls { get; private set; }

        public void Activate()
        {
            Calls++;
            if (fail)
            {
                throw new InvalidOperationException();
            }
        }
    }

    private sealed class TestParticipant(Action stop) : ILifecycleParticipant
    {
        public Task StopAsync(CancellationToken ct = default)
        {
            stop();
            return Task.CompletedTask;
        }
    }
}
