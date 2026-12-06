using System.Globalization;
using System.Text.Json;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.Metadata;

public sealed class TmdbProvider(IProviderHttp http, INetworkMonitor network, Func<string?> getApiKey)
    : IMetadataProvider
{
    private const string ApiRoot = "https://api.themoviedb.org/3/";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public string Name => "tmdb";
    public bool RequiresNetwork => true;

    public Task<OperationResult<IReadOnlyList<MetadataCandidate>>> SearchMovieAsync(
        string title, int? year, string language, CancellationToken ct = default) =>
        SearchAsync(title, year, language, series: false, ct);

    public Task<OperationResult<IReadOnlyList<MetadataCandidate>>> SearchSeriesAsync(
        string title, int? year, string language, CancellationToken ct = default) =>
        SearchAsync(title, year, language, series: true, ct);

    public Task<OperationResult<MovieMetadata>> GetMovieAsync(
        string providerId, string language, CancellationToken ct = default) =>
        GetTitleAsync(providerId, language, false, (details, id, title) =>
            new MovieMetadata(id, title, Clean(details.OriginalTitle), ReadYear(details.ReleaseDate),
                Clean(details.Overview), ReadGenres(details.Genres), Clean(details.PosterPath), Clean(details.BackdropPath)), ct);

    public Task<OperationResult<SeriesMetadata>> GetSeriesAsync(
        string providerId, string language, CancellationToken ct = default) =>
        GetTitleAsync(providerId, language, true, (details, id, title) =>
            new SeriesMetadata(id, title, Clean(details.OriginalName), ReadYear(details.FirstAirDate),
                Clean(details.Overview), ReadGenres(details.Genres), Clean(details.PosterPath), Clean(details.BackdropPath)), ct);

    public async Task<OperationResult<EpisodeMetadata>> GetEpisodeAsync(
        string providerId, int season, int episode, string language, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryReadId(providerId, out var id) || season < 0 || episode < 1)
            return new(OperationStatus.NotFound, null, "TMDB 剧集编号无效。");

        var path = FormattableString.Invariant($"tv/{id}/season/{season}/episode/{episode}");
        var result = await GetAsync<EpisodeResponse>(path, language, null, ct).ConfigureAwait(false);
        if (result.Value is not { } details)
            return new(result.Status, null, result.Error);
        if (details.Id <= 0 || details.SeasonNumber != season || details.EpisodeNumber != episode)
            return InvalidResponse<EpisodeMetadata>();

        return new(OperationStatus.Success, new EpisodeMetadata(season, episode,
            Clean(details.Name) ?? $"第 {episode} 集", Clean(details.Overview), Clean(details.StillPath)));
    }

    private async Task<OperationResult<IReadOnlyList<MetadataCandidate>>> SearchAsync(
        string title, int? year, string language, bool series, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(title))
            return new(OperationStatus.NotFound, null, "请输入要搜索的名称。");

        var path = series ? "search/tv" : "search/movie";
        var query = "&include_adult=false&query=" + Uri.EscapeDataString(title.Trim());
        if (year is > 0)
        {
            var yearKey = series ? "first_air_date_year" : "year";
            query += FormattableString.Invariant($"&{yearKey}={year}");
        }

        var result = await GetAsync<SearchResponse>(path, language, query, ct).ConfigureAwait(false);
        if (result.Value is not { } payload)
            return new(result.Status, null, result.Error);
        if (payload.Results is not { } titles)
            return InvalidResponse<IReadOnlyList<MetadataCandidate>>();
        if (titles.Length == 0)
            return new(OperationStatus.NotFound, null, "TMDB 未找到匹配的条目。");

        var candidates = new List<MetadataCandidate>();
        foreach (var entry in titles)
        {
            ct.ThrowIfCancellationRequested();
            if (entry is null || entry.Id <= 0 || ReadTitle(entry, series) is not { } displayTitle)
                continue;

            candidates.Add(new MetadataCandidate(entry.Id.ToString(CultureInfo.InvariantCulture), displayTitle,
                Clean(series ? entry.OriginalName : entry.OriginalTitle),
                ReadYear(series ? entry.FirstAirDate : entry.ReleaseDate), Clean(entry.PosterPath)));
        }

        return candidates.Count > 0
            ? new(OperationStatus.Success, candidates.AsReadOnly())
            : InvalidResponse<IReadOnlyList<MetadataCandidate>>();
    }

    private async Task<OperationResult<T>> GetTitleAsync<T>(string providerId, string language, bool series,
        Func<TitleResponse, string, string, T> map, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryReadId(providerId, out var id))
            return new(OperationStatus.NotFound, default, "TMDB 条目编号无效。");

        var normalizedId = id.ToString(CultureInfo.InvariantCulture);
        var path = (series ? "tv/" : "movie/") + normalizedId;
        var result = await GetAsync<TitleResponse>(path, language, null, ct).ConfigureAwait(false);
        if (result.Value is not { } details)
            return new(result.Status, default, result.Error);
        if (details.Id != id || ReadTitle(details, series) is not { } title)
            return InvalidResponse<T>();

        return new(OperationStatus.Success, map(details, normalizedId, title));
    }

    private async Task<OperationResult<T>> GetAsync<T>(string path, string language, string? query, CancellationToken ct)
        where T : class
    {
        var apiKey = Clean(getApiKey());
        if (apiKey is null)
            return new(OperationStatus.NotConfigured, null, "请配置 TMDB API Key。");
        if (!network.IsOnline)
            return new(OperationStatus.Offline, null, "当前离线，已跳过 TMDB 请求。");

        var uri = ApiRoot + path + "?language=" + Uri.EscapeDataString(Clean(language) ?? "zh-CN")
            + query + "&api_key=" + Uri.EscapeDataString(apiKey);
        var result = await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, uri), ct).ConfigureAwait(false);
        using var response = result.Value;
        if (!result.IsSuccess)
            return new(result.Status, null, result.Error);
        if (response is null)
            return InvalidResponse<T>();

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var payload = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, ct).ConfigureAwait(false);
            return payload is null ? InvalidResponse<T>() : new(OperationStatus.Success, payload);
        }
        catch (JsonException) { return InvalidResponse<T>(); }
        catch (IOException) { return new(OperationStatus.Failed, null, "无法读取 TMDB 响应。"); }
        catch (HttpRequestException) { return new(OperationStatus.Failed, null, "无法读取 TMDB 响应。"); }
    }

    private static OperationResult<T> InvalidResponse<T>() => new(OperationStatus.Failed, default, "TMDB 响应格式无效。");

    private static bool TryReadId(string value, out long id) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;

    private static string? ReadTitle(TitleResponse title, bool series) => series
        ? Clean(title.Name) ?? Clean(title.OriginalName)
        : Clean(title.Title) ?? Clean(title.OriginalTitle);

    private static int? ReadYear(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.Year : null;

    private static string? ReadGenres(GenreResponse?[]? genres)
    {
        var names = genres?.Select(genre => Clean(genre?.Name)).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        return names is { Length: > 0 } ? string.Join(',', names) : null;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed record SearchResponse(TitleResponse?[]? Results);

    private sealed record TitleResponse(long Id, string? Title, string? OriginalTitle, string? Name, string? OriginalName,
        string? ReleaseDate, string? FirstAirDate, string? Overview, GenreResponse?[]? Genres, string? PosterPath,
        string? BackdropPath);

    private sealed record EpisodeResponse(long Id, int? SeasonNumber, int? EpisodeNumber, string? Name, string? Overview,
        string? StillPath);

    private sealed record GenreResponse(string? Name);
}
