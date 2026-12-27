using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiDiagnostics.Parsing;
using AiDiagnostics.Tools;

namespace AiDiagnostics;

/// <summary>
/// 自购 OpenAI 兼容 API 的 AI 诊断客户端（SRS v3.5）：列举模型、把文本交给模型分析并流式取回回答。
/// </summary>
/// <remarks>
/// 只走标准 HTTP：<c>GET /v1/models</c> 与 <c>POST /v1/chat/completions</c>（SSE 流式），
/// <c>Authorization: Bearer</c> 鉴权；不依赖任何本机 CLI、本地网关、常驻服务或第三方 NuGet 包。
/// 库不感知业务域：人设、提示词与日志材料全部由宿主注入；联网查证走库内 function calling 工具循环。
/// </remarks>
public sealed class AiDiagnosticsClient : IDisposable
{
    private enum PostOutcome { Ok, ToolUnsupported, Failed }

    private readonly Func<AiApiOptions> _optionsFactory;
    private readonly HttpClient _http;
    private readonly HttpMessageHandler? _fetchHandler;
    private bool _disposed;

    public AiDiagnosticsClient(Func<AiApiOptions>? optionsFactory = null)
        : this(optionsFactory, new HttpClientHandler { AllowAutoRedirect = false }, null, ownsHandler: true)
    {
    }

    /// <summary>测试桩注入点：替换 HTTP 传输层，客户端契约不出网。</summary>
    internal AiDiagnosticsClient(Func<AiApiOptions>? optionsFactory, HttpMessageHandler handler)
        : this(optionsFactory, handler, handler, ownsHandler: false)
    {
    }

    private AiDiagnosticsClient(Func<AiApiOptions>? optionsFactory, HttpMessageHandler handler,
        HttpMessageHandler? fetchHandler, bool ownsHandler)
    {
        _optionsFactory = optionsFactory ?? (() => new AiApiOptions());
        _fetchHandler = fetchHandler;
        _http = new HttpClient(handler, disposeHandler: ownsHandler) { Timeout = Timeout.InfiniteTimeSpan };
    }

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

    /// <summary>列出当前 API 可用的模型。</summary>
    public async Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var options = _optionsFactory();
        if (!options.IsConfigured)
        {
            throw new InvalidOperationException("尚未配置 AI API：请点击「API 设置」填写 BaseUrl 与 API Key。");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Math.Max(1, options.ModelsTimeoutMs));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl(options.BaseUrl, "models"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            await response.Content.LoadIntoBufferAsync(1024 * 1024, timeout.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException(FormatHttpError(response.StatusCode, body));

            try
            {
                return ModelListParser.Parse(body);
            }
            catch (JsonException)
            {
                throw new InvalidOperationException($"/v1/models 返回了非 JSON 响应：{FirstLine(body)}");
            }
            catch (InvalidOperationException)
            {
                throw; // data 数组缺失等契约错误保留原文
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"读取模型超时（限时 {options.ModelsTimeoutMs / 1000} 秒）。");
        }
    }

    /// <summary>
    /// 发送提问并流式取回回答：正文片段经 <paramref name="onDelta"/>（宿主直接 Append），
    /// 工具调用与轮次状态经 <paramref name="onStatus"/>；取消时保留已流出的部分正文。
    /// </summary>
    public async Task<AiAnswer> AskAsync(
        AiRequest request,
        Action<string>? onDelta = null,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ModelId)) return new AiAnswer(false, "请先选择一个模型。");

        var options = _optionsFactory();
        if (!options.IsConfigured)
        {
            return new AiAnswer(false, "尚未配置 AI API：请点击「API 设置」填写 BaseUrl 与 API Key。");
        }

        var content = new StringBuilder();
        string? failure = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Math.Max(1, options.AnswerTimeoutMs));

        void OnContent(string chunk)
        {
            content.Append(chunk);
            onDelta?.Invoke(chunk);
        }

        try
        {
            var tools = request.UseTools && options.EnableTools ? ToolCatalog.Build(options) : [];
            var useTools = tools.Count > 0;
            using var executor = useTools ? new CompositeToolExecutor(options, _http, _fetchHandler) : null;
            var degraded = false;
            var maxRounds = Math.Clamp(options.MaxToolRounds, 1, 8);

            var messages = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = request.Agent.SystemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = request.Prompt },
            };

            var round = 0;
            while (round < maxRounds)
            {
                var body = BuildRequestBody(options, request.ModelId, messages, useTools ? tools : null);
                var roundResult = new SseRoundResult();
                onStatus?.Invoke(round == 0 ? "正在等待模型回应…" : "正在整理查证结果…");

                var outcome = await PostChatAsync(options, body, OnContent, roundResult, timeout.Token)
                    .ConfigureAwait(false);

                if (outcome == PostOutcome.ToolUnsupported && useTools && !degraded)
                {
                    // 上游不支持 tools：去掉 tools 用同一组 messages 重发本轮，整次分析不因此失败
                    degraded = true;
                    useTools = false;
                    continue;
                }
                if (outcome != PostOutcome.Ok)
                {
                    failure = roundResult.Error ?? "API 请求失败。";
                    break;
                }
                if (roundResult.ToolCalls.Count == 0) break; // 正常产出正文，结束
                if (!useTools)
                {
                    failure = "当前请求未允许联网工具，已拒绝模型返回的工具调用。";
                    break;
                }
                if (roundResult.ToolCalls.Any(call => string.IsNullOrWhiteSpace(call.Id) || string.IsNullOrWhiteSpace(call.Name)))
                {
                    failure = "API 返回了不完整的工具调用。";
                    break;
                }

                messages.Add(BuildAssistantMessage(roundResult));
                foreach (var call in roundResult.ToolCalls)
                {
                    onStatus?.Invoke($"正在调用 {call.Name} 查证资料…");
                    var result = await executor!
                        .ExecuteAsync(call.Name, call.Arguments.ToString(), timeout.Token)
                        .ConfigureAwait(false);
                    messages.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = call.Id,
                        ["content"] = result,
                    });
                }

                round++;
                if (round >= maxRounds)
                {
                    // 工具轮次用尽：禁用 tools 再收尾一次，强制模型依据已有素材给出正文
                    var finalBody = BuildRequestBody(options, request.ModelId, messages, null);
                    var finalResult = new SseRoundResult();
                    onStatus?.Invoke("工具轮次已用尽，正在整理最终回答…");
                    var finalOutcome = await PostChatAsync(options, finalBody, OnContent, finalResult, timeout.Token)
                        .ConfigureAwait(false);
                    if (finalOutcome != PostOutcome.Ok) failure = finalResult.Error ?? "API 请求失败。";
                    else if (finalResult.ToolCalls.Count > 0)
                        failure = "工具轮次已用尽，已拒绝收尾轮返回的工具调用。";
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            failure = $"分析超时（限时 {Math.Max(1, options.AnswerTimeoutMs) / 1000.0:g} 秒，包含联网查证）。";
        }
        catch (OperationCanceledException)
        {
            throw; // 用户取消交给宿主按「保留部分正文」处理
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            failure = ex.Message;
        }

        var text = content.ToString().Trim();
        if (failure is { Length: > 0 }) return new AiAnswer(false, PartialOr(failure, text));
        return text.Length > 0
            ? new AiAnswer(true, text)
            : new AiAnswer(false, "API 没有返回可解析的回答内容。请检查模型是否支持当前请求（可在「API 设置」里测试连接或更换模型）。");
    }

    /// <summary>构造 chat/completions 请求体；messages 每次深拷贝，避免 JsonNode 复用父节点报错。</summary>
    internal static string BuildRequestBody(
        AiApiOptions options, string modelId, JsonArray messages, IReadOnlyList<ToolDefinition>? tools)
    {
        var body = new JsonObject
        {
            ["model"] = modelId,
            ["messages"] = messages.DeepClone(),
            ["stream"] = true,
            ["temperature"] = options.Temperature,
        };
        if (tools is { Count: > 0 })
        {
            body["tools"] = ToolCatalog.ToJsonArray(tools);
            body["tool_choice"] = "auto";
        }
        return body.ToJsonString();
    }

    private static JsonObject BuildAssistantMessage(SseRoundResult result)
    {
        var calls = new JsonArray();
        foreach (var call in result.ToolCalls)
        {
            calls.Add(new JsonObject
            {
                ["id"] = call.Id,
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = call.Name,
                    ["arguments"] = call.Arguments.ToString(),
                },
            });
        }
        return new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = result.Content.ToString(),
            ["tool_calls"] = calls,
        };
    }

    private async Task<PostOutcome> PostChatAsync(
        AiApiOptions options,
        string bodyJson,
        Action<string> onContent,
        SseRoundResult result,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl(options.BaseUrl, "chat/completions"))
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await response.Content.LoadIntoBufferAsync(64 * 1024, cancellationToken).ConfigureAwait(false);
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            result.Error = FormatHttpError(response.StatusCode, errorBody);
            if ((int)response.StatusCode is 400 or 404 or 422 && LooksLikeToolUnsupported(errorBody))
            {
                return PostOutcome.ToolUnsupported;
            }
            return PostOutcome.Failed;
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            await ReadSseAsync(reader, result, onContent, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // 部分网关忽略 stream=true，直接回一个完整 JSON
            await response.Content.LoadIntoBufferAsync(SseParser.MaxFrameChars, cancellationToken).ConfigureAwait(false);
            var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            SseParser.ParseFrame(raw, result, onContent);
        }
        return result.Error is null ? PostOutcome.Ok : PostOutcome.Failed;
    }

    private static async Task ReadSseAsync(StreamReader reader, SseRoundResult result,
        Action<string> onContent, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        void ParseLine()
        {
            if (line.Length >= 5 && line.ToString(0, 5) == "data:")
                SseParser.ParseFrame(line.ToString(5, line.Length - 5).Trim(), result, onContent);
            line.Clear();
        }
        while (!result.Done && result.Error is null)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (count == 0) { ParseLine(); break; }
            for (var i = 0; i < count && !result.Done && result.Error is null; i++)
            {
                if (buffer[i] == '\n') ParseLine();
                else if (line.Length < SseParser.MaxFrameChars + 5) line.Append(buffer[i]);
                else result.Error = "API 响应帧过大，已停止接收。";
            }
        }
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

    private static bool LooksLikeToolUnsupported(string body) =>
        body.Contains("tool", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("function", StringComparison.OrdinalIgnoreCase);

    private static string PartialOr(string failure, string partial) =>
        partial.Length > 0 ? $"{failure}\n\n已收到的部分内容：\n{partial}" : failure;

    private static string FirstLine(string text)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0) return trimmed.Length > 300 ? trimmed[..300] : trimmed;
        }
        return "（无响应内容）";
    }

    public void Dispose()
    {
        _disposed = true;
        _http.Dispose();
    }
}
