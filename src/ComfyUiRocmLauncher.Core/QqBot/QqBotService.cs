using ComfyUiRocmLauncher.Core.QqBot.Comfy;
using ComfyUiRocmLauncher.Core.QqBot.Config;
using ComfyUiRocmLauncher.Core.QqBot.Pipeline;

namespace ComfyUiRocmLauncher.Core.QqBot;

/// <summary>
/// 启动器内的 QQ 机器人托管服务：串行化启停/重启、8 秒网关拉起节流（避开 /gateway 频率限制）、
/// 运行中保存后热重载，以及不连 QQ 网关的本地链路模拟。
/// </summary>
public sealed class QqBotService : IAsyncDisposable
{
    internal static TimeSpan MinRestartInterval { get; set; } = TimeSpan.FromSeconds(8);

    private readonly string _dataRoot;
    private readonly string _logDirectory;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly SemaphoreSlim _simulationGate = new(1, 1);
    private readonly object _simulationSync = new();

    private BotHost? _host;
    private DateTimeOffset _lastStartAt = DateTimeOffset.MinValue;
    private string? _statusOverride;
    private CancellationTokenSource? _simulationCts;
    private volatile bool _isSimulationRunning;

    public QqBotService(string dataRoot, string? logDirectory = null)
    {
        _dataRoot = Path.GetFullPath(dataRoot);
        _logDirectory = Path.GetFullPath(logDirectory ?? Path.Combine(_dataRoot, "logs"));
        BotLog.ConfigureDirectory(_logDirectory);
    }

    public string DataRoot => _dataRoot;
    public string ConfigDirectory => Path.Combine(_dataRoot, "config");
    public string LogDirectory => _logDirectory;
    public string OutputDirectory => Path.Combine(_dataRoot, "output");

    public BotState State => _host?.State ?? BotState.Stopped;
    public string StatusText => _statusOverride ?? _host?.StatusText ?? "未启动";
    public string? LastError => _host?.LastError;
    public int WaitingCount => _host?.WaitingCount ?? 0;
    public int EnabledCommandCount => _host?.EnabledCommandCount ?? 0;
    public bool IsSimulationRunning => _isSimulationRunning;
    public bool IsOperationInProgress => _operationGate.CurrentCount == 0;

    public event Action? Changed;

    private readonly object _startCancelSync = new();
    private CancellationTokenSource? _startCancelSignal;

    public Task StartAsync(BotSettings settings, WorkflowRegistry registry, CancellationToken ct = default) =>
        StartOrRestartAsync(settings, registry, skipIfAlreadyRunning: true, ct);

    public Task RestartAsync(BotSettings settings, WorkflowRegistry registry, CancellationToken ct = default) =>
        StartOrRestartAsync(settings, registry, skipIfAlreadyRunning: false, ct);

    private async Task StartOrRestartAsync(BotSettings settings, WorkflowRegistry registry, bool skipIfAlreadyRunning, CancellationToken ct)
    {
        CancellationTokenSource stopSignal;
        lock (_startCancelSync)
        {
            _startCancelSignal = new CancellationTokenSource();
            stopSignal = _startCancelSignal;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopSignal.Token);

        try
        {
            await _operationGate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch
        {
            ClearStopSignal(stopSignal);
            throw;
        }

        try
        {
            if (skipIfAlreadyRunning && _host?.State is BotState.Running or BotState.Starting) return;
            await ThrottleAsync(linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            _statusOverride = null;
            var host = EnsureHost(settings, registry);
            await host.RestartAsync(settings, registry, linked.Token).ConfigureAwait(false);
            _lastStartAt = DateTimeOffset.UtcNow;
        }
        finally
        {
            _statusOverride = null;
            ClearStopSignal(stopSignal);
            NotifyChanged();
            _operationGate.Release();
        }
    }

    private void ClearStopSignal(CancellationTokenSource stopSignal)
    {
        lock (_startCancelSync)
        {
            if (ReferenceEquals(_startCancelSignal, stopSignal)) _startCancelSignal = null;
        }
        stopSignal.Dispose();
    }

    public async Task<bool> ReloadIfRunningAsync(BotSettings settings, WorkflowRegistry registry, CancellationToken ct = default)
    {
        await _operationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_host is null || _host.State is not (BotState.Running or BotState.Starting)) return false;
            await ThrottleAsync(ct).ConfigureAwait(false);
            _statusOverride = null;
            await _host.ReloadAsync(settings, registry, ct).ConfigureAwait(false);
            _lastStartAt = DateTimeOffset.UtcNow;
            return true;
        }
        finally
        {
            _statusOverride = null;
            NotifyChanged();
            _operationGate.Release();
        }
    }

    /// <summary>停止总是把清理做完，不因调用方令牌取消而半途释放 HttpClient。</summary>
    public async Task StopAsync()
    {
        lock (_startCancelSync)
        {
            try { _startCancelSignal?.Cancel(); } catch (ObjectDisposedException) { }
        }

        await _operationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_host is not null) await _host.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            NotifyChanged();
            _operationGate.Release();
        }
    }

    public void CancelSimulation()
    {
        lock (_simulationSync) _simulationCts?.Cancel();
    }

    /// <summary>
    /// 本地链路验证：不连 QQ 网关、不换 token，直接走解析/预算/队列/ComfyUI 出图，
    /// 把本应发给 QQ 的文字与图片路径作为结果返回。
    /// </summary>
    public async Task<IReadOnlyList<string>> SimulateAsync(
        string content, BotSettings settings, WorkflowRegistry registry, CancellationToken ct = default)
    {
        settings.Normalize();
        await _simulationGate.WaitAsync(ct).ConfigureAwait(false);

        CancellationTokenSource linked;
        lock (_simulationSync)
        {
            _simulationCts = linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        }
        _isSimulationRunning = true;
        NotifyChanged();

        try
        {
            var token = linked.Token;
            using var comfyHttp = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
            })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };

            var replies = new List<string>();
            var comfy = new ComfyClient(comfyHttp, settings.Comfy, _dataRoot);
            var queue = new JobQueue();
            var channel = new CallbackReplyChannel(
                (target, text, _) =>
                {
                    lock (replies) replies.Add(text);
                    BotLog.Info("simulate", $"回话：{text}");
                    return Task.CompletedTask;
                },
                (target, image, _) =>
                {
                    var summary = $"图片已生成：{image.FilePath}（{image.Bytes / 1024} KB）";
                    lock (replies) replies.Add(summary);
                    BotLog.Info("simulate", summary);
                    return Task.CompletedTask;
                });
            var pipeline = new BotPipeline(settings, registry, queue, comfy, channel);
            var worker = Task.Run(() => pipeline.WorkerLoopAsync(token), CancellationToken.None);
            try
            {
                await pipeline.SimulateAsync(content, token).ConfigureAwait(false);
            }
            finally
            {
                try { await linked.CancelAsync().ConfigureAwait(false); } catch { }
                try { await worker.ConfigureAwait(false); } catch { }
            }

            lock (replies) return replies.ToArray();
        }
        finally
        {
            lock (_simulationSync)
            {
                _simulationCts?.Dispose();
                _simulationCts = null;
            }
            _isSimulationRunning = false;
            NotifyChanged();
            _simulationGate.Release();
        }
    }

    public static async Task<(bool Ok, string Message)> ProbeAsync(BotSettings settings, CancellationToken ct = default) =>
        await BotHost.ProbeAsync(settings, ct).ConfigureAwait(false);

    private BotHost EnsureHost(BotSettings settings, WorkflowRegistry registry)
    {
        if (_host is not null) return _host;
        _host = new BotHost(_dataRoot, settings, registry, _logDirectory);
        _host.Changed += OnHostChanged;
        return _host;
    }

    private async Task ThrottleAsync(CancellationToken ct)
    {
        var wait = MinRestartInterval - (DateTimeOffset.UtcNow - _lastStartAt);
        if (wait <= TimeSpan.Zero) return;

        _statusOverride = $"等待 {wait.TotalSeconds:0.#} 秒后连接网关（避开接口频率限制）…";
        NotifyChanged();
        await Task.Delay(wait, ct).ConfigureAwait(false);
    }

    private void OnHostChanged() => NotifyChanged();

    private void NotifyChanged()
    {
        if (Changed is not { } handlers) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action)handler)(); }
            catch { /* 单个 UI 订阅者异常不影响托管状态 */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        CancelSimulation();
        await StopAsync().ConfigureAwait(false);
        if (_host is not null)
        {
            _host.Changed -= OnHostChanged;
            await _host.DisposeAsync().ConfigureAwait(false);
            _host = null;
        }
    }
}
