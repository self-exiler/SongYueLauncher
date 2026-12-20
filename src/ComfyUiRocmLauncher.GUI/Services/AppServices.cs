using Microsoft.UI.Dispatching;
using ComfyUiRocmLauncher.Core.Ai;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.GUI.Services;

/// <summary>
/// GUI 侧的服务容器：持有配置、日志、启动服务与全局状态机（SRS 2.4）。
/// 页面通过它访问 Core，不直接互相依赖。
/// </summary>
public sealed class AppServices : IDisposable
{
    private readonly DispatcherQueueTimer _saveTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _savePending;
    private bool _disposed;
    private ComfyUiAiService? _ai;
    private QqBotService? _qqBot;

    public AppServices()
    {
        ConfigService = new ConfigService();
        Settings = ConfigService.Load();
        Log = new LogService(ConfigService.LogDirectory);
        ShutdownToken = _lifetime.Token;

        // 单一状态机：启动流程与环境任务都汇报到这里，界面只订阅它（SRS 2.4）
        Machine = new AppStateMachine();
        Machine.StateChanged += state => StateChanged?.Invoke(state);

        Launch = new LaunchService(Log, Machine);

        Tasks = new TaskRunner(Machine, Log, Settings);

        _saveTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _saveTimer.Interval = TimeSpan.FromMilliseconds(400);
        _saveTimer.IsRepeating = false;
        _saveTimer.Tick += (_, _) => FlushSave();
    }

    public ConfigService ConfigService { get; }

    public LogService Log { get; }

    public LaunchService Launch { get; }

    public string BrowserUrl => Launch.GetBrowserUrl(Settings);

    /// <summary>环境任务调度器（全局单任务互斥，供环境与更新页使用）。</summary>
    public TaskRunner Tasks { get; }
    public PluginUpdateService PluginUpdates { get; } = new();

    /// <summary>首次打开 AI 分析时创建客户端，请求仍读取最新配置。</summary>
    public ComfyUiAiService Ai => _ai ??= new(() => AiApiOptionsFactory.From(Settings));

    public QqBotService QqBot => _qqBot ??= new(Path.Combine(ConfigService.RootDirectoryPath, "qq-bot"));
    public bool IsQqBotActive => _qqBot?.IsActive == true;
    public Task StopQqBotAsync(CancellationToken ct = default) => _qqBot?.StopAsync(ct) ?? Task.CompletedTask;

    public AppConfig Settings { get; }

    /// <summary>窗口最终关闭时取消短时后台检测与 AI 请求，已取消的令牌在 Dispose 后仍可安全读取。</summary>
    public CancellationToken ShutdownToken { get; }

    /// <summary>应用状态机（启动流程 + 环境任务忙碌位的唯一真相）。</summary>
    public AppStateMachine Machine { get; }

    /// <summary>对外展示状态：直接取状态机，不再由两处状态互相同步。</summary>
    public LaunchState State => Machine.State;

    /// <summary>转发状态机的状态变化（界面只订阅这一处）。</summary>
    public event Action<LaunchState>? StateChanged;

    public event Action? ThemeChanged;

    /// <summary>立即落盘前给仍持有未失焦草稿的页面一次提交机会。</summary>
    public event Action? BeforeFlushSave;

    public void SetTheme(string theme)
    {
        var previous = Settings.Theme;
        Settings.Theme = theme;
        if (Settings.Theme == previous) return;

        Save();
        ThemeChanged?.Invoke();
    }

    /// <summary>防抖保存：连续编辑（如文本框逐字符）合并为一次落盘。</summary>
    public void Save()
    {
        if (_disposed) return;
        _savePending = true;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>立即落盘待写配置（窗口关闭前调用）；无待写变更时为空操作。</summary>
    public void FlushSave()
    {
        _saveTimer.Stop();
        // 文本框改为失焦提交后，关闭窗口时焦点可能仍停在输入框；先让页面提交草稿，再统一落盘。
        BeforeFlushSave?.Invoke();
        _saveTimer.Stop(); // 提交草稿会重新启动防抖定时器，本次立即保存后不再重复排队。
        if (!_savePending) return;
        try
        {
            ConfigService.Save(Settings);
            _savePending = false; // 写失败仍保留待写位，后续编辑或最终关闭会重试。
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Append($"[启动器] 警告：配置写入失败：{ex.Message}");
        }
    }

    private Task<(string Name, ArchInfo Arch)>? _gpuDetection;
    private Task<string>? _versionRefresh;
    private (string Directory, string? GitExe) _versionTarget;

    /// <summary>首页和环境页共用一次后台硬件检测，避免在界面线程等待 WMI。</summary>
    public Task<(string Name, ArchInfo Arch)> DetectGpuAsync() =>
        _gpuDetection ??= Task.Run(ToolchainService.DetectGpu, ShutdownToken);

    /// <summary>刷新真实 Git HEAD；无法取得时读取本地版本文件。同一目标的并发查询共用任务。</summary>
    public Task<string> RefreshVersionAsync(string directory, string? gitExe)
    {
        if (_versionRefresh is { IsCompleted: false } &&
            string.Equals(_versionTarget.Directory, directory, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_versionTarget.GitExe, gitExe, StringComparison.OrdinalIgnoreCase)) return _versionRefresh;

        _versionTarget = (directory, gitExe);
        return _versionRefresh = Task.Run(async () =>
        {
            if (string.IsNullOrWhiteSpace(directory)) return "unknown";
            var input = new AppConfig { ComfyUiDir = directory, GitExe = gitExe };
            var git = await RepoService.DetectGitHeadAsync(input, ShutdownToken).ConfigureAwait(false);
            if (git is not null) return git;

            var hash = RepoService.ReadLocalHash(directory);
            if (!string.IsNullOrEmpty(hash)) return RepoService.ShortHash(hash);
            var version = RepoService.ReadComfyVersion(directory);
            return version is null ? "unknown" : "v" + version;
        }, ShutdownToken);
    }

    public void Dispose()
    {
        if (_disposed) return;
        FlushSave();
        _disposed = true;
        _saveTimer.Stop();
        _lifetime.Cancel();
        Tasks.Cancel();
        _ai?.Dispose();
        Log.EndSession();
        StateChanged = null;
        BeforeFlushSave = null;
        _lifetime.Dispose();
    }
}
