using System.Net.Http.Headers;
using System.Text.Json;

namespace AiDiagnostics.Tools;

/// <summary>
/// websearch：调用用户配置的 SearXNG 兼容 JSON 端点（<c>?q=...&amp;format=json</c>）。
/// 未配置端点时该工具不注册；可选 Bearer 凭据用于需要鉴权的自建搜索服务。
/// </summary>
internal sealed class WebSearchTool : IDisposable
{
    private const int MaxResults = 5;
    private const int MaxSnippetChars = 400;

    private readonly HttpClient _http;
    private readonly string _endpoint;
    private readonly string _apiKey;

    public WebSearchTool(HttpMessageHandler handler, string endpoint, string apiKey)
    {
        _http = new HttpClient(handler, disposeHandler: false);
        _endpoint = endpoint;
        _apiKey = apiKey;
    }

    public async Task<string> ExecuteAsync(string argumentsJson, CancellationToken cancellationToken)
    {
        string query;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            query = doc.RootElement.TryGetProperty("query", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? string.Empty
                : string.Empty;
        }
        catch (JsonException)
        {
            return Error("工具参数不是合法 JSON");
        }

        if (string.IsNullOrWhiteSpace(query)) return Error("缺少搜索关键词 query");
        if (!Uri.TryCreate(_endpoint, UriKind.Absolute, out var endpoint) ||
            (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
        {
            return Error("搜索端点不是合法的 http/https 地址，请在「API 设置」中修正");
        }

        var sep = _endpoint.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var url = $"{_endpoint}{sep}q={Uri.EscapeDataString(query)}&format=json";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(_apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        }

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return Error($"搜索失败：HTTP {(int)response.StatusCode}");
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        var results = new List<object>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var array) || array.ValueKind != JsonValueKind.Array)
            {
                return Error("搜索端点返回的 JSON 缺少 results 数组");
            }
            foreach (var item in array.EnumerateArray())
            {
                if (results.Count >= MaxResults) break;
                var title = Str(item, "title");
                var link = Str(item, "url") ?? Str(item, "link");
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
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Error(string message) => JsonSerializer.Serialize(new { error = message });

    public void Dispose() => _http.Dispose();
}
