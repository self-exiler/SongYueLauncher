using System.Net.Http.Headers;
using System.Text.Json;

namespace AiDiagnostics.Tools;

/// <summary>
/// websearch：调用用户配置的 SearXNG 兼容 JSON 端点（<c>?q=...&amp;format=json</c>）。
/// 未配置端点时该工具不注册；可选 Bearer 凭据用于需要鉴权的自建搜索服务。
/// </summary>
internal sealed class WebSearchTool
{
    private const int MaxResults = 5;
    private const int MaxSnippetChars = 400;

    private readonly HttpClient _http;
    private readonly string _endpoint;
    private readonly string _apiKey;
    private readonly int _timeoutMs;

    public WebSearchTool(HttpClient http, string endpoint, string apiKey, int timeoutMs)
    {
        _http = http;
        _endpoint = endpoint;
        _apiKey = apiKey;
        _timeoutMs = Math.Max(1, timeoutMs);
    }

    public async Task<string> ExecuteAsync(string argumentsJson, CancellationToken cancellationToken)
    {
        string query;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            query = doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("query", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? string.Empty
                : string.Empty;
        }
        catch (JsonException)
        {
            return Error("工具参数不是合法 JSON");
        }

        if (string.IsNullOrWhiteSpace(query)) return Error("缺少搜索关键词 query");
        if (query.Length > 2048) return Error("搜索关键词过长");
        if (!Uri.TryCreate(_endpoint, UriKind.Absolute, out var endpoint) ||
            (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(endpoint.UserInfo))
        {
            return Error("搜索端点不是合法的 http/https 地址，请在「API 设置」中修正");
        }

        var builder = new UriBuilder(endpoint) { Fragment = string.Empty };
        var parameters = builder.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => Uri.UnescapeDataString(p.Split('=')[0]) is not ("q" or "format"));
        builder.Query = string.Join('&', parameters.Append($"q={Uri.EscapeDataString(query)}").Append("format=json"));
        using var request = new HttpRequestMessage(HttpMethod.Get, builder.Uri);
        if (!string.IsNullOrWhiteSpace(_apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeoutMs);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return Error($"搜索失败：HTTP {(int)response.StatusCode}");
        await response.Content.LoadIntoBufferAsync(256 * 1024, timeout.Token).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

        var results = new List<object>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("results", out var array) || array.ValueKind != JsonValueKind.Array)
            {
                return Error("搜索端点返回的 JSON 缺少 results 数组");
            }
            foreach (var item in array.EnumerateArray())
            {
                if (results.Count >= MaxResults) break;
                if (item.ValueKind != JsonValueKind.Object) continue;
                var title = Str(item, "title");
                var link = Str(item, "url") ?? Str(item, "link");
                if (title is { Length: > 256 }) title = title[..256] + "…";
                if (link is { Length: > 2048 }) link = null;
                var snippet = Str(item, "content") ?? Str(item, "snippet") ?? string.Empty;
                if (snippet.Length > MaxSnippetChars) snippet = snippet[..MaxSnippetChars] + "…";
                results.Add(new { title, url = link, snippet });
            }
        }
        catch (JsonException)
        {
            return Error("搜索端点返回了非 JSON 响应");
        }

        return JsonSerializer.Serialize(new { query, results });
    }

    private static string? Str(System.Text.Json.JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Error(string message) => JsonSerializer.Serialize(new { error = message });

}
