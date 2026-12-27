using System.Net;
using System.Text;
using System.Text.Json;
using AiDiagnostics.Agents;
using Microsoft.Extensions.AI;

namespace AiDiagnostics.Test;

/// <summary>
/// 真实 OpenAI SDK + MAF 链路测试：只替换 SDK 的 HTTP 传输层（<see cref="HttpMessageHandler"/>），不出网。
/// 覆盖原自研客户端的契约：/v1 归一化、Bearer、SSE 流式正文、tools 降级、中文错误折算、工具循环与超时。
/// </summary>
public class AgentRuntimeSdkTests
{
    private static readonly AiApiOptions Options = new()
    {
        BaseUrl = "https://api.example.com/v1",
        ApiKey = "sk-test",
        EnableTools = true,
        ModelsTimeoutMs = 5_000,
        AnswerTimeoutMs = 5_000,
    };

    private static AgentSpec Spec(bool enableTools, int maxToolRounds = 2, IReadOnlyList<AIFunction>? tools = null, string? prompt = "请打招呼") => new()
    {
        Id = "test-agent",
        Name = "Test Agent",
        SystemPrompt = "你是只读测试助手。",
        UserPrompt = prompt,
        Policy = new AgentExecutionPolicy { Temperature = 0.1, EnableTools = enableTools, MaxToolRounds = maxToolRounds },
        Tools = tools ?? [],
    };

    [Fact]
    public async Task ListModels_UsesNormalizedEndpointAndBearer_AndParsesIds()
    {
        using var handler = new SdkStubHandler((_, _) => Json(HttpStatusCode.OK, ModelsJson));
        using var runtime = new AgentRuntime(() => Options, transportHandler: handler);

        var models = await runtime.ListModelsAsync();

        Assert.Equal(["model-a", "model-b"], models.Select(m => m.ModelId));
        Assert.Equal(["model-a", "model-b"], models.Select(m => m.DisplayName));
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.example.com/v1/models", request.Url);
        Assert.Equal("Bearer sk-test", request.Authorization);
        Assert.Equal("GET", request.Method);
    }

    [Theory]
    [InlineData("https://api.example.com")]
    [InlineData("https://api.example.com/")]
    public async Task ListModels_AppendsV1WhenBaseUrlHasNoVersion(string baseUrl)
    {
        using var handler = new SdkStubHandler((_, _) => Json(HttpStatusCode.OK, ModelsJson));
        using var runtime = new AgentRuntime(() => Options with { BaseUrl = baseUrl }, transportHandler: handler);

        await runtime.ListModelsAsync();

        Assert.Equal("https://api.example.com/v1/models", Assert.Single(handler.Requests).Url);
    }

    [Fact]
    public async Task ListModels_NotConfigured_FailsFastWithoutRequest()
    {
        using var handler = new SdkStubHandler((_, _) => throw new InvalidOperationException("不应发起请求"));
        using var runtime = new AgentRuntime(() => new AiApiOptions(), transportHandler: handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ListModelsAsync());
        Assert.Contains("尚未配置 AI API", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ListModels_401_ReportsReadableMessage_WithoutSdkRetry()
    {
        using var handler = new SdkStubHandler((_, _) => Json(HttpStatusCode.Unauthorized,
            """{"error":{"message":"invalid api key","type":"invalid_request_error","code":"invalid_api_key"}}"""));
        using var runtime = new AgentRuntime(() => Options, transportHandler: handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ListModelsAsync());

        Assert.Contains("API Key 无效或无权限（HTTP 401）", ex.Message);
        Assert.Contains("invalid api key", ex.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RunAsync_StreamsSseContent_AndSendsExpectedChatRequest()
    {
        var sse = Sse(
            ContentChunk("你好"),
            ContentChunk("，世界"),
            FinishChunk("stop"));
        using var handler = new SdkStubHandler((_, _) => SseResponse(sse));
        using var runtime = new AgentRuntime(() => Options, transportHandler: handler);
        var deltas = new List<string>();
        var statuses = new List<string>();

        var result = await runtime.RunAsync(Spec(enableTools: false), "model-x", onDelta: deltas.Add, onStatus: statuses.Add);

        Assert.True(result.Success, result.Error);
        Assert.Equal("你好，世界", result.Text);
        Assert.Equal("你好，世界", string.Concat(deltas));
        Assert.Contains("正在等待模型回应…", statuses);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.example.com/v1/chat/completions", request.Url);
        Assert.Equal("Bearer sk-test", request.Authorization);
        Assert.Equal("POST", request.Method);
        using var body = JsonDocument.Parse(request.Body);
        var root = body.RootElement;
        Assert.Equal("model-x", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        var messages = root.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("你是只读测试助手。", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[^1].GetProperty("role").GetString());
        Assert.Equal("请打招呼", messages[^1].GetProperty("content").GetString());
        Assert.False(root.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task RunAsync_UnsupportedTools400_DegradesAndRetriesWithoutTools()
    {
        using var handler = new SdkStubHandler((_, body) => body.Contains("\"tools\"", StringComparison.Ordinal)
            ? Json(HttpStatusCode.BadRequest, """{"error":{"message":"tools is not supported by this model","type":"invalid_request_error"}}""")
            : SseResponse(Sse(ContentChunk("降级后的回答"), FinishChunk("stop"))));
        using var runtime = new AgentRuntime(() => Options, transportHandler: handler);
        var statuses = new List<string>();

        var result = await runtime.RunAsync(Spec(enableTools: true), "model-x", onStatus: statuses.Add);

        Assert.True(result.Success, result.Error);
        Assert.Equal("降级后的回答", result.Text);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("\"tools\"", handler.Requests[0].Body);
        Assert.DoesNotContain("\"tools\"", handler.Requests[1].Body);
        Assert.Contains("上游不支持工具调用，已自动降级重试…", statuses);
    }

    [Fact]
    public async Task RunAsync_Http500_ReportsUpstreamMessage_WithoutSdkRetry()
    {
        using var handler = new SdkStubHandler((_, _) => Json(HttpStatusCode.InternalServerError,
            """{"error":{"message":"upstream unavailable","type":"server_error"}}"""));
        using var runtime = new AgentRuntime(() => Options, transportHandler: handler);

        var result = await runtime.RunAsync(Spec(enableTools: false), "model-x");

        Assert.False(result.Success);
        Assert.Contains("API 服务端错误（HTTP 500）", result.Error);
        Assert.Contains("upstream unavailable", result.Error);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RunAsync_NonStreamingJsonResponse_IsHandled()
    {
        // 部分兼容网关忽略 stream:true，直接回 application/json 的完整 chat.completion。
        using var handler = new SdkStubHandler((_, _) => Json(HttpStatusCode.OK,
            """{"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"model-x","choices":[{"index":0,"message":{"role":"assistant","content":"完整回答"},"finish_reason":"stop"}]}"""));
        using var runtime = new AgentRuntime(() => Options, transportHandler: handler);

        var result = await runtime.RunAsync(Spec(enableTools: false), "model-x");

        Assert.True(result.Success, result.Error);
        Assert.Equal("完整回答", result.Text);
    }

    [Fact]
    public async Task RunAsync_EmptyStream_FailsWithReadableHint()
    {
        using var handler = new SdkStubHandler((_, _) => SseResponse("data: [DONE]\n\n"));
        using var runtime = new AgentRuntime(() => Options, transportHandler: handler);

        var result = await runtime.RunAsync(Spec(enableTools: false), "model-x");

        Assert.False(result.Success);
        Assert.Contains("没有返回可解析的回答内容", result.Error);
    }

    [Fact]
    public async Task RunAsync_ToolCall_RoundTripsThroughFunctionInvocation_AndEmitsToolStatus()
    {
        var call = 0;
        using var handler = new SdkStubHandler((_, _) => ++call == 1
            ? SseResponse(Sse(ToolCallChunk("lookup_doc", """{"url":"https://example.com"}"""), FinishChunk("tool_calls")))
            : SseResponse(Sse(ContentChunk("根据文档 DOC-BODY，结论是……"), FinishChunk("stop"))));
        using var runtime = new AgentRuntime(() => Options, transportHandler: handler);
        var deltas = new List<string>();
        var statuses = new List<string>();
        var tool = AIFunctionFactory.Create(
            (string url) => Task.FromResult($"DOC-BODY for {url}"), "lookup_doc", "查官方文档");
        var spec = Spec(enableTools: true, tools: [tool]);

        var result = await runtime.RunAsync(spec, "model-x", onDelta: deltas.Add, onStatus: statuses.Add);

        Assert.True(result.Success, result.Error);
        Assert.Equal("根据文档 DOC-BODY，结论是……", result.Text);
        Assert.Equal(["根据文档 DOC-BODY，结论是……"], deltas);
        Assert.Contains("正在调用 lookup_doc 查证资料…", statuses);
        Assert.Equal(2, handler.Requests.Count);

        using var second = JsonDocument.Parse(handler.Requests[1].Body);
        var roles = second.RootElement.GetProperty("messages").EnumerateArray()
            .Select(m => m.GetProperty("role").GetString()).ToList();
        Assert.Contains("tool", roles);
        Assert.Contains("DOC-BODY for https://example.com", handler.Requests[1].Body);
    }

    [Fact]
    public async Task RunAsync_ToolRoundsExhausted_ReportsClearError()
    {
        using var handler = new SdkStubHandler((_, body) =>
        {
            // 每次都给工具调用：中间件调用一轮后达到上限，把最后一次 tool_calls 原样返回（没有正文）。
            var toolCalls = CountOf(body, "\"role\":\"tool\"");
            return SseResponse(Sse(ToolCallChunk("lookup_doc", "{}", id: $"call_{toolCalls + 1}"), FinishChunk("tool_calls")));
        });
        using var runtime = new AgentRuntime(() => Options, transportHandler: handler);
        var tool = AIFunctionFactory.Create((string url) => Task.FromResult("x"), "lookup_doc", "查官方文档");

        var result = await runtime.RunAsync(Spec(enableTools: true, maxToolRounds: 1, tools: [tool]), "model-x");

        Assert.False(result.Success);
        Assert.Contains("未给出最终回答", result.Error);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Runtime_CanBeReusedAcrossCalls_HttpClientIsNotDisposedByChatClient()
    {
        using var handler = new SdkStubHandler((request, _) => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.OK, ModelsJson)
            : SseResponse(Sse(ContentChunk("ok"), FinishChunk("stop"))));
        using var runtime = new AgentRuntime(() => Options, transportHandler: handler);

        var first = await runtime.RunAsync(Spec(enableTools: false), "model-x");
        var second = await runtime.RunAsync(Spec(enableTools: false), "model-x");
        var models = await runtime.ListModelsAsync();

        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        Assert.Equal(2, models.Count);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task RunAsync_Timeout_IsReportedAsAnalysisTimeout()
    {
        using var handler = new HangingHandler();
        using var runtime = new AgentRuntime(() => Options with { AnswerTimeoutMs = 200 }, transportHandler: handler);

        var result = await runtime.RunAsync(Spec(enableTools: false), "model-x");

        Assert.False(result.Success);
        Assert.Contains("分析超时", result.Error);
    }

    [Fact]
    public async Task RunAsync_UserCancellation_PropagatesOperationCanceled()
    {
        using var handler = new HangingHandler();
        using var runtime = new AgentRuntime(() => Options, transportHandler: handler);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runtime.RunAsync(Spec(enableTools: false), "model-x", cancellationToken: cts.Token));
    }

    // ---------- SSE / stub 工具 ----------

    private const string ModelsJson =
        """{"object":"list","data":[{"id":"model-a","object":"model","created":1700000000,"owned_by":"test"},{"id":"model-b","object":"model","created":1700000000,"owned_by":"test"}]}""";

    private static string ContentChunk(string content) =>
        "data: " + JsonSerializer.Serialize(new
        {
            id = "chatcmpl-1",
            @object = "chat.completion.chunk",
            created = 1,
            model = "model-x",
            choices = new[] { new { index = 0, delta = new { content }, finish_reason = (string?)null } },
        }) + "\n\n";

    private static string ToolCallChunk(string name, string arguments, string id = "call_1") =>
        "data: " + JsonSerializer.Serialize(new
        {
            id = "chatcmpl-1",
            @object = "chat.completion.chunk",
            created = 1,
            model = "model-x",
            choices = new[]
            {
                new
                {
                    index = 0,
                    delta = new
                    {
                        role = "assistant",
                        tool_calls = new[]
                        {
                            new { index = 0, id, type = "function", function = new { name, arguments } },
                        },
                    },
                    finish_reason = (string?)null,
                },
            },
        }) + "\n\n";

    private static string FinishChunk(string reason) =>
        "data: " + JsonSerializer.Serialize(new
        {
            id = "chatcmpl-1",
            @object = "chat.completion.chunk",
            created = 1,
            model = "model-x",
            choices = new[] { new { index = 0, delta = new { }, finish_reason = reason } },
        }) + "\n\n";

    private static string Sse(params string[] events) => string.Concat(events) + "data: [DONE]\n\n";

    private static int CountOf(string text, string token)
    {
        var count = 0;
        for (var i = text.IndexOf(token, StringComparison.Ordinal); i >= 0; i = text.IndexOf(token, i + token.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) => new(code)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    // SSE 响应体用不可寻址的流：真实网络流也是 CanSeek=false，SDK 的 SSE 读取器按此前提工作。
    private static HttpResponseMessage SseResponse(string sse) => new(HttpStatusCode.OK)
    {
        Content = new NonSeekableContent(sse, "text/event-stream"),
    };

    private sealed class NonSeekableContent : HttpContent
    {
        private readonly byte[] _bytes;

        public NonSeekableContent(string text, string mediaType)
        {
            _bytes = Encoding.UTF8.GetBytes(text);
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_bytes, 0, _bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new NonSeekableStream(_bytes));
    }

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }

    private sealed record RecordedRequest(string Method, string Url, string? Authorization, string Body);

    private sealed class SdkStubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method.Method, request.RequestUri!.AbsoluteUri,
                request.Headers.Authorization?.ToString(), body));
            var response = respond(request, body);
            response.RequestMessage ??= request;
            return response;
        }
    }

    /// <summary>永不返回响应头，直到调用方取消（验证超时与用户取消路径）。</summary>
    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}