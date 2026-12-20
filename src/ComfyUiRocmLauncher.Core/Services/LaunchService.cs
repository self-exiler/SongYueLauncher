using System.Diagnostics;
using System.Text.Json;
using AiDiagnostics.Runtime;
using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 启动编排（SRS FR-4.1）：校验 → 合成环境 → rocm-sdk 推导 → 追踪包同步 → 拉起 ComfyUI → 就绪检测。
/// </summary>
public sealed class LaunchService
{
    private static readonly HttpClient ReadyProbe = new() { Timeout = TimeSpan.FromMilliseconds(300) };
    private readonly ProcessService _process = new();
    private readonly CliArgsCatalog _catalog = CliArgsCatalog.Instance;
    private readonly AppStateMachine _stateMachine;
    private object Gate => _stateMachine.Gate;
    private string? _sessionUrl;
    private CancellationTokenSource? _startCancellation;
    private Task<bool>? _startTask;
    private Task? _stopTask;

    public LaunchService(LogService log, AppStateMachine stateMachine)
    {
        Log = log;
        _stateMachine = stateMachine;
        _process.OutputReceived += line =>
        {
            Log.Append(line);
            OutputReceived?.Invoke(line);
        };
        // ComfyUI 崩溃或被外部关闭时复位状态，避免 UI 停留在"运行中"
        _process.Exited += () =>
        {
            lock (Gate)
            {
                // Starting 由启动任务收尾，Stopping 由停止任务收尾；不能提前释放启动入口。
                if (State == LaunchState.Running)
                {
                    Log.Append("[启动器] 子进程已退出");
                    Log.EndSession();
                    SetState(LaunchState.Idle);
                }
            }
        };
    }

    public LogService Log { get; }

    /// <summary>启动流程状态只存在状态机里，这里不再存第二份（S-12）。</summary>
    private LaunchState State => _stateMachine.LaunchState;

    public event Action<string>? OutputReceived;

    /// <summary>运行中的进程使用启动时地址。空闲时才预览尚未生效的编辑值。</summary>
    public string GetBrowserUrl(AppConfig config)
    {
        lock (Gate) return _sessionUrl ?? ArgsBuilder.DeriveBrowserUrl(config.Args, config.ExtraArgs);
    }

    private void SetState(LaunchState state)
    {
        if (state == LaunchState.Idle) _sessionUrl = null;
        _stateMachine.ReportLaunch(state);
    }

    /// <summary>启动 ComfyUI；返回是否检测到就绪。失败时状态复位为 Idle 并重抛。</summary>
    public Task<bool> StartAsync(AppConfig config, TimeSpan readyTimeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (Gate)
        {
            if (_stateMachine.State != LaunchState.Idle || _startTask is { IsCompleted: false }
                || _stopTask is { IsCompleted: false }) return Task.FromResult(false);

            // 在调用线程固定本次启动输入，避免后台准备/就绪探测读取正在被界面修改的集合。
            var startConfig = new AppConfig
            {
                ComfyUiDir = config.ComfyUiDir,
                PythonExe = config.PythonExe,
                Args = config.Args.Clone(),
                ExtraArgs = config.ExtraArgs,
                CustomEnvVars = AppConfig.NormalizeEnvVars(config.CustomEnvVars),
                EnvUpdate = new() { GithubMirror = config.EnvUpdate.GithubMirror },
                LogRetainCount = config.LogRetainCount,
                LogRetainTotalMB = config.LogRetainTotalMB,
            };
            var address = ArgsBuilder.DeriveBrowserUrl(startConfig.Args, startConfig.ExtraArgs);
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _sessionUrl = address;
            _startCancellation = cancellation;
            // 准备阶段有同步文件操作，放到后台；任务先登记，状态事件中的 Stop 也能等它收尾。
            _startTask = Task.Run(() => StartOperationAsync(startConfig, address, readyTimeout, cancellation, cancellationToken));
            SetState(LaunchState.Starting);
            return _startTask;
        }
    }

    private async Task<bool> StartOperationAsync(AppConfig config, string address, TimeSpan readyTimeout,
        CancellationTokenSource cancellation, CancellationToken callerToken)
    {
        try
        {
            lock (Gate) cancellation.Token.ThrowIfCancellationRequested();
            return await StartCoreAsync(config, address, readyTimeout, cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (Gate) SetState(LaunchState.Stopping);
            await _process.StopAsync().ConfigureAwait(false);
            Log.EndSession();
            lock (Gate)
            {
                if (_stopTask is not { IsCompleted: false }) SetState(LaunchState.Idle);
            }
            // 点击停止是正常放弃启动；调用方取消仍以异常返回，不能伪装成就绪超时。
            if (ex is OperationCanceledException && cancellation.IsCancellationRequested && !callerToken.IsCancellationRequested)
                return false;
            throw;
        }
        finally
        {
            lock (Gate)
            {
                _startCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    private async Task<bool> StartCoreAsync(AppConfig config, string address, TimeSpan readyTimeout, CancellationToken cancellationToken)
    {
        var comfyDir = config.ComfyUiDir;
        var mainPy = Path.Combine(comfyDir, "main.py");

        if (!File.Exists(config.PythonExe))
            throw new FileNotFoundException($"未找到 Python 解释器：{config.PythonExe}");
        if (!File.Exists(mainPy))
            throw new FileNotFoundException($"未找到 main.py：{mainPy}");

        cancellationToken.ThrowIfCancellationRequested();
        Log.Append("[启动器] 校验 python.exe / main.py … OK");
        cancellationToken.ThrowIfCancellationRequested();

        // FR-8.9：ComfyUI-Manager 数据通道接管（每次启动重放，幂等；失败只降级为警告）
        var channelSync = ComfyManagerChannelService.Sync(config);
        Log.Append($"[启动器] {channelSync.Summary}");
        foreach (var warning in channelSync.Warnings)
            Log.Append($"[启动器] 警告：{warning}");

        cancellationToken.ThrowIfCancellationRequested();
        var rocmRoot = await RunRocmSdkStepsAsync(config, cancellationToken).ConfigureAwait(false);

        var env = LaunchEnvBuilder.Build(config, rocmRoot, out var conflicts);
        foreach (var key in conflicts)
            Log.Append($"[启动器] 警告：自定义环境变量 {key} 与固定注入层冲突，已忽略");

        var created = LaunchEnvBuilder.EnsureCacheDirs(comfyDir, env);
        foreach (var dir in created) Log.Append($"[启动器] 已创建缓存目录：{dir}");

        var tokens = ArgsBuilder.Build(config.Args, _catalog, config.ExtraArgs);
        var arguments = "main.py " + CommandLine.Join(tokens);
        var readySignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(string line)
        {
            if (line.Contains("To see the GUI go to", StringComparison.OrdinalIgnoreCase)) readySignal.TrySetResult();
        }

        // 先订阅再 spawn，快速启动时的首条就绪输出也不能漏掉。
        OutputReceived += Handler;
        try
        {
            lock (Gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var logFile = Log.StartSession();
                Log.ApplyRetention(config.LogRetainCount, config.LogRetainTotalMB);
                Log.Append($"[启动器] 会话日志：{logFile ?? "不可写（仅内存缓冲）"}");
                Log.Append($"[启动器] spawn: {config.PythonExe} {arguments}");
                _process.Start(config.PythonExe, arguments, comfyDir, env, cancellationToken);
            }

            var ready = await WaitForReadyAsync(new Uri(address), readyTimeout, readySignal.Task, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (State != LaunchState.Starting) return false;
                if (_process.IsRunning)
                {
                    // SRS 2.4：真正的就绪超时且进程仍在才置 Running，取消不能走此分支。
                    if (!ready) Log.Append("[启动器] 等待就绪超时，进程仍在运行，状态置为运行中");
                    SetState(LaunchState.Running);
                    return ready;
                }
            }
            // HasExited 不代表输出已读完；等待退出观察任务后再关日志和释放启动入口。
            await _process.StopAsync().ConfigureAwait(false);
            lock (Gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Log.Append("[启动器] 进程在启动过程中已退出");
                Log.EndSession();
                SetState(LaunchState.Idle);
                return false;
            }
        }
        finally
        {
            OutputReceived -= Handler;
        }
    }

    public Task StopAsync()
    {
        lock (Gate)
        {
            if (_stopTask is { IsCompleted: false }) return _stopTask;
            if (State is not (LaunchState.Starting or LaunchState.Running or LaunchState.Stopping)
                && _startTask is not { IsCompleted: false }) return Task.CompletedTask;
            var starting = _startTask;
            _stopTask = Task.Run(() => StopCoreAsync(starting));
            SetState(LaunchState.Stopping);
            _startCancellation?.Cancel();
            return _stopTask;
        }
    }

    private async Task StopCoreAsync(Task? starting)
    {
        lock (Gate) { } // 等 StopAsync 发布状态和取消，避免与同步状态回调重入竞争。
        if (starting is not null)
        {
            try { await starting.ConfigureAwait(false); }
            catch { /* 启动错误由启动调用方处理；停止仍须尝试清理保留的进程。 */ }
        }

        // FR-4.2：上游 ComfyUI 未提供 /shutdown 端点（server.py 的 POST 路由只有 prompt/queue/
        // interrupt/free 等），停止只能强杀进程树。绝不用 AttachConsole + CTRL_BREAK——
        // 组 0 信号会广播给控制台内全部进程，事件异步派发晚于保护窗口撤销，实测把启动器自己打死。
        Log.Append("[启动器] 强杀进程树…");
        await _process.StopAsync().ConfigureAwait(false);
        Log.EndSession();
        Log.Append("[启动器] 进程已退出");
        lock (Gate) SetState(LaunchState.Idle);
    }

    private async Task<string?> RunRocmSdkStepsAsync(AppConfig config, CancellationToken cancellationToken)
    {
        var sdk = LaunchEnvBuilder.RocmSdkExeFrom(config.PythonExe);
        if (!File.Exists(sdk))
        {
            Log.Append($"[启动器] 警告：未找到 {sdk}，跳过 rocm-sdk init 与 HIP_PATH 推导");
            return null;
        }

        var initCode = await ProcessService.RunCommandAsync(
            sdk, "init", config.ComfyUiDir, Log.Append, cancellationToken).ConfigureAwait(false);
        if (initCode != 0) Log.Append("[启动器] 警告：rocm-sdk init 返回非零（不阻断启动）");

        string? root = null;
        var code = await ProcessService.RunCommandAsync(
            sdk, "path --root", config.ComfyUiDir, line =>
            {
                var value = line.Trim();
                if (Path.IsPathRooted(value) && Directory.Exists(value)) root = value;
                Log.Append(line);
            }, cancellationToken).ConfigureAwait(false);

        if (code != 0 || string.IsNullOrEmpty(root))
        {
            Log.Append("[启动器] 警告：rocm-sdk path --root 未取到结果（不阻断启动）");
            return null;
        }
        return root;
    }

    private async Task<bool> WaitForReadyAsync(Uri address, TimeSpan timeout, Task readySignal,
        CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        while (timeout == Timeout.InfiniteTimeSpan || clock.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (readySignal.IsCompleted) return true;
            if (!_process.IsRunning) return false;
            if (await IsComfyUiReadyAsync(address, cancellationToken).ConfigureAwait(false)) return true;
            var delay = timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromMilliseconds(400)
                : TimeSpan.FromMilliseconds(Math.Clamp((timeout - clock.Elapsed).TotalMilliseconds, 0, 400));
            await Task.WhenAny(readySignal, Task.Delay(delay, cancellationToken)).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return readySignal.IsCompleted;
    }

    private static async Task<bool> IsComfyUiReadyAsync(Uri address, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await ReadyProbe.GetAsync(new Uri(address, "/system_stats"), cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("system", out _)
                && root.TryGetProperty("devices", out var devices)
                && devices.ValueKind == JsonValueKind.Array;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            return false;
        }
    }
}
