using System.Diagnostics;
using System.Text;

namespace AiDiagnostics.Runtime;

/// <summary>
/// 一次性命令执行；支持有界捕获或仅流式回调，超时与取消会终止进程树。
/// </summary>
/// <remarks>
/// 三条硬规则（踩坑换来的，勿改）：
/// <list type="number">
/// <item>stdin 必须显式重定向并主动关闭：GUI 宿主继承的 stdin 是无效句柄，Python 子进程在
/// DuplicateHandle 时会抛 WinError 6；非 TTY 子进程也要读到 EOF 才开工。</item>
/// <item>stdin 写入必须纳入同一超时/取消窗口：子进程不读 stdin 且输入超过管道缓冲时，
/// 无时限的 WriteAsync 会永久阻塞，界面既等不到超时、点取消也无效。</item>
/// <item>不等待「进程结束 + 管道关闭」：被拉起的孙进程可能继承 stdout/stderr 句柄，导致进程结束后管道
/// 仍不关闭。**<c>WaitForExit()</c> 与 <c>WaitForExitAsync()</c> 都会因此卡住**（实测 <c>cmd /c start /b …</c>
/// 场景两者都等满 15 秒），所以进程退出只认 <see cref="Process.Exited"/> 事件；输出读取最多再等 3 秒即返回。</item>
/// </list>
/// <para>
/// 额外契约：<c>onOutputLine</c> 是**串行**调用的。stdout / stderr 各有一条读取线程，
/// 若并发进回调，宿主侧 `list.Add` 这类非线程安全容器会静默丢行。
/// </para>
/// </remarks>
public static class ProcessRunner
{
    /// <summary>
    /// 执行命令并捕获输出。传入 <paramref name="standardInput"/> 时会写入该文本再关闭 stdin；
    /// 未传则立即关闭 stdin。传入 <paramref name="environment"/> 时覆盖对应子进程环境变量。
    /// 返回 <c>ExitCode = -1</c> 表示超时、取消或捕获超限；maxCaptureChars=0 表示仅流式回调、不缓存输出。
    /// </summary>
    public static async Task<(int ExitCode, string StdOut, string StdErr)> RunCapturedAsync(
        string fileName,
        string arguments,
        string workingDirectory,
        int timeoutMs,
        Action<string>? onOutputLine = null,
        CancellationToken cancellationToken = default,
        string? standardInput = null,
        IDictionary<string, string>? environment = null,
        int maxCaptureChars = 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutMs, Timeout.Infinite);
        ArgumentOutOfRangeException.ThrowIfNegative(maxCaptureChars);
        if (cancellationToken.IsCancellationRequested) return (-1, string.Empty, "操作已取消。");
        using var timeoutCts = new CancellationTokenSource(timeoutMs);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        using var process = new Process
        {
            StartInfo = CreateStartInfo(fileName, arguments, workingDirectory),
            EnableRaisingEvents = true,
        };
        if (environment is not null)
        {
            foreach (var kv in environment) process.StartInfo.Environment[kv.Key] = kv.Value;
        }

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var outDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // stdout / stderr 各由一条读取线程抛出事件，两路会并发进回调。回调体是宿主代码
        // （最常见的就是 list.Add），必须串行化，否则宿主拿到的是会丢行的并发集合。
        var emitGate = new object();
        var captureGate = new object();
        var captureClosed = false;
        var truncated = false;
        var drainIncomplete = false;
        var capturedChars = 0;
        Exception? callbackFailure = null;
        void Receive(string line, StringBuilder target)
        {
            lock (captureGate)
            {
                if (captureClosed) return;
                if (maxCaptureChars > 0)
                {
                    var remaining = maxCaptureChars - capturedChars;
                    var value = line + Environment.NewLine;
                    var count = Math.Min(value.Length, Math.Max(0, remaining));
                    if (count > 0)
                    {
                        target.Append(value.AsSpan(0, count));
                        capturedChars += count;
                    }
                    if (value.Length > count) truncated = true;
                }
            }
            if (onOutputLine is null) return;
            lock (emitGate)
            {
                lock (captureGate) { if (captureClosed || callbackFailure is not null) return; }
                try { onOutputLine(line); }
                catch (Exception ex)
                {
                    // 回调异常不能逃出 Process 的后台读取线程，否则会直接终止宿主。
                    lock (captureGate) callbackFailure = ex;
                    TryKill(process);
                }
            }
        }

        process.Exited += (_, _) => exited.TrySetResult();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) { outDone.TrySetResult(); return; }
            Receive(e.Data, stdout);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) { errDone.TrySetResult(); return; }
            Receive(e.Data, stderr);
        };

        if (linked.IsCancellationRequested)
            return (-1, string.Empty, cancellationToken.IsCancellationRequested ? "操作已取消。" : "操作超时。");
        if (!process.Start()) throw new InvalidOperationException($"无法启动进程：{fileName}");

        var interrupted = 0;
        using var registration = linked.Token.Register(() =>
        {
            Interlocked.Exchange(ref interrupted, 1);
            TryKill(process);
        });

        try
        {
            if (process.HasExited) exited.TrySetResult();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try
            {
                if (standardInput is not null)
                {
                    await process.StandardInput.WriteAsync(standardInput.AsMemory(), linked.Token).ConfigureAwait(false);
                    await process.StandardInput.FlushAsync(linked.Token).ConfigureAwait(false);
                }
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // 子进程已主动关闭 stdin（或刚退出）：继续等待进程退出并收集其最终输出。
            }

            // 用 Exited 事件而不是 WaitForExitAsync：后者在孙进程继承 stdout 句柄时同样会等到管道
            // 关闭才返回（实测 cmd /c start /b 场景等满 15 秒），等价于踩回硬规则 3 的坑。
            // Exited 只反映「本进程已退出」，与管道无关；残余输出由 finally 里的 3 秒冲刷兜住。
            await exited.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Exchange(ref interrupted, 1);
            TryKill(process);
        }
        catch
        {
            // spawn 后的管道初始化或 stdin 操作失败，也必须回收已启动的进程。
            TryKill(process);
            throw;
        }
        finally
        {
            try { await Task.WhenAll(exited.Task, outDone.Task, errDone.Task).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                drainIncomplete = true;
            }
        }

        // 返回值必须在冲刷之后构造，且关闭捕获后不能再被后台事件修改。
        lock (captureGate)
        {
            captureClosed = true;
            if (callbackFailure is not null) throw new InvalidOperationException("进程输出回调失败。", callbackFailure);
            var error = stderr.ToString();
            if (interrupted != 0)
                error += cancellationToken.IsCancellationRequested ? "操作已取消。" : $"操作超时（限时 {timeoutMs / 1000.0:g}s）。";
            if (truncated) error += "输出超过捕获限制，结果不完整。";
            if (drainIncomplete) error += "输出管道未在等待期限内关闭，结果不完整。";
            return (interrupted != 0 || truncated || drainIncomplete ? -1 : SafeExitCode(process), stdout.ToString(), error);
        }
    }

    private static int SafeExitCode(Process process)
    {
        try { return process.HasExited ? process.ExitCode : -1; }
        catch { return -1; }
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }

    /// <summary>
    /// 子进程启动配置：不建窗口、三流重定向、输出按 UTF-8 解码。
    /// 公开给宿主复用（启动 ComfyUI 也要同一套语义），避免两个程序集各写一份。
    /// stdin 必须重定向：GUI 宿主自身无控制台，默认继承的 stdin 是无效句柄，
    /// Python 的 subprocess 在 DuplicateHandle 时会抛 WinError 6。
    /// </summary>
    public static ProcessStartInfo CreateStartInfo(string fileName, string arguments, string workingDirectory) =>
        new()
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
}
