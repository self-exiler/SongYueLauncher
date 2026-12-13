using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>一个操作可包含多条命令，独占期覆盖 UI 准备、子进程、取消和日志收尾。</summary>
public sealed class TaskRunner(AppStateMachine machine, LogService log, AppConfig settings)
{
    private CancellationTokenSource? _cts;
    private TaskCompletionSource? _completion;

    /// <summary>是否已有任务在跑（与任务槽同源，不再维护独立标志位）。</summary>
    public bool IsBusy { get { lock (machine.Gate) return _cts is not null; } }

    /// <summary>当前任务取消令牌（无任务时为 None）。</summary>
    public CancellationToken Token { get { lock (machine.Gate) return _cts?.Token ?? CancellationToken.None; } }

    /// <summary>已有任务或 ComfyUI 非空闲时返回 false。已受理的任务按原样传播异常和取消。</summary>
    public async Task<bool> TryRunAsync(string label, Func<Task> body, bool writeLog = true)
    {
        if (!TryStart()) return false;
        try
        {
            if (writeLog)
            {
                log.StartEnvironmentSession();
                log.ApplyRetention(settings.LogRetainCount, settings.LogRetainTotalMB);
                log.Append($"[任务] {label}");
            }
            await body();
            return true;
        }
        catch (OperationCanceledException)
        {
            log.Append("[已取消] " + label);
            throw;
        }
        catch (Exception ex)
        {
            log.Append("[错误] " + ex.Message);
            throw;
        }
        finally
        {
            try
            {
                if (writeLog) log.EndSession();
            }
            finally { Complete(); }
        }
    }

    internal bool TryStart()
    {
        lock (machine.Gate)
        {
            if (_cts is not null || machine.State != LaunchState.Idle) return false;
            _cts = new CancellationTokenSource();
            _completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try { machine.ReportEnvBusy(true); }
            catch
            {
                Complete();
                throw;
            }
            return true;
        }
    }

    internal void Complete()
    {
        lock (machine.Gate)
        {
            if (_cts is null) return;
            var cancellation = _cts;
            var completion = _completion;
            _cts = null;
            _completion = null;
            try { machine.ReportEnvBusy(false); }
            finally
            {
                cancellation.Dispose();
                completion?.TrySetResult();
            }
        }
    }

    public void Cancel() => _ = RequestCancellation();

    /// <summary>退出时等待整个操作收尾，包括子进程、临时文件和日志。</summary>
    public Task CancelAndWaitAsync() => RequestCancellation();

    private Task RequestCancellation()
    {
        CancellationTokenSource? cancellation;
        Task completion;
        lock (machine.Gate)
        {
            cancellation = _cts;
            completion = _completion?.Task ?? Task.CompletedTask;
        }
        try { cancellation?.Cancel(); }
        catch (ObjectDisposedException) { /* 请求取消之前任务已经收尾 */ }
        return completion;
    }

    /// <summary>在当前任务槽内执行一条命令，输出流式回调，返回退出码。</summary>
    public Task<int> Run(string fileName, string arguments, string workingDirectory, Action<string>? onOutput = null,
        IDictionary<string, string>? environment = null) =>
        ProcessService.RunCommandAsync(fileName, arguments, workingDirectory, onOutput, Token, environment);
}
