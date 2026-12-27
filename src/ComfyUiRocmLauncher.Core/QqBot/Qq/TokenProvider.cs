using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ComfyUiRocmLauncher.Core.QqBot.Config;

namespace ComfyUiRocmLauncher.Core.QqBot.Qq;

/// <summary>
/// AppAccessToken 的获取与续期。
/// 官方 expires_in 通常 7200 秒, 这里提前 60 秒刷新, 并且用信号量防止并发风暴
/// (群聊里同时来几条 @ 消息时, 不能让它们各自去换一次 token)。
///
/// 服务端可能因为密钥轮换、平台侧主动作废等原因提前拒绝 token(401 / code 11244),
/// 而本地时间戳此时还没到 _expiresAt。所以必须允许调用方显式作废缓存, 否则
/// 重连循环会一直复用同一个坏 token, 直到本地两小时到期或人工重启才自愈。
/// </summary>
public sealed class TokenProvider
{
    private const string TokenEndpoint = "https://bots.qq.com/app/getAppAccessToken";
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(60);
    private const int FallbackExpiresInSeconds = 7200;

    private readonly HttpClient _http;
    private readonly QqSettings _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>保护 _token / _expiresAt 的读写, Invalidate 与 GetAsync 共用同一把锁。</summary>
    private readonly object _sync = new();

    private string? _token;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    public TokenProvider(HttpClient http, QqSettings settings)
    {
        _http = http;
        _settings = settings;
    }

    public async Task<string> GetAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            if (_token is not null && DateTimeOffset.UtcNow < _expiresAt)
                return _token;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                if (_token is not null && DateTimeOffset.UtcNow < _expiresAt)
                    return _token;
            }

            if (string.IsNullOrWhiteSpace(_settings.AppId) || string.IsNullOrWhiteSpace(_settings.AppSecret))
                throw new InvalidOperationException("AppID / AppSecret 未配置。请填 config/appsettings.Local.json 或设置 QQBOT_APPID / QQBOT_APPSECRET。");

            var payload = new JsonObject
            {
                ["appId"] = _settings.AppId,
                ["clientSecret"] = _settings.AppSecret,
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
            {
                Content = new StringContent(payload.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
            };

            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"获取 access_token 失败 HTTP {(int)response.StatusCode}: {body}");

            var node = JsonNode.Parse(body)?.AsObject()
                ?? throw new InvalidOperationException("获取 access_token 响应不是 JSON 对象");

            // 业务失败也可能套在 HTTP 200 里: {"code":100016,"message":"invalid appid or secret"}
            var code = ReadInt(node["code"]);
            if (code is > 0)
                throw new InvalidOperationException($"获取 access_token 失败: code={code} {ReadString(node["message"]) ?? "无错误信息"}");

            var token = ReadString(node["access_token"]);
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("获取 access_token 响应缺少 access_token");

            // 官方示例里 expires_in 是字符串 "7200"。老写法 TryGetValue<int> 对它返回 false,
            // 于是无论平台实际下发多少秒都默默按 7200 缓存。这里把数字/字符串都吃下,
            // 并把真实值打到日志, 便于发现平台缩短有效期的情况。
            var expiresInSeconds = ParseExpiresIn(node["expires_in"]);

            lock (_sync)
            {
                _token = token;
                _expiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds) - RefreshMargin;
            }

            BotLog.Info("token", $"access_token 已刷新, 有效期 {expiresInSeconds}s");
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 服务端明确判定某个 token 无效时调用。只丢弃「被拒的那一个」:
    /// 并发场景下 A 请求迟到的 401 不能把 B 刚换到的新 token 一起清掉。
    /// 作废后下一次 GetAsync 会重新向平台换取 token。
    /// </summary>
    public void Invalidate(string rejectedToken)
    {
        if (string.IsNullOrEmpty(rejectedToken)) return;

        lock (_sync)
        {
            if (!string.Equals(_token, rejectedToken, StringComparison.Ordinal)) return;
            _token = null;
            _expiresAt = DateTimeOffset.MinValue;
            BotLog.Info("token", "已作废被服务端拒绝的 access_token, 下次调用将重新获取");
        }
    }

    private static int ParseExpiresIn(JsonNode? value)
    {
        if (ReadInt(value) is { } seconds && seconds > 0)
            return seconds;

        BotLog.Warn("token", $"expires_in 缺失或无法解析, 按 {FallbackExpiresInSeconds}s 兜底");
        return FallbackExpiresInSeconds;
    }

    /// <summary>兼容数字、字符串以及 long 形式的数值, 取不到返回 null。</summary>
    private static int? ReadInt(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var parsed)) return parsed;
        if (v.TryGetValue<long>(out var l) && l is > 0 and <= int.MaxValue) return (int)l;
        return null;
    }

    private static string? ReadString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

internal sealed class DispatchFrame
{
    [JsonPropertyName("op")] public int Op { get; set; }
    [JsonPropertyName("s")] public long? Seq { get; set; }
    [JsonPropertyName("t")] public string? Type { get; set; }
    [JsonPropertyName("d")] public JsonNode? Data { get; set; }
}
