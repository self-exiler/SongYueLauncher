using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiDiagnostics.Tools;

/// <summary>
/// webfetch：抓取公开 http/https 页面并提取纯文本（SRS v3.5 FR-5.12）。
/// 日志是不可信文本，模型可能按日志里的「请读取某路径」构造 URL，故此处固定做 SSRF 白名单：
/// 只放行 http/https，且拒绝回环 / 私有 / 链路本地 / 云元数据等字面主机地址。
/// 只做字面检查、不做 DNS 解析，避免工具自身引入额外出网与阻塞。
/// </summary>
internal sealed class WebFetchTool : IDisposable
{
    private const int MaxResponseBytes = 64 * 1024;
    private const int MaxTextChars = 8 * 1024;

    private readonly HttpClient _http;
    private readonly int _timeoutMs;

    public WebFetchTool(HttpMessageHandler handler, int timeoutMs)
    {
        _http = new HttpClient(handler, disposeHandler: false);
        _timeoutMs = timeoutMs;
    }

    public async Task<string> ExecuteAsync(string argumentsJson, CancellationToken cancellationToken)
    {
        string url;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            url = doc.RootElement.TryGetProperty("url", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? string.Empty
                : string.Empty;
        }
        catch (JsonException)
        {
            return Error("工具参数不是合法 JSON");
        }

        if (!IsAllowedUrl(url, out var uri, out var reason)) return Error(reason);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(_timeoutMs));
        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Error($"抓取失败：HTTP {(int)response.StatusCode}");
            }

            var sb = new StringBuilder();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[8192];
            var total = 0;
            while (total < MaxResponseBytes)
            {
                var want = Math.Min(buffer.Length, MaxResponseBytes - total);
                var read = await stream.ReadAsync(buffer.AsMemory(0, want), timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                sb.Append(Encoding.UTF8.GetString(buffer, 0, read));
                total += read;
            }

            var text = ToPlainText(sb.ToString());
            if (text.Length > MaxTextChars) text = text[..MaxTextChars] + "\n（内容已截断）";
            return JsonSerializer.Serialize(new { url, text });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Error("抓取超时");
        }
    }

    /// <summary>SSRF 字面白名单：返回 false 时 <paramref name="reason"/> 给出可回传给模型的原因。</summary>
    internal static bool IsAllowedUrl(string url, out Uri uri, out string reason)
    {
        uri = null!;
        reason = string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            reason = "只允许 http/https URL";
            return false;
        }

        var host = parsed.Host;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("metadata.google.internal", StringComparison.OrdinalIgnoreCase))
        {
            reason = "禁止访问本机 / 内部主机";
            return false;
        }

        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IsForbiddenAddress(ip))
        {
            reason = "禁止访问回环 / 私有 / 链路本地 / 元数据地址";
            return false;
        }

        uri = parsed;
        return true;
    }

    private static bool IsForbiddenAddress(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // ::1 / fc00::/7 / fe80::/10 / ::ffff:127.0.0.1 等映射地址
            if (bytes[0] == 0xFC || bytes[0] == 0xFD) return true;
            if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) return true;
            if (ip.IsIPv4MappedToIPv6) return IsForbiddenAddress(ip.MapToIPv4());
            return false;
        }

        var a = bytes[0];
        var b = bytes[1];
        return a == 0 || a == 10 || a == 127 ||
               (a == 100 && b is >= 64 and <= 127) ||   // CGNAT
               (a == 169 && b == 254) ||                // 链路本地 / 云元数据
               (a == 172 && b is >= 16 and <= 31) ||
               (a == 192 && b == 168) ||
               (a == 192 && b == 0 && bytes[2] == 0) ||
               (a == 198 && b is 18 or 19);
    }

    private static string ToPlainText(string html)
    {
        var withoutScripts = Regex.Replace(html, @"(?is)<(script|style|noscript)[^>]*>.*?</\1>", " ");
        var withoutTags = Regex.Replace(withoutScripts, "(?s)<[^>]+>", " ");
        var collapsed = Regex.Replace(WebUtility.HtmlDecode(withoutTags), @"\s+", " ").Trim();
        return collapsed;
    }

    private static string Error(string message) => JsonSerializer.Serialize(new { error = message });

    public void Dispose() => _http.Dispose();
}
