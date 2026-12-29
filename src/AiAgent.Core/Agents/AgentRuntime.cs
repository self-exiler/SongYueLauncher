using System.ClientModel.Primitives;
using System.Text;
using AiDiagnostics.Middleware;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;

namespace AiDiagnostics.Agents;

/// <summary>
/// 基于 Microsoft Agent Framework（<c>ChatClientAgent</c> + <c>IChatClient</c> 中间件）的通用 Agent 运行时。
/// 业务模块只注入 <see cref="AgentSpec"/>，本类不感知任何领域提示词与日志/图像业务。
/// </summary>
public sealed class AgentRuntime : IDisposable
{
    private readonly Func<AiApiOptions> _optionsFactory;
    private readonly Func<AiApiOptions, IChatClient>? _chatClientFactory;
    private readonly HttpClient _httpClient;

    /// <param name="optionsFactory">每次调用重新取配置（含解密后的 Key）。</param>
    /// <param name="chatClientFactory">测试注入点：替换 IChatClient，MAF 全链路不出网。</param>
    /// <param name="transportHandler">测试注入点：替换 OpenAI SDK 的底层 HTTP 传输。</param>
    public AgentRuntime(
        Func<AiApiOptions>? optionsFactory = null,
        Func<AiApiOptions, IChatClient>? chatClientFactory = null,
        HttpMessageHandler? transportHandler = null)
    {
        _optionsFactory = optionsFactory ?? (() => new AiApiOptions());
        _chatClientFactory = chatClientFactory;
        // 传输链固定：SseCompatHandler（非流式 JSON 兜底）→ 底层 handler。
        // 沿用旧客户端策略：关闭自动重定向；不设 HttpClient.Timeout（由每次调用的取消令牌限时）。
        var inner = transportHandler ?? new HttpClientHandler { AllowAutoRedirect = false };
        _httpClient = new HttpClient(new SseCompatHandler(inner)) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>列举当前 API 可用模型（沿用既有 <c>/v1/models</c> 归一化与错误折算）。</summary>
    public async Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var options = _optionsFactory();
        if (!options.IsConfigured)
            throw new InvalidOperationException("尚未配置 AI API：请点击「API 设置」填写 BaseUrl 与 API Key。");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Math.Max(1, options.ModelsTimeoutMs));
        try
        {
            var client = CreateOpenAIClient(options);
            var models = await client.GetOpenAIModelClient()
                .GetModelsAsync(timeout.Token).ConfigureAwait(false);
            return models.Value.Select(m => new AiModel(m.Id, m.Id)).ToList();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"读取模型超时（限时 {options.ModelsTimeoutMs / 1000} 秒）。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(GatewayCompatChatClient.TranslateError(ex), ex);
        }
    }

    /// <summary>用 MAF 执行一次 Agent 运行；正文增量进 <paramref name="onDelta"/>，状态提示只进 <paramref name="onStatus"/>。</summary>
    public async Task<AgentRunResult> RunAsync(
        AgentSpec spec,
        string modelId,
        string? userPrompt = null,
        Action<string>? onDelta = null,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        var prompt = userPrompt ?? spec.ResolveUserPrompt();
        if (string.IsNullOrWhiteSpace(prompt))
            return new AgentRunResult(false, string.Empty, "缺少用户提示词。");
        return await RunAsync(spec, modelId, [new ChatMessage(ChatRole.User, prompt)],
            onDelta, onStatus, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>多模态运行入口：支持文本 + 图片 data URL 等 <see cref="ChatMessage"/> 内容片段。</summary>
    public async Task<AgentRunResult> RunAsync(
        AgentSpec spec,
        string modelId,
        IReadOnlyList<ChatMessage> messages,
        Action<string>? onDelta = null,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (messages is null || messages.Count == 0)
            return new AgentRunResult(false, string.Empty, "缺少用户提示词。");
        var options = _optionsFactory();
        if (!options.IsConfigured)
            return new AgentRunResult(false, string.Empty, "尚未配置 AI API：请点击「API 设置」填写 BaseUrl 与 API Key。");
        if (string.IsNullOrWhiteSpace(modelId))
            return new AgentRunResult(false, string.Empty, "请先选择一个模型。");

        var policy = spec.Policy;
        var timeoutMs = policy.TimeoutMs > 0 ? policy.TimeoutMs : options.AnswerTimeoutMs;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Math.Max(1, timeoutMs));

        var content = new StringBuilder();
        IChatClient? baseClient = null;
        try
        {
            baseClient = _chatClientFactory?.Invoke(options) ?? CreateChatClient(options, modelId);
            var compat = new GatewayCompatChatClient(baseClient, onStatus);
            var tools = new List<AIFunction>();
            if (policy.EnableTools)
            {
                // 内置联网工具仍受全局开关（AiApiOptions.EnableTools）约束；模块自带的只读工具只受策略开关约束。
                if (policy.IncludeBuiltInTools && options.EnableTools)
                    tools.AddRange(AgentToolPolicy.CreateBuiltInFunctions(options));
                tools.AddRange(spec.Tools);
            }
            var useTools = tools.Count > 0;
            IChatClient pipeline = compat;
            if (useTools)
            {
                pipeline = new ChatClientBuilder(compat)
                    .UseFunctionInvocation(null, f => f.MaximumIterationsPerRequest = Math.Clamp(policy.MaxToolRounds, 1, 8))
                    .Build();
            }
            var agentOptions = new ChatClientAgentOptions
            {
                Name = spec.Name,
                Description = spec.Description,
                UseProvidedChatClientAsIs = true,
                ChatOptions = new ChatOptions
                {
                    Instructions = spec.ResolveSystemPrompt(),
                    Temperature = (float)policy.Temperature,
                    Tools = tools.Count > 0 ? tools.Cast<AITool>().ToList() : null,
                    ResponseFormat = policy.JsonResponse ? ChatResponseFormat.Json : null,
                },
            };

            var agent = new ChatClientAgent(pipeline, agentOptions);
            var sawToolCall = false;
            await foreach (var update in agent.RunStreamingAsync(messages, cancellationToken: timeout.Token)
                .ConfigureAwait(false))
            {
                // 工具轮次用尽时函数调用中间件会把最后一轮的 tool_calls 原样返回（没有正文）；
                // 记录一下，好把「空回答」与「模型只要工具不答话」区分开。
                if (update.Contents.Any(c => c is FunctionCallContent)) sawToolCall = true;
                if (string.IsNullOrEmpty(update.Text)) continue;
                content.Append(update.Text);
                onDelta?.Invoke(update.Text);
            }

            var text = content.ToString().Trim();
            if (text.Length > 0) return new AgentRunResult(true, text);
            return new AgentRunResult(false, text, sawToolCall
                ? "模型连续请求工具调用但未给出最终回答，请重试或关闭联网查证。"
                : "API 没有返回可解析的回答内容。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AgentRunResult(false, content.ToString().Trim(),
                $"分析超时（限时 {Math.Max(1, timeoutMs) / 1000.0:g} 秒，包含联网查证）。");
        }
        catch (OperationCanceledException)
        {
            throw; // 用户取消交给宿主按「保留部分正文」处理
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            return new AgentRunResult(false, content.ToString().Trim(), GatewayCompatChatClient.TranslateError(ex));
        }
        catch (InvalidOperationException ex)
        {
            return new AgentRunResult(false, content.ToString().Trim(), ex.Message);
        }
        finally
        {
            (baseClient as IDisposable)?.Dispose();
        }
    }

    private OpenAIClient CreateOpenAIClient(AiApiOptions options)
    {
        var clientOptions = new OpenAIClientOptions
        {
            // 末尾带斜杠的归一化地址：SDK 以相对路径拼 /models、/chat/completions。
            Endpoint = new Uri(AiHttp.BuildUrl(options.BaseUrl, string.Empty)),
            // 超时与重试都由上层（ModelsTimeoutMs / AnswerTimeoutMs 的取消令牌）统一控制，
            // 关掉 SDK 自带的重试（避免 5xx/429 被静默重发多次）与 100 秒单次网络超时（联网查证可能更久）。
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            NetworkTimeout = Timeout.InfiniteTimeSpan,
            Transport = new HttpClientPipelineTransport(_httpClient),
        };
        return new OpenAIClient(new System.ClientModel.ApiKeyCredential(options.ApiKey), clientOptions);
    }

    private IChatClient CreateChatClient(AiApiOptions options, string modelId) =>
        CreateOpenAIClient(options).GetChatClient(modelId).AsIChatClient();

    /// <summary>释放共享的 HttpClient（含 SseCompatHandler 与底层 handler）。</summary>
    public void Dispose() => _httpClient.Dispose();
}
