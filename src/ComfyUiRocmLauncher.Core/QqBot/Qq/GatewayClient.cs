using System.Buffers;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ComfyUiRocmLauncher.Core.QqBot.Config;

namespace ComfyUiRocmLauncher.Core.QqBot.Qq;

/// <summary>
/// QQ 开放平台 WebSocket 网关客户端。
///
/// 官方没有 .NET SDK, 所以这一层是自己实现的:
///   GET /gateway 拿 wss 地址 -> op10 Hello 拿心跳间隔 -> op2 Identify(带 intents)
///   -> 周期 op1 心跳 -> 断线时带 session_id + seq 走 op6 Resume 续上, 避免丢事件。
///
/// 只处理 GROUP_AT_MESSAGE_CREATE, 也就是群内 @ 机器人的消息。
/// </summary>
public sealed class GatewayClient
{
    private const int OpDispatch = 0;
    private const int OpHeartbeat = 1;
    private const int OpIdentify = 2;
    private const int OpResume = 6;
    private const int OpReconnect = 7;
    private const int OpInvalidSession = 9;
    private const int OpHello = 10;
    private const int OpHeartbeatAck = 11;

    private readonly HttpClient _http;
    private readonly TokenProvider _tokens;
    private readonly BotSettings _settings;

    private string? _sessionId;
    private long _lastSeq = 0;
    private string? _resumeUrl;

    /// <summary>连续遇到「token 被拒」的次数, 用来区分偶发失效与凭据本身有问题。</summary>
    private int _authFailures;

    public event Func<ChatMessage, Task>? MessageReceived;
    public event Action<string>? StatusChanged;

    public GatewayClient(HttpClient http, TokenProvider tokens, BotSettings settings)
    {
        _http = http;
        _tokens = tokens;
        _settings = settings;
    }

    /// <summary>连接并持续收事件, 内部自动重连, 直到 ct 取消。</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PumpOnceAsync(ct).ConfigureAwait(false);
                attempt = 0;
                _authFailures = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (QqApiException ex) when (ex.IsAccessTokenInvalid)
            {
                // 坏 token 已在 GetGatewayUrlAsync 里作废, 下一轮 GetAsync 会重新向平台换取。
                // 前几次快速重试(自愈动作已完成, 没必要先等 30s); 若换新 token 仍被拒,
                // 说明是凭据/机器人状态的问题, 降速到常规退避并明确告警, 不再无声空转。
                _authFailures++;
                attempt++;
                var delay = _authFailures <= 3
                    ? TimeSpan.FromSeconds(2)
                    : TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(attempt, 5))));

                BotLog.Warn("gateway",
                    $"access_token 被服务端拒绝, 缓存已作废, {delay.TotalSeconds:0}s 后重新获取" +
                    $"(鉴权连续失败第 {_authFailures} 次): {ex.Message}");
                if (_authFailures == 4)
                    BotLog.Error("gateway", "连续换取新 token 仍被拒绝, 请检查 AppID / AppSecret 与开放平台机器人状态; 重试已降速");

                StatusChanged?.Invoke("鉴权失败, 正在重新获取 token");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                attempt++;
                var delay = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(attempt, 5))));
                BotLog.Warn("gateway", $"连接中断({ex.GetType().Name}: {ex.Message}), {delay.TotalSeconds:0}s 后重试 第 {attempt} 次");
                StatusChanged?.Invoke($"重连中(第 {attempt} 次)");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task PumpOnceAsync(CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct).ConfigureAwait(false);
        var url = _resumeUrl ?? await GetGatewayUrlAsync(token, ct).ConfigureAwait(false);

        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);

        BotLog.Info("gateway", $"正在连接 {url}");
        await ws.ConnectAsync(new Uri(url), ct).ConfigureAwait(false);

        var sendLock = new SemaphoreSlim(1, 1);
        Task? heartbeat = null;
        var helloReceived = new TaskCompletionSource();

        try
        {
            var buffer = new byte[64 * 1024];
            var pending = new MemoryStream();

            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    BotLog.Warn("gateway", $"服务端关闭连接: {ws.CloseStatus} {ws.CloseStatusDescription}");
                    return;
                }

                pending.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;

                var text = Encoding.UTF8.GetString(pending.GetBuffer(), 0, (int)pending.Length);
                pending.SetLength(0);

                var frame = JsonSerializer.Deserialize(text, BotJsonContext.Default.DispatchFrame);
                if (frame is null) continue;

                switch (frame.Op)
                {
                    case OpHello:
                        if (heartbeat is null)
                        {
                            var interval = frame.Data?["heartbeat_interval"]?.GetValue<int>() ?? 41250;
                            heartbeat = Task.Run(() => HeartbeatLoopAsync(ws, sendLock, interval, ct), ct);

                            if (_sessionId is not null && _lastSeq > 0)
                                await SendAsync(ws, sendLock, BuildResume(token), ct).ConfigureAwait(false);
                            else
                                await SendAsync(ws, sendLock, BuildIdentify(token), ct).ConfigureAwait(false);

                            helloReceived.TrySetResult();
                        }
                        break;

                    case OpHeartbeatAck:
                        break;

                    case OpDispatch:
                        if (frame.Seq is { } seq) _lastSeq = seq;
                        await HandleDispatchAsync(frame, ct).ConfigureAwait(false);
                        break;

                    case OpReconnect:
                        BotLog.Warn("gateway", "服务端要求重连");
                        return;

                    case OpInvalidSession:
                        BotLog.Warn("gateway", "会话失效, 丢弃 session 重新 Identify");
                        _sessionId = null;
                        _lastSeq = 0;
                        _resumeUrl = null;
                        return;
                }
            }
        }
        finally
        {
            if (heartbeat is not null)
            {
                try { await Task.WhenAny(heartbeat, Task.Delay(2000, CancellationToken.None)).ConfigureAwait(false); }
                catch { /* 心跳退出失败无所谓 */ }
            }
        }
    }

    private async Task HandleDispatchAsync(DispatchFrame frame, CancellationToken ct)
    {
        if (frame.Type == "READY")
        {
            _sessionId = frame.Data?["session_id"]?.GetValue<string>();
            _resumeUrl = frame.Data?["resume_gateway_url"]?.GetValue<string>() ?? _resumeUrl;
            var user = frame.Data?["user"]?["username"]?.GetValue<string>() ?? "?";
            BotLog.Info("gateway", $"已就绪, 机器人 {user}, session={_sessionId}");
            // 能收到 READY 就说明当前 token 是好的, 清掉之前的鉴权失败计数
            _authFailures = 0;
            StatusChanged?.Invoke("在线");
            return;
        }

        var message = frame.Type switch
        {
            "GROUP_AT_MESSAGE_CREATE" => BuildMessage(frame.Data, ChatKind.Group),
            "C2C_MESSAGE_CREATE" => BuildMessage(frame.Data, ChatKind.C2C),
            _ => null,
        };

        if (message is null) return;

        var handler = MessageReceived;
        if (handler is null) return;

        // 不阻塞接收循环, 否则心跳会被拖慢
        _ = Task.Run(async () =>
        {
            try { await handler(message).ConfigureAwait(false); }
            catch (Exception ex)
            {
                // 这里吞掉异常 == 群里完全静默。必须带上会话/消息/发送者, 否则多群并发时
                // 根本分不清是哪个群丢的、是平台没推还是回执发送失败。
                BotLog.Error("pipeline",
                    $"处理消息异常 {message.Kind}/{message.ConversationOpenId} " +
                    $"from={message.AuthorOpenId} msgId={message.MessageId}", ex);
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// 群聊的会话 id 在 d.group_openid, 单聊在 d.author.user_openid(回复也发给它)。
    /// 两个事件结构不同, 这里收口成一个 ChatMessage。
    /// </summary>
    private static ChatMessage? BuildMessage(JsonNode? data, ChatKind kind)
    {
        if (data is null) return null;

        var messageId = data["id"]?.GetValue<string>() ?? "";
        if (string.IsNullOrEmpty(messageId)) return null;

        var openId = kind == ChatKind.Group
            ? data["group_openid"]?.GetValue<string>()
            : data["author"]?["user_openid"]?.GetValue<string>();

        if (string.IsNullOrEmpty(openId)) return null;

        var authorId = kind == ChatKind.Group
            ? data["author"]?["member_openid"]?.GetValue<string>()
            : data["author"]?["user_openid"]?.GetValue<string>();

        return new ChatMessage(
            MessageId: messageId,
            Kind: kind,
            ConversationOpenId: openId,
            AuthorOpenId: authorId ?? "",
            Content: data["content"]?.GetValue<string>() ?? "",
            ReceivedAt: DateTimeOffset.UtcNow);
    }

    private async Task HeartbeatLoopAsync(ClientWebSocket ws, SemaphoreSlim sendLock, int intervalMs, CancellationToken ct)
    {
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                await Task.Delay(intervalMs, ct).ConfigureAwait(false);
                if (ws.State != WebSocketState.Open) break;

                var payload = new JsonObject { ["op"] = OpHeartbeat, ["d"] = _lastSeq };
                await SendAsync(ws, sendLock, payload, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { BotLog.Debug("gateway", $"心跳结束: {ex.Message}"); }
    }

    private async Task<string> GetGatewayUrlAsync(string token, CancellationToken ct)
    {
        var baseUrl = _settings.ResolveQqApiBase();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/gateway");
        request.Headers.Authorization = new AuthenticationHeaderValue("QQBot", token);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var api = QqApiException.FromResponse("GET", $"{baseUrl}/gateway", (int)response.StatusCode, body);
            // 关键: 服务端说这个 token 无效, 就不能让本地缓存继续认为它还有两小时有效期。
            // 作废后重连循环的下一轮 GetAsync 会重新换取 token, 而不是拿坏 token 空转到第 50 次。
            if (api.IsAccessTokenInvalid) _tokens.Invalidate(token);
            throw api;
        }

        return JsonNode.Parse(body)?["url"]?.GetValue<string>()
            ?? throw new InvalidOperationException($"网关响应缺少 url: {body}");
    }

    private JsonObject BuildIdentify(string token) => new()
    {
        ["op"] = OpIdentify,
        ["d"] = new JsonObject
        {
            ["token"] = $"QQBot {token}",
            ["intents"] = _settings.Qq.Intents,
            ["shard"] = new JsonArray(0, 1),
            ["properties"] = new JsonObject
            {
                ["$os"] = Environment.OSVersion.Platform.ToString(),
                ["$browser"] = "qqcomfybot",
                ["$device"] = "qqcomfybot",
            },
        },
    };

    private JsonObject BuildResume(string token) => new()
    {
        ["op"] = OpResume,
        ["d"] = new JsonObject
        {
            ["token"] = $"QQBot {token}",
            ["session_id"] = _sessionId!,
            ["seq"] = _lastSeq,
        },
    };

    private static async Task SendAsync(ClientWebSocket ws, SemaphoreSlim sendLock, JsonObject payload, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        await sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            sendLock.Release();
        }
    }

}

