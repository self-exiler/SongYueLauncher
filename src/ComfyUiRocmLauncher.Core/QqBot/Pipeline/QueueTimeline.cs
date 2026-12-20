using System.Collections.Immutable;
using QqComfyBot.Config;
using QqComfyBot.Qq;

namespace QqComfyBot.Pipeline;

/// <summary>按 FIFO 快照计算准入与回复预算，不读取时钟或修改队列。</summary>
internal sealed class QueueTimeline(PipelineSettings settings)
{
    internal readonly record struct Entry(string Workflow, int EstimatedSeconds, DateTimeOffset ReceivedAt, ChatKind Kind)
    {
        public static Entry From(RenderJob job) =>
            new(job.Workflow.Command, job.Workflow.EstimatedSeconds, job.ReceivedAt, job.Kind);
    }

    internal readonly record struct Snapshot(
        ImmutableArray<Entry> Pending, Entry? Active, string? LastWorkflow, DateTimeOffset? RunningUntil);

    public QueueAdmission Evaluate(Snapshot snapshot, Entry candidate, DateTimeOffset now)
    {
        var running = snapshot.Active is null ? 0 : 1;
        if (snapshot.Pending.Length + running >= settings.MaxWaiting + 1)
            return new(0, 0, "前面已经排满了，这单没接。等一分钟再发一次吧。");

        // 已占槽但尚未开始生成时，仍需保留完整的生成估时。
        var elapsed = snapshot.Active is not { } active ? 0
            : snapshot.RunningUntil is { } end ? Math.Max(1, (int)Math.Ceiling((end - now).TotalSeconds))
            : Duration(snapshot.LastWorkflow, active);
        var previous = snapshot.Active?.Workflow ?? snapshot.LastWorkflow;
        for (var i = 0; i <= snapshot.Pending.Length; i++)
        {
            var current = i < snapshot.Pending.Length ? snapshot.Pending[i] : candidate;
            elapsed += Duration(previous, current);
            previous = current.Workflow;
            var age = Math.Max(0, (now - current.ReceivedAt).TotalSeconds);
            if (age + elapsed + settings.SafetyMarginSeconds > settings.WindowFor(current.Kind))
                return new(0, elapsed, "剩余回复时间不足，这次没有接单。请稍后重新发送。");
        }
        return new(snapshot.Pending.Length + 1 + running, elapsed, null);
    }

    public int Duration(string? previous, Entry job) =>
        job.EstimatedSeconds + (previous is null || string.Equals(previous, job.Workflow, StringComparison.OrdinalIgnoreCase)
            ? 0 : settings.WorkflowSwitchSeconds);
}
