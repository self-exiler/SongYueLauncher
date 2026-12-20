using System.Collections.Immutable;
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
    internal TaskCompletionSource? TrialCompletion { get; init; }
    internal TaskCompletionSource Acknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public readonly record struct QueueAdmission(int Position, int EstimatedSeconds, string? Rejection);

/// <summary>单卡串行 FIFO 队列。入队后的位置与预计时间不会因后续任务改变。</summary>
public sealed class JobQueue(PipelineSettings settings, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly QueueTimeline _timeline = new(settings);
    private readonly object _gate = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly List<RenderJob> _pending = [];
    private RenderJob? _active;
    private string? _lastWorkflow;
    private DateTimeOffset? _runningUntil;

    public int WaitingCount { get { lock (_gate) return _pending.Count; } }

    public QueueAdmission Enqueue(RenderJob job)
    {
        QueueAdmission admission;
        lock (_gate)
        {
            var snapshot = new QueueTimeline.Snapshot(
                _pending.Select(QueueTimeline.Entry.From).ToImmutableArray(),
                _active is null ? null : QueueTimeline.Entry.From(_active), _lastWorkflow, _runningUntil);
            admission = _timeline.Evaluate(snapshot, QueueTimeline.Entry.From(job), _timeProvider.GetUtcNow());
            if (admission.Rejection is not null) return admission;
            _pending.Add(job);
        }
        _signal.Release();
        return admission;
    }

    public async Task<RenderJob> DequeueAsync(CancellationToken ct)
    {
        await _signal.WaitAsync(ct).ConfigureAwait(false);
        lock (_gate)
        {
            var job = _pending[0];
            _pending.RemoveAt(0);
            // 这里只占用执行槽。回执尚未发出，生成也尚未开始，不能提前登记完成时间或切换工作流。
            _active = job;
            return job;
        }
    }

    /// <summary>回执完成且消息仍在回复窗口内后调用；从这一刻起才开始消耗生成估时。</summary>
    public void StartRunning(RenderJob job)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_active, job))
                throw new InvalidOperationException("任务已不在执行槽，不能开始生成。");
            var previous = _lastWorkflow;
            _lastWorkflow = job.Workflow.Command;
            _runningUntil = _timeProvider.GetUtcNow().AddSeconds(_timeline.Duration(previous, QueueTimeline.Entry.From(job)));
        }
    }

    public void Complete()
    {
        lock (_gate)
        {
            _active = null;
            _runningUntil = null;
        }
    }
}
