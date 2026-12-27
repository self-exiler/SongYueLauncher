using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using ComfyUiRocmLauncher.Core.Ai;
using ComfyUiRocmLauncher.Core.Localization;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.QqBot;
using ComfyUiRocmLauncher.Core.Services;
using ComfyUiRocmLauncher.GUI.Helpers;

namespace ComfyUiRocmLauncher.GUI.Views;

public sealed partial class SettingsPage : Page
{
    public const string RepoUrl = "https://github.com/self-exiler/SongYueLauncher";
    private const string ReleasesUrl = RepoUrl + "/releases";

    private bool _suppressEvents;
    private bool _cleaning;
    private int _usageVersion;
    private CancellationTokenSource? _aiTestCts;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private string RootPath => App.Services.ConfigService.RootDirectoryPath;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _suppressEvents = true;
        try
        {
            LocalizeComboItems(ThemeCombo);
            LocalizeComboItems(LanguageCombo);
            var theme = AppConfig.NormalizeTheme(App.Services.Settings.Theme);
            SelectByTag(ThemeCombo, theme);
            SelectByTag(LanguageCombo, Localizer.NormalizePreference(App.Services.Settings.Language));
        }
        finally
        {
            _suppressEvents = false;
        }

        DataDirText.Text = RootPath;
        VersionText.Text = "v" + GetAppVersion();
        GitHubUrlText.Text = RepoUrl;
        RefreshLanguageStatus();
        if (App.Services.ConfigSaveSuppressed) ConfigSuppressedPanel.Visibility = Visibility.Visible;
        LoadAiApiForm();
        _ = RefreshUsageAsync();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string s && s.Equals("api", StringComparison.OrdinalIgnoreCase))
        {
            DispatcherQueue.TryEnqueue(async () =>
            {
                await System.Threading.Tasks.Task.Delay(200);
                AiApiCard.StartBringIntoView();
            });
        }
    }

    // ---------- LLM API 配置卡（与 AI 日志诊断 / 提示词编写共用 AppConfig.AiApi） ----------

    private void LoadAiApiForm()
    {
        var cfg = App.Services.Settings.AiApi;
        AiBaseUrlBox.Text = cfg.BaseUrl;
        AiApiKeyBox.Password = string.Empty;
        AiApiKeyBox.PlaceholderText = string.IsNullOrWhiteSpace(cfg.ApiKeyCipher) ? "sk-..." : "已保存，留空表示不修改";
        AiModelBox.Text = cfg.Model;
        AiSearchEndpointBox.Text = cfg.SearchEndpoint;
        AiSearchKeyBox.Password = string.Empty;
        AiSearchKeyBox.PlaceholderText = string.IsNullOrWhiteSpace(cfg.SearchApiKeyCipher) ? "可选" : "已保存，留空表示不修改";
        AiTimeoutBox.Text = Math.Max(1, cfg.AnswerTimeoutMs / 60_000).ToString();
        AiEnableToolsToggle.IsOn = cfg.EnableTools;
    }

    private void SaveAiApi_Click(object sender, RoutedEventArgs e)
    {
        var cfg = App.Services.Settings.AiApi;
        if (!TryValidateBaseUrl(AiBaseUrlBox.Text, out var error))
        {
            SetAiApiStatus(error, false);
            return;
        }
        if (string.IsNullOrWhiteSpace(cfg.ApiKeyCipher) && string.IsNullOrWhiteSpace(AiApiKeyBox.Password))
        {
            SetAiApiStatus("请填写 API Key。", false);
            return;
        }

        try
        {
            // 加密全部成功后才改共享配置，避免留下半份新配置
            var apiKeyCipher = string.IsNullOrWhiteSpace(AiApiKeyBox.Password)
                ? cfg.ApiKeyCipher : DpapiProtector.Protect(AiApiKeyBox.Password);
            var searchKeyCipher = string.IsNullOrWhiteSpace(AiSearchKeyBox.Password)
                ? cfg.SearchApiKeyCipher : DpapiProtector.Protect(AiSearchKeyBox.Password);
            var minutes = int.TryParse(AiTimeoutBox.Text.Trim(), out var m) && m is >= 1 and <= 120 ? m : 10;

            cfg.BaseUrl = AiBaseUrlBox.Text.Trim();
            cfg.ApiKeyCipher = apiKeyCipher;
            cfg.Model = AiModelBox.Text.Trim();
            cfg.SearchEndpoint = AiSearchEndpointBox.Text.Trim();
            cfg.SearchApiKeyCipher = searchKeyCipher;
            cfg.EnableTools = AiEnableToolsToggle.IsOn;
            cfg.AnswerTimeoutMs = minutes * 60_000;
            App.Services.Save();
            App.Services.FlushSave();
            AiApiKeyBox.Password = string.Empty;
            AiSearchKeyBox.Password = string.Empty;
            LoadAiApiForm();
            SetAiApiStatus("AI API 配置已保存，AI 分析与提示词编写将读取最新配置。", true);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or InvalidOperationException
            or ArgumentException or PlatformNotSupportedException)
        {
            SetAiApiStatus("保存设置失败：" + ex.Message, false);
        }
    }

    private async void TestAiApi_Click(object sender, RoutedEventArgs e)
    {
        if (_aiTestCts is not null) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(App.Services.ShutdownToken);
        _aiTestCts = cts;
        SetAiApiTesting(true);
        try
        {
            var cfg = App.Services.Settings.AiApi;
            var key = !string.IsNullOrWhiteSpace(AiApiKeyBox.Password)
                ? AiApiKeyBox.Password
                : DpapiProtector.Unprotect(cfg.ApiKeyCipher);
            if (string.IsNullOrWhiteSpace(key))
            {
                SetAiApiStatus("请填写 API Key 后再测试连接。", false);
                return;
            }
            SetAiApiStatus("正在测试连接…", true);
            var (ok, message) = await ComfyUiAiService.TestConnectionAsync(
                AiBaseUrlBox.Text.Trim(), key, cancellationToken: cts.Token);
            SetAiApiStatus(message, ok);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SetAiApiStatus("测试连接出错：" + ex.Message, false);
        }
        finally
        {
            _aiTestCts = null;
            SetAiApiTesting(false);
        }
    }

    private void SetAiApiTesting(bool testing)
    {
        SaveAiApiButton.IsEnabled = !testing;
        TestAiApiButton.IsEnabled = !testing;
    }

    private static bool TryValidateBaseUrl(string url, out string error)
    {
        url = url.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            error = "请填写不含凭据、查询参数和片段的 http/https API 地址（例如 https://api.example.com/v1）。";
            return false;
        }
        error = string.Empty;
        return true;
    }

    private void SetAiApiStatus(string text, bool ok)
    {
        AiApiStatusText.Text = text;
        AiApiStatusText.Foreground = ThemeHelper.Brush(ok ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush", ActualTheme);
    }

    /// <summary>ComboBox 折叠时 ComboBoxItem 不在可视化树中，UiLocalizer 扫不到；这里显式翻译其 Content。</summary>
    private static void LocalizeComboItems(ComboBox combo)
    {
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (item.Content is not string text) continue;
            var translated = Localizer.T(text, allowFragmentFallback: false);
            if (!string.Equals(translated, text, StringComparison.Ordinal)) item.Content = translated;
        }
    }

    private static void SelectByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (Equals(item.Tag, tag))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private static string GetAppVersion()
    {
        var assembly = typeof(App).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return plus >= 0 ? info[..plus] : info;
        }
        return assembly.GetName().Version?.ToString(3) ?? "1.2.1";
    }

    private void RefreshLanguageStatus() =>
        CurrentLanguageText.Text = Localizer.CurrentLanguage == Localizer.English ? "English" : "简体中文";

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || ThemeCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        var theme = AppConfig.NormalizeTheme(tag);
        App.Services.Settings.Theme = theme;
        ThemeHelper.ApplyTheme(theme);
        App.Services.Save();
        App.Services.FlushSave();
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || LanguageCombo.SelectedItem is not ComboBoxItem { Tag: string language }) return;
        var normalized = Localizer.NormalizePreference(language);
        if (normalized == App.Services.Settings.Language) return;
        App.Services.Settings.Language = normalized;
        App.Services.Save();
        App.Services.FlushSave();
        RefreshLanguageStatus();
    }

    private void OpenRepo_Click(object sender, RoutedEventArgs e) => UiHelpers.OpenUrl(RepoUrl);

    private void OpenReleases_Click(object sender, RoutedEventArgs e) => UiHelpers.OpenUrl(ReleasesUrl);

    private void CopyRepoUrl_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(RepoUrl);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            DataCleanStatusText.Text = Localizer.T("项目链接已复制到剪贴板。");
        }
        catch (Exception ex)
        {
            DataCleanStatusText.Text = Localizer.T("复制失败：") + ex.Message;
        }
    }

    private void OpenDataDir_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(RootPath);
        if (!UiHelpers.OpenFolder(RootPath))
            DataCleanStatusText.Text = Localizer.T("无法打开数据目录") + "：" + RootPath;
    }

    private async void RefreshUsage_Click(object sender, RoutedEventArgs e) => await RefreshUsageAsync();

    private AppDataCleanTargets SelectedTargets()
    {
        var targets = AppDataCleanTargets.None;
        if (ClearConfigCheck.IsChecked == true) targets |= AppDataCleanTargets.Config;
        if (ClearLogsCheck.IsChecked == true) targets |= AppDataCleanTargets.Logs;
        if (ClearBotCheck.IsChecked == true) targets |= AppDataCleanTargets.BotData;
        if (ClearBackupCheck.IsChecked == true) targets |= AppDataCleanTargets.PluginBackups;
        return targets;
    }

    private async Task RefreshUsageAsync()
    {
        var version = ++_usageVersion;
        var root = RootPath;
        try
        {
            var snapshot = await Task.Run(() => (
                Config: AppDataCleaner.Measure(root, AppDataCleanTargets.Config),
                Logs: AppDataCleaner.Measure(root, AppDataCleanTargets.Logs),
                Bot: AppDataCleaner.Measure(root, AppDataCleanTargets.BotData),
                Backup: AppDataCleaner.Measure(root, AppDataCleanTargets.PluginBackups),
                All: AppDataCleaner.Measure(root, AppDataCleanTargets.All)));

            if (!IsLoaded || version != _usageVersion) return;
            ConfigUsageText.Text = FormatUsage(snapshot.Config);
            LogsUsageText.Text = FormatUsage(snapshot.Logs);
            BotUsageText.Text = FormatUsage(snapshot.Bot);
            BackupUsageText.Text = FormatUsage(snapshot.Backup);
            DataUsageText.Text = Localizer.T($"本软件自有数据总占用：{AppDataCleaner.FormatBytes(snapshot.All.Bytes)}（{snapshot.All.FileCount} 个文件）");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (IsLoaded) DataUsageText.Text = Localizer.T("统计占用失败：") + ex.Message;
        }
    }

    private static string FormatUsage(AppDataUsage usage) => AppDataCleaner.FormatBytes(usage.Bytes);

    private async void ClearData_Click(object sender, RoutedEventArgs e)
    {
        if (_cleaning) return;
        var targets = SelectedTargets();
        if (targets == AppDataCleanTargets.None)
        {
            DataCleanStatusText.Text = Localizer.T("请先勾选要清除的数据类型。");
            return;
        }

        if (App.Services.State != LaunchState.Idle || App.Services.Tasks.IsBusy)
        {
            await UiHelpers.ShowErrorAsync(XamlRoot, Localizer.T("暂时无法清除数据"),
                Localizer.T("ComfyUI 正在运行或存在进行中的环境任务。请先停止 ComfyUI 并等待环境任务结束后再清理。"));
            return;
        }

        if (targets.HasFlag(AppDataCleanTargets.BotData) &&
            (App.Services.QqBot.State is BotState.Starting or BotState.Running || App.Services.QqBot.IsSimulationRunning))
        {
            await UiHelpers.ShowErrorAsync(XamlRoot, Localizer.T("暂时无法清除机器人数据"),
                Localizer.T("QQ 机器人正在运行或正在模拟测试，请先在「QQ 机器人」页停止后再清除。"));
            return;
        }

        var root = RootPath;
        AppDataUsage selectedUsage;
        try
        {
            selectedUsage = await Task.Run(() => AppDataCleaner.Measure(root, targets));
        }
        catch (Exception ex)
        {
            DataCleanStatusText.Text = Localizer.T("统计占用失败：") + ex.Message;
            return;
        }

        var items = new List<string>();
        if (targets.HasFlag(AppDataCleanTargets.Config)) items.Add("· " + Localizer.T("配置文件 config.json 及损坏备份"));
        if (targets.HasFlag(AppDataCleanTargets.Logs)) items.Add("· " + Localizer.T("logs 目录下的全部日志文件"));
        if (targets.HasFlag(AppDataCleanTargets.BotData)) items.Add("· " + Localizer.T("qqbot 目录（指令注册表、模板副本与生成图片）"));
        if (targets.HasFlag(AppDataCleanTargets.PluginBackups)) items.Add("· " + Localizer.T("plugin_backup 目录"));

        var message =
            Localizer.T("即将永久删除以下数据（不可撤销）：") + "\n" +
            string.Join("\n", items) + "\n\n" +
            Localizer.T($"预计释放空间：{AppDataCleaner.FormatBytes(selectedUsage.Bytes)}") + "\n" +
            (targets.HasFlag(AppDataCleanTargets.Config)
                ? Localizer.T("注意：包含配置文件！下次启动将恢复默认路径、主题与语言，API 密钥与 QQ 机器人凭据需重新填写。") + "\n\n"
                : "") +
            Localizer.T("不会删除 ComfyUI 整合包、模型、自定义节点或其他软件的文件夹。");

        if (!await UiHelpers.ConfirmAsync(XamlRoot, Localizer.T("确认清除 AppData 数据"), message, Localizer.T("确认清除")))
            return;

        // 弹窗关闭后再次确认状态未变，且若选了配置先禁止任何并发写盘（含关闭窗口时的 FlushSave）。
        if (App.Services.State != LaunchState.Idle || App.Services.Tasks.IsBusy)
        {
            DataCleanStatusText.Text = Localizer.T("检测到新任务已开始，已取消清除。");
            return;
        }

        _cleaning = true;
        ClearDataButton.IsEnabled = false;
        RefreshUsageButton.IsEnabled = false;
        try
        {
            if (targets.HasFlag(AppDataCleanTargets.Config))
                App.Services.SuppressConfigSave();

            if (targets.HasFlag(AppDataCleanTargets.Logs))
                App.Services.Log.EndSession(); // 关闭当前会话日志句柄（FileShare.Read 不含删除共享），避免占用失败

            var result = await Task.Run(() => AppDataCleaner.Clean(root, targets));

            if (targets.HasFlag(AppDataCleanTargets.Logs))
                App.Services.Log.Clear();
            if (targets.HasFlag(AppDataCleanTargets.Logs) || targets.HasFlag(AppDataCleanTargets.BotData))
                BotLog.Clear();

            DataCleanStatusText.Text = result.HasFailures
                ? Localizer.T($"部分清理完成：已释放 {AppDataCleaner.FormatBytes(result.BytesFreed)}，但以下项目被占用或无法删除：") +
                  "\n" + string.Join("\n", result.FailedPaths.Select(p => "  · " + p))
                : Localizer.T($"清理完成，已释放 {AppDataCleaner.FormatBytes(result.BytesFreed)}，删除 {result.DeletedFiles} 个文件。");

            if (result.ConfigDeleted) ClearConfigCheck.IsChecked = false;
            if (targets.HasFlag(AppDataCleanTargets.Config)) ConfigSuppressedPanel.Visibility = Visibility.Visible;
            if (targets.HasFlag(AppDataCleanTargets.Logs)) ClearLogsCheck.IsChecked = false;
            if (targets.HasFlag(AppDataCleanTargets.BotData)) ClearBotCheck.IsChecked = false;
            if (targets.HasFlag(AppDataCleanTargets.PluginBackups)) ClearBackupCheck.IsChecked = false;
        }
        catch (Exception ex)
        {
            DataCleanStatusText.Text = Localizer.T("清理失败：") + ex.Message;
        }
        finally
        {
            _cleaning = false;
            if (IsLoaded)
            {
                ClearDataButton.IsEnabled = true;
                RefreshUsageButton.IsEnabled = true;
            }
        }

        await RefreshUsageAsync();
    }

    private void ExitAfterClean_Click(object sender, RoutedEventArgs e)
    {
        // 走正常窗口关闭流程：如有运行中任务仍会弹确认；FlushSave 已被 SuppressConfigSave 拦截。
        App.Window.Close();
    }
}
