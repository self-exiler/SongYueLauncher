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
    private readonly HttpMessageHandler? _transportHandler;

    /// <param name="optionsFactory">每次调用重新取配置（含解密后的 Key）。</param>
    /// <param name="chatClientFactory">测试注入点：替换 IChatClient，MAF 全链路不出网。</param>
    /// <param name="transportHandler">测试注入点：替换 OpenAI SDK 的 HTTP 传输层。</param>
    public AgentRuntime(
        Func<AiApiOptions>? optionsFactory = null,
        Func<AiApiOptions, IChatClient>? chatClientFactory = null,
        HttpMessageHandler? transportHandler = null)
    {
        _optionsFactory = optionsFactory ?? (() => new AiApiOptions());
        _chatClientFactory = chatClientFactory;
        _transportHandler = transportHandler;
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
            var useTools = policy.EnableTools && options.EnableTools;
            IChatClient pipeline = compat;
            if (useTools)
            {
                pipeline = new ChatClientBuilder(compat)
                    .UseFunctionInvocation(null, f => f.MaximumIterationsPerRequest = Math.Clamp(policy.MaxToolRounds, 1, 8))
                    .Build();
            }

            var tools = useTools
                ? AgentToolPolicy.CreateBuiltInFunctions(options).Concat(spec.Tools).ToList()
                : [];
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
            await foreach (var update in agent.RunStreamingAsync(messages, cancellationToken: timeout.Token)
                .ConfigureAwait(false))
            {
                if (string.IsNullOrEmpty(update.Text)) continue;
                content.Append(update.Text);
                onDelta?.Invoke(update.Text);
            }

            var text = content.ToString().Trim();
            return text.Length > 0
                ? new AgentRunResult(true, text)
                : new AgentRunResult(false, text, "API 没有返回可解析的回答内容。");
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
            Endpoint = new Uri(AiDiagnosticsClient.BuildUrl(options.BaseUrl, string.Empty)),
        };
        if (_transportHandler is not null)
            clientOptions.Transport = new HttpClientPipelineTransport(new HttpClient(_transportHandler));
        return new OpenAIClient(new System.ClientModel.ApiKeyCredential(options.ApiKey), clientOptions);
    }

    private IChatClient CreateChatClient(AiApiOptions options, string modelId) =>
        CreateOpenAIClient(options).GetChatClient(modelId).AsIChatClient();

    /// <summary>运行期客户端按请求创建并随请求释放，本类不持有长连接资源。</summary>
    public void Dispose()
    {
    }
}
