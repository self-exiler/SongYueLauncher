using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ComfyUiRocmLauncher.Core.Localization;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.QqBot;
using ComfyUiRocmLauncher.Core.QqBot.Config;
using ComfyUiRocmLauncher.Core.Services;
using ComfyUiRocmLauncher.GUI.Controls;
using ComfyUiRocmLauncher.GUI.Helpers;
using ComfyUiRocmLauncher.GUI.Services;

namespace ComfyUiRocmLauncher.GUI.Views;

/// <summary>
/// QQ 机器人原生管理页：替代原项目的 Avalonia 面板，核心逻辑全部走 Core.QqBot。
/// </summary>
public sealed partial class QqBotPage : Page
{
    private const int MaxLogRows = 500;

    private sealed class WorkflowRow
    {
        public string Command = string.Empty;
        public string DisplayName = string.Empty;
        public string TemplatePath = string.Empty;
        public int EstimatedSeconds = 90;
        public int TimeoutSeconds = 420;
        public bool Enabled = true;
        public IReadOnlyList<WorkflowPatch> Patches = [];
        public string Notice = string.Empty;

        public string PatchSummary => Patches.Count == 0
            ? Localizer.T("（无注入点）")
            : string.Join("   ", Patches.Select(p => $"{p.Path} ← {p.From ?? Localizer.T("固定值")}"));
    }

    private readonly List<WorkflowRow> _workflows = new();
    private readonly ObservableCollection<string> _logItems = new();
    private readonly HashSet<BotLogEntry> _renderedLogEntries = new(ReferenceEqualityComparer.Instance);
    private DispatcherQueueTimer? _statusTimer;
    private bool _settingsLoaded;
    private bool _suppressEvents;
    private bool _commandBusy;
    private bool _probeBusy;

    public QqBotPage()
    {
        InitializeComponent();
        AutomationProperties.SetLabeledBy(SimulateInputBox, SimLabel);
        BotLogList.ItemsSource = _logItems;
        LogLevelCombo.ItemsSource = new[] { "Debug", "Info", "Warn", "Error" };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private AppServices Services => App.Services;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded)
        {
            LoadSettingsToUi();
            LoadWorkflowsFromDisk();
            _settingsLoaded = true;
        }

        BotLog.Emitted -= OnBotLogEmitted;
        BotLog.Emitted += OnBotLogEmitted;
        ReloadLogSnapshot();
        Services.QqBot.Changed += OnQqBotChanged;
        Services.StateChanged += OnLauncherStateChanged;

        _statusTimer ??= CreateStatusTimer();
        _statusTimer.Start();

        BotLog.MinLevel = Services.Settings.QqBot.ParseBotLogLevel();
        RefreshRuntime();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        BotLog.Emitted -= OnBotLogEmitted;
        Services.QqBot.Changed -= OnQqBotChanged;
        Services.StateChanged -= OnLauncherStateChanged;
        _statusTimer?.Stop();
    }

    private DispatcherQueueTimer CreateStatusTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) =>
        {
            RefreshRuntime();
            RefreshEffectiveComfyText();
        };
        return timer;
    }

    // ---------- 配置读写 ----------

    private void LoadSettingsToUi()
    {
        var cfg = Services.Settings.QqBot;
        _suppressEvents = true;
        try
        {
            AppIdBox.Text = cfg.AppId;
            AppSecretBox.Password = Services.DecryptQqBotSecret();
            EnvCombo.SelectedIndex = cfg.Environment == "prod" ? 1 : 0;
            CommandPrefixBox.Text = cfg.CommandPrefix;
            MaxWaitingBox.Text = cfg.MaxWaiting.ToString();
            AutoStartToggle.IsOn = cfg.AutoStartWithComfyUi;
            FollowAddressToggle.IsOn = cfg.FollowLauncherAddress;
            CustomComfyUrlBox.Text = cfg.ComfyBaseUrl;
            LogLevelCombo.SelectedIndex = cfg.LogLevel switch
            {
                "debug" => 0,
                "warn" => 2,
                "error" => 3,
                _ => 1,
            };
        }
        finally
        {
            _suppressEvents = false;
        }
        RefreshEffectiveComfyText();
    }

    private QqBotConfig ReadConfigFromUi(out string? error)
    {
        error = null;
        var cfg = new QqBotConfig
        {
            AppId = AppIdBox.Text.Trim(),
            Environment = SelectedEnvironment(),
            CommandPrefix = CommandPrefixBox.Text.Trim(),
            FollowLauncherAddress = FollowAddressToggle.IsOn,
            ComfyBaseUrl = CustomComfyUrlBox.Text.Trim(),
            AutoStartWithComfyUi = AutoStartToggle.IsOn,
            LogLevel = NormalizeLogLevel(LogLevelCombo.SelectedIndex),
        };

        if (!int.TryParse(MaxWaitingBox.Text.Trim(), out var maxWaiting) || maxWaiting is < 0 or > 50)
        {
            error = "排队上限必须是 0～50 的整数";
            return cfg;
        }
        cfg.MaxWaiting = maxWaiting;

        if (!cfg.FollowLauncherAddress)
        {
            try { cfg.ComfyBaseUrl = BotSettings.NormalizeBaseUrl(cfg.ComfyBaseUrl); }
            catch (Exception ex)
            {
                error = ex.Message;
                return cfg;
            }
        }
        return cfg;
    }

    private string SelectedEnvironment() =>
        (EnvCombo.SelectedItem as ComboBoxItem)?.Tag as string == "prod" ? "prod" : "sandbox";

    private static string NormalizeLogLevel(int index) => index switch
    {
        0 => "debug",
        2 => "warn",
        3 => "error",
        _ => "info",
    };

    private BotSettings BuildBotSettingsFromUi(out string? error)
    {
        error = null;
        var cfg = ReadConfigFromUi(out error);
        if (error is not null) return new BotSettings();
        try
        {
            return cfg.ToBotSettings(AppSecretBox.Password.Trim(), LauncherComfyUrl());
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return new BotSettings();
        }
    }

    private static string LauncherComfyUrl() =>
        ArgsBuilder.DeriveBrowserUrl(App.Services.Settings.Args, App.Services.Settings.ExtraArgs);

    private bool SaveSettingsToConfig(bool announce)
    {
        var candidate = ReadConfigFromUi(out var error);
        if (error is not null)
        {
            SetNotice(error);
            return false;
        }

        var target = Services.Settings.QqBot;
        target.AppId = candidate.AppId;
        var plainSecret = AppSecretBox.Password.Trim();
        target.AppSecretCipher = string.IsNullOrEmpty(plainSecret)
            ? string.Empty
            : Services.ProtectQqBotSecret(plainSecret);
        target.Environment = candidate.Environment;
        target.CommandPrefix = candidate.CommandPrefix;
        target.FollowLauncherAddress = candidate.FollowLauncherAddress;
        target.ComfyBaseUrl = candidate.ComfyBaseUrl;
        target.MaxWaiting = candidate.MaxWaiting;
        target.AutoStartWithComfyUi = candidate.AutoStartWithComfyUi;
        target.LogLevel = candidate.LogLevel;

        BotLog.MinLevel = target.ParseBotLogLevel();
        Services.Save();
        try
        {
            Services.FlushSave();
            if (announce) SetNotice("配置已保存");
            return true;
        }
        catch (Exception ex)
        {
            SetNotice("保存配置失败：" + ex.Message);
            return false;
        }
    }

    // ---------- 启停 / 探活 ----------

    private async void ToggleBot_Click(object sender, RoutedEventArgs e)
    {
        if (_commandBusy || Services.ShutdownToken.IsCancellationRequested) return;
        _commandBusy = true;
        RefreshRuntime();
        try
        {
            if (Services.QqBot.State is BotState.Running or BotState.Starting)
            {
                SetNotice("正在停止机器人…");
                await Services.QqBot.StopAsync();
                SetNotice("机器人已停止");
                return;
            }

            if (!SaveSettingsToConfig(announce: false)) return;
            if (!SaveWorkflowsToDisk(announce: false, out var workflowError))
            {
                SetNotice("工作流保存失败：" + workflowError);
                return;
            }

            var botSettings = Services.BuildQqBotSettings();
            var registry = WorkflowRegistry.Load(Services.QqBot.DataRoot, allowMissing: true);
            if (!registry.Enabled.Any())
            {
                SetNotice("请先添加并启用至少一个工作流指令");
                return;
            }

            SetNotice("正在启动机器人并连接 QQ 网关…");
            await Services.QqBot.StartAsync(botSettings, registry, Services.ShutdownToken);
            SetNotice(Services.QqBot.State == BotState.Running
                ? "机器人已启动，网关连接状态见上方提示"
                : "启动失败：" + (Services.QqBot.LastError ?? Services.QqBot.StatusText));
        }
        catch (OperationCanceledException) when (Services.ShutdownToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SetNotice("操作失败：" + ex.Message);
            BotLog.Error("ui", "启停操作异常", ex);
        }
        finally
        {
            _commandBusy = false;
            if (!Services.ShutdownToken.IsCancellationRequested) RefreshRuntime();
        }
    }

    private async void RestartBot_Click(object sender, RoutedEventArgs e)
    {
        if (_commandBusy || Services.ShutdownToken.IsCancellationRequested) return;
        string? saveError = null;
        if (!SaveSettingsToConfig(announce: false) || !SaveWorkflowsToDisk(announce: false, out saveError))
        {
            if (saveError is not null) SetNotice("工作流保存失败：" + saveError);
            return;
        }

        _commandBusy = true;
        RefreshRuntime();
        try
        {
            var botSettings = Services.BuildQqBotSettings();
            var registry = WorkflowRegistry.Load(Services.QqBot.DataRoot, allowMissing: true);
            if (!registry.Enabled.Any())
            {
                SetNotice("请先添加并启用至少一个工作流指令");
                return;
            }

            SetNotice("正在重启机器人…");
            await Services.QqBot.RestartAsync(botSettings, registry, Services.ShutdownToken);
            SetNotice(Services.QqBot.State == BotState.Running
                ? "机器人已重启"
                : "重启后未能运行：" + (Services.QqBot.LastError ?? Services.QqBot.StatusText));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetNotice("重启失败：" + ex.Message);
        }
        finally
        {
            _commandBusy = false;
            RefreshRuntime();
        }
    }

    private async Task ReloadIfRunningAsync(string prefix)
    {
        if (Services.QqBot.State is not (BotState.Running or BotState.Starting)) return;
        try
        {
            var registry = WorkflowRegistry.Load(Services.QqBot.DataRoot, allowMissing: true);
            var reloaded = await Services.QqBot.ReloadIfRunningAsync(
                Services.BuildQqBotSettings(), registry, Services.ShutdownToken);
            if (reloaded) SetNotice(prefix + "，机器人已自动重连生效");
        }
        catch (Exception ex)
        {
            SetNotice(prefix + "，但自动重连失败：" + ex.Message);
        }
    }

    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_commandBusy) return;
        _commandBusy = true;
        SaveSettingsButton.IsEnabled = false;
        try
        {
            if (!SaveSettingsToConfig(announce: true)) return;
            SetNotice("配置已保存");
            await ReloadIfRunningAsync("配置已保存");
        }
        finally
        {
            _commandBusy = false;
            SaveSettingsButton.IsEnabled = true;
        }
    }

    private async void Probe_Click(object sender, RoutedEventArgs e)
    {
        if (_probeBusy || Services.ShutdownToken.IsCancellationRequested) return;
        var botSettings = BuildBotSettingsFromUi(out var error);
        if (error is not null)
        {
            SetNotice(error);
            return;
        }

        _probeBusy = true;
        ProbeButton.IsEnabled = false;
        SetNotice("正在测试 ComfyUI 与 QQ 开放平台连接…");
        try
        {
            var (ok, message) = await QqBotService.ProbeAsync(botSettings, Services.ShutdownToken);
            SetNotice((ok ? "√ " : "× ") + message);
        }
        catch (OperationCanceledException) when (Services.ShutdownToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SetNotice("测试失败：" + ex.Message);
        }
        finally
        {
            _probeBusy = false;
            if (IsLoaded) ProbeButton.IsEnabled = true;
        }
    }

    private void RefreshRuntime()
    {
        if (!IsLoaded) return;
        var host = Services.QqBot;
        BotStatusText.Text = Localizer.T(host.StatusText);
        var active = host.State is BotState.Running or BotState.Starting;
        BotQueueText.Text = active
            ? Localizer.T($"排队 {host.WaitingCount} · 启用指令 {host.EnabledCommandCount}")
            : Localizer.T("机器人未连接 QQ");

        BotStateDot.Fill = ThemeHelper.Brush(active ? "SystemFillColorSuccessBrush" :
            host.State == BotState.Failed ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush", ActualTheme);
        ToggleBotButton.Content = Localizer.T(active ? "停止机器人" : "启动机器人");
        // 强调色只给「启动」这一正向主操作；运行中的「停止」用常规按钮弱化权重（M3）
        ToggleBotButton.Style = (Style)Application.Current.Resources[active ? "DefaultButtonStyle" : "AccentButtonStyle"];
        ToggleBotButton.IsEnabled = !_commandBusy;
        RestartBotButton.IsEnabled = !_commandBusy;
        SaveSettingsButton.IsEnabled = !_commandBusy;
        BotComfyStatusText.Text = Localizer.T(
            $"ComfyUI 当前状态：{LaunchStates.Text(Services.State)} · 网关环境：{(Services.Settings.QqBot.Environment == "prod" ? "正式" : "沙箱")}",
            allowFragmentFallback: false);

        if (SimulateButton is not null)
            SimulateButton.Content = Localizer.T(host.IsSimulationRunning ? "取消模拟" : "开始模拟");
    }

    private void RefreshEffectiveComfyText()
    {
        if (EffectiveComfyUrlText is null) return;
        var url = FollowAddressToggle.IsOn
            ? LauncherComfyUrl()
            : (CustomComfyUrlBox.Text.Trim().Length > 0 ? CustomComfyUrlBox.Text.Trim() : "(未填写)");
        EffectiveComfyUrlText.Text = Localizer.T("当前生效地址：") + url;
        CustomComfyUrlBox.IsEnabled = !FollowAddressToggle.IsOn;
    }

    private void SetNotice(string text)
    {
        BotNoticeText.Text = Localizer.T(text);
        BotNoticeText.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FollowAddressToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_suppressEvents) RefreshEffectiveComfyText();
    }

    private void CustomComfyUrlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_suppressEvents) RefreshEffectiveComfyText();
    }

    private void SettingsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 环境切换无需立即落盘，点保存或启动时统一保存。
    }

    private void LogLevelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || LogLevelCombo.SelectedIndex < 0) return;
        var level = NormalizeLogLevel(LogLevelCombo.SelectedIndex);
        Services.Settings.QqBot.LogLevel = level;
        BotLog.MinLevel = Services.Settings.QqBot.ParseBotLogLevel();
        Services.Save();
    }

    // ---------- 工作流管理 ----------

    private void LoadWorkflowsFromDisk()
    {
        _workflows.Clear();
        try
        {
            var registry = WorkflowRegistry.Load(Services.QqBot.DataRoot, allowMissing: true);
            foreach (var def in registry.All.OrderBy(d => d.Command, StringComparer.OrdinalIgnoreCase))
            {
                _workflows.Add(new WorkflowRow
                {
                    Command = def.Command,
                    DisplayName = def.DisplayName,
                    TemplatePath = def.TemplatePath,
                    EstimatedSeconds = def.EstimatedSeconds,
                    TimeoutSeconds = def.TimeoutSeconds,
                    Enabled = def.Enabled,
                    Patches = def.Patches,
                });
            }
        }
        catch (Exception ex)
        {
            SetNotice("工作流加载失败：" + ex.Message);
            BotLog.Error("ui", "加载工作流失败", ex);
        }
        RebuildWorkflowCards();
    }

    private IReadOnlyList<WorkflowDefinition> BuildDefinitionsFromRows(out string? error)
    {
        error = null;
        var list = new List<WorkflowDefinition>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in _workflows)
        {
            var command = row.Command.Trim();
            if (command.Length == 0 || command.Any(char.IsWhiteSpace))
            {
                error = "指令名不能为空或包含空格";
                return list;
            }
            if (WorkflowRegistry.IsReservedCommand(command))
            {
                error = $"「{command}」是内置帮助指令，请换一个指令名";
                return list;
            }
            if (!seen.Add(command))
            {
                error = $"指令名「{command}」重复了";
                return list;
            }
            if (!File.Exists(row.TemplatePath))
            {
                error = $"指令「{command}」的模板文件不存在：{row.TemplatePath}";
                return list;
            }
            if (row.EstimatedSeconds <= 0 || row.TimeoutSeconds < row.EstimatedSeconds)
            {
                error = $"指令「{command}」的预计秒数需大于 0，且不能超过超时上限（{row.TimeoutSeconds} 秒）";
                return list;
            }

            list.Add(new WorkflowDefinition
            {
                Command = command,
                DisplayName = string.IsNullOrWhiteSpace(row.DisplayName) ? command : row.DisplayName.Trim(),
                TemplateRelative = Path.GetRelativePath(Services.QqBot.DataRoot, row.TemplatePath).Replace('\\', '/'),
                TemplatePath = Path.GetFullPath(row.TemplatePath),
                EstimatedSeconds = row.EstimatedSeconds,
                TimeoutSeconds = row.TimeoutSeconds,
                Enabled = row.Enabled,
                Patches = row.Patches,
                TemplateJson = File.ReadAllText(row.TemplatePath),
            });
        }

        // 在写盘前统一验证注入点与路径越界；空列表是合法的（先把凭据配好）。
        try { WorkflowRegistry.Create(list); }
        catch (Exception ex) { error = ex.Message; }
        return list;
    }

    private bool SaveWorkflowsToDisk(bool announce, out string? error)
    {
        var definitions = BuildDefinitionsFromRows(out error);
        if (error is not null) return false;
        try
        {
            WorkflowRegistry.Save(Services.QqBot.DataRoot, definitions);
            foreach (var row in _workflows) row.Command = row.Command.Trim();
            RebuildWorkflowCards();
            if (announce) SetNotice("工作流已保存");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private async void SaveWorkflows_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveWorkflowsToDisk(announce: true, out var error))
        {
            SetNotice("保存工作流失败：" + error);
            return;
        }
        await ReloadIfRunningAsync("工作流已保存");
    }

    private void ReloadWorkflows_Click(object sender, RoutedEventArgs e)
    {
        LoadWorkflowsFromDisk();
        SetNotice("已从磁盘重新加载工作流");
    }

    private async void AddWorkflow_Click(object sender, RoutedEventArgs e)
    {
        var path = await UiHelpers.PickFileAsync(".json");
        if (path is null || !IsLoaded) return;
        ImportTemplateFile(path, replace: null);
    }

    private void ImportTemplateFile(string sourcePath, WorkflowRow? replace)
    {
        try
        {
            var text = File.ReadAllText(sourcePath);
            if (JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) is not JsonObject obj)
                throw new InvalidOperationException("所选文件不是合法的 JSON 对象");
            if (obj.ContainsKey("nodes"))
                throw new InvalidOperationException("这是 ComfyUI 的 UI 格式，请在 ComfyUI 里选择「导出(API)」另存后再添加");

            var detection = WorkflowInspector.Detect(text);
            if (detection.PositivePath is null)
                throw new InvalidOperationException("找不到文本提示词节点（如 CLIPTextEncode），无法定位正向提示词");

            var baseCommand = SanitizeCommand(Path.GetFileNameWithoutExtension(sourcePath));
            var command = replace?.Command ?? UniqueCommand(baseCommand);
            var (_, absolute) = EnsureTemplateInDataRoot(sourcePath, command, replace);

            var patches = new List<WorkflowPatch>();
            if (detection.PositivePath is not null)
                patches.Add(new WorkflowPatch { Path = detection.PositivePath, From = "prompt" });
            if (detection.SeedPath is not null)
                patches.Add(new WorkflowPatch { Path = detection.SeedPath, From = "seed" });
            if (detection.BatchPath is not null)
                patches.Add(new WorkflowPatch { Path = detection.BatchPath, Value = JsonValue.Create(1) });

            var note = string.Join(" · ", detection.Describe());
            if (replace is null)
            {
                _workflows.Add(new WorkflowRow
                {
                    Command = command,
                    DisplayName = command.ToUpperInvariant(),
                    TemplatePath = absolute,
                    Patches = patches,
                    EstimatedSeconds = 90,
                    TimeoutSeconds = 420,
                    Enabled = true,
                    Notice = note,
                });
            }
            else
            {
                replace.TemplatePath = absolute;
                replace.Patches = patches;
                replace.Notice = note;
            }

            RebuildWorkflowCards();
            if (SaveWorkflowsToDisk(announce: false, out var saveError))
            {
                SetNotice(replace is null
                    ? $"已添加工作流「{command}」，核对注入点后即可启动"
                    : $"「{replace.Command}」的模板已更换");
                // 新添加/换模板不自动打断正在跑的任务，下次保存或重启生效。
            }
            else
            {
                SetNotice("工作流未能保存：" + saveError);
            }
        }
        catch (Exception ex)
        {
            SetNotice("添加工作流失败：" + ex.Message);
            BotLog.Error("ui", "导入工作流失败", ex);
        }
    }

    private void RebuildWorkflowCards()
    {
        if (WorkflowListHost is null) return;
        WorkflowListHost.Children.Clear();
        WorkflowSummaryText.Text = Localizer.T($"共 {_workflows.Count} 条指令（{_workflows.Count(w => w.Enabled)} 条启用）");
        WorkflowEmptyText.Visibility = _workflows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var row in _workflows) WorkflowListHost.Children.Add(BuildWorkflowCard(row));
    }

    private Border BuildWorkflowCard(WorkflowRow row)
    {
        var enable = new CheckBox
        {
            Content = Localizer.T("启用"),
            IsChecked = row.Enabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        enable.Checked += (_, _) => row.Enabled = true;
        enable.Unchecked += (_, _) => row.Enabled = false;

        var commandBox = new TextBox
        {
            Header = Localizer.T("指令名"),
            Text = row.Command,
            Width = 160,
            PlaceholderText = "anima",
        };
        commandBox.TextChanged += (_, _) => row.Command = commandBox.Text;

        var displayBox = new TextBox
        {
            Header = Localizer.T("显示名"),
            Text = row.DisplayName,
            Width = 200,
        };
        displayBox.TextChanged += (_, _) => row.DisplayName = displayBox.Text;

        var estimateBox = new TextBox
        {
            Header = Localizer.T("预计秒数"),
            Text = row.EstimatedSeconds.ToString(),
            Width = 110,
        };
        estimateBox.TextChanged += (_, _) =>
        {
            if (int.TryParse(estimateBox.Text, out var value) && value > 0) row.EstimatedSeconds = value;
        };

        var fields = new ActionWrapPanel { Children = { enable, commandBox, displayBox, estimateBox } };
        var templateButton = new Button
        {
            Content = Path.GetFileName(row.TemplatePath),
            MaxWidth = 320,
            Tag = row,
            HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        ToolTipService.SetToolTip(templateButton, row.TemplatePath);
        AutomationProperties.SetName(templateButton, "更换工作流模板文件");
        templateButton.Click += ChangeTemplate_Click;

        var detectButton = new Button { Content = Localizer.T("重新探测注入点"), Tag = row };
        detectButton.Click += DetectRow_Click;
        var removeButton = new Button { Content = Localizer.T("删除"), Tag = row };
        removeButton.Click += RemoveRow_Click;

        var actions = new ActionWrapPanel { Children = { templateButton, detectButton, removeButton } };
        var patchText = new TextBlock
        {
            Text = row.PatchSummary,
            Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
            TextWrapping = TextWrapping.Wrap,
        };
        ToolTipService.SetToolTip(patchText, row.TemplatePath);
        var stack = new StackPanel { Spacing = 10, Children = { fields, actions, patchText } };

        if (!string.IsNullOrEmpty(row.Notice))
        {
            stack.Children.Add(new TextBlock
            {
                Text = row.Notice,
                Foreground = ThemeHelper.Brush("SystemFillColorSuccessBrush", ActualTheme),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
            });
        }

        return new Border
        {
            Style = (Style)Application.Current.Resources["GalleryCardStyle"],
            Padding = (Thickness)Application.Current.Resources["GallerySamplePadding"],
            Child = stack,
        };
    }

    private async void ChangeTemplate_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not WorkflowRow row) return;
        var path = await UiHelpers.PickFileAsync(".json");
        if (path is null || !IsLoaded) return;
        ImportTemplateFile(path, replace: row);
    }

    private void DetectRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not WorkflowRow row) return;
        try
        {
            var detection = WorkflowInspector.Detect(File.ReadAllText(row.TemplatePath));
            var patches = new List<WorkflowPatch>();
            if (detection.PositivePath is not null) patches.Add(new WorkflowPatch { Path = detection.PositivePath, From = "prompt" });
            if (detection.SeedPath is not null) patches.Add(new WorkflowPatch { Path = detection.SeedPath, From = "seed" });
            if (detection.BatchPath is not null) patches.Add(new WorkflowPatch { Path = detection.BatchPath, Value = JsonValue.Create(1) });
            row.Patches = patches;
            row.Notice = string.Join(" · ", detection.Describe());
            RebuildWorkflowCards();
        }
        catch (Exception ex)
        {
            row.Notice = "探测失败：" + ex.Message;
            RebuildWorkflowCards();
        }
    }

    private async void RemoveRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not WorkflowRow row) return;
        if (!await UiHelpers.ConfirmAsync(XamlRoot, "删除指令",
            $"确定移除指令「{row.Command}」？模板 JSON 文件会保留在磁盘目录中，不会被删除。", "删除")) return;
        _workflows.Remove(row);
        RebuildWorkflowCards();
        if (SaveWorkflowsToDisk(announce: false, out var error)) SetNotice($"已删除指令「{row.Command}」");
        else SetNotice("删除后保存失败：" + error);
    }

    private string SanitizeCommand(string raw)
    {
        var cleaned = new string(raw.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (cleaned.Length == 0) cleaned = "wf";
        if (char.IsDigit(cleaned[0])) cleaned = "wf" + cleaned;
        return cleaned[..Math.Min(cleaned.Length, 24)];
    }

    private string UniqueCommand(string baseCommand)
    {
        var candidate = baseCommand;
        var n = 2;
        while (_workflows.Any(w => w.Command.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            candidate = baseCommand + n++;
        return candidate;
    }

    private (string Relative, string Absolute) EnsureTemplateInDataRoot(string sourcePath, string baseName, WorkflowRow? exclude)
    {
        var dir = Path.Combine(Services.QqBot.DataRoot, "workflows");
        Directory.CreateDirectory(dir);

        // 已在本目录内则直接引用，不复制成多份；外部文件复制一份受管副本。
        var dirPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)) + Path.DirectorySeparatorChar;
        var sourceFull = Path.GetFullPath(sourcePath);
        if (sourceFull.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var relExisting = Path.GetRelativePath(Services.QqBot.DataRoot, sourceFull).Replace('\\', '/');
            return (relExisting, sourceFull);
        }

        var name = baseName + ".api.json";
        var n = 2;
        while (File.Exists(Path.Combine(dir, name)) ||
               _workflows.Any(w => !ReferenceEquals(w, exclude) &&
                   Path.GetFileName(w.TemplatePath).Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            name = $"{baseName}{n++}.api.json";
        }

        var target = Path.Combine(dir, name);
        File.Copy(sourceFull, target, overwrite: false);
        return ($"workflows/{name}", target);
    }

    // ---------- 日志与本地模拟 ----------

    private void ReloadLogSnapshot()
    {
        _logItems.Clear();
        _renderedLogEntries.Clear();
        foreach (var entry in BotLog.Recent().TakeLast(MaxLogRows))
        {
            _logItems.Add(FormatLogLine(entry));
            _renderedLogEntries.Add(entry);
        }
        ScrollLogsToEnd();
    }

    private void OnBotLogEmitted(BotLogEntry entry)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsLoaded || !_renderedLogEntries.Add(entry)) return;
            _logItems.Add(FormatLogLine(entry));
            while (_logItems.Count > MaxLogRows) _logItems.RemoveAt(0);
            ScrollLogsToEnd();
        });
    }

    private static string FormatLogLine(BotLogEntry entry)
    {
        var text = entry.DisplayText;
        if (!string.IsNullOrEmpty(entry.Exception))
        {
            var firstLine = entry.Exception.Split('\n')[0].Trim();
            text += "\n  " + firstLine;
        }
        return text;
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        BotLog.Clear();
        _logItems.Clear();
        _renderedLogEntries.Clear();
    }

    private void ScrollLogsToEnd()
    {
        if (_logItems.Count > 0) BotLogList.ScrollIntoView(_logItems[^1]);
    }

    private async void Simulate_Click(object sender, RoutedEventArgs e)
    {
        var service = Services.QqBot;
        if (service.IsSimulationRunning)
        {
            service.CancelSimulation();
            SimulateButton.Content = Localizer.T("取消模拟");
            SetNotice("正在取消本地模拟…");
            return;
        }

        var botSettings = BuildBotSettingsFromUi(out var settingsError);
        if (settingsError is not null)
        {
            SetNotice(settingsError);
            return;
        }

        var definitions = BuildDefinitionsFromRows(out var workflowError);
        if (workflowError is not null)
        {
            SetNotice(workflowError);
            return;
        }

        WorkflowRegistry registry;
        try { registry = WorkflowRegistry.Create(definitions); }
        catch (Exception ex) { SetNotice(ex.Message); return; }

        var content = SimulateInputBox.Text.Trim();
        if (content.Length == 0)
        {
            SetNotice("请输入要模拟的指令和提示词");
            return;
        }

        LogsTab.IsSelected = true;
        SimulateButton.Content = Localizer.T("取消模拟");
        SetNotice("本地模拟已开始，正在提交到 ComfyUI…");
        BotLog.Info("simulate", $"开始本地模拟：{content}");

        try
        {
            var replies = await service.SimulateAsync(content, botSettings, registry, Services.ShutdownToken);
            SetNotice(replies.Count > 0
                ? $"本地模拟完成，产生 {replies.Count} 条回复（图片见上方日志中的路径）"
                : "本地模拟已结束，消息被忽略或未产生回复");
        }
        catch (OperationCanceledException)
        {
            BotLog.Warn("simulate", "本地模拟已取消");
            SetNotice("本地模拟已取消");
        }
        catch (Exception ex)
        {
            BotLog.Error("simulate", "本地模拟失败", ex);
            SetNotice("本地模拟失败：" + ex.Message);
        }
        finally
        {
            if (IsLoaded) RefreshRuntime();
        }
    }

    private void OnQqBotChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (IsLoaded) RefreshRuntime();
    });

    private void OnLauncherStateChanged(LaunchState _) => DispatcherQueue.TryEnqueue(() =>
    {
        if (IsLoaded) RefreshRuntime();
    });

    // ---------- 目录与页签 ----------

    private void OpenDataDir_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(Services.QqBot.DataRoot);
        UiHelpers.OpenFolder(Services.QqBot.DataRoot);
    }

    private void OpenTemplatesDir_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.Combine(Services.QqBot.DataRoot, "workflows");
        Directory.CreateDirectory(dir);
        UiHelpers.OpenFolder(dir);
    }

    private void OpenLogsDir_Click(object sender, RoutedEventArgs e) =>
        UiHelpers.OpenFolder(Services.ConfigService.EnsureLogDirectory());
}
