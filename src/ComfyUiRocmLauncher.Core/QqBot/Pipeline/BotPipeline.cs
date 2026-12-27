using ComfyUiRocmLauncher.Core.QqBot.Comfy;
using ComfyUiRocmLauncher.Core.QqBot.Config;
using ComfyUiRocmLauncher.Core.QqBot.Qq;

namespace ComfyUiRocmLauncher.Core.QqBot.Pipeline;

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

    public async Task HandleMessageAsync(ChatMessage message, CancellationToken ct)
    {
        var parsed = CommandParser.Parse(message.Content, _registry, _settings.Pipeline.CommandPrefix);

        if (parsed.Ignored)
        {
            BotLog.Debug("job", "消息不含指令前缀, 静默忽略");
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
            await _channel.SendTextAsync(target, CommandParser.BuildHelpText(_registry), ct).ConfigureAwait(false);
            return;
        }

        if (parsed.Error is not null)
        {
            await _channel.SendTextAsync(target, parsed.Error, ct).ConfigureAwait(false);
            return;
        }

        var workflow = parsed.Workflow!;

        var budgetError = CheckBudget(workflow, message.Kind);
        if (budgetError is not null)
        {
            await _channel.SendTextAsync(target, budgetError, ct).ConfigureAwait(false);
            return;
        }

        // 任务对象本身就是回执的发送目标 —— 否则回执和后续的图片/失败提示会各用一套
        // 从 0 开始的 msg_seq, 在同一个 msg_id 下撞车, 官方会直接拒发。
        var job = new RenderJob
        {
            Kind = message.Kind,
            ConversationOpenId = message.ConversationOpenId,
            MessageId = message.MessageId,
            ReceivedAt = message.ReceivedAt,
            Workflow = workflow,
            Prompt = parsed.Prompt,
            Seed = Random.Shared.NextInt64(0, long.MaxValue),
        };

        if (!_queue.TryEnqueue(job, _settings.Pipeline.MaxWaiting, out var position))
        {
            await _channel.SendTextAsync(target, "前面已经排满了，这单没接。等一分钟再发一次吧。", ct).ConfigureAwait(false);
            return;
        }
        Interlocked.Increment(ref _acceptedJobs);

        BotLog.Info("job", $"入队 {workflow.Command} 位置={position} 提示词长度={job.Prompt.Length}");

        var ack = position == 1
            ? $"收到，开始画「{workflow.Command}」。预计 {workflow.EstimatedSeconds} 秒左右。"
            : $"收到，排第 {position} 位。前面还有 {position - 1} 个，预计 {workflow.EstimatedSeconds * position} 秒左右。";

        await _channel.SendTextAsync(job, ack, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 排队前先算时间预算。这是本项目最重要的一道闸:
    /// 与其让用户等 6 分钟然后什么都收不到, 不如当场告诉他排不下。
    /// </summary>
    private string? CheckBudget(WorkflowDefinition workflow, ChatKind kind)
    {
        var settings = _settings.Pipeline;
        var waiting = _queue.WaitingCount;
        // WaitingCount 只数"排队中", 不含正在跑的那一单。多群同时发消息时, 后到的群
        // 看到的 waiting=0 但前面其实还有 1 单在跑, 旧算法会把预算算短一整单。
        var running = _busy ? 1 : 0;
        var last = _queue.LastWorkflowCommand;

        var switchCost = last is not null &&
                         !string.Equals(last, workflow.Command, StringComparison.OrdinalIgnoreCase)
            ? settings.WorkflowSwitchSeconds
            : 0;

        var perJob = workflow.EstimatedSeconds + switchCost;
        var needed = (waiting + running + 1) * perJob;

        // 群聊 5 分钟 / 单聊 60 分钟, 预算按会话类型取
        var window = kind == ChatKind.Group ? settings.PassiveWindowSeconds : settings.DirectWindowSeconds;
        var budget = window - settings.SafetyMarginSeconds;

        if (needed <= budget) return null;

        BotLog.Warn("job", $"时间预算不足, 拒绝入队: 需要 {needed}s > 预算 {budget}s " +
                        $"(排队 {waiting} + 在跑 {running}, 每单 {perJob}s)");
        return kind == ChatKind.Group
            ? $"这单接不了了：前面还有 {waiting} 个，加上你要 {needed} 秒，超过群消息 5 分钟的回传窗口。等一两分钟再试。"
            : $"这单接不了了：前面还有 {waiting} 个，加上你要 {needed} 秒，超时了。等一会儿再试。";
    }

    /// <summary>串行执行队列, 直到取消。</summary>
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

            _busy = true;
            try
            {
                await RunJobAsync(job, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 重启/停止打断了正在生成的这一单, 正常收摊, 别把异常抛到循环外
                BotLog.Info("job", "服务停止, 当前生成已中断");
                break;
            }
            catch (Exception ex)
            {
                // RunJobAsync 内部已经上报过错误, 这里只兜底保证 worker 不退出
                BotLog.Error("job", "任务执行异常, 继续处理后续", ex);
            }
            finally
            {
                _busy = false;
                Interlocked.Increment(ref _completedJobs);
            }
        }
    }

    private volatile bool _busy;
    private int _acceptedJobs;
    private int _completedJobs;

    /// <summary>模拟模式：走完整解析/排队/生成链路。按精确计数等待本次任务完成，不靠固定延时猜。</summary>
    public async Task SimulateAsync(string content, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var message = new ChatMessage(
            MessageId: "sim-" + Guid.NewGuid().ToString("N")[..10],
            Kind: ChatKind.C2C,
            ConversationOpenId: "sim-openid",
            AuthorOpenId: "sim-user",
            Content: content,
            ReceivedAt: DateTimeOffset.UtcNow);

        var before = Volatile.Read(ref _acceptedJobs);
        await HandleMessageAsync(message, ct).ConfigureAwait(false);
        var target = Volatile.Read(ref _acceptedJobs);
        while (Volatile.Read(ref _completedJobs) - before < target - before)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(120, ct).ConfigureAwait(false);
        }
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

            BotLog.Info("job", $"开始生成 {job.Workflow.Command} seed={job.Seed}");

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
                    BotLog.Warn("job", $"图片被内容审核拦下(code={ex.Api.Code}), 原图留在 {ex.FilePath}");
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
            BotLog.Info("job", $"完成 {job.Workflow.Command} 用时 {elapsed:0.0}s, 出图 {images.Count} 张" +
                            (rejected > 0 ? $", 被拦 {rejected} 张" : ""));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            BotLog.Error("job", $"生成失败 {job.Workflow.Command}", ex);

            // 别把 HTTP 原始报文(带 trace_id / 接口地址)贴进群里, 只给错误码和人话
            var reason = ex switch
            {
                MediaRejectedException m => $"图片被内容审核拦下，原图在 {Path.GetFileName(m.FilePath)}",
                QqApiException api => $"平台接口报错 code={api.Code} {api.ApiMessage}",
                _ => ex.Message.Length > 120 ? ex.Message[..120] + "..." : ex.Message,
            };

            try
            {
                await _channel.SendTextAsync(job, $"这单失败了：{reason}", ct).ConfigureAwait(false);
            }
            catch (Exception sendEx)
            {
                BotLog.Error("job", "失败提示也发不出去", sendEx);
            }
        }
    }
}
