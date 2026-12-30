using ComfyUiRocmLauncher.QqBot.Comfy;
using ComfyUiRocmLauncher.QqBot.Config;
using ComfyUiRocmLauncher.QqBot.Pipeline;
using ComfyUiRocmLauncher.QqBot.Qq;

namespace ComfyUiRocmLauncher.QqBot;

public enum BotState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Failed,
}

/// <summary>
/// 启动器内的 QQ 机器人托管服务：校验配置并装配客户端/队列/网关、串行化启停与热重载、
/// 8 秒网关拉起节流（避开 /gateway 频率限制），以及不连 QQ 网关的本地链路模拟。
/// </summary>
public sealed class QqBotService : IAsyncDisposable
{
    internal static TimeSpan MinRestartInterval { get; set; } = TimeSpan.FromSeconds(8);

    private readonly string _dataRoot;
    private readonly string _logDirectory;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly SemaphoreSlim _simulationGate = new(1, 1);
    private readonly object _simulationSync = new();
    private readonly object _startCancelSync = new();

    private BotSettings? _settings;
    private WorkflowRegistry? _registry;

    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private Task? _gatewayTask;
    private HttpClient? _apiHttp;
    private HttpClient? _comfyHttp;
    private GatewayClient? _gateway;
    private JobQueue? _queue;

    private BotState _state = BotState.Stopped;
    private string _statusText = "未启动";
    private DateTimeOffset _lastStartAt = DateTimeOffset.MinValue;
    private string? _statusOverride;
    private CancellationTokenSource? _startCancelSignal;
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

    public BotState State => _state;
    public string StatusText => _statusOverride ?? _statusText;
    public string? LastError { get; private set; }
    public int WaitingCount => _queue?.WaitingCount ?? 0;
    public int EnabledCommandCount => _registry?.Enabled.Count() ?? 0;
    public bool IsSimulationRunning => _isSimulationRunning;
    public bool IsOperationInProgress => _operationGate.CurrentCount == 0;

    /// <summary>状态或文案变化时触发，UI 侧负责切回 UI 线程。</summary>
    public event Action? Changed;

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
            if (skipIfAlreadyRunning && _state is BotState.Running or BotState.Starting) return;
            await ThrottleAsync(linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            _statusOverride = null;
            await StopCoreAsync().ConfigureAwait(false);
            _settings = settings;
            _registry = registry;
            await StartCoreAsync().ConfigureAwait(false);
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
            if (_state is not (BotState.Running or BotState.Starting)) return false;
            await ThrottleAsync(ct).ConfigureAwait(false);
            _statusOverride = null;
            var wasActive = _state is BotState.Running or BotState.Starting;
            if (wasActive) await StopCoreAsync().ConfigureAwait(false);
            _settings = settings;
            _registry = registry;
            if (wasActive) await StartCoreAsync().ConfigureAwait(false);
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
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            NotifyChanged();
            _operationGate.Release();
        }
    }

    private async Task StartCoreAsync()
    {
        if (_state is BotState.Running or BotState.Starting) return;

        LastError = null;
        SetState(BotState.Starting, "正在启动…");
        try
        {
            var settings = _settings ?? throw new InvalidOperationException("未提供机器人配置");
            var registry = _registry ?? WorkflowRegistry.Empty;
            settings.Normalize();
            if (string.IsNullOrWhiteSpace(settings.Qq.AppId) || string.IsNullOrWhiteSpace(settings.Qq.AppSecret))
                throw new InvalidOperationException("AppID / AppSecret 未配置");
            if (!registry.Enabled.Any())
                throw new InvalidOperationException("没有已启用的工作流指令，请先在「工作流与指令」中添加并启用至少一个工作流");

            _apiHttp = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            _apiHttp.DefaultRequestHeaders.UserAgent.ParseAdd("SongYueLauncher-QqBot/1.0");

            // ComfyUI 必须绕开系统代理，否则开启 HTTP 代理时会拿到 502。
            _comfyHttp = ComfyHttp.CreateLongLived();

            var tokens = new TokenProvider(_apiHttp, settings.Qq);
            var chatApi = new ChatApi(_apiHttp, tokens, settings);
            var comfy = new ComfyClient(_comfyHttp, settings.Comfy, _dataRoot);
            _queue = new JobQueue();

            var channel = new QqReplyChannel(chatApi, settings.Pipeline);
            var pipeline = new BotPipeline(settings, registry, _queue, comfy, channel);

            _cts = new CancellationTokenSource();
            var lifetimeToken = _cts.Token;
            _workerTask = Task.Run(() => pipeline.WorkerLoopAsync(lifetimeToken), CancellationToken.None);

            var gateway = new GatewayClient(_apiHttp, tokens, settings);
            gateway.StatusChanged += status => SetStatus(status);
            gateway.MessageReceived += message =>
            {
                if (lifetimeToken.IsCancellationRequested) return Task.CompletedTask;
                var kind = message.Kind == ChatKind.C2C ? "单聊" : "群聊";
                BotLog.Info("event",
                    $"收到{kind}消息 会话={message.ConversationOpenId} 发送者={message.AuthorOpenId} " +
                    $"msgId={message.MessageId} content={Truncate(message.Content, 60)}");
                return pipeline.HandleMessageAsync(message, lifetimeToken);
            };

            _gateway = gateway;
            _gatewayTask = Task.Run(() => gateway.RunAsync(lifetimeToken), CancellationToken.None);
            SetState(BotState.Running, "连接中…");
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            BotLog.Error("host", "启动失败", ex);
            await StopCoreAsync().ConfigureAwait(false);
            SetState(BotState.Failed, "启动失败");
        }
    }

    private async Task StopCoreAsync()
    {
        if (_state == BotState.Stopped) return;

        SetState(BotState.Stopping, "正在停止…");
        try
        {
            if (_cts is not null) await _cts.CancelAsync().ConfigureAwait(false);
        }
        catch { /* 已释放 */ }

        foreach (var task in new[] { _gatewayTask, _workerTask })
        {
            if (task is null) continue;
            try
            {
                var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
                // 真正 await 已结束的任务以观察异常，Task.WhenAny 本身不会抛出内部任务异常。
                if (ReferenceEquals(completed, task)) await task.ConfigureAwait(false);
            }
            catch { /* 停止过程中的取消与异常均无需上报 */ }
        }

        _gatewayTask = null;
        _workerTask = null;
        _gateway = null;
        _queue = null;

        _cts?.Dispose();
        _cts = null;
        _apiHttp?.Dispose();
        _apiHttp = null;
        _comfyHttp?.Dispose();
        _comfyHttp = null;

        SetState(BotState.Stopped, "未启动");
    }

    /// <summary>探活：ComfyUI /system_stats 可达 + 开放平台 token 可换取。</summary>
    public static async Task<(bool Ok, string Message)> ProbeAsync(BotSettings settings, CancellationToken ct = default)
    {
        try { settings.Normalize(); }
        catch (Exception ex) { return (false, ex.Message); }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var comfyHttp = ComfyHttp.CreateProbe();
        using var apiHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        try
        {
            using var response = await comfyHttp.GetAsync($"{settings.Comfy.BaseUrl.TrimEnd('/')}/system_stats", linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return (false, $"ComfyUI 返回 HTTP {(int)response.StatusCode}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return (false, $"ComfyUI 连不上：{ex.Message}");
        }

        try
        {
            var tokens = new TokenProvider(apiHttp, settings.Qq);
            await tokens.GetAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return (false, $"开放平台鉴权失败：{ex.Message}");
        }

        return (true, "ComfyUI 与开放平台均正常");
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
            using var comfyHttp = ComfyHttp.CreateLongLived();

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

    private async Task ThrottleAsync(CancellationToken ct)
    {
        var wait = MinRestartInterval - (DateTimeOffset.UtcNow - _lastStartAt);
        if (wait <= TimeSpan.Zero) return;

        _statusOverride = $"等待 {wait.TotalSeconds:0.#} 秒后连接网关（避开接口频率限制）…";
        NotifyChanged();
        await Task.Delay(wait, ct).ConfigureAwait(false);
    }

    private void SetStatus(string status)
    {
        _statusText = status;
        NotifyChanged();
    }

    private void SetState(BotState state, string status)
    {
        _state = state;
        _statusText = status;
        NotifyChanged();
    }

    private static string Truncate(string text, int max)
    {
        text = text.Replace('\n', ' ').Replace('\r', ' ');
        return text.Length <= max ? text : text[..max] + "…";
    }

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
        _operationGate.Dispose();
        _simulationGate.Dispose();
    }
}
