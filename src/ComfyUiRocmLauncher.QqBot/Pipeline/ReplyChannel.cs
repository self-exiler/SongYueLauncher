using ComfyUiRocmLauncher.QqBot.Comfy;
using ComfyUiRocmLauncher.QqBot.Config;
using ComfyUiRocmLauncher.QqBot.Qq;
using Polly;
using Polly.Retry;

namespace ComfyUiRocmLauncher.QqBot.Pipeline;

public interface IReplyChannel
{
    Task SendTextAsync(MessageTarget target, string text, CancellationToken ct);
    Task SendImageAsync(MessageTarget target, ComfyImage image, CancellationToken ct);
}

/// <summary>
/// 图片被平台内容审核拦下(40034006)。
///
/// 这条路和"发送失败"要分开: 上传能过、发送这一步才审, 说明是画面内容的问题,
/// 重发同一张图不会有任何不同结果; 而且这不是程序缺陷, 不该走"生成失败"分支。
/// </summary>
public sealed class MediaRejectedException(string filePath, QqApiException api)
    : InvalidOperationException($"图片被平台内容审核拦下: {Path.GetFileName(filePath)}", api)
{
    public string FilePath { get; } = filePath;
    public QqApiException Api { get; } = api;
}

/// <summary>
/// 真链路: 走 QQ 开放平台 REST。
///
/// 所有发送前都检查被动回复窗口(群 5 分钟 / 单聊 60 分钟) —— 一旦超时, 带 msg_id 的回复
/// 会直接失败, 这时候报错只会污染日志, 不如干净地记一笔然后放弃。
/// </summary>
public sealed class QqReplyChannel : IReplyChannel
{
    private readonly ChatApi _api;
    private readonly PipelineSettings _pipeline;

    public QqReplyChannel(ChatApi api, PipelineSettings pipeline)
    {
        _api = api;
        _pipeline = pipeline;
    }

    public async Task SendTextAsync(MessageTarget target, string text, CancellationToken ct)
    {
        if (!WithinWindow(target, out var age))
        {
            BotLog.Error("reply", $"文本回复超窗被丢弃: 会话={target.ConversationOpenId} " +
                              $"msgId={target.MessageId} age={age:0}s > {WindowFor(target.Kind)}s");
            return;
        }

        // seq 只取一次: 重试时必须是同一个 msg_seq, 否则同 msg_id 下会冒出第二条重复回复
        var seq = target.NextSeq();
        await ExecuteWithRetryAsync(target, "文本回复", async token =>
        {
            await _api.SendTextAsync(target.Kind, target.ConversationOpenId, target.MessageId, seq, text, token)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task SendImageAsync(MessageTarget target, ComfyImage image, CancellationToken ct)
    {
        if (!WithinWindow(target, out var age))
        {
            BotLog.Error("reply", $"图片回复超窗被丢弃: 会话={target.ConversationOpenId} " +
                              $"msgId={target.MessageId} age={age:0}s, 图片留在 {image.FilePath}");
            return;
        }

        var seq = target.NextSeq();
        await ExecuteWithRetryAsync(target, "图片回复", async token =>
        {
            var fileInfo = await _api.UploadImageAsync(target.Kind, target.ConversationOpenId, image.FilePath, token)
                .ConfigureAwait(false);

            try
            {
                await _api.SendImageAsync(target.Kind, target.ConversationOpenId, target.MessageId, seq, fileInfo, token)
                    .ConfigureAwait(false);
            }
            catch (QqApiException ex) when (ex.IsMediaAuditRejected)
            {
                BotLog.Warn("reply", $"图片被内容审核拦下({ex.Code} {ex.ApiMessage}), 原图留在 {image.FilePath}");
                throw new MediaRejectedException(image.FilePath, ex);
            }

            BotLog.Info("reply", $"图片已发送({KindLabel(target.Kind)}) 会话={target.ConversationOpenId}");
        }, ct).ConfigureAwait(false);
    }

    /// <summary>多群并发时最容易撞代理 502 / 平台频控，一次 800ms 退避通常就能救回。</summary>
    /// <remarks>
    /// 策略本身与具体会话无关，所以只构建一次并静态复用（Polly pipeline 线程安全）；
    /// 每次发送只在 <see cref="ResilienceContext"/> 上带重试日志要用的会话与动作名。
    /// </remarks>
    private static readonly ResiliencePropertyKey<string> RetryLabelKey = new("reply-label");
    private static readonly ResiliencePropertyKey<string> RetryConversationKey = new("reply-conversation");

    private static readonly ResiliencePipeline RetryPipeline = new ResiliencePipelineBuilder()
        .AddRetry(new RetryStrategyOptions
        {
            MaxRetryAttempts = 1,
            Delay = TimeSpan.FromMilliseconds(800),
            BackoffType = DelayBackoffType.Constant,
            UseJitter = false,
            ShouldHandle = args => ValueTask.FromResult(
                args.Outcome.Exception is { } ex &&
                !args.Context.CancellationToken.IsCancellationRequested &&
                IsTransient(ex)),
            OnRetry = args =>
            {
                var label = args.Context.Properties.GetValue(RetryLabelKey, "回复");
                var conversation = args.Context.Properties.GetValue(RetryConversationKey, string.Empty);
                BotLog.Warn("reply",
                    $"{label}失败, 800ms 后重试一次: 会话={conversation} {Brief(args.Outcome.Exception!)}");
                return ValueTask.CompletedTask;
            },
        })
        .Build();

    private static async Task ExecuteWithRetryAsync(
        MessageTarget target,
        string label,
        Func<CancellationToken, ValueTask> action,
        CancellationToken ct)
    {
        // 带 context 的重载从 ResilienceContext 取取消令牌，所以 context 必须先带上 ct。
        var context = ResilienceContextPool.Shared.Get(ct);
        context.Properties.Set(RetryLabelKey, label);
        context.Properties.Set(RetryConversationKey, target.ConversationOpenId);
        try
        {
            await RetryPipeline.ExecuteAsync<CancellationToken>(
                async (ResilienceContext ctx, CancellationToken token) => await action(token).ConfigureAwait(false),
                context, ct).ConfigureAwait(false);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    /// <summary>只重试"再来一次可能就好"的错误。审核拒绝/去重/窗口过期重试只会更糟。</summary>
    private static bool IsTransient(Exception ex) => ex switch
    {
        HttpRequestException => true,          // 代理 502 / 隧道失败
        TimeoutException => true,
        TaskCanceledException => true,         // HttpClient 超时
        // 401/11244 已经在 ChatApi 里把坏 token 作废了, 重试一次就能用新 token 发出去
        QqApiException api => api.IsAccessTokenInvalid
                              || api.HttpStatus >= 500
                              || api.Code is 100017 or 40023001 or QqApiException.MediaTransferFailed,
        _ => false,
    };

    private static string Brief(Exception ex)
    {
        var s = $"{ex.GetType().Name}: {ex.Message}";
        return s.Length > 160 ? s[..160] + "…" : s;
    }

    private int WindowFor(ChatKind kind) =>
        kind == ChatKind.Group ? _pipeline.PassiveWindowSeconds : _pipeline.DirectWindowSeconds;

    private bool WithinWindow(MessageTarget target, out double age)
    {
        age = target.AgeSeconds;
        return age <= WindowFor(target.Kind);
    }

    internal static string KindLabel(ChatKind kind) => kind == ChatKind.Group ? "群聊" : "单聊";
}

/// <summary>
/// 回调回复通道：本地模拟测试把文字与产物图片路径交给调用方（UI / 日志），不连 QQ 也不写控制台。
/// </summary>
public sealed class CallbackReplyChannel(
    Func<MessageTarget, string, CancellationToken, Task> sendText,
    Func<MessageTarget, ComfyImage, CancellationToken, Task> sendImage) : IReplyChannel
{
    public Task SendTextAsync(MessageTarget target, string text, CancellationToken ct) =>
        sendText(target, text, ct);

    public Task SendImageAsync(MessageTarget target, ComfyImage image, CancellationToken ct) =>
        sendImage(target, image, ct);
}
