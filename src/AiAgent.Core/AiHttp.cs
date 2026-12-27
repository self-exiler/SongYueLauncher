using System.Net;
using System.Text.Json;

namespace AiDiagnostics;

/// <summary>
/// OpenAI 兼容 API 的地址归一化与错误文案折算。
/// 自研 HTTP/SSE 客户端拆除后，这两项协议约定仍由 MAF / OpenAI SDK 路径共用
/// （<see cref="Agents.AgentRuntime"/> 建 Endpoint、<see cref="Middleware.GatewayCompatChatClient"/> 折算异常）。
/// </summary>
internal static class AiHttp
{
    /// <summary>BaseUrl 归一化：去尾部斜杠、缺失时补 <c>/v1</c>，避免拼出 <c>/v1/v1/models</c>。</summary>
    internal static string BuildUrl(string baseUrl, string path)
    {
        var root = baseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(root, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new InvalidOperationException("AI BaseUrl 必须是无凭据、查询参数和片段的 http/https 地址。");
        if (!root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) root += "/v1";
        return $"{root}/{path}";
    }

    /// <summary>把 HTTP 状态与响应体折算成可读的中文失败原因。</summary>
    internal static string FormatHttpError(HttpStatusCode code, string body)
    {
        var detail = ReadErrorMessage(body) ?? FirstLine(body);
        var hint = code switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "API Key 无效或无权限",
            HttpStatusCode.NotFound => "端点路径错误（检查 BaseUrl 是否以 /v1 结尾）",
            HttpStatusCode.TooManyRequests => "请求过于频繁或额度不足",
            _ when (int)code >= 500 => "API 服务端错误",
            _ => "API 请求失败",
        };
        return $"{hint}（HTTP {(int)code}）：{detail}";
    }

    /// <summary>读取 OpenAI 风格错误体：error.message / error 字符串 / 顶层 message。</summary>
    internal static string? ReadErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String) return error.GetString();
                if (error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                {
                    return m.GetString();
                }
            }
            if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
            {
                return msg.GetString();
            }
        }
        catch (JsonException)
        {
            // 非 JSON 错误页：交给 FirstLine 截断展示
        }
        return null;
    }

    private static string FirstLine(string text)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0) return trimmed.Length > 300 ? trimmed[..300] : trimmed;
        }
        return "（无响应内容）";
    }
}