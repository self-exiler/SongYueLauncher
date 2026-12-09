using System.Globalization;
using System.Text.Json;
using ComfyUiRocmLauncher.Core.Localization;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;
using ComfyUiRocmLauncher.GUI.Helpers;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QqComfyBot;
using QqComfyBot.Config;

namespace ComfyUiRocmLauncher.GUI.Views;

public sealed partial class QqBotPage : Page
{
    private sealed record WorkflowRow(string Label, WorkflowDefinition Definition);

    private static readonly JsonSerializerOptions PatchJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly DispatcherQueueTimer _refresh;
    private CancellationTokenSource? _trial;
    private bool _busy;
    private QqBotService Bot => App.Services.QqBot;
    private WorkflowDefinition? Selected => (WorkflowList.SelectedItem as WorkflowRow)?.Definition;

    public QqBotPage()
    {
        InitializeComponent();
        _refresh = DispatcherQueue.CreateTimer();
        _refresh.Interval = TimeSpan.FromSeconds(1);
        _refresh.Tick += (_, _) => RefreshStatus();
        Loaded += (_, _) =>
        {
            LoadPreferences();
            LoadWorkflows();
            LogLevelBox.SelectedIndex = (int)Log.MinLevel;
            RefreshStatus();
            _refresh.Start();
        };
        Unloaded += (_, _) => _refresh.Stop();
    }

    private void LoadPreferences()
    {
        var settings = App.Services.Settings.QqBot;
        AppIdBox.Text = settings.AppId;
        AddressBox.Text = settings.ComfyBaseUrl;
        AddressBox.PlaceholderText = ArgsBuilder.DeriveBrowserUrl(App.Services.Settings.Args, App.Services.Settings.ExtraArgs);
        PrefixBox.Text = settings.CommandPrefix;
        WaitingBox.Text = settings.MaxWaiting.ToString(CultureInfo.InvariantCulture);
        ProductionSwitch.IsOn = settings.Production;
        AppSecretBox.Password = string.Empty;
        SecretStatus.Text = settings.AppSecretCipher.Length != 0 ? "AppSecret 已加密保存，留空保留原值。" : "尚未保存 AppSecret。";
    }

    private QqBotPreferences ReadPreferences(bool protect)
    {
        if (!int.TryParse(WaitingBox.Text, out var waiting) || waiting is < 0 or > 20)
            throw new InvalidOperationException("等待队列上限必须是 0–20 的整数。");
        var password = AppSecretBox.Password.Trim();
        return new QqBotPreferences
        {
            AppId = AppIdBox.Text.Trim(),
            AppSecretCipher = protect && password.Length > 0
                ? DpapiProtector.Protect(password) : App.Services.Settings.QqBot.AppSecretCipher,
            ComfyBaseUrl = AddressBox.Text.Trim(),
            CommandPrefix = PrefixBox.Text.Trim(),
            MaxWaiting = waiting,
            Production = ProductionSwitch.IsOn,
        };
    }

    private static BotSettings BuildRuntime(QqBotPreferences options, string secret)
    {
        var app = App.Services.Settings;
        return QqBotWorkspace.RuntimeSettings(new AppConfig { QqBot = options, Args = app.Args, ExtraArgs = app.ExtraArgs }, secret);
    }

    private BotSettings SavePreferences()
    {
        var options = ReadPreferences(protect: true);
        var runtime = BuildRuntime(options, DpapiProtector.Unprotect(options.AppSecretCipher));
        App.Services.Settings.QqBot = options;
        App.Services.Save();
        App.Services.FlushSave();
        LoadPreferences();
        return runtime;
    }

    private void LoadWorkflows(string? select = null)
    {
        try
        {
            var selected = select ?? Selected?.Command;
            var rows = Bot.Workspace.Load().All.OrderBy(w => w.Command, StringComparer.OrdinalIgnoreCase)
                .Select(w => new WorkflowRow($"{w.Command} · {w.DisplayName} · {w.EstimatedSeconds}s" + (w.Enabled ? "" : " · " + Localizer.T("已禁用")), w))
                .ToArray();
            WorkflowList.ItemsSource = rows;
            WorkflowList.SelectedItem = rows.FirstOrDefault(r => r.Definition.Command == selected);
        }
        catch (Exception ex) { NoticeText.Text = ex.Message; }
    }

    private void RefreshStatus()
    {
        if (!IsLoaded || App.Services.ShutdownToken.IsCancellationRequested) return;
        StatusText.Text = Bot.State == BotState.Running
            ? $"{Localizer.T(Bot.StatusText)} · {Localizer.T("排队")} {Bot.WaitingCount} · {Localizer.T("指令")} {Bot.EnabledCommandCount}"
            : Localizer.T(Bot.StatusText);
        StartButton.IsEnabled = !_busy && !Bot.IsActive;
        StopButton.IsEnabled = !_busy && Bot.IsActive;
        RestartButton.IsEnabled = !_busy;
        TrialButton.IsEnabled = !_busy;
        CancelTrialButton.IsEnabled = _trial is not null;
        foreach (var control in SettingsForm.Children.OfType<Control>()) control.IsEnabled = !_busy;
        WorkflowList.IsEnabled = !_busy;
        ClearSecretButton.IsEnabled = !_busy && !Bot.IsActive && App.Services.Settings.QqBot.AppSecretCipher.Length > 0;
        EditWorkflowButton.IsEnabled = ReplaceWorkflowButton.IsEnabled = RemoveWorkflowButton.IsEnabled = !_busy && Selected is not null;
        if (LogsTab.IsSelected)
        {
            var text = string.Join(Environment.NewLine, Log.Recent().Where(e => e.Level >= Log.MinLevel)
                .Select(e => $"{e.Time:HH:mm:ss} {e.Level} [{e.Tag}] {e.Message}" +
                (e.Exception is null ? "" : $" · {e.Exception}")));
            if (!string.Equals(LogsBox.Text, text, StringComparison.Ordinal)) LogsBox.Text = text;
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy || App.Services.ShutdownToken.IsCancellationRequested) return;
        _busy = true;
        RefreshStatus();
        try { await action(); }
        catch (OperationCanceledException) { NoticeText.Text = "已取消"; }
        catch (Exception ex) { NoticeText.Text = ex.Message; }
        finally { _busy = false; RefreshStatus(); }
    }

    private async void Start_Click(object sender, RoutedEventArgs e) => await StartAsync(restart: false);
    private async void Restart_Click(object sender, RoutedEventArgs e) => await StartAsync(restart: true);
    private Task StartAsync(bool restart) => RunAsync(async () =>
    {
        if (restart && Bot.IsActive && !await UiHelpers.ConfirmAsync(XamlRoot, "重启机器人", "重启会停止当前机器人队列，并重新加载配置与工作流。", "重启机器人")) return;
        var runtime = SavePreferences();
        NoticeText.Text = "正在启动机器人…";
        await Bot.StartAsync(runtime, restart, App.Services.ShutdownToken);
        NoticeText.Text = "已启动，等待 QQ 网关就绪。";
    });

    private async void Stop_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        await Bot.StopAsync();
        NoticeText.Text = "机器人已停止";
    });

    private async void SaveSettings_Click(object sender, RoutedEventArgs e) => await RunAsync(() =>
    {
        SavePreferences();
        NoticeText.Text = Bot.IsActive ? "配置已保存，重启机器人后生效。" : "配置已保存";
        return Task.CompletedTask;
    });

    private async void Probe_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var options = ReadPreferences(protect: false);
        var secret = AppSecretBox.Password.Trim();
        if (secret.Length == 0) secret = DpapiProtector.Unprotect(options.AppSecretCipher);
        if (options.AppId.Length == 0 || secret.Length == 0) throw new InvalidOperationException("请先填写 AppID 和 AppSecret。");
        NoticeText.Text = "正在测试连接…";
        var result = await BotHost.ProbeAsync(BuildRuntime(options, secret), App.Services.ShutdownToken);
        NoticeText.Text = (result.Ok ? "✓ " : "× ") + result.Message;
    });

    private async void ClearSecret_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (Bot.IsActive || !await UiHelpers.ConfirmAsync(XamlRoot, "清除已保存密钥", "下次连接 QQ 时需要重新填写 AppSecret。", "清除")) return;
        App.Services.Settings.QqBot.AppSecretCipher = string.Empty;
        App.Services.Save();
        App.Services.FlushSave();
        LoadPreferences();
    });

    private async void AddWorkflow_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (await UiHelpers.PickFileAsync(".json") is { } path) await EditWorkflowAsync(null, path);
    });
    private async void EditWorkflow_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (Selected is { } selected) await EditWorkflowAsync(selected, null);
    });
    private async void ReplaceWorkflow_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (Selected is { } selected && await UiHelpers.PickFileAsync(".json") is { } path) await EditWorkflowAsync(selected, path);
    });

    private async Task EditWorkflowAsync(WorkflowDefinition? old, string? newTemplate)
    {
        var json = newTemplate is null ? old!.TemplateJson : QqBotWorkspace.ReadTemplate(newTemplate);
        var suggested = newTemplate is null ? old!.Command : System.Text.RegularExpressions.Regex.Replace(
            Path.GetFileNameWithoutExtension(newTemplate).ToLowerInvariant(), "[^a-z0-9_-]+", "-").Trim('-', '_');
        if (suggested.Length == 0 || suggested == "help") suggested = "draw";
        var command = new TextBox { Header = "QQ 指令名", Text = old?.Command ?? suggested[..Math.Min(32, suggested.Length)], MaxLength = 32 };
        var display = new TextBox { Header = "显示名", Text = old?.DisplayName ?? command.Text, MaxLength = 64 };
        var estimate = new TextBox { Header = "预计用时（秒）", Text = (old?.EstimatedSeconds ?? 90).ToString(CultureInfo.InvariantCulture), MaxLength = 4 };
        var timeout = new TextBox { Header = "生成超时（秒）", Text = (old?.TimeoutSeconds ?? 420).ToString(CultureInfo.InvariantCulture), MaxLength = 4 };
        var enabled = new ToggleSwitch { Header = "启用指令", IsOn = old?.Enabled ?? true };
        var patches = new TextBox
        {
            Header = "注入规则（JSON）", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 100, MaxHeight = 165,
            Text = JsonSerializer.Serialize(newTemplate is null ? old!.Patches : QqBotWorkspace.DetectPatches(json), PatchJson),
        };
        var detect = new Button { Content = "探测注入点" };
        detect.Click += (_, _) => patches.Text = JsonSerializer.Serialize(QqBotWorkspace.DetectPatches(json), PatchJson);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["GalleryErrorTextStyle"] };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ThemeHelper.RequestedTheme,
            Title = old is null ? "添加工作流" : "编辑 QQ 出图工作流",
            Content = new ScrollViewer
            {
                MaxHeight = 400, Content = new StackPanel { Spacing = 8, Children = { command, display, estimate, timeout, enabled, patches, detect, error } },
            },
            PrimaryButtonText = "保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            try
            {
                var name = command.Text.Trim().ToLowerInvariant();
                var rules = JsonSerializer.Deserialize<List<WorkflowPatch>>(patches.Text, PatchJson)
                    ?? throw new InvalidOperationException("注入规则须为 JSON 数组。");
                if (rules.Any(p => p is null) || !rules.Any(p => string.Equals(p.From, "prompt", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("至少配置一条 from 为 prompt 的注入规则。");
                var definition = new WorkflowDefinition
                {
                    Command = name, DisplayName = string.IsNullOrWhiteSpace(display.Text) ? name : display.Text.Trim(),
                    Enabled = enabled.IsOn, Patches = rules, TemplateJson = json,
                    TemplateRelative = old?.TemplateRelative ?? string.Empty, TemplatePath = old?.TemplatePath ?? string.Empty,
                    EstimatedSeconds = int.TryParse(estimate.Text, out var seconds) ? seconds : 0,
                    TimeoutSeconds = int.TryParse(timeout.Text, out var limit) ? limit : 0,
                };
                Bot.Workspace.SaveWorkflow(old?.Command, definition, newTemplate is not null);
                LoadWorkflows(name);
                NoticeText.Text = Bot.IsActive ? "工作流已保存，重启机器人后生效。" : "工作流已保存";
                args.Cancel = false;
            }
            catch (Exception ex) { error.Text = ex.Message; }
        };
        await dialog.ShowAsync();
    }

    private async void RemoveWorkflow_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (Selected is not { } selected || !await UiHelpers.ConfirmAsync(XamlRoot, "移除 QQ 出图指令",
                $"移除「{selected.Command}」的注册，不会删除原工作流文件。", "移除")) return;
        Bot.Workspace.RemoveWorkflow(selected.Command);
        LoadWorkflows();
        NoticeText.Text = Bot.IsActive ? "工作流已移除，重启机器人后生效。" : "工作流已移除";
    });

    private async void Trial_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var message = TrialBox.Text.Trim();
        if (message.Length == 0) throw new InvalidOperationException("请输入试跑指令。");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(App.Services.ShutdownToken);
        _trial = cts;
        RefreshStatus();
        try
        {
            NoticeText.Text = "正在本地试跑…";
            await Bot.SimulateAsync(BuildRuntime(ReadPreferences(protect: false), ""), message, cts.Token);
            NoticeText.Text = "试跑已结束，结果见机器人日志。";
        }
        finally { _trial = null; }
    });

    private void CancelTrial_Click(object sender, RoutedEventArgs e) => _trial?.Cancel();
    private void WorkflowSelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshStatus();
    private void ReloadWorkflows_Click(object sender, RoutedEventArgs e) => LoadWorkflows();
    private void ClearLogs_Click(object sender, RoutedEventArgs e) { Log.Clear(); RefreshStatus(); }
    private void LogLevelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedIndex: >= 0 and <= 3 } box) Log.MinLevel = (LogLevel)box.SelectedIndex;
        RefreshStatus();
    }
    private void OpenOutput_Click(object sender, RoutedEventArgs e) => OpenFolder(Bot.Workspace.OutputDirectory);
    private void OpenData_Click(object sender, RoutedEventArgs e) => OpenFolder(Bot.Workspace.DirectoryPath);

    private void OpenFolder(string path)
    {
        try { Directory.CreateDirectory(path); UiHelpers.OpenFolder(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { NoticeText.Text = ex.Message; }
    }
}
