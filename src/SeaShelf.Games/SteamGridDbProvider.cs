using System.Net.Http.Headers;
using System.Text.Json;
using SeaShelf.Domain;
using SeaShelf.Games.Abstractions;

namespace SeaShelf.Games;

public sealed class SteamGridDbProvider(HttpClient client, Func<string?> getApiKey, TimeProvider clock) : ICoverProvider
{
    private const string ApiRoot = "https://www.steamgriddb.com/api/v2/";
    private const int MaximumResponseBytes = 2 * 1024 * 1024;

    public async Task<OperationResult<IReadOnlyList<CoverCandidate>>> SearchAsync(string gameName,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var key = getApiKey()?.Trim();
        if (string.IsNullOrEmpty(key) || key.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')))
            return new(OperationStatus.NotConfigured, null, "请配置有效的 SteamGridDB API Key。");
        if (string.IsNullOrWhiteSpace(gameName))
            return new(OperationStatus.NotFound, [], "请输入游戏名称。");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20), clock);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            var matches = await GetDataAsync("search/autocomplete/" + Uri.EscapeDataString(gameName.Trim()),
                key, cancellation.Token).ConfigureAwait(false);
            if (!matches.IsSuccess)
                return new(matches.Status, null, matches.Error);

            var gameId = matches.Value.EnumerateArray().Select(match => ReadId(match)).FirstOrDefault(id => id is not null);
            if (gameId is null)
                return new(OperationStatus.NotFound, [], "SteamGridDB 未找到游戏。");

            var grids = await GetDataAsync($"grids/game/{gameId}?dimensions=600x900", key, cancellation.Token)
                .ConfigureAwait(false);
            if (!grids.IsSuccess)
                return new(grids.Status, null, grids.Error);

            var covers = new List<CoverCandidate>();
            foreach (var grid in grids.Value.EnumerateArray())
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var id = ReadId(grid);
                var image = ReadUrl(grid, "url");
                if (id is not null && image is not null)
                    covers.Add(new CoverCandidate(id, ReadUrl(grid, "thumb") ?? image, image));
            }

            return covers.Count > 0 ? new(OperationStatus.Success, covers.AsReadOnly())
                : new(OperationStatus.NotFound, [], "SteamGridDB 未找到竖版封面。");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(OperationStatus.Offline, null, "SteamGridDB 请求超时。");
        }
        catch (JsonException) { return new(OperationStatus.Failed, null, "SteamGridDB 响应格式无效。"); }
        catch (IOException) { return new(OperationStatus.Failed, null, "无法读取 SteamGridDB 响应。"); }
        catch (HttpRequestException) { return new(OperationStatus.Failed, null, "SteamGridDB 请求失败。"); }
    }

    private async Task<OperationResult<JsonElement>> GetDataAsync(string path, string apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiRoot + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var result = await GameCoverHttp.SendAsync(client, request, ct).ConfigureAwait(false);
        using var response = result.Value;
        if (!result.IsSuccess || response is null)
            return new(result.Status, default, result.Error);

        var bytes = await GameCoverHttp.ReadBytesAsync(response.Content, MaximumResponseBytes, ct).ConfigureAwait(false);
        if (bytes is null)
            return new(OperationStatus.Failed, default, "SteamGridDB 响应过大。");
        using var json = JsonDocument.Parse(bytes);
        if (ReadProperty(json.RootElement, "success").ValueKind == JsonValueKind.True
            && ReadProperty(json.RootElement, "data") is { ValueKind: JsonValueKind.Array } data)
            return new(OperationStatus.Success, data.Clone());

        return new(OperationStatus.Failed, default, "SteamGridDB 返回无效数据。");
    }

    private static JsonElement ReadProperty(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

    private static string? ReadId(JsonElement element) => ReadProperty(element, "id") is
    { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var id) && id > 0 ? value.GetRawText() : null;

    private static string? ReadUrl(JsonElement element, string property) => ReadProperty(element, property) is
    { ValueKind: JsonValueKind.String } value && Uri.TryCreate(value.GetString(), UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && string.IsNullOrEmpty(uri.UserInfo) ? uri.AbsoluteUri : null;
}
