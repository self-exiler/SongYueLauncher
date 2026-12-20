using QqComfyBot.Comfy;
using QqComfyBot.Config;
using QqComfyBot.Pipeline;
using QqComfyBot.Qq;

namespace QqComfyBot;

public enum BotState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Failed,
}

/// <summary>
/// 把「读配置 -> 建客户端 -> 起队列 -> 连网关」这一整套装配收成一个对象,
/// 由启动器显式启停，运行时不读取凭据文件。
/// </summary>
public sealed class BotHost : IAsyncDisposable
{
    private readonly string _root;

    private readonly BotSettings _settings;
    private readonly WorkflowRegistry _registry;

    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private Task? _gatewayTask;
    private HttpClient? _apiHttp;
    private HttpClient? _comfyHttp;
    private GatewayClient? _gateway;
    private JobQueue? _queue;

    public BotHost(string root, BotSettings settings, WorkflowRegistry registry)
    {
        _root = root;
        _settings = settings;
        _registry = registry;

        // 无论从控制台还是面板启动, 都把日志按天落盘, 事后才能回溯多群并发问题
        Log.Configure(root);
    }

    public BotState State { get; private set; } = BotState.Stopped;

    public string StatusText { get; private set; } = "未启动";

    public string? LastError { get; private set; }

    public int WaitingCount => _queue?.WaitingCount ?? 0;

    public int EnabledCommandCount => _registry.Enabled.Count();

    public async Task StartAsync()
    {
        if (State is BotState.Running or BotState.Starting)
            return;

        LastError = null;
        SetState(BotState.Starting, "正在启动…");

        try
        {
            if (string.IsNullOrWhiteSpace(_settings.Qq.AppId) || string.IsNullOrWhiteSpace(_settings.Qq.AppSecret))
                throw new InvalidOperationException("AppID / AppSecret 未配置");

            _apiHttp = CreateQqHttpClient();
            _apiHttp.DefaultRequestHeaders.UserAgent.ParseAdd("QqComfyBot/0.2");

            _comfyHttp = CreateComfyHttpClient();

            var tokens = new TokenProvider(_apiHttp, _settings.Qq);
            var chatApi = new ChatApi(_apiHttp, tokens, _settings);
            var comfy = new ComfyClient(_comfyHttp, _settings.Comfy, _root);
            _queue = new JobQueue(_settings.Pipeline);

            var channel = new QqReplyChannel(chatApi, _settings.Pipeline);
            var pipeline = new BotPipeline(_settings, _registry, _queue, comfy, channel);

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _workerTask = Task.Run(() => pipeline.WorkerLoopAsync(token), token);

            _gateway = new GatewayClient(_apiHttp, tokens, _settings);
            _gateway.StatusChanged += status => SetStatus(status);
            _gateway.MessageReceived += message => pipeline.HandleMessageAsync(message, token);

            SetState(BotState.Running, "连接中…");
            var gateway = _gateway;
            _gatewayTask = Task.Run(() => gateway.RunAsync(token), token);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log.Error("host", "启动失败", ex);
            await StopAsync().ConfigureAwait(false);
            SetState(BotState.Failed, "启动失败");
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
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
                // 关闭时令牌到期后立即进入资源释放，不能让单个后台任务拖住窗口退出。
                await Task.WhenAny(task, Task.Delay(3000, ct)).ConfigureAwait(false);
            }
            catch { /* 停止过程中的异常无需上报 */ }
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

    /// <summary>探活: ComfyUI 是否可达 + token 能否换取。面板的「测试连接」用它。</summary>
    public static async Task<(bool Ok, string Message)> ProbeAsync(BotSettings settings, CancellationToken ct = default)
    {
        using var comfyHttp = CreateComfyHttpClient();
        using var apiHttp = CreateQqHttpClient();

        try
        {
            using var response = await comfyHttp.GetAsync($"{settings.Comfy.BaseUrl.TrimEnd('/')}/system_stats", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return (false, $"ComfyUI 返回 HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (false, $"ComfyUI 连不上: {ex.Message}");
        }

        try
        {
            var tokens = new TokenProvider(apiHttp, settings.Qq);
            await tokens.GetAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (false, $"开放平台鉴权失败: {ex.Message}");
        }

        return (true, "ComfyUI 与开放平台均正常");
    }

    private void SetStatus(string status)
    {
        StatusText = status;
    }

    private void SetState(BotState state, string status)
    {
        State = state;
        StatusText = status;
    }

    internal static HttpClient CreateComfyHttpClient() => new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }) { Timeout = TimeSpan.FromSeconds(30) };

    private static HttpClient CreateQqHttpClient() => new(new SocketsHttpHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(20) };

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
