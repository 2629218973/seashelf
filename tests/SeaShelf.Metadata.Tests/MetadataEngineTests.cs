using System.Net;
using SeaShelf.Domain;
using SeaShelf.Infrastructure;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.Metadata.Tests;

public sealed class MetadataEngineTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j8i8AAAAASUVORK5CYII=");
    private readonly string root = Directory.CreateTempSubdirectory("SeaShelf-metadata-").FullName;

    [Fact]
    public async Task NfoReadsTitleYearAndPreferredProviderFromMovieAndSeries()
    {
        var reader = new NfoReader(new PhysicalFileSystem());
        var media = Path.Combine(root, "电影.mkv");
        var sidecar = Path.ChangeExtension(media, ".nfo");
        var content = """
            <movie><title> 电影 </title><year>2025</year>
              <uniqueid type="imdb" default="true">tt123</uniqueid><uniqueid type="TMDB">42</uniqueid></movie>
            """;
        File.WriteAllText(sidecar, content);
        Assert.Equal(new NfoMetadata("电影", 2025, "tmdb", "42"), await reader.TryReadAsync(media));
        Assert.Equal(content, File.ReadAllText(sidecar));

        File.WriteAllText(Path.Combine(root, "tvshow.nfo"),
            "<tvshow><title>剧集</title><premiered>2022-06-30</premiered><id>tt456</id></tvshow>");
        Assert.Equal(new NfoMetadata("剧集", 2022, "imdb", "tt456"),
            await reader.TryReadAsync(Path.Combine(root, "episode.mkv")));
    }

    [Fact]
    public async Task NfoIgnoresMissingMalformedAndExternalEntitiesAndToleratesMissingFields()
    {
        var reader = new NfoReader(new PhysicalFileSystem());
        var media = Path.Combine(root, "film.mkv");
        var sidecar = Path.ChangeExtension(media, ".nfo");
        Assert.Null(await reader.TryReadAsync(media));
        File.WriteAllText(sidecar, "<movie>broken");
        Assert.Null(await reader.TryReadAsync(media));

        var privateFile = Path.Combine(root, "private.txt");
        File.WriteAllText(privateFile, "private");
        File.WriteAllText(sidecar, $"""
            <!DOCTYPE movie [<!ENTITY external SYSTEM "{new Uri(privateFile).AbsoluteUri}">]>
            <movie><title>&external;</title></movie>
            """);
        Assert.Null(await reader.TryReadAsync(media));
        File.WriteAllText(sidecar, "<movie><title>Known</title><year>unknown</year></movie>");
        Assert.Equal(new NfoMetadata("Known", null, null, null), await reader.TryReadAsync(media));
    }

    [Fact]
    public async Task HttpRoutesProxyRateLimitsAndRetriesOneConnectionFailure()
    {
        var clock = new AdvancingClock();
        var calls = new List<long>();
        var factory = new ClientFactory((request, _) =>
        {
            Assert.Equal("SeaShelf/1.0", request.Headers.UserAgent.ToString());
            calls.Add(clock.GetTimestamp());
            if (calls.Count == 1)
                throw new HttpRequestException(HttpRequestError.ConnectionError, "credential");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var proxy = new ProxySettings { Enabled = true, Url = "http://localhost:8888" };
        using var http = new ProviderHttp(factory, proxy, clock, minimumInterval: TimeSpan.FromSeconds(2));
        var result = await http.SendAsync(Request);

        Assert.Equal(proxy, factory.Proxy);
        Assert.Equal(OperationStatus.Success, result.Status);
        result.Value?.Dispose();
        Assert.Equal(new long[] { 0, TimeSpan.FromSeconds(2).Ticks }, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, OperationStatus.Failed)]
    [InlineData(HttpStatusCode.NotFound, OperationStatus.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests, OperationStatus.Failed)]
    [InlineData(HttpStatusCode.ServiceUnavailable, OperationStatus.Failed)]
    public async Task HttpDoesNotRetryStatusCodesAndOmitsResponseSecrets(HttpStatusCode code, OperationStatus status)
    {
        var factory = new ClientFactory((_, _) => Task.FromResult(new HttpResponseMessage(code)
        { Content = new StringContent("credential"), ReasonPhrase = "credential" }));
        using var http = new ProviderHttp(factory, new ProxySettings(), TimeProvider.System, minimumInterval: TimeSpan.Zero);
        var result = await http.SendAsync(Request);

        Assert.Equal(status, result.Status);
        Assert.Null(result.Value);
        Assert.DoesNotContain("credential", result.Error);
        Assert.Equal(1, factory.Calls);
    }

    [Fact]
    public async Task HttpClassifiesRepeatedConnectionFailureAndTimeoutAndPreservesCancellation()
    {
        var factory = new ClientFactory((_, _) => throw new HttpRequestException(HttpRequestError.NameResolutionError, "credential"));
        using var http = new ProviderHttp(factory, new ProxySettings(), TimeProvider.System, minimumInterval: TimeSpan.Zero);
        var result = await http.SendAsync(Request);
        Assert.Equal(OperationStatus.Offline, result.Status);
        Assert.DoesNotContain("credential", result.Error);
        Assert.Equal(2, factory.Calls);

        var blocking = new ClientFactory(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        });
        using var shortTimeout = new ProviderHttp(blocking, new ProxySettings(), TimeProvider.System,
            requestTimeout: TimeSpan.FromMilliseconds(30));
        var timedOut = await shortTimeout.SendAsync(Request);
        Assert.Equal(OperationStatus.Offline, timedOut.Status);
        Assert.Contains("超时", timedOut.Error);
        Assert.Equal(1, blocking.Calls);

        using var canceled = new CancellationTokenSource();
        var callerCancellation = new ClientFactory((_, ct) =>
        {
            canceled.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(ct);
        });
        using var cancellable = new ProviderHttp(callerCancellation, new ProxySettings(), TimeProvider.System);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancellable.SendAsync(Request, canceled.Token));
        Assert.Equal(1, callerCancellation.Calls);
    }

    [Fact]
    public async Task ArtworkCachesByUrlAndKindAndRecoversFromInvalidLocalFiles()
    {
        var factory = new ClientFactory((_, _) => Task.FromResult(ImageResponse()));
        using var http = new ProviderHttp(factory, new ProxySettings(), TimeProvider.System, minimumInterval: TimeSpan.Zero);
        using var artwork = new ArtworkCache(http, new PhysicalFileSystem(), root);
        const string url = "https://test.invalid/x.png";
        var poster = await artwork.DownloadAsync(url, ArtworkKind.Poster);
        Assert.NotNull(poster);
        Assert.False(Path.IsPathRooted(poster));
        Assert.EndsWith(".png", poster);
        Assert.Equal(poster, await artwork.DownloadAsync(url, ArtworkKind.Poster));
        Assert.Equal(1, factory.Calls);
        Assert.NotEqual(poster, await artwork.DownloadAsync(url, ArtworkKind.Backdrop));
        Assert.NotEqual(poster, await artwork.DownloadAsync("https://different.invalid/x.png", ArtworkKind.Poster));

        var fullPath = artwork.ResolveLocal(poster);
        Assert.Equal(Path.Combine(root, poster), fullPath);
        Assert.Equal(Png, File.ReadAllBytes(fullPath!));
        File.WriteAllText(fullPath!, "invalid PNG");
        Assert.Null(artwork.ResolveLocal(poster));
        Assert.Null(artwork.ResolveLocal(Path.Combine("..", "escape.png")));
        Assert.Equal(poster, await artwork.DownloadAsync(url, ArtworkKind.Poster));
        Assert.Equal(4, factory.Calls);
    }

    [Fact]
    public async Task ArtworkLimitsConcurrentRequestsAndCancellationLeavesNoPartialFiles()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ClientFactory(async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return ImageResponse();
        });
        using var http = new ProviderHttp(factory, new ProxySettings(), TimeProvider.System, minimumInterval: TimeSpan.Zero);
        using var artwork = new ArtworkCache(http, new PhysicalFileSystem(), root, 1);
        using var canceled = new CancellationTokenSource();
        var first = artwork.DownloadAsync("/a.png", ArtworkKind.Poster);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = artwork.DownloadAsync("/b.png", ArtworkKind.Poster, canceled.Token);
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Equal(1, factory.Calls);
        release.SetResult();
        Assert.NotNull(await first);
        Assert.Single(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ArtworkDiscardsCorruptPayloadsAndHttpFailures(HttpStatusCode status)
    {
        var factory = new ClientFactory((_, _) => Task.FromResult(new HttpResponseMessage(status)
        { Content = new StringContent("not an image") }));
        using var http = new ProviderHttp(factory, new ProxySettings(), TimeProvider.System, minimumInterval: TimeSpan.Zero);
        using var artwork = new ArtworkCache(http, new PhysicalFileSystem(), root);
        Assert.Null(await artwork.DownloadAsync("/x.jpg", ArtworkKind.Poster));
        Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
    }

    private static HttpRequestMessage Request() => new(HttpMethod.Get, "https://test.invalid/?api_key=credential");
    private static HttpResponseMessage ImageResponse() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Png) };

    public void Dispose() => Directory.Delete(root, recursive: true);

    private sealed class ClientFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : IProviderHttpClientFactory
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public ProxySettings? Proxy { get; private set; }

        public HttpClient CreateClient(ProxySettings proxy)
        {
            Proxy = proxy;
            return new HttpClient(new Handler((request, ct) =>
            {
                Interlocked.Increment(ref calls);
                return send(request, ct);
            }));
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class AdvancingClock : TimeProvider
    {
        private long timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref timestamp);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromSeconds(2))
            {
                Interlocked.Add(ref timestamp, dueTime.Ticks);
                dueTime = TimeSpan.Zero;
            }

            return System.CreateTimer(callback, state, dueTime, period);
        }
    }
}
