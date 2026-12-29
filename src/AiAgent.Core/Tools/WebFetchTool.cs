using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace AiDiagnostics.Tools;

/// <summary>
/// webfetch：抓取公开 http/https 页面并提取纯文本（SRS v3.5 FR-5.12）。
/// 日志与模型生成的 URL 都不可信：逐跳验证 URL，DNS 解析后只连接已验证的公网 IP，
/// 禁用系统代理与自动重定向，防止私网访问、重定向绕过和 DNS 重绑定。
/// </summary>
internal sealed class WebFetchTool : IDisposable
{
    private const int MaxResponseBytes = 64 * 1024;
    private const int MaxTextChars = 8 * 1024;
    private const int MaxRedirects = 5;

    private readonly HttpClient _http;
    private readonly int _timeoutMs;

    public WebFetchTool(int timeoutMs, HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? CreateHandler(), disposeHandler: handler is null)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _timeoutMs = Math.Max(1, timeoutMs);
    }

    public async Task<string> ExecuteAsync(string argumentsJson, CancellationToken cancellationToken)
    {
        string url;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            url = doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("url", out var v) && v.ValueKind == JsonValueKind.String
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
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                if (!IsAllowedUrl(uri.AbsoluteUri, out uri, out reason)) return Error(reason);
                using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (response.Headers.Location is not { } location) return Error("重定向缺少目标地址");
                    uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                    continue;
                }
                if (!response.IsSuccessStatusCode) return Error($"抓取失败：HTTP {(int)response.StatusCode}");

                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                var buffer = new byte[MaxResponseBytes + 1];
                var total = 0;
                while (total < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(total), timeout.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                }

                var truncated = total > MaxResponseBytes;
                var count = Math.Min(total, MaxResponseBytes);
                var chars = new char[Encoding.UTF8.GetMaxCharCount(count)];
                // 一次性解码，避免跨 Read 边界的 UTF-8 字符被破坏；截断时不冲刷未完成的字符。
                var charCount = Encoding.UTF8.GetDecoder().GetChars(buffer, 0, count, chars, 0, flush: !truncated);
                var text = ToPlainText(new string(chars, 0, charCount));
                if (text.Length > MaxTextChars) { text = text[..MaxTextChars]; truncated = true; }
                if (truncated) text += "\n（内容已截断）";
                return JsonSerializer.Serialize(new { url = uri.AbsoluteUri, text });
            }
            return Error("重定向次数过多");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Error("抓取超时");
        }
    }

    /// <summary>URL 首层检查；实际 DNS 地址在 ConnectCallback 内验证并固定连接。</summary>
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

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            reason = "不允许 URL 携带用户名或密码";
            return false;
        }
        var host = parsed.IdnHost.Trim('[', ']').TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase) ||
            (!host.Contains('.') && !IPAddress.TryParse(host, out _)))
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

    internal static bool IsForbiddenAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) return IsForbiddenAddress(ip.MapToIPv4());
        if (IPAddress.IsLoopback(ip)) return true;
        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // 只放行全球单播 2000::/3；排除范围 ID、Teredo/6to4 与文档地址。
            return ip.ScopeId != 0 || (bytes[0] & 0xE0) != 0x20 ||
                (bytes[0] == 0x20 && bytes[1] == 0x02) ||
                (bytes[0] == 0x20 && bytes[1] == 0x01 &&
                    (bytes[2] < 2 || (bytes[2] == 0x0D && bytes[3] == 0xB8)));
        }

        var a = bytes[0];
        var b = bytes[1];
        return a == 0 || a == 10 || a == 127 || a >= 224 ||
               (a == 100 && b is >= 64 and <= 127) ||   // CGNAT
               (a == 169 && b == 254) ||                // 链路本地 / 云元数据
               (a == 172 && b is >= 16 and <= 31) ||
               (a == 192 && b == 168) ||
               (a == 192 && b == 0 && bytes[2] == 0) ||
               (a == 192 && b == 0 && bytes[2] == 2) ||
               (a == 192 && b == 88 && bytes[2] == 99) ||
               (a == 198 && b == 51 && bytes[2] == 100) ||
               (a == 203 && b == 0 && bytes[2] == 113) ||
               (a == 198 && b is 18 or 19);
    }

    internal static SocketsHttpHandler CreateHandler(
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? connect = null) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = async (context, cancellationToken) =>
        {
            var host = context.DnsEndPoint.Host.Trim('[', ']').TrimEnd('.');
            var addresses = IPAddress.TryParse(host, out var literal) ? [literal]
                : await (resolve is null ? Dns.GetHostAddressesAsync(host, cancellationToken)
                    : resolve(host, cancellationToken)).ConfigureAwait(false);
            // 任一解析结果为私网即拒绝，不允许回落到另一结果掩盖混合 DNS 响应。
            if (addresses.Length == 0 || addresses.Any(IsForbiddenAddress))
                throw new HttpRequestException("DNS 解析包含非公网地址，已拒绝访问。");

            SocketException? lastError = null;
            foreach (var address in addresses)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var endpoint = new IPEndPoint(address, context.DnsEndPoint.Port);
                try
                {
                    return await (connect is null ? ConnectSocketAsync(endpoint, cancellationToken)
                        : connect(endpoint, cancellationToken)).ConfigureAwait(false);
                }
                catch (SocketException ex) { lastError = ex; }
            }
            throw new HttpRequestException("无法连接公网地址。", lastError);
        },
    };

    private static async ValueTask<Stream> ConnectSocketAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static readonly HashSet<string> BlockElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "br", "dd", "div", "dl", "dt", "fieldset",
        "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header",
        "hr", "li", "main", "nav", "ol", "p", "pre", "section", "table", "tbody", "td", "tfoot",
        "th", "thead", "tr", "ul",
    };

    private static readonly HtmlParser HtmlParser = new(new HtmlParserOptions
    {
        IsScripting = false,
        IsEmbedded = false,
    });

    private static string ToPlainText(string html)
    {
        var document = HtmlParser.ParseDocument(html);
        foreach (var node in document.QuerySelectorAll("script, style, noscript").ToArray())
            node.Remove();

        // TextContent 会把相邻块元素直接粘连；按块边界补空格后再压缩空白，保持可读文本。
        var text = new StringBuilder();
        AppendVisibleText(document.Body ?? document.DocumentElement, text);
        return Regex.Replace(text.ToString(), @"\s+", " ").Trim();
    }

    private static void AppendVisibleText(INode? node, StringBuilder builder)
    {
        if (node is null) return;
        if (node.NodeType == NodeType.Text)
        {
            builder.Append(node.TextContent);
            return;
        }

        var isBlock = node is IElement element && BlockElements.Contains(element.LocalName);
        if (isBlock) builder.Append(' ');
        foreach (var child in node.ChildNodes) AppendVisibleText(child, builder);
        if (isBlock) builder.Append(' ');
    }

    private static string Error(string message) => JsonSerializer.Serialize(new { error = message });

    public void Dispose() => _http.Dispose();
}
