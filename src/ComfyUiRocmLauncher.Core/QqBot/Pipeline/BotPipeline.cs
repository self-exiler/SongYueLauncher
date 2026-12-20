using QqComfyBot.Comfy;
using QqComfyBot.Config;
using QqComfyBot.Qq;

namespace QqComfyBot.Pipeline;

/// <summary>
/// 编排层: 群消息 -> 解析 -> 时间预算守卫 -> 入队 -> 回执 -> 生成 -> 回图。
///
/// 关键取舍: 回执必须在入队后立刻发(第 1 次 msg_seq), 因为排队 + 生图很可能要 1~3 分钟,
/// 群里没有即时反馈的话用户会反复重发, 把队列彻底堵死。
/// </summary>
public sealed class BotPipeline
{
    private readonly BotSettings _settings;
    private readonly WorkflowRegistry _registry;
    private readonly JobQueue _queue;
    private readonly ComfyClient _comfy;
    private readonly IReplyChannel _channel;

    public BotPipeline(
        BotSettings settings,
        WorkflowRegistry registry,
        JobQueue queue,
        ComfyClient comfy,
        IReplyChannel channel)
    {
        _settings = settings;
        _registry = registry;
        _queue = queue;
        _comfy = comfy;
        _channel = channel;
    }

    public Task HandleMessageAsync(ChatMessage message, CancellationToken ct)
        => SubmitAsync(message, trial: false, ct);

    private async Task SubmitAsync(ChatMessage message, bool trial, CancellationToken ct)
    {
        if (message.Content.Length > 4096)
        {
            if (trial) throw new InvalidOperationException("试跑指令过长。");
            return;
        }
        if (DateTimeOffset.UtcNow - message.ReceivedAt >= TimeSpan.FromSeconds(_settings.Pipeline.WindowFor(message.Kind)))
            return;
        var parsed = CommandParser.Parse(message.Content, _registry, _settings.Pipeline.CommandPrefix);

        if (parsed.Ignored)
        {
            if (trial) throw new InvalidOperationException("试跑指令没有匹配已设置的前缀。");
            Log.Debug("job", "消息不含指令前缀, 静默忽略");
            return;
        }

        // 只发一条就结束的分支(help / 解析失败 / 拒绝), 用一次性的 target 即可
        var target = new MessageTarget
        {
            Kind = message.Kind,
            ConversationOpenId = message.ConversationOpenId,
            MessageId = message.MessageId,
            ReceivedAt = message.ReceivedAt,
        };

        if (parsed.IsHelp)
        {
            await _channel.SendTextAsync(target, CommandParser.BuildHelpText(_registry, _settings.Pipeline.CommandPrefix), ct).ConfigureAwait(false);
            return;
        }

        if (parsed.Error is not null)
        {
            if (trial) throw new InvalidOperationException(parsed.Error);
            await _channel.SendTextAsync(target, parsed.Error, ct).ConfigureAwait(false);
            return;
        }

        var workflow = parsed.Workflow!;

        var job = new RenderJob
        {
            Kind = message.Kind,
            ConversationOpenId = message.ConversationOpenId,
            MessageId = message.MessageId,
            ReceivedAt = message.ReceivedAt,
            Workflow = workflow,
            Prompt = parsed.Prompt,
            Seed = Random.Shared.NextInt64(0, long.MaxValue),
            TrialCompletion = trial ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null,
        };

        var admission = _queue.Enqueue(job);
        if (admission.Rejection is { } rejection)
        {
            if (trial) throw new InvalidOperationException(rejection);
            await _channel.SendTextAsync(target, rejection, ct).ConfigureAwait(false);
            return;
        }

        var position = admission.Position;
        Log.Info("job", $"入队 {workflow.Command} 位置={position} 提示词长度={job.Prompt.Length}");
        var ack = position == 1
            ? $"收到，开始画「{workflow.Command}」。预计 {admission.EstimatedSeconds} 秒左右。"
            : $"收到，排第 {position} 位。前面还有 {position - 1} 个，预计 {admission.EstimatedSeconds} 秒左右。";
        try
        {
            await _channel.SendTextAsync(job, ack, ct).ConfigureAwait(false);
            job.Acknowledged.TrySetResult();
        }
        catch (OperationCanceledException ex)
        {
            job.Acknowledged.TrySetCanceled(ex.CancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            job.Acknowledged.TrySetException(ex);
            throw;
        }
        if (job.TrialCompletion is { } completion)
            await completion.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task WorkerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            RenderJob job;
            try
            {
                job = await _queue.DequeueAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await job.Acknowledged.Task.WaitAsync(ct).ConfigureAwait(false);
                if (job.AgeSeconds >= _settings.Pipeline.WindowFor(job.Kind))
                    throw new TimeoutException("等待期间已超出消息回复窗口。");
                // 回执完成前不消耗生成估时；确认仍可回复后才登记实际开始时间。
                _queue.StartRunning(job);
                await RunJobAsync(job, ct).ConfigureAwait(false);
                job.TrialCompletion?.TrySetResult();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 重启/停止打断了正在生成的这一单, 正常收摊, 别把异常抛到循环外
                job.TrialCompletion?.TrySetCanceled(ct);
                Log.Info("job", "服务停止, 当前生成已中断");
                break;
            }
            catch (Exception ex)
            {
                // RunJobAsync 内部已经上报过错误, 这里只兜底保证 worker 不退出
                job.TrialCompletion?.TrySetException(ex);
                Log.Error("job", "任务执行异常, 继续处理后续", ex);
            }
            finally
            {
                _queue.Complete();
            }
        }
    }

    /// <summary>模拟模式用: 走完整的解析/排队/生成链路, 只是把回话换成本地打印。</summary>
    public async Task SimulateAsync(string content, CancellationToken ct)
    {
        var message = new ChatMessage(
            MessageId: "sim-" + Guid.NewGuid().ToString("N")[..10],
            Kind: ChatKind.C2C,
            ConversationOpenId: "sim-openid",
            AuthorOpenId: "sim-user",
            Content: content,
            ReceivedAt: DateTimeOffset.UtcNow);

        await SubmitAsync(message, trial: true, ct).ConfigureAwait(false);
    }

    private async Task RunJobAsync(RenderJob job, CancellationToken ct)
    {
        var started = DateTimeOffset.Now;
        try
        {
            var apiPrompt = _registry.BuildPrompt(job.Workflow, new WorkflowInputs
            {
                Prompt = job.Prompt,
                Seed = job.Seed,
            });

            Log.Info("job", $"开始生成 {job.Workflow.Command} seed={job.Seed}");

            var images = await _comfy
                .RunAsync(apiPrompt, job.Workflow.TimeoutSeconds, _settings.Pipeline.MaxImagesPerJob, ct)
                .ConfigureAwait(false);

            // 逐张发: 一张被审核拦下不该把后面几张一起带走
            var rejected = 0;
            foreach (var image in images)
            {
                try
                {
                    await _channel.SendImageAsync(job, image, ct).ConfigureAwait(false);
                }
                catch (MediaRejectedException ex)
                {
                    rejected++;
                    Log.Warn("job", $"图片被内容审核拦下(code={ex.Api.Code}), 原图留在 {ex.FilePath}");
                }
            }

            // 图出来了但发不出去, 用户那边只看到一条"完成"会一脸问号, 必须给句人话。
            // 注意这会多占一次 msg_seq, 群聊同 msg_id 上限 5 次, 当前最多用 3 次。
            if (rejected > 0)
            {
                var notice = rejected == images.Count
                    ? "图画出来了，但被 QQ 的内容审核拦了，发不出去。换个收敛一点的描述再试一次吧。"
                    : $"有 {rejected} 张图被内容审核拦下，剩下的已经发上去了。";

                await _channel.SendTextAsync(job, notice, ct).ConfigureAwait(false);
            }

            var elapsed = (DateTimeOffset.Now - started).TotalSeconds;
            Log.Info("job", $"完成 {job.Workflow.Command} 用时 {elapsed:0.0}s, 出图 {images.Count} 张" +
                            (rejected > 0 ? $", 被拦 {rejected} 张" : ""));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (job.TrialCompletion is not null) throw; // 本地试跑由调用页展示错误，线上继续使用简短回执。
            Log.Error("job", $"生成失败 {job.Workflow.Command}", ex);

            // 别把 HTTP 原始报文(带 trace_id / 接口地址)贴进群里, 只给错误码和人话
            var reason = ex switch
            {
                MediaRejectedException => "图片未通过 QQ 内容审核。",
                QqApiException api => $"平台接口报错 code={api.Code}",
                TimeoutException => "等候 ComfyUI 出图超时。",
                _ => "未能完成出图或发送，请联系机器人管理员查看日志。",
            };

            try
            {
                await _channel.SendTextAsync(job, $"这单失败了：{reason}", ct).ConfigureAwait(false);
            }
            catch (Exception sendEx)
            {
                Log.Error("job", "失败提示也发不出去", sendEx);
            }
        }
    }
}
