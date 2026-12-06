using System.Net;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.Metadata.Tests;

public sealed class TmdbProviderTests
{
    [Fact]
    public async Task MovieAndSeriesSearchUseTheirOwnFieldsYearsAndLanguage()
    {
        var client = new FakeClient((request, _) =>
        {
            var uri = Assert.IsType<Uri>(request.RequestUri);
            Assert.Equal("api.themoviedb.org", uri.Host);
            Assert.Equal(HttpMethod.Get, request.Method);
            var query = Uri.UnescapeDataString(uri.Query);
            Assert.Contains("language=zh-CN", query);
            Assert.Contains("query=片名 & 剧名", query);
            Assert.Contains("api_key=test-key", query);
            return uri.AbsolutePath switch
            {
                "/3/search/movie" => Reply(AssertQuery(query, "&year=2020&", """
                    {"results":[{"id":8,"title":"电影","original_title":"Movie","release_date":"2020-02-29","poster_path":"/p.jpg"}]}
                    """)),
                "/3/search/tv" => Reply(AssertQuery(query, "&first_air_date_year=2020&", """
                    {"results":[{"id":9,"name":" ","original_name":"Series","first_air_date":"","poster_path":null}]}
                    """)),
                _ => throw new InvalidOperationException(uri.AbsolutePath)
            };
        });
        using var http = BuildHttp(client);
        var provider = new TmdbProvider(http, new FakeNetwork(), () => "test-key");
        Assert.Equal("tmdb", provider.Name);
        Assert.True(provider.RequiresNetwork);

        var movie = await provider.SearchMovieAsync(" 片名 & 剧名 ", 2020, "zh-CN");
        var tv = await provider.SearchSeriesAsync("片名 & 剧名", 2020, "zh-CN");
        Assert.Equal(OperationStatus.Success, movie.Status);
        Assert.Equal(OperationStatus.Success, tv.Status);
        Assert.Equal(new MetadataCandidate("8", "电影", "Movie", 2020, "/p.jpg"), Assert.Single(movie.Value!));
        Assert.Equal(new MetadataCandidate("9", "Series", "Series", null, null), Assert.Single(tv.Value!));
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public async Task DetailMethodsMapGenresArtworkDatesAndEpisodeNumbersWithEmptyFields()
    {
        var client = new FakeClient((request, _) =>
        {
            var uri = Assert.IsType<Uri>(request.RequestUri);
            Assert.Contains("language=en-US", uri.Query);
            return uri.AbsolutePath switch
            {
                "/3/movie/12" => Reply("""
                    {"id":12,"title":"Local Movie","original_title":"Original Movie","release_date":"2024-01-30",
                     "overview":" ","genres":[{"name":"Drama"},{"name":"Mystery"},null,{"name":"Drama"}],
                     "poster_path":"/movie.jpg","backdrop_path":"/back.jpg"}
                    """),
                "/3/tv/42" => Reply("""
                    {"id":42,"name":null,"original_name":"Original Series","first_air_date":"unknown","overview":"Synopsis"}
                    """),
                "/3/tv/42/season/0/episode/5" => Reply("""
                    {"id":74,"season_number":0,"episode_number":5,"name":"","overview":null,"still_path":"/still.jpg"}
                    """),
                _ => throw new InvalidOperationException(uri.AbsolutePath)
            };
        });
        using var http = BuildHttp(client);
        var provider = new TmdbProvider(http, new FakeNetwork(), () => "test-key");

        var movie = await provider.GetMovieAsync("12", "en-US");
        var series = await provider.GetSeriesAsync("42", "en-US");
        var episode = await provider.GetEpisodeAsync("42", 0, 5, "en-US");

        Assert.Equal(new MovieMetadata("12", "Local Movie", "Original Movie", 2024, null, "Drama,Mystery", "/movie.jpg", "/back.jpg"), movie.Value);
        Assert.Equal(new SeriesMetadata("42", "Original Series", "Original Series", null, "Synopsis", null, null, null), series.Value);
        Assert.Equal(new EpisodeMetadata(0, 5, "第 5 集", null, "/still.jpg"), episode.Value);
    }

    [Fact]
    public async Task MissingKeyAndOfflineDoNotSendRequestsAndEmptySearchIsNotFound()
    {
        var client = new FakeClient((_, _) => Reply("""{"results":[]}"""));
        using var http = BuildHttp(client);
        string? key = null;
        var network = new FakeNetwork { IsOnline = false };
        var provider = new TmdbProvider(http, network, () => key);

        var missingKey = await provider.SearchMovieAsync("Film", null, "zh-CN");
        Assert.Equal(OperationStatus.NotConfigured, missingKey.Status);
        Assert.Null(missingKey.Value);
        key = "test-key";
        var offline = await provider.GetMovieAsync("1", "zh-CN");
        Assert.Equal(OperationStatus.Offline, offline.Status);
        Assert.Equal(0, client.Calls);
        network.IsOnline = true;
        var notFound = await provider.SearchMovieAsync("Film", null, "zh-CN");
        Assert.Equal(OperationStatus.NotFound, notFound.Status);
        Assert.Null(notFound.Value);
        Assert.Equal(1, client.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, OperationStatus.Failed)]
    [InlineData(HttpStatusCode.NotFound, OperationStatus.NotFound)]
    [InlineData(HttpStatusCode.BadGateway, OperationStatus.Failed)]
    public async Task HttpErrorsPropagateWithoutExposingCredentials(HttpStatusCode code, OperationStatus status)
    {
        var client = new FakeClient((_, _) => Reply("credential", code));
        using var http = BuildHttp(client);
        var provider = new TmdbProvider(http, new FakeNetwork(), () => "credential");
        var result = await provider.GetMovieAsync("12", "zh-CN");
        Assert.Equal(status, result.Status);
        Assert.Null(result.Value);
        Assert.DoesNotContain("credential", result.Error);
        Assert.Equal(1, client.Calls);
    }

    [Fact]
    public async Task SharedHttpClassifiesTimeoutAndDistinguishesCallerCancellation()
    {
        var client = new FakeClient(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        });
        using var http = BuildHttp(client, TimeSpan.FromMilliseconds(30));
        var provider = new TmdbProvider(http, new FakeNetwork(), () => "test-key");
        var result = await provider.GetSeriesAsync("1", "zh-CN");
        Assert.Equal(OperationStatus.Offline, result.Status);
        Assert.Contains("超时", result.Error);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetEpisodeAsync("42", 1, 1, "zh-CN", cancellation.Token));
        Assert.Equal(1, client.Calls);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{")]
    [InlineData("{\"results\":[{\"id\":13}]}")]
    public async Task MalformedSearchPayloadIsAnExplicitFailure(string payload)
    {
        var client = new FakeClient((_, _) => Reply(payload));
        using var http = BuildHttp(client);
        var provider = new TmdbProvider(http, new FakeNetwork(), () => "test-key");
        var result = await provider.SearchSeriesAsync("Unknown", null, "zh-CN");
        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Null(result.Value);
    }

    private static string AssertQuery(string query, string expected, string response)
    {
        Assert.Contains(expected, query);
        return response;
    }

    private static Task<HttpResponseMessage> Reply(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });

    private static ProviderHttp BuildHttp(FakeClient client, TimeSpan? timeout = null) =>
        new(client, new ProxySettings(), TimeProvider.System, timeout, TimeSpan.Zero);

    private sealed class FakeClient(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler, IProviderHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(ProxySettings proxy) => new(this);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return send(request, cancellationToken);
        }
    }

    private sealed class FakeNetwork : INetworkMonitor
    {
        public bool IsOnline { get; set; } = true;
        public event EventHandler<bool>? OnlineChanged { add { } remove { } }
        public Task RefreshAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
