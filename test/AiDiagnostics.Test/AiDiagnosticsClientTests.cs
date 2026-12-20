using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AiDiagnostics;
using AiDiagnostics.Agents;
using AiDiagnostics.Parsing;
using AiDiagnostics.Tools;

namespace AiDiagnostics.Test;

/// <summary>
/// OpenAI 兼容 HTTP 客户端契约测试（SRS v3.5 FR-5.8/5.9/5.12）：用内存 HttpMessageHandler 桩模拟
/// /v1/models 与 chat/completions 的 SSE 流与工具循环，不出网、不拉起任何进程。
/// </summary>
public class AiDiagnosticsClientTests
{
    private readonly StubHandler _handler = new();

    private AiDiagnosticsClient CreateClient(
        string baseUrl = "https://api.example.com/v1",
        string apiKey = "sk-test",
        bool enableTools = true,
        int maxToolRounds = 2,
        int answerTimeoutMs = 30_000) =>
        new(() => new AiApiOptions
        {
            BaseUrl = baseUrl,
            ApiKey = apiKey,
            EnableTools = enableTools,
            MaxToolRounds = maxToolRounds,
            ModelsTimeoutMs = 5_000,
            AnswerTimeoutMs = answerTimeoutMs,
        }, _handler);

    private static AiAgentProfile Analyst => new()
    {
        Id = "analyst",
        Description = "Read-only analyst.",
        SystemPrompt = "只读分析日志。",
    };

    private static AiRequest Request(string modelId = "gpt-4o-mini", bool useTools = true) => new()
    {
        Prompt = "分析这段日志。",
        ModelId = modelId,
        Agent = Analyst,
        UseTools = useTools,
    };

    // ---------- GET /v1/models ----------

    [Fact]
    public async Task ListModels_ParsesOpenAiFormatAndSendsBearer()
    {
        _handler.Respond = (_, _) => Json(HttpStatusCode.OK, """{"data":[{"id":"gpt-4o-mini"},{"id":"o1"}]}""");

        var models = await CreateClient(baseUrl: "https://api.example.com/v1/").ListModelsAsync();

        Assert.Equal(2, models.Count);
        Assert.Equal("gpt-4o-mini", models[0].QualifiedId);
        Assert.Equal("o1", models[1].QualifiedId);
        var call = Assert.Single(_handler.Calls);
        Assert.Equal("https://api.example.com/v1/models", call.Url);
        Assert.Equal("sk-test", call.BearerToken);
        Assert.Equal(HttpMethod.Get, call.Method);
    }

    [Fact]
    public async Task ListModels_AppendsV1WhenMissing()
    {
        _handler.Respond = (_, _) => Json(HttpStatusCode.OK, """{"data":[]}""");

        await CreateClient(baseUrl: "https://api.example.com").ListModelsAsync();

        Assert.Equal("https://api.example.com/v1/models", Assert.Single(_handler.Calls).Url);
    }

    [Fact]
    public async Task ListModels_NotConfigured_FailsWithoutRequest()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateClient("", "").ListModelsAsync());
        Assert.Empty(_handler.Calls);
    }

    [Fact]
    public async Task ListModels_Http401_GivesReadableError()
    {
        _handler.Respond = (_, _) => Json(HttpStatusCode.Unauthorized, """{"error":{"message":"invalid api key"}}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateClient().ListModelsAsync());

        Assert.Contains("API Key 无效或无权限", ex.Message);
        Assert.Contains("invalid api key", ex.Message);
    }

    [Fact]
    public async Task ListModels_NonJson_ThrowsReadableError()
    {
        _handler.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>login</html>", Encoding.UTF8, "text/html"),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateClient().ListModelsAsync());

        Assert.Contains("非 JSON 响应", ex.Message);
    }

    // ---------- POST /v1/chat/completions（SSE 流式） ----------

    [Fact]
    public async Task AskAsync_StreamsContent_SkipsHeartbeatFrames()
    {
        _handler.Respond = (_, _) => Sse(
            ": ping",
            Data("""{"choices":[{"delta":{"content":"结论："}}]}"""),
            Data("""{"choices":[{"delta":{"content":"显存不足"}}]}"""),
            "data: [DONE]");

        var deltas = new List<string>();
        var statuses = new List<string>();
        var answer = await CreateClient().AskAsync(Request(), deltas.Add, statuses.Add);

        Assert.True(answer.Success);
        Assert.Equal("结论：显存不足", answer.Text);
        Assert.Equal("结论：显存不足", string.Concat(deltas));
        Assert.Contains("正在等待模型回应…", statuses);

        var call = Assert.Single(_handler.Calls);
        Assert.Equal("https://api.example.com/v1/chat/completions", call.Url);
        Assert.Equal("sk-test", call.BearerToken);
        using var body = JsonDocument.Parse(call.Body);
        Assert.Equal("gpt-4o-mini", body.RootElement.GetProperty("model").GetString());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal(0.1, body.RootElement.GetProperty("temperature").GetDouble(), 3);
        var messages = body.RootElement.GetProperty("messages");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("只读分析日志。", messages[0].GetProperty("content").GetString());
        Assert.Equal("分析这段日志。", messages[1].GetProperty("content").GetString());
        Assert.True(body.RootElement.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task TruncatedToolRoundCannotInvokeTools()
    {
        _handler.Respond = (_, _) => Sse(
            Data("""{"choices":[{"delta":{"content":"预告","tool_calls":[{"index":0,"id":"c","function":{"name":"webfetch","arguments":"{\"url\":\"https://example.com\"}"}}]}}]}"""));
        using var client = CreateClient();
        var answer = await client.AskAsync(Request());
        Assert.False(answer.Success);
        Assert.Contains("意外中断", answer.Text);
        Assert.Contains("预告", answer.Text);
        Assert.Single(_handler.Calls);
    }

    [Theory]
    [InlineData("length")]
    [InlineData("content_filter")]
    public async Task IncompleteFinishPreservesPartialTextEvenWithDone(string reason)
    {
        _handler.Respond = (_, _) => Sse(Data("""{"choices":[{"delta":{"content":"partial"}}]}"""),
            Data(JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = reason } } })), "data: [DONE]");
        using var client = CreateClient();
        var answer = await client.AskAsync(Request());
        Assert.False(answer.Success);
        Assert.Contains(reason, answer.Text);
        Assert.Contains("partial", answer.Text);
    }

    [Fact]
    public async Task ExplicitStopCanFinishWithoutDone()
    {
        _handler.Respond = (_, _) => Sse(Data("""{"choices":[{"delta":{"content":"OK"}}]}"""),
            Data("""{"choices":[{"finish_reason":"stop"}]}"""));
        using var client = CreateClient();
        var answer = await client.AskAsync(Request());
        Assert.True(answer.Success);
        Assert.Equal("OK", answer.Text);
    }

    [Fact]
    public async Task ToolPreambleCannotSubstituteForEmptyFinalAnswer()
    {
        _handler.Respond = (req, n) => req.RequestUri!.Host == "example.com"
            ? Json(HttpStatusCode.OK, "doc")
            : n == 0
                ? Sse(Data("""{"choices":[{"delta":{"content":"查证中","tool_calls":[{"index":0,"id":"c","function":{"name":"webfetch","arguments":"{\"url\":\"https://example.com\"}"}}]},"finish_reason":"tool_calls"}]}"""))
                : Sse("data: [DONE]");
        using var client = CreateClient(maxToolRounds: 1);
        var answer = await client.AskAsync(Request());
        Assert.False(answer.Success);
        Assert.Contains("没有返回可解析的回答内容", answer.Text);
        Assert.Contains("查证中", answer.Text);
        Assert.Equal(3, _handler.Calls.Count);
    }

    [Fact]
    public async Task AskAsync_NonStreamingJsonResponse_IsHandled()
    {
        _handler.Respond = (_, _) => Json(HttpStatusCode.OK,
            """{"choices":[{"message":{"content":"完整回答"}}]}""");

        var answer = await CreateClient().AskAsync(Request());

        Assert.True(answer.Success);
        Assert.Equal("完整回答", answer.Text);
    }

    [Fact]
    public async Task AskAsync_InStreamError_IsReportedAsFailure()
    {
        _handler.Respond = (_, _) => Sse(
            Data("""{"choices":[{"delta":{"content":"部分结论"}}]}"""),
            Data("""{"error":{"message":"quota exceeded"}}"""));

        var answer = await CreateClient().AskAsync(Request());

        Assert.False(answer.Success);
        Assert.Contains("quota exceeded", answer.Text);
        Assert.Contains("部分结论", answer.Text);
    }

    [Fact]
    public async Task AskAsync_Http500_ReportsUpstreamMessage()
    {
        _handler.Respond = (_, _) => Json(HttpStatusCode.InternalServerError,
            """{"error":{"message":"upstream unavailable"}}""");

        var answer = await CreateClient().AskAsync(Request());

        Assert.False(answer.Success);
        Assert.Contains("API 服务端错误", answer.Text);
        Assert.Contains("upstream unavailable", answer.Text);
    }

    [Fact]
    public async Task AskAsync_NoModelOrNotConfigured_FailsFast()
    {
        var noModel = await CreateClient().AskAsync(Request(string.Empty));
        var noConfig = await CreateClient(apiKey: "").AskAsync(Request());

        Assert.False(noModel.Success);
        Assert.False(noConfig.Success);
        Assert.Empty(_handler.Calls);
    }

    [Fact]
    public async Task AskAsync_EmptyStream_FailsWithReadableHint()
    {
        _handler.Respond = (_, _) => Sse("data: [DONE]");

        var answer = await CreateClient().AskAsync(Request());

        Assert.False(answer.Success);
        Assert.Contains("没有返回可解析的回答内容", answer.Text);
    }

    // ---------- function calling 工具循环（FR-5.12） ----------

    [Fact]
    public async Task AskAsync_ToolCallAccumulatesAcrossFrames_AndToolResultIsAppended()
    {
        _handler.Respond = (req, n) =>
        {
            if (req.RequestUri!.Host == "example.com")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><script>evil()</script><body>Hello &amp; docs</body></html>",
                        Encoding.UTF8, "text/html"),
                };
            }
            return n == 0
                ? Sse(
                    Data("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"webfetch","arguments":"{\"ur"}}]}}]}"""),
                    Data("""{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"l\":\"https://example.com/doc\"}"}}]}}]}"""),
                    "data: [DONE]")
                : Sse(Data("""{"choices":[{"delta":{"content":"最终结论：升级驱动"}}]}"""), "data: [DONE]");
        };

        var statuses = new List<string>();
        var answer = await CreateClient().AskAsync(Request(), null, statuses.Add);

        Assert.True(answer.Success);
        Assert.Equal("最终结论：升级驱动", answer.Text);
        Assert.Contains("正在调用 webfetch 查证资料…", statuses);
        Assert.Equal(3, _handler.Calls.Count); // 第 1 轮 chat + webfetch + 第 2 轮 chat

        var finalBody = _handler.Calls[2].Body;
        Assert.Contains("\"role\":\"tool\"", finalBody);
        Assert.Contains("call_1", finalBody);
        Assert.Contains("Hello", finalBody);            // HTML 已剥离成纯文本后作为素材进 messages
        Assert.DoesNotContain("<script>", finalBody);  // script 内容不得混进分析素材
    }

    [Fact]
    public async Task AskAsync_UnsupportedTools400_DegradesAndRetriesWithoutTools()
    {
        var n = 0;
        _handler.Respond = (_, _) => ++n == 1
            ? Json(HttpStatusCode.BadRequest, """{"error":{"message":"tools is not supported by this model"}}""")
            : Sse(Data("""{"choices":[{"delta":{"content":"降级后的回答"}}]}"""), "data: [DONE]");

        var answer = await CreateClient().AskAsync(Request());

        Assert.True(answer.Success);
        Assert.Equal("降级后的回答", answer.Text);
        Assert.Equal(2, _handler.Calls.Count);
        Assert.Contains("\"tools\"", _handler.Calls[0].Body);
        Assert.DoesNotContain("\"tools\"", _handler.Calls[1].Body);
    }

    [Fact]
    public async Task AskAsync_UnrelatedToolTextInErrorDoesNotTriggerFallback()
    {
        _handler.Respond = (_, _) => Json(HttpStatusCode.BadRequest,
            """{"error":{"message":"tool backend failed"}}""");

        var answer = await CreateClient().AskAsync(Request());

        Assert.False(answer.Success);
        Assert.Contains("tool backend failed", answer.Text);
        Assert.Single(_handler.Calls);
    }

    [Fact]
    public async Task AskAsync_ToolRoundsExhausted_ForcesFinalAnswerWithoutTools()
    {
        _handler.Respond = (req, n) => req.RequestUri!.Host == "example.com"
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body>doc</body></html>", Encoding.UTF8, "text/html"),
            }
            : n == 0
                ? Sse(Data("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","function":{"name":"webfetch","arguments":"{\"url\":\"https://example.com/doc\"}"}}]}}]}"""), "data: [DONE]")
                : Sse(Data("""{"choices":[{"delta":{"content":"收尾回答"}}]}"""), "data: [DONE]");

        var answer = await CreateClient(maxToolRounds: 1).AskAsync(Request());

        Assert.True(answer.Success);
        Assert.Equal("收尾回答", answer.Text);
        Assert.Equal(3, _handler.Calls.Count);
        Assert.DoesNotContain("\"tools\"", _handler.Calls[2].Body);
    }

    [Fact]
    public async Task AskAsync_FinalRoundRejectsFurtherToolsEvenWithPartialContent()
    {
        _handler.Respond = (req, n) => req.RequestUri!.Host == "example.com"
            ? Json(HttpStatusCode.OK, "doc")
            : n == 0
                ? Sse(Data("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","function":{"name":"webfetch","arguments":"{\"url\":\"https://example.com/doc\"}"}}]}}]}"""), "data: [DONE]")
                : Sse(Data("""{"choices":[{"delta":{"content":"部分回答","tool_calls":[{"index":0,"id":"c2","function":{"name":"webfetch","arguments":"{\"url\":\"https://example.com/again\"}"}}]}}]}"""), "data: [DONE]");

        using var client = CreateClient(maxToolRounds: 1);
        var answer = await client.AskAsync(Request());

        Assert.False(answer.Success);
        Assert.Contains("工具调用", answer.Text);
        Assert.Contains("部分回答", answer.Text);
        Assert.Equal(3, _handler.Calls.Count); // 收尾轮不得继续联网。
    }

    [Fact]
    public async Task AskAsync_ToolsDisabled_RequestBodyHasNoTools()
    {
        _handler.Respond = (_, _) => Sse(Data("""{"choices":[{"delta":{"content":"离线回答"}}]}"""), "data: [DONE]");

        var answer = await CreateClient(enableTools: false).AskAsync(Request(useTools: true));

        Assert.True(answer.Success);
        Assert.DoesNotContain("\"tools\"", Assert.Single(_handler.Calls).Body);
    }

    [Fact]
    public async Task AskAsync_UseToolsFalse_RequestBodyHasNoTools()
    {
        _handler.Respond = (_, _) => Sse(Data("""{"choices":[{"delta":{"content":"离线回答"}}]}"""), "data: [DONE]");

        await CreateClient().AskAsync(Request(useTools: false));

        Assert.DoesNotContain("\"tools\"", Assert.Single(_handler.Calls).Body);
    }

    [Fact]
    public async Task AskAsync_ToolsDisabled_DoesNotExecuteUnsolicitedToolCall()
    {
        _handler.Respond = (_, _) => Sse(Data("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c","function":{"name":"webfetch","arguments":"{\"url\":\"https://example.com\"}"}}]}}]}"""), "data: [DONE]");

        using var client = CreateClient(enableTools: false);
        var answer = await client.AskAsync(Request());

        Assert.False(answer.Success);
        Assert.Contains("未允许联网工具", answer.Text);
        Assert.Single(_handler.Calls);
    }

    [Fact]
    public async Task AskAsync_TimeoutIsSharedAcrossAllChatRounds()
    {
        _handler.AsyncRespond = async (request, _, token) =>
        {
            if (request.RequestUri!.Host == "example.com") return Json(HttpStatusCode.OK, "doc");
            await Task.Delay(180, token);
            return _handler.Calls.Count == 1
                ? Sse(Data("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c","function":{"name":"webfetch","arguments":"{\"url\":\"https://example.com\"}"}}]}}]}"""), "data: [DONE]")
                : Sse(Data("""{"choices":[{"delta":{"content":"too late"}}]}"""), "data: [DONE]");
        };
        using var client = CreateClient(answerTimeoutMs: 300);

        var answer = await client.AskAsync(Request());

        Assert.False(answer.Success);
        Assert.Contains("分析超时", answer.Text);
    }

    [Fact]
    public async Task AskAsync_TimeoutIncludesToolsAndPreservesPartialAnswer()
    {
        _handler.AsyncRespond = async (request, _, token) =>
        {
            if (request.RequestUri!.Host == "example.com") await Task.Delay(Timeout.Infinite, token);
            return Sse(Data("""{"choices":[{"delta":{"content":"partial","tool_calls":[{"index":0,"id":"c","function":{"name":"webfetch","arguments":"{\"url\":\"https://example.com\"}"}}]}}]}"""), "data: [DONE]");
        };
        using var client = CreateClient(answerTimeoutMs: 150);

        var answer = await client.AskAsync(Request());

        Assert.False(answer.Success);
        Assert.Contains("分析超时", answer.Text);
        Assert.Contains("partial", answer.Text);
    }

    [Fact]
    public async Task AskAsync_UserCancellationStillPropagates()
    {
        _handler.AsyncRespond = async (_, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return Json(HttpStatusCode.OK, "{}");
        };
        using var client = CreateClient();
        using var cancellation = new CancellationTokenSource(100);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.AskAsync(Request(), cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task Dispose_PreventsFurtherRequests()
    {
        var client = CreateClient();
        client.Dispose();
        client.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.ListModelsAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.AskAsync(Request()));
        Assert.Empty(_handler.Calls);
    }

    // ---------- 解析器 / 工具与 URL 边界 ----------

    [Fact]
    public void TruncatedFrameRetainsPreviousTextAndInvalidatesTheRound()
    {
        var result = new SseRoundResult();

        SseParser.ParseFrame("""{"choices":[{"delta":{"content":"OK"}}]}""", result);
        SseParser.ParseFrame("""{"choices":[{"delta":{"content":"BROKEN""", result);

        SseParser.ParseFrame("[DONE]", result);
        result.Validate(streaming: true);
        Assert.Equal("OK", result.Content.ToString());
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void ModelListParser_MissingData_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => ModelListParser.Parse("""{"object":"list"}"""));
    }

    [Theory]
    [InlineData("https://example.com/v1/", "models", "https://example.com/v1/models")]
    [InlineData("https://example.com", "chat/completions", "https://example.com/v1/chat/completions")]
    [InlineData("https://example.com/v1", "models", "https://example.com/v1/models")]
    public void BuildUrl_NormalizesBaseUrl(string baseUrl, string path, string expected) =>
        Assert.Equal(expected, AiDiagnosticsClient.BuildUrl(baseUrl, path));

    [Theory]
    [InlineData("http://127.0.0.1/x", false)]
    [InlineData("http://169.254.169.254/latest/meta-data", false)]
    [InlineData("http://192.168.1.1/admin", false)]
    [InlineData("http://localhost/x", false)]
    [InlineData("http://localhost./x", false)]
    [InlineData("http://node.internal./x", false)]
    [InlineData("http://[::]/x", false)]
    [InlineData("http://[ff02::1]/x", false)]
    [InlineData("http://224.0.0.1/x", false)]
    [InlineData("http://255.255.255.255/x", false)]
    [InlineData("http://user:pass@example.com/x", false)]
    [InlineData("file:///C:/secret.txt", false)]
    [InlineData("https://example.com/doc", true)]
    public void WebFetchTool_RejectsLocalAndPrivateUrls(string url, bool allowed) =>
        Assert.Equal(allowed, WebFetchTool.IsAllowedUrl(url, out _, out _));

    [Fact]
    public void FormatHttpError_404_HintsAtBaseUrl() =>
        Assert.Contains("端点路径错误", AiDiagnosticsClient.FormatHttpError(HttpStatusCode.NotFound, "not found"));

    [Fact]
    public void ReadErrorMessage_HandlesBothOpenAiShapes()
    {
        Assert.Equal("a", AiDiagnosticsClient.ReadErrorMessage("""{"error":{"message":"a"}}"""));
        Assert.Equal("b", AiDiagnosticsClient.ReadErrorMessage("""{"error":"b"}"""));
        Assert.Null(AiDiagnosticsClient.ReadErrorMessage("<html>oops</html>"));
    }

    // ---------- 内存 HTTP 桩 ----------

    private static string Data(string json) => "data: " + json;

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Sse(params string[] lines)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(string.Join("\n", lines) + "\n", Encoding.UTF8),
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return response;
    }

    /// <summary>按请求返回预设响应，并记录 method / URL / Bearer / 请求体。</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, int, HttpResponseMessage>? Respond { get; set; }
        public Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>>? AsyncRespond { get; set; }

        public List<Call> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add(new Call(
                request.Method,
                request.RequestUri!.ToString(),
                request.Headers.Authorization?.Parameter,
                body));
            if (AsyncRespond is not null) return await AsyncRespond(request, Calls.Count - 1, cancellationToken);
            return Respond?.Invoke(request, Calls.Count - 1)
                   ?? Json(HttpStatusCode.OK, """{"data":[]}""");
        }

        internal sealed record Call(HttpMethod Method, string Url, string? BearerToken, string Body);
    }
}
