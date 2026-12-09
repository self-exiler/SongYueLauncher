using QqComfyBot.Config;
using QqComfyBot.Qq;

namespace QqComfyBot.Pipeline;

/// <summary>
/// 一次会话内可回复的目标。msg_seq 必须单调递增, 所以计数器挂在目标上。
/// </summary>
public class MessageTarget
{
    private int _seq;

    public required ChatKind Kind { get; init; }
    public required string ConversationOpenId { get; init; }
    public required string MessageId { get; init; }
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>同一个 msg_id 下必须递增, 否则官方返回「重复发送」错误。</summary>
    public int NextSeq() => Interlocked.Increment(ref _seq);

    public double AgeSeconds => (DateTimeOffset.UtcNow - ReceivedAt).TotalSeconds;
}

public sealed class RenderJob : MessageTarget
{
    public required WorkflowDefinition Workflow { get; init; }
    public required string Prompt { get; init; }
    public required long Seed { get; init; }
    internal TaskCompletionSource Acknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// 全局串行队列。
///
/// 两条设计约束来自 12GB 单卡 + 群聊 5 分钟被动窗口:
///   1. 永远只跑 1 个任务, 排队上限默认 2 —— 第 3 个进来就必定超时, 不如直接拒绝。
///   2. 出队时优先挑上一个任务同工作流的, 减少 checkpoint 反复卸载/加载。
/// </summary>
public sealed class JobQueue
{
    private readonly object _gate = new();
    private readonly LinkedList<RenderJob> _pending = new();
    private readonly SemaphoreSlim _signal = new(0);
    private string? _lastWorkflowCommand;
    private bool _running;

    public bool HasRunningJob { get { lock (_gate) return _running; } }
    public bool HasWork { get { lock (_gate) return _running || _pending.Count > 0; } }

    /// <summary>正在等待(不含正在执行)的任务数。</summary>
    public int WaitingCount
    {
        get { lock (_gate) return _pending.Count; }
    }

    public string? LastWorkflowCommand
    {
        get { lock (_gate) return _lastWorkflowCommand; }
    }

    public bool TryEnqueue(RenderJob job, int maxWaiting, out int position)
    {
        lock (_gate)
        {
            if (_pending.Count >= maxWaiting + (_running ? 0 : 1))
            {
                position = -1;
                return false;
            }

            _pending.AddLast(job);
            position = _pending.Count + (_running ? 1 : 0);
        }

        _signal.Release();
        return true;
    }

    public async Task<RenderJob> DequeueAsync(CancellationToken ct)
    {
        await _signal.WaitAsync(ct).ConfigureAwait(false);

        lock (_gate)
        {
            RenderJob? picked = null;

            // 优先同工作流, 减少模型切换
            if (_lastWorkflowCommand is not null)
            {
                for (var node = _pending.First; node is not null; node = node.Next)
                {
                    if (string.Equals(node.Value.Workflow.Command, _lastWorkflowCommand, StringComparison.OrdinalIgnoreCase))
                    {
                        picked = node.Value;
                        _pending.Remove(node);
                        break;
                    }
                }
            }

            picked ??= PopFirstUnsafe();

            // 信号量与队列长度不严格一一对应(取消等场景会多出信号), 这里是唯一的不变量检查点
            if (picked is null)
                throw new InvalidOperationException("队列为空却收到了执行信号");

            _lastWorkflowCommand = picked.Workflow.Command;
            _running = true;
            return picked;
        }
    }

    public void Complete() { lock (_gate) _running = false; }

    private RenderJob? PopFirstUnsafe()
    {
        var first = _pending.First;
        if (first is null) return null;
        _pending.RemoveFirst();
        return first.Value;
    }
}
