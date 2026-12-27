using System.Net;
using System.Text;
using AiDiagnostics;
using AiLogDiagnostics;
using Microsoft.Extensions.AI;

namespace AiLogDiagnostics.Test;

/// <summary>
/// 诊断服务门面经 MAF AgentRuntime 运行的契约：成功流式、失败保留部分正文、取消透传、连接测试文案。
/// </summary>
public class DiagnosisServiceTests
{
    private static readonly AiApiOptions Options = new()
    {
        BaseUrl = "https://api.example.com/v1",
        ApiKey = "sk-test",
        EnableTools = false,
        ModelsTimeoutMs = 5_000,
        AnswerTimeoutMs = 10_000,
    };

    private static DiagnosisScanResult SampleExtraction() => new(
        [new DiagnosisGroup("RuntimeError: CUDA/HIP out of memory", DiagnosisGroupKind.PythonInterpreter, 1, 3, 5, "Traceback ...")],
        20,
        false);

    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> _stream;
        public ScriptedChatClient(Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> stream) => _stream = stream;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("诊断路径只走流式");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            _stream(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task AskAsync_Success_StreamsDeltas_AndReturnsAnswer()
    {
        var fake = new ScriptedChatClient(_ => Yield(
            new ChatResponseUpdate(ChatRole.Assistant, "根因是"),
            new ChatResponseUpdate(ChatRole.Assistant, "显存不足。")));
        using var service = new DiagnosisService(() => Options, _ => fake);
        var deltas = new List<string>();
        var statuses = new List<string>();

        var answer = await service.AskAsync(SampleExtraction(), "model-x", @"C:\pack", @"C:\pack\python.exe",
            deltas.Add, statuses.Add);

        Assert.True(answer.Success);
        Assert.Equal("根因是显存不足。", answer.Text);
        Assert.Equal("根因是显存不足。", string.Concat(deltas));
        Assert.Contains("正在等待模型回应…", statuses);
    }

    [Fact]
    public async Task AskAsync_FailureWithPartialContent_KeepsReasonAndPartialText()
    {
        var fake = new ScriptedChatClient(_ => YieldThenThrow(
            new ChatResponseUpdate(ChatRole.Assistant, "已收到的半截结论"), new InvalidOperationException("网关断开")));
        using var service = new DiagnosisService(() => Options, _ => fake);

        var answer = await service.AskAsync(SampleExtraction(), "model-x", null, null);

        Assert.False(answer.Success);
        Assert.Contains("网关断开", answer.Text);
        Assert.Contains("已收到的部分内容：", answer.Text);
        Assert.Contains("已收到的半截结论", answer.Text);
    }

    [Fact]
    public async Task AskAsync_UserCancellation_Propagates()
    {
        var fake = new ScriptedChatClient(ct => WaitForCancel(ct));
        using var service = new DiagnosisService(() => Options, _ => fake);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.AskAsync(SampleExtraction(), "model-x", null, null, cancellationToken: cts.Token));
    }

    [Fact]
    public async Task TestConnectionAsync_Success_ReportsModelCount()
    {
        using var handler = new StubHandler(_ => Json(HttpStatusCode.OK,
            """{"object":"list","data":[{"id":"m1","object":"model","created":1,"owned_by":"t"},{"id":"m2","object":"model","created":1,"owned_by":"t"}]}"""));

        var (ok, message) = await DiagnosisService.TestConnectionAsync("https://api.example.com", "sk-test", transportHandler: handler);

        Assert.True(ok);
        Assert.Contains("连接成功，共 2 个可用模型。", message);
        Assert.Equal("https://api.example.com/v1/models", Assert.Single(handler.Urls));
    }

    [Fact]
    public async Task TestConnectionAsync_Unauthorized_ReturnsReadableFailure()
    {
        using var handler = new StubHandler(_ => Json(HttpStatusCode.Unauthorized,
            """{"error":{"message":"bad key","type":"invalid_request_error"}}"""));

        var (ok, message) = await DiagnosisService.TestConnectionAsync("https://api.example.com/v1", "sk-bad", transportHandler: handler);

        Assert.False(ok);
        Assert.Contains("API Key 无效或无权限（HTTP 401）", message);
        Assert.Contains("bad key", message);
    }

    [Fact]
    public async Task ListModelsAsync_ThroughRuntime_ReturnsOptions()
    {
        using var handler = new StubHandler(_ => Json(HttpStatusCode.OK,
            """{"object":"list","data":[{"id":"m1","object":"model","created":1,"owned_by":"t"}]}"""));
        using var service = new DiagnosisService(() => Options, transportHandler: handler);

        var models = await service.ListModelsAsync();

        Assert.Equal("m1", Assert.Single(models).ModelId);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Yield(params ChatResponseUpdate[] updates)
    {
        foreach (var update in updates) yield return update;
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> YieldThenThrow(ChatResponseUpdate first, Exception error)
    {
        yield return first;
        await Task.Yield();
        throw error;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> WaitForCancel([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        yield break;
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) => new(code)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            var response = respond(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }
}