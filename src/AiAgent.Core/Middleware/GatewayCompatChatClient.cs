using System.ClientModel;
using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AiDiagnostics.Middleware;

/// <summary>
/// 自购 OpenAI 兼容网关的兼容中间件：统一中文错误折算、上游不支持 tools 的自动降级、
/// 以及正文/状态分流所需的状态回调。状态文本绝不写进回答正文。
/// </summary>
public sealed class GatewayCompatChatClient : DelegatingChatClient
{
    private readonly Action<string>? _onStatus;

    public GatewayCompatChatClient(IChatClient innerClient, Action<string>? onStatus = null)
        : base(innerClient)
    {
        _onStatus = onStatus;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        _onStatus?.Invoke("正在等待模型回应…");
        try
        {
            return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (await TryDowngradeAsync(messages, options, ex, streaming: false, cancellationToken)
                is { } fallback) return fallback;
            throw new InvalidOperationException(TranslateError(ex), ex);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // 流开始前先发一次状态；后续增量由 AgentRuntime 通过 onDelta 渲染，状态只进状态栏。
        _onStatus?.Invoke("正在等待模型回应…");
        ChatResponse? fallback = null;
        Exception? failure = null;
        IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;
        try
        {
            enumerator = base.GetStreamingResponseAsync(messages, options, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            fallback = await TryDowngradeAsync(messages, options, ex, streaming: true, cancellationToken)
                .ConfigureAwait(false);
            failure = fallback is null ? new InvalidOperationException(TranslateError(ex), ex) : null;
        }

        if (fallback is not null)
        {
            foreach (var update in fallback.ToChatResponseUpdates()) yield return update;
            yield break;
        }
        if (failure is not null) throw failure;

        var active = enumerator!;
        await using (active.ConfigureAwait(false))
        {
            while (true)
            {
                ChatResponseUpdate update;
                try
                {
                    if (!await active.MoveNextAsync().ConfigureAwait(false)) break;
                    update = active.Current;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    fallback = await TryDowngradeAsync(messages, options, ex, streaming: true, cancellationToken)
                        .ConfigureAwait(false);
                    failure = fallback is null ? new InvalidOperationException(TranslateError(ex), ex) : null;
                    break;
                }
                yield return update;
            }
        }
        if (fallback is not null)
        {
            foreach (var item in fallback.ToChatResponseUpdates()) yield return item;
        }
        else if (failure is not null)
        {
            throw failure;
        }
    }

    private async Task<ChatResponse?> TryDowngradeAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options, Exception ex,
        bool streaming, CancellationToken cancellationToken)
    {
        if (options?.Tools is not { Count: > 0 }) return null;
        if (!LooksLikeToolUnsupported(ex)) return null;

        _onStatus?.Invoke("上游不支持工具调用，已自动降级重试…");
        var withoutTools = options.Clone();
        withoutTools.Tools = null;
        return streaming
            ? await base.GetStreamingResponseAsync(messages, withoutTools, cancellationToken)
                .ToChatResponseAsync(cancellationToken).ConfigureAwait(false)
            : await base.GetResponseAsync(messages, withoutTools, cancellationToken).ConfigureAwait(false);
    }

    private static bool LooksLikeToolUnsupported(Exception ex)
    {
        var status = StatusCodeOf(ex);
        if (status is not (400 or 404 or 422)) return false;
        var text = ex.Message;
        return text.Contains("tool", StringComparison.OrdinalIgnoreCase)
            || text.Contains("function", StringComparison.OrdinalIgnoreCase);
    }

    private static int? StatusCodeOf(Exception ex) => ex switch
    {
        ClientResultException cre => cre.Status,
        HttpRequestException hre when hre.StatusCode is { } code => (int)code,
        _ => null,
    };

    /// <summary>把 SDK / HTTP 异常折算成与既有诊断一致的可读中文原因。</summary>
    public static string TranslateError(Exception ex)
    {
        if (ex is ClientResultException cre)
            return AiDiagnosticsClient.FormatHttpError((HttpStatusCode)cre.Status, cre.Message);
        if (ex is HttpRequestException hre && hre.StatusCode is { } code)
            return AiDiagnosticsClient.FormatHttpError(code, hre.Message);
        return ex.Message;
    }
}
