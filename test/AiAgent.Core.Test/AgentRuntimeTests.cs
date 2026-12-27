using System.Net;
using System.Runtime.CompilerServices;
using AiDiagnostics;
using AiDiagnostics.Agents;
using Microsoft.Extensions.AI;

namespace AiDiagnostics.Test;

/// <summary>
/// MAF <see cref="AgentRuntime"/> 与挂载点契约测试：用内存 IChatClient 桩覆盖全链路，不出网。
/// </summary>
public class AgentRuntimeTests
{
    private sealed class FakeChatClient : IChatClient
    {
        private readonly Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>> _handler;
        public int Calls { get; private set; }
        public ChatOptions? LastOptions { get; private set; }
        public IReadOnlyList<ChatMessage>? LastMessages { get; private set; }

        public FakeChatClient(Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>> handler)
            => _handler = handler;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastOptions = options;
            LastMessages = messages.ToList();
            return _handler(messages, options, cancellationToken);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            foreach (var update in response.ToChatResponseUpdates()) yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static AiApiOptions Configured { get; } = new()
    {
        BaseUrl = "https://api.example.com/v1",
        ApiKey = "test-key",
        AnswerTimeoutMs = 30_000,
    };

    private static AgentSpec Spec(string? userPrompt = null, AgentExecutionPolicy? policy = null) => new()
    {
        Id = "test-agent",
        Name = "Test Agent",
        SystemPrompt = "你是只读测试助手。",
        UserPrompt = userPrompt,
        Policy = policy ?? new AgentExecutionPolicy { EnableTools = false },
    };

    [Fact]
    public void AgentSpec_ResolveSystemPrompt_AppendsSkillAddendum()
    {
        var spec = Spec() with
        {
            Skills =
            [
                new AgentSkill { Id = "a", Name = "技能 A", SystemPromptAddendum = "输出 JSON。" },
                new AgentSkill { Id = "b", Name = "技能 B", SystemPromptAddendum = "不要臆测。" },
            ],
        };

        var system = spec.ResolveSystemPrompt();
        Assert.Contains("你是只读测试助手。", system);
        Assert.Contains("## 技能：技能 A", system);
        Assert.Contains("输出 JSON。", system);
        Assert.Contains("不要臆测。", system);
    }

    [Fact]
    public async Task AgentRuntime_RunAsync_StreamsDeltaAndStatus_AndInjectsInstructions()
    {
        var fake = new FakeChatClient((_, _, _) => Task.FromResult(
            new ChatResponse([new ChatMessage(ChatRole.Assistant, "你好，世界")])));
        using var runtime = new AgentRuntime(() => Configured, _ => fake);
        var deltas = new List<string>();
        var statuses = new List<string>();

        var result = await runtime.RunAsync(
            Spec("请打招呼", new AgentExecutionPolicy { Temperature = 0.7, EnableTools = false }),
            "model-x",
            onDelta: deltas.Add,
            onStatus: statuses.Add);

        Assert.True(result.Success);
        Assert.Equal("你好，世界", result.Text);
        Assert.Equal("你好，世界", string.Concat(deltas));
        Assert.Contains("正在等待模型回应…", statuses);
        Assert.Equal("你是只读测试助手。", fake.LastOptions?.Instructions);
        Assert.Equal(0.7f, fake.LastOptions?.Temperature);
        Assert.Single(fake.LastMessages!);
        Assert.Equal("请打招呼", fake.LastMessages![0].Text);
    }

    [Fact]
    public async Task AgentRuntime_RunAsync_Unconfigured_ReturnsGuidance()
    {
        using var runtime = new AgentRuntime(() => new AiApiOptions());
        var result = await runtime.RunAsync(Spec("hello"), "model-x");
        Assert.False(result.Success);
        Assert.Contains("尚未配置 AI API", result.Error);
    }

    [Fact]
    public async Task AgentRuntime_RunAsync_ToolUnsupported_DowngradesWithoutTools()
    {
        var fake = new FakeChatClient((_, options, _) =>
            options?.Tools is { Count: > 0 }
                ? throw new HttpRequestException("HTTP 400: tool unsupported", null, HttpStatusCode.BadRequest)
                : Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, "降级成功")])));
        using var runtime = new AgentRuntime(() => Configured, _ => fake);

        var result = await runtime.RunAsync(
            Spec("分析问题", new AgentExecutionPolicy { EnableTools = true }),
            "model-x");

        Assert.True(result.Success);
        Assert.Equal("降级成功", result.Text);
        Assert.Equal(2, fake.Calls);
        Assert.Null(fake.LastOptions?.Tools);
    }

    [Fact]
    public void AgentToolPolicy_BuiltInAllowlist_IsFixed()
    {
        Assert.True(AgentToolPolicy.IsAllowed("webfetch"));
        Assert.True(AgentToolPolicy.IsAllowed("websearch"));
        Assert.False(AgentToolPolicy.IsAllowed("bash"));
        Assert.False(AgentToolPolicy.IsAllowed("read_file"));

        var withoutSearch = AgentToolPolicy.CreateBuiltInFunctions(Configured);
        Assert.Single(withoutSearch);
        Assert.Equal("webfetch", withoutSearch[0].Name);

        var withSearch = AgentToolPolicy.CreateBuiltInFunctions(Configured with { SearchEndpoint = "https://search.example.com" });
        Assert.Equal(2, withSearch.Count);
    }
}
