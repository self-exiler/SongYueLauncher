using Microsoft.UI.Dispatching;
using ComfyUiRocmLauncher.Core.Ai;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.QqBot;
using ComfyUiRocmLauncher.Core.QqBot.Config;
using ComfyUiRocmLauncher.Core.Services;
using ComfyUiRocmLauncher.GUI.Helpers;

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
    private PromptComposerFacade? _promptComposer;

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

        QqBot = new QqBotService(
            Path.Combine(ConfigService.RootDirectoryPath, "qqbot"),
            ConfigService.LogDirectory);
        BotLog.MinLevel = Settings.QqBot.ParseBotLogLevel();
        Machine.StateChanged += OnMachineStateChanged;

        Tasks = new TaskRunner();
        Tasks.BusyChanged += Machine.ReportEnvBusy;

        _saveTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _saveTimer.Interval = TimeSpan.FromMilliseconds(400);
        _saveTimer.IsRepeating = false;
        _saveTimer.Tick += (_, _) => FlushSave();
    }

    public ConfigService ConfigService { get; }

    public LogService Log { get; }

    public LaunchService Launch { get; }

    /// <summary>QQ 机器人托管服务（进程内运行，随启动器退出停止）。</summary>
    public QqBotService QqBot { get; }

    public string DecryptQqBotSecret() => DpapiProtector.Unprotect(Settings.QqBot.AppSecretCipher);

    public string ProtectQqBotSecret(string plain) => DpapiProtector.Protect(plain, DpapiProtector.QqBotDescription);

    public BotSettings BuildQqBotSettings() => Settings.QqBot.ToBotSettings(
        DecryptQqBotSecret(),
        ArgsBuilder.DeriveBrowserUrl(Settings.Args, Settings.ExtraArgs));

    private bool _wasLaunchRunning;
    private bool _qqBotAutoStartInFlight;

    private void OnMachineStateChanged(LaunchState previousState)
    {
        var running = Machine.LaunchState == LaunchState.Running;
        if (!running)
        {
            _wasLaunchRunning = false;
            return;
        }
        if (_wasLaunchRunning) return;
        _wasLaunchRunning = true;
        if (Settings.QqBot.AutoStartWithComfyUi && QqBot.State is not (BotState.Running or BotState.Starting))
            _ = AutoStartQqBotAsync();
    }

    private async Task AutoStartQqBotAsync()
    {
        if (_qqBotAutoStartInFlight || _disposed) return;
        _qqBotAutoStartInFlight = true;
        try
        {
            if (ShutdownToken.IsCancellationRequested) return;
            WorkflowRegistry registry;
            try
            {
                registry = WorkflowRegistry.Load(QqBot.DataRoot, allowMissing: true);
            }
            catch (Exception ex)
            {
                Log.Append($"[QQBot] 自动启动跳过：工作流配置无效（{ex.Message}）");
                return;
            }

            if (string.IsNullOrWhiteSpace(DecryptQqBotSecret()))
            {
                Log.Append("[QQBot] 自动启动跳过：AppSecret 未配置或无法解密");
                return;
            }

            await QqBot.StartAsync(BuildQqBotSettings(), registry, ShutdownToken);
            if (QqBot.State == BotState.Running)
                Log.Append("[QQBot] 已随 ComfyUI 就绪自动启动");
            else
                Log.Append($"[QQBot] 自动启动未完成：{QqBot.LastError ?? QqBot.StatusText}");
        }
        catch (OperationCanceledException) when (ShutdownToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Append($"[QQBot] 自动启动失败：{ex.Message}");
        }
        finally
        {
            _qqBotAutoStartInFlight = false;
        }
    }

    /// <summary>环境任务调度器（全局单任务互斥，供环境与更新页使用）。</summary>
    public TaskRunner Tasks { get; }

    /// <summary>首次打开 AI 分析时创建客户端，请求仍读取最新配置。</summary>
    public ComfyUiAiService Ai => _ai ??= new(() => AiApiOptionsFactory.From(Settings));

    /// <summary>首次打开提示词编写页时创建服务，后续读取最新 API 与技能目录配置。</summary>
    public PromptComposerFacade PromptComposer => _promptComposer ??=
        new(() => AiApiOptionsFactory.From(Settings), () => Settings.PromptComposer.SkillDirectory);

    public AppConfig Settings { get; }

    /// <summary>窗口最终关闭时取消短时后台检测与 AI 请求，已取消的令牌在 Dispose 后仍可安全读取。</summary>
    public CancellationToken ShutdownToken { get; }

    /// <summary>应用状态机（启动流程 + 环境任务忙碌位的唯一真相）。</summary>
    public AppStateMachine Machine { get; }

    /// <summary>对外展示状态：直接取状态机，不再由两处状态互相同步。</summary>
    public LaunchState State => Machine.State;

    /// <summary>转发状态机的状态变化（界面只订阅这一处）。</summary>
    public event Action<LaunchState>? StateChanged;

    /// <summary>防抖保存：连续编辑（如文本框逐字符）合并为一次落盘。</summary>
    public void Save()
    {
        if (_disposed) return;
        _savePending = true;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>清除 AppData 配置后暂停本会话配置回写；下次启动重新加载默认配置。</summary>
    public bool ConfigSaveSuppressed { get; private set; }

    public void SuppressConfigSave()
    {
        _saveTimer.Stop();
        _savePending = false;
        ConfigSaveSuppressed = true;
        ConfigService.SuppressFutureSaves();
    }

    /// <summary>立即落盘待写配置（窗口关闭前调用）；无待写变更时为空操作。</summary>
    public void FlushSave()
    {
        _saveTimer.Stop();
        if (ConfigSaveSuppressed)
        {
            _savePending = false;
            return;
        }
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
        _gpuDetection ??= Task.Run(() => (GpuInfoService.GetAmdGpuName(), ToolchainService.DetectArch()), ShutdownToken);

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
        Machine.StateChanged -= OnMachineStateChanged;
        try { QqBot.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        catch { /* 退出兜底：不阻断其余资源释放 */ }
        _ai?.Dispose();
        _promptComposer?.Dispose();
        Log.EndSession();
        StateChanged = null;
        _lifetime.Dispose();
    }
}
