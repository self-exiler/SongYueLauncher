using ComfyUiRocmLauncher.Core.QqBot.Comfy;
using ComfyUiRocmLauncher.Core.QqBot.Config;
using ComfyUiRocmLauncher.Core.QqBot.Qq;

namespace ComfyUiRocmLauncher.Core.QqBot.Pipeline;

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
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await _api.SendTextAsync(target.Kind, target.ConversationOpenId, target.MessageId, seq, text, ct)
                    .ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt == 0 && !ct.IsCancellationRequested && IsTransient(ex))
            {
                // 多群并发时最容易撞代理 502 / 平台频控, 一次短退避重试就能救回大部分
                BotLog.Warn("reply", $"文本回复失败, 800ms 后重试一次: 会话={target.ConversationOpenId} {Brief(ex)}");
                await Task.Delay(800, ct).ConfigureAwait(false);
            }
        }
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
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var fileInfo = await _api.UploadImageAsync(target.Kind, target.ConversationOpenId, image.FilePath, ct)
                    .ConfigureAwait(false);

                try
                {
                    await _api.SendImageAsync(target.Kind, target.ConversationOpenId, target.MessageId, seq, fileInfo, ct)
                        .ConfigureAwait(false);
                }
                catch (QqApiException ex) when (ex.IsMediaAuditRejected)
                {
                    BotLog.Warn("reply", $"图片被内容审核拦下({ex.Code} {ex.ApiMessage}), 原图留在 {image.FilePath}");
                    throw new MediaRejectedException(image.FilePath, ex);
                }

                BotLog.Info("reply", $"图片已发送({KindLabel(target.Kind)}) 会话={target.ConversationOpenId}");
                return;
            }
            catch (Exception ex) when (attempt == 0 && !ct.IsCancellationRequested && IsTransient(ex))
            {
                BotLog.Warn("reply", $"图片回复失败, 800ms 后重试一次: 会话={target.ConversationOpenId} {Brief(ex)}");
                await Task.Delay(800, ct).ConfigureAwait(false);
            }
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
