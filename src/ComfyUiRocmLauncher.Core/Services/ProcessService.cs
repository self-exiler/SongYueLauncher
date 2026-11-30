using System.Diagnostics;
using AiDiagnostics.Runtime;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 子进程管理（SRS 3.2 / FR-4）：启动 ComfyUI、流式输出、停止时强杀整个进程树。
/// 上游 ComfyUI 没有可用的 HTTP 停止端点（FR-4.2），因此不存在「优雅退出」阶段。
/// </summary>
public sealed class ProcessService
{
    private Process? _process;
    private Task _completion = Task.CompletedTask;
    private readonly object _gate = new();
    private readonly object _outputGate = new();

    /// <summary>合并后的 stdout/stderr 行。</summary>
    public event Action<string>? OutputReceived;

    /// <summary>被管理的子进程退出时触发（含自行退出，供上层复位状态）。</summary>
    public event Action? Exited;

    public bool IsRunning
    {
        get { lock (_gate) return _process is { HasExited: false }; }
    }

    public void Start(string fileName, string arguments, string workingDirectory, IDictionary<string, string>? environment,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_process is not null || !_completion.IsCompleted)
                throw new InvalidOperationException("已有进程在运行或收尾，不能重复启动。");
            var process = new Process { StartInfo = ProcessRunner.CreateStartInfo(fileName, arguments, workingDirectory), EnableRaisingEvents = true };
            if (environment is not null)
                foreach (var kv in environment) process.StartInfo.Environment[kv.Key] = kv.Value;

            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stdoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stderrDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var acceptOutput = true;
            Exception? outputFailure = null;
            void Receive(string? line, TaskCompletionSource done)
            {
                if (line is null) { done.TrySetResult(); return; }
                lock (_outputGate)
                {
                    if (!acceptOutput) return;
                    try { OutputReceived?.Invoke(line); }
                    catch (Exception ex)
                    {
                        // DataReceived 的线程不能抛回宿主：安全终止进程，错误由等待收尾的调用方观察。
                        outputFailure = ex;
                        acceptOutput = false;
                        TryKill(process);
                    }
                }
            }
            process.OutputDataReceived += (_, e) => Receive(e.Data, stdoutDone);
            process.ErrorDataReceived += (_, e) => Receive(e.Data, stderrDone);
            process.Exited += (_, _) => exited.TrySetResult();

            async Task ObserveExitAsync()
            {
                await exited.Task.ConfigureAwait(false);
                try { await Task.WhenAll(stdoutDone.Task, stderrDone.Task).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                catch (TimeoutException) { } // 孙进程继承管道时不无限等。
                lock (_outputGate) acceptOutput = false;
                lock (_gate)
                {
                    if (ReferenceEquals(_process, process)) _process = null;
                    process.Dispose();
                }
                Exited?.Invoke(); // 最终输出已经送达，宿主现在才可关闭会话日志。
                if (outputFailure is not null) throw new InvalidOperationException("处理进程输出失败。", outputFailure);
            }

            _process = process;
            var started = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!process.Start()) throw new InvalidOperationException($"无法启动进程：{fileName}");
                started = true;
                _completion = Task.Run(ObserveExitAsync);
                if (process.HasExited) exited.TrySetResult();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                process.StandardInput.Close();
            }
            catch
            {
                if (started)
                {
                    TryKill(process);
                    stdoutDone.TrySetResult();
                    stderrDone.TrySetResult();
                }
                else
                {
                    _process = null;
                    process.Dispose();
                }
                throw;
            }
        }
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }

    /// <summary>强杀进程树并等待退出与输出收尾；失败时保留句柄以便重试，不把仍在运行的进程丢掉。</summary>
    public async Task StopAsync()
    {
        Task completion;
        lock (_gate)
        {
            if (_process is not null) TryKill(_process);
            completion = _completion;
        }
        try { await completion.WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false); }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException("进程未能结束或输出仍在收尾，请稍后重试停止。", ex);
        }
        finally
        {
            lock (_gate)
            {
                // 已清理的进程不因一次回调错误永远卡住停止入口；仍在运行或收尾则保留原任务供重试。
                if (_process is null && completion.IsCompleted && ReferenceEquals(_completion, completion))
                    _completion = Task.CompletedTask;
            }
        }
    }

    /// <summary>
    /// 查找由该 venv 拉起的 Python 进程（含 ComfyUI 派生的子进程）：
    /// 进程可执行文件位于 venv 根目录内且名为 python/python3/pythonw（.exe 可能带版本号）。
    /// 返回的进程归调用方所有（用完 Dispose；<see cref="KillProcessesAsync"/> 会负责）；
    /// 未入选的进程在这里就地释放。
    /// </summary>
    public static Process[] FindPythonProcesses(string venvRoot)
    {
        var normalized = Path.GetFullPath(venvRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        var matches = new List<Process>();
        foreach (var p in Process.GetProcesses())
        {
            var matched = false;
            try
            {
                var name = p.ProcessName;
                matched = !p.HasExited && name.Length is >= 6 and <= 10 // python ~ python3.13
                    && name.StartsWith("python", StringComparison.OrdinalIgnoreCase)
                    && Path.GetFullPath(p.MainModule!.FileName!)
                        .StartsWith(normalized, StringComparison.OrdinalIgnoreCase);
                if (matched) matches.Add(p);
            }
            catch
            {
                // 无权限或已退出：视为无关进程
            }
            finally
            {
                if (!matched) p.Dispose();
            }
        }
        return matches.ToArray();
    }

    /// <summary>强杀指定 Python 进程（含进程树），等待最多 3 秒。</summary>
    public static async Task KillProcessesAsync(IEnumerable<Process> processes)
    {
        using var timeout = new CancellationTokenSource(3000);
        async Task KillOneAsync(Process p)
        {
            try
            {
                TryKill(p);
                await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (InvalidOperationException) { }
            catch (NotSupportedException) { }
            catch (System.ComponentModel.Win32Exception) { }
            catch (OperationCanceledException) { }
            finally
            {
                p.Dispose();
            }
        }
        await Task.WhenAll(processes.Distinct().Select(KillOneAsync)).ConfigureAwait(false);
    }

    /// <summary>
    /// 一次性命令执行（环境管理任务用）：stdout/stderr 合并流式回调，取消即终止整个进程树，返回退出码。
    /// 进程创建、超时/取消、输出冲刷统一委托给 <see cref="ProcessRunner.RunCapturedAsync"/>，Core 不再自持一份。
    /// **不设墙钟超时**（torch 安装可能跑十几分钟），只受取消令牌约束——这里也绝不能再出现无超时的
    /// <c>WaitForExit()</c>：孙进程继承管道时它会永久挂起，任务槽不释放、界面卡在进行中。
    /// </summary>
    public static async Task<int> RunCommandAsync(
        string fileName,
        string arguments,
        string workingDirectory,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default,
        IDictionary<string, string>? environment = null)
    {
        var (exitCode, _, _) = await ProcessRunner.RunCapturedAsync(
            fileName, arguments, workingDirectory, Timeout.Infinite, onOutput, cancellationToken,
            environment: environment, maxCaptureChars: 0)
            .ConfigureAwait(false);

        // RunCapturedAsync 用 -1 表达「被打断」，但环境任务的上层靠异常区分「取消」与「失败」
        cancellationToken.ThrowIfCancellationRequested();
        return exitCode;
    }
}
