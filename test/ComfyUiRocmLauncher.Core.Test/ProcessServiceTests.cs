using System.Diagnostics;
using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

/// <summary>
/// <see cref="ProcessService.RunCommandAsync"/> 是全部环境任务（uv / git / robocopy）的唯一出口。
/// 它现在委托给 <c>ProcessRunner.RunCapturedAsync</c>，这里只断言「委托后必须保持」的两条外部契约：
/// 输出合并流式回调 + 取消抛异常（GUI 靠异常区分「已取消」与「失败」）。
/// 进程层的契约（分离流 / stdin / 超时）见 AiDiagnostics.Test 的 ProcessRunnerTests。
/// </summary>
public class ProcessServiceTests
{
    [Fact]
    public async Task RunCommandAsync_MergesBothStreamsIntoOneCallback()
    {
        var lines = new List<string>();

        var code = await ProcessService.RunCommandAsync(
            "cmd.exe", "/c echo out-line & echo err-line 1>&2", Environment.CurrentDirectory, lines.Add);

        Assert.Equal(0, code);
        Assert.Contains(lines, l => l.Contains("out-line"));
        Assert.Contains(lines, l => l.Contains("err-line"));
    }

    [Fact]
    public async Task RunCommandAsync_ReturnsRealExitCode()
    {
        var code = await ProcessService.RunCommandAsync(
            "cmd.exe", "/c exit 3", Environment.CurrentDirectory);

        Assert.Equal(3, code);
    }

    [Fact]
    public async Task RunCommandAsync_CancellationThrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource(800);
        var sw = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProcessService.RunCommandAsync(
                "cmd.exe", "/c ping -n 20 127.0.0.1 >nul", Environment.CurrentDirectory, null, cts.Token));

        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"取消后返回过慢：{sw.Elapsed}");
    }

    [Fact]
    public async Task ManagedProcess_ClosesStdinSoReaderCanExit()
    {
        var service = new ProcessService();
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Exited += () => exited.TrySetResult();
        try
        {
            service.Start("cmd.exe", "/c findstr /n \"^\"", Environment.CurrentDirectory, null);
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(service.IsRunning);
        }
        finally { await service.StopAsync(); }
    }

    [Fact]
    public async Task ManagedProcess_ExitedIsRaisedOnlyAfterBothOutputStreamsDrain()
    {
        var service = new ProcessService();
        var count = 0;
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.OutputReceived += _ => { Thread.Sleep(5); Interlocked.Increment(ref count); };
        service.Exited += () => exited.TrySetResult(Volatile.Read(ref count));
        try
        {
            service.Start("cmd.exe", "/c (for /L %i in (1,1,50) do @echo out%i) & (for /L %i in (1,1,50) do @echo err%i 1>&2)",
                Environment.CurrentDirectory, null);
            Assert.Equal(100, await exited.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { await service.StopAsync(); }
    }

    [Fact]
    public async Task ManagedProcess_OutputCallbackFailureCannotEscapeBackgroundThreadOrLeaveAProcess()
    {
        var service = new ProcessService();
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<string> fail = _ => throw new InvalidOperationException("subscriber failed");
        service.OutputReceived += fail;
        service.Exited += () => exited.TrySetResult();
        try
        {
            service.Start("cmd.exe", "/d /c echo trigger & ping -n 30 127.0.0.1 >nul", Environment.CurrentDirectory, null);
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StopAsync());
            Assert.Equal("subscriber failed", error.InnerException?.Message);
            Assert.False(service.IsRunning);
            service.OutputReceived -= fail;
            await service.StopAsync(); // 已清理的错误不应让下一次停止永远失败。
        }
        finally { await service.StopAsync(); }
    }

    [Fact]
    public async Task ManagedProcess_DuplicateStartCannotLoseOriginalProcess()
    {
        var root = Path.Combine(Path.GetTempPath(), "crl-duplicate-" + Guid.NewGuid().ToString("N"));
        var scripts = Path.Combine(root, "Scripts");
        Directory.CreateDirectory(scripts);
        var python = Path.Combine(scripts, "python.exe");
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), python);
        var service = new ProcessService();
        try
        {
            service.Start(python, "/c ping -n 30 127.0.0.1 >nul", root, null);
            Assert.Throws<InvalidOperationException>(() => service.Start(python, "/c exit", root, null));
            Assert.True(service.IsRunning);
        }
        finally
        {
            await service.StopAsync();
            await ProcessService.KillProcessesAsync(ProcessService.FindPythonProcesses(root));
            PathHelpers.TryDeleteDirectory(root);
        }
    }

    /// <summary>
    /// F-05 回归：孙进程继承 stdout 句柄时，无超时的 WaitForExit() 会一直挂到孙进程自己退出。
    /// 这里 cmd 立即退出但 start /b 派生的 ping 仍持有管道，所以方法必须在「输出冲刷最多再等 3 秒」内返回，
    /// 而不是等 ping 跑完（约 14 秒）。
    /// </summary>
    [Fact]
    public async Task RunCommandAsync_ReturnsPromptlyWhenGrandchildHoldsThePipe()
    {
        var sw = Stopwatch.StartNew();

        await ProcessService.RunCommandAsync(
            "cmd.exe", "/c start /b ping -n 15 127.0.0.1 >nul & exit", Environment.CurrentDirectory);

        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8),
            $"孙进程持有管道导致等待过久：{sw.Elapsed}（应只等 ≤3 秒输出冲刷）");
    }

    /// <summary>
    /// 回归（审查 #1）：FindPythonProcesses 曾把要返回的进程也 Dispose 掉，
    /// 导致关窗「结束 Python 并关闭」实际一个进程都杀不掉。这里用假 venv（cmd 复制为 python.exe）
    /// 断言返回的进程是活的、可读、且能被 KillProcessesAsync 真正终止。
    /// </summary>
    [Fact]
    public async Task FindPythonProcesses_ReturnsLiveProcessesAndKillActuallyKills()
    {
        var venvRoot = Path.Combine(Path.GetTempPath(), "fake-venv", Guid.NewGuid().ToString("N"));
        var scripts = Path.Combine(venvRoot, "Scripts");
        Directory.CreateDirectory(scripts);
        var fakePython = Path.Combine(scripts, "python.exe");
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), fakePython);

        try
        {
            var proc = Process.Start(new ProcessStartInfo(fakePython, "/c ping -n 30 127.0.0.1 >nul")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            Assert.NotNull(proc);

            var found = ProcessService.FindPythonProcesses(venvRoot);
            Assert.Contains(found, p => p.Id == proc!.Id);

            // 返回项必须未被释放：读 HasExited 不抛 ObjectDisposedException
            var mine = found.First(p => p.Id == proc!.Id);
            Assert.False(mine.HasExited);

            await ProcessService.KillProcessesAsync(found);
            Assert.True(proc.WaitForExit(5000), "KillProcessesAsync 未能在 5 秒内终止假 python 进程");
        }
        finally
        {
            try { Directory.Delete(venvRoot, recursive: true); } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
