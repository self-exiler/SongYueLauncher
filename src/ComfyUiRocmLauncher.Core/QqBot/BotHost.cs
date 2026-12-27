using ComfyUiRocmLauncher.Core.QqBot.Comfy;
using ComfyUiRocmLauncher.Core.QqBot.Config;
using ComfyUiRocmLauncher.Core.QqBot.Pipeline;
using ComfyUiRocmLauncher.Core.QqBot.Qq;

namespace ComfyUiRocmLauncher.Core.QqBot;

public enum BotState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Failed,
}

/// <summary>
/// 把「校验配置 -> 建客户端 -> 起队列 -> 连网关」整套装配收成一个可安全启停的对象。
/// 启停通过生命周期信号量串行化，避免界面连点造成网关任务或 HttpClient 泄漏。
/// </summary>
public sealed class BotHost : IAsyncDisposable
{
    private readonly string _root;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private BotSettings _settings;
    private WorkflowRegistry _registry;

    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private Task? _gatewayTask;
    private HttpClient? _apiHttp;
    private HttpClient? _comfyHttp;
    private GatewayClient? _gateway;
    private JobQueue? _queue;

    public BotHost(string root, BotSettings settings, WorkflowRegistry registry, string? logDirectory = null)
    {
        _root = root;
        _settings = settings;
        _registry = registry;
        BotLog.ConfigureDirectory(logDirectory ?? Path.Combine(root, "logs"));
    }

    public BotState State { get; private set; } = BotState.Stopped;
    public string StatusText { get; private set; } = "未启动";
    public string? LastError { get; private set; }
    public int WaitingCount => _queue?.WaitingCount ?? 0;
    public int EnabledCommandCount => _registry.Enabled.Count();

    /// <summary>状态或文案变化时触发，UI 侧负责切回 UI 线程。</summary>
    public event Action? Changed;

    public async Task ReloadAsync(BotSettings settings, WorkflowRegistry registry, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wasActive = State is BotState.Running or BotState.Starting;
            if (wasActive) await StopCoreAsync().ConfigureAwait(false);
            _settings = settings;
            _registry = registry;
            if (wasActive) await StartCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task RestartAsync(BotSettings settings, WorkflowRegistry registry, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            _settings = settings;
            _registry = registry;
            await StartCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try { await StartCoreAsync().ConfigureAwait(false); }
        finally { _lifecycleGate.Release(); }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { _lifecycleGate.Release(); }
    }

    private async Task StartCoreAsync()
    {
        if (State is BotState.Running or BotState.Starting) return;

        LastError = null;
        SetState(BotState.Starting, "正在启动…");
        try
        {
            _settings.Normalize();
            if (string.IsNullOrWhiteSpace(_settings.Qq.AppId) || string.IsNullOrWhiteSpace(_settings.Qq.AppSecret))
                throw new InvalidOperationException("AppID / AppSecret 未配置");
            if (!_registry.Enabled.Any())
                throw new InvalidOperationException("没有已启用的工作流指令，请先在「工作流与指令」中添加并启用至少一个工作流");

            _apiHttp = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            _apiHttp.DefaultRequestHeaders.UserAgent.ParseAdd("SongYueLauncher-QqBot/1.0");

            // ComfyUI 必须绕开系统代理，否则开启 HTTP 代理时会拿到 502。
            _comfyHttp = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };

            var tokens = new TokenProvider(_apiHttp, _settings.Qq);
            var chatApi = new ChatApi(_apiHttp, tokens, _settings);
            var comfy = new ComfyClient(_comfyHttp, _settings.Comfy, _root);
            _queue = new JobQueue();

            var channel = new QqReplyChannel(chatApi, _settings.Pipeline);
            var pipeline = new BotPipeline(_settings, _registry, _queue, comfy, channel);

            _cts = new CancellationTokenSource();
            var lifetimeToken = _cts.Token;
            _workerTask = Task.Run(() => pipeline.WorkerLoopAsync(lifetimeToken), CancellationToken.None);

            var gateway = new GatewayClient(_apiHttp, tokens, _settings);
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
        if (State == BotState.Stopped) return;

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
        using var comfyHttp = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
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

    private void SetStatus(string status)
    {
        StatusText = status;
        NotifyChanged();
    }

    private void SetState(BotState state, string status)
    {
        State = state;
        StatusText = status;
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        if (Changed is not { } handlers) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action)handler)(); }
            catch { /* UI 订阅异常不能打断网关状态回调 */ }
        }
    }

    private static string Truncate(string text, int max)
    {
        text = text.Replace('\n', ' ').Replace('\r', ' ');
        return text.Length <= max ? text : text[..max] + "…";
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifecycleGate.Dispose();
    }
}
