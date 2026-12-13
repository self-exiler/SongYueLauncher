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

/// <summary>单卡串行队列。用实际执行顺序估算回复时间，并保证插队不会挤掉已接单的回复窗口。</summary>
public sealed class JobQueue(PipelineSettings settings)
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _signal = new(0);
    private List<RenderJob> _pending = [];
    private RenderJob? _active;
    private string? _lastWorkflow;
    private DateTimeOffset? _runningUntil;

    public int WaitingCount { get { lock (_gate) return _pending.Count; } }

    public QueueAdmission Enqueue(RenderJob job)
    {
        QueueAdmission admission;
        lock (_gate)
        {
            // 出队后到回执完成前也占用执行槽；此时不能按「已经开始」倒计时。
            var running = _active is null ? 0 : 1;
            if (_pending.Count + running >= settings.MaxWaiting + 1)
                return new(0, 0, "前面已经排满了，这单没接。等一分钟再发一次吧。");

            var now = DateTimeOffset.UtcNow;
            var elapsed = _active is null ? 0
                : _runningUntil is { } end ? Math.Max(1, (int)Math.Ceiling((end - now).TotalSeconds))
                : Duration(_lastWorkflow, _active);
            var previous = _active?.Workflow.Command ?? _lastWorkflow;
            // 等待数上限 20。先在副本中排好同工作流优先的实际顺序，只有全部可按时回复才提交。
            List<RenderJob> ordered = [.. _pending, job];
            admission = default;
            for (var i = 0; i < ordered.Count; i++)
            {
                var match = ordered.FindIndex(i, item => SameWorkflow(previous, item.Workflow.Command));
                if (match > i)
                {
                    var preferred = ordered[match];
                    ordered.RemoveAt(match);
                    ordered.Insert(i, preferred);
                }

                var current = ordered[i];
                elapsed += Duration(previous, current);
                previous = current.Workflow.Command;
                var age = Math.Max(0, (now - current.ReceivedAt).TotalSeconds);
                if (age + elapsed + settings.SafetyMarginSeconds > settings.WindowFor(current.Kind))
                    return new(0, elapsed, "剩余回复时间不足，这次没有接单。请稍后重新发送。");
                if (ReferenceEquals(current, job)) admission = new(i + 1 + running, elapsed, null);
            }
            _pending = ordered;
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
            _runningUntil = DateTimeOffset.UtcNow.AddSeconds(Duration(previous, job));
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

    private static bool SameWorkflow(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private int Duration(string? previous, RenderJob job) =>
        job.Workflow.EstimatedSeconds + (previous is null || SameWorkflow(previous, job.Workflow.Command)
            ? 0 : settings.WorkflowSwitchSeconds);
}
