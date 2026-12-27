using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using ComfyUiRocmLauncher.GUI.Controls;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;
using ComfyUiRocmLauncher.GUI.Helpers;

namespace ComfyUiRocmLauncher.GUI.Views;

/// <summary>
/// 插件管理页（SRS FR-10 方案 A）：custom_nodes 扫描 + 启用/禁用 + 卸载备份与恢复。
/// 扫描口径与上游加载器一致（见 <see cref="PluginService"/>）；改名与移动目录都会撞上运行中的
/// ComfyUI 文件锁，因此全部写操作只在 Idle 状态放行。
/// </summary>
public sealed partial class PluginsPage : Page
{
    private List<PluginService.PluginInfo> _plugins = new();
    private readonly List<Button> _actionButtons = new();
    private readonly List<Button> _backupButtons = new();

    public PluginsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private AppConfig Settings => App.Services.Settings;

    private string BackupRoot => Path.Combine(App.Services.ConfigService.RootDirectoryPath, "plugin_backup");

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        App.Services.StateChanged += OnStateChanged;
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => App.Services.StateChanged -= OnStateChanged;

    /// <summary>状态变化只重算按钮可用性：整表重建会打断滚动与正在进行的确认弹窗。</summary>
    private void OnStateChanged(LaunchState state) => DispatcherQueue.TryEnqueue(ApplyBusyState);

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private void OpenDir_Click(object sender, RoutedEventArgs e)
    {
        var dir = PluginService.CustomNodesDir(Settings);
        if (!UiHelpers.OpenFolder(dir))
            PluginOpText.Text = $"插件目录不存在：{dir}";
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RebuildRows();

    private void Refresh()
    {
        try { _plugins = PluginService.Scan(PluginService.CustomNodesDir(Settings)).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _plugins.Clear();
            PluginOpText.Text = "[错误] 扫描插件失败：" + ex.Message;
        }
        _selectedPaths.IntersectWith(_plugins.Select(SelectionKey));
        RebuildRows();
        RebuildBackups();
        ApplyBusyState();
    }

    private void ApplyBusyState()
    {
        var idle = App.Services.State == LaunchState.Idle;
        InstallButton.IsEnabled = idle;
        CheckUpdatesButton.IsEnabled = idle;
        BatchUpdateButton.IsEnabled = idle;
        foreach (var button in _actionButtons) button.IsEnabled = idle;
        foreach (var button in _backupButtons) button.IsEnabled = idle;
        UpdateBatchBar();
    }

    // ---------- 安装新插件（方案 B） ----------

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (!GuardIdle()) return;

        var url = InstallUrlBox.Text.Trim();
        if (!PluginInstallService.IsClonableUrl(url))
        {
            PluginOpText.Text = "[错误] 地址无效：请粘贴 https://github.com/作者/仓库 形式的地址";
            return;
        }

        var target = Path.Combine(PluginService.CustomNodesDir(Settings), PluginInstallService.RepoName(url));
        var mirror = Settings.EnvUpdate.GithubMirror.Trim();
        var ok = await UiHelpers.ConfirmAsync(
            XamlRoot, "安装插件",
            $"将把仓库克隆到：\n{target}\n\n" +
            $"GitHub 镜像：{(mirror.Length > 0 ? mirror + "（在「环境与更新」页设置）" : "直连")}\n" +
            $"依赖：{(AutoDepsToggle.IsOn ? "自动安装（requirements.txt 或 install.py，走已设的 PyPI 镜像）" : "跳过，只克隆代码")}\n\n" +
            "克隆与安装期间请勿关闭启动器；失败会留下提示，残留目录会被自动清理。",
            "安装");
        if (!ok) return;

        await RunInstallAsync(url);
    }

    private async Task RunInstallAsync(string url)
    {
        var installed = false;
        var ran = await RunExclusiveAsync("安装", async () =>
            installed = await PluginInstallService.InstallAsync(
                App.Services.Tasks, Settings, url, AutoDepsToggle.IsOn, Append));
        if (!ran) return;

        PluginOpText.Text = installed ? "√ 安装流程结束，重启 ComfyUI 后生效" : "× 安装未完成，详见任务输出";
        if (installed) InstallUrlBox.Text = string.Empty;
        Refresh();
    }

    /// <summary>安装/检测/更新/批量卸载共用外壳：占用全局单任务槽（与「环境与更新」页同一互斥契约），异常与取消都落到输出区。</summary>
    /// <returns>false 表示任务槽被占用、本次根本没跑（调用方据此不要再报「未完成」）。</returns>
    private async Task<bool> RunExclusiveAsync(string label, Func<Task> body)
    {
        // 确认框等待期间状态可能变化，所有异步写操作在占槽前重新校验。
        if (!GuardIdle()) return false;
        if (!App.Services.Tasks.TryStart())
        {
            PluginOpText.Text = "[提示] 已有任务在运行，请稍后再试。";
            return false;
        }

        CancelButton.IsEnabled = true;
        ConsoleHintText.Text = label + "进行中…";
        ApplyBusyState();
        try
        {
            // 不 ConfigureAwait(false)：body 里的 Append 与末尾刷新都要回到 UI 线程碰控件
            await body();
        }
        catch (OperationCanceledException)
        {
            Append("[已取消] " + label + "（已完成的步骤保持原样，可重新执行）");
            PluginOpText.Text = "已取消" + label + "，已完成的步骤保持原样。";
        }
        catch (Exception ex)
        {
            Append("[错误] " + ex.Message);
            PluginOpText.Text = "[错误] " + ex.Message;
        }
        finally
        {
            App.Services.Tasks.Complete();
            CancelButton.IsEnabled = false;
            ConsoleHintText.Text = string.Empty;
            ApplyBusyState();
        }
        return true;
    }

    private static string? Short(string? hash) => hash is { Length: > 7 } h ? h[..7] : hash;

    private void Append(string line) => App.Services.Log.Append(line);

    private void Cancel_Click(object sender, RoutedEventArgs e) => App.Services.Tasks.Cancel();

    // ---------- 插件列表 ----------

    /// <summary>检测结论按插件路径缓存于 Core（带 TTL），页面只留最近一次的展示副本。</summary>
    private readonly Dictionary<string, PluginUpdateService.CheckResult> _updates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CheckBox> _checks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 选择键只去掉路径末尾的 .disabled，启停后仍可接着卸载；保留目录和 .py 文件的区别，
    /// 也不把另一个整合包里的同名插件当作已选项。
    /// </summary>
    private readonly HashSet<string> _selectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _selectionMode;

    private static string SelectionKey(PluginService.PluginInfo plugin) =>
        plugin.IsDisabled ? plugin.Path[..^".disabled".Length] : plugin.Path;

    private void RebuildRows()
    {
        var query = SearchBox?.Text.Trim() ?? string.Empty;
        PluginListHost.Children.Clear();
        _actionButtons.Clear();
        _checks.Clear();
        foreach (var stale in _updates.Keys.Where(k => !Directory.Exists(k)).ToList()) _updates.Remove(stale);

        if (!Directory.Exists(PluginService.CustomNodesDir(Settings)))
        {
            PluginListHost.Children.Add(HintText($"插件目录不存在：{PluginService.CustomNodesDir(Settings)}"));
            PluginCountText.Text = "0 个插件";
            ApplyBusyState();
            return;
        }

        var shown = _plugins
            .Where(p => query.Length == 0
                || p.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (p.RemoteUrl?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();

        var updatable = _plugins.Count(p => _updates.TryGetValue(p.Path, out var u) && u.HasUpdate);
        var baseCount = shown.Count == _plugins.Count
            ? $"共 {_plugins.Count} 个插件（{_plugins.Count(p => p.IsDisabled)} 已禁用）"
            : $"命中 {shown.Count} / {_plugins.Count} 个插件";
        PluginCountText.Text = updatable > 0 ? $"{baseCount} · {updatable} 可更新" : baseCount;

        if (shown.Count == 0)
            PluginListHost.Children.Add(HintText(query.Length > 0 ? "没有匹配的插件。" : "还没有安装任何插件。"));

        foreach (var plugin in shown) PluginListHost.Children.Add(BuildRow(plugin));
        ApplyBusyState();
    }

    private Border BuildRow(PluginService.PluginInfo p)
    {
        var nameLine = new TextBlock { Text = p.Name, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], TextTrimming = TextTrimming.CharacterEllipsis };
        var repoLine = new TextBlock
        {
            Text = p.RemoteUrl ?? (p.IsDirectory ? "本地插件（无 .git 仓库）" : "单文件插件（.py）"),
            Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (p.RemoteUrl is not null) ToolTipService.SetToolTip(repoLine, p.RemoteUrl);

        var textColumn = new StackPanel { Children = { nameLine, repoLine } };
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var leading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (_selectionMode)
        {
            var selectionKey = SelectionKey(p);
            var box = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
            // 勾选状态只记在页面上：自动化名称带上插件名，读屏能听懂勾的是哪一个
            AutomationProperties.SetName(box, $"选择插件 {p.Name}");
            box.Checked += (_, _) => { _selectedPaths.Add(selectionKey); UpdateBatchBar(); };
            box.Unchecked += (_, _) => { _selectedPaths.Remove(selectionKey); UpdateBatchBar(); };
            if (_selectedPaths.Contains(selectionKey)) box.IsChecked = true;
            _checks[p.Path] = box;
            leading.Children.Add(box);
        }
        leading.Children.Add(new FontIcon { Glyph = p.IsDirectory ? "\uE8B7" : "\uE943" });
        header.Children.Add(leading);
        Grid.SetColumn(textColumn, 1);
        header.Children.Add(textColumn);
        textColumn.Children.Add(new TextBlock { Text = Describe(p), Style = (Style)Application.Current.Resources["SecondaryTextStyle"] });

        var toggle = new Button
        {
            Content = p.IsDisabled ? "启用" : "禁用",
            MinWidth = 76,
            Tag = p,
        };
        AutomationProperties.SetName(toggle, $"{(p.IsDisabled ? "启用" : "禁用")}插件 {p.Name}");
        toggle.Click += Toggle_Click;

        var uninstall = new Button { Content = "卸载", MinWidth = 68, Tag = p };
        AutomationProperties.SetName(uninstall, $"卸载插件 {p.Name}");
        uninstall.Click += Uninstall_Click;

        _actionButtons.Add(toggle);
        _actionButtons.Add(uninstall);

        var hasUpdate = _updates.TryGetValue(p.Path, out var check) && check.HasUpdate;
        var actions = new ActionWrapPanel();
        if (p.IsDisabled) actions.Children.Add(Badge("已禁用", "SystemFillColorCautionBrush", ActualTheme));
        if (hasUpdate)
        {
            // 「可更新」优先占位：这时「含依赖清单」只是次要信息，挤在一起反而看不清
            actions.Children.Add(Badge("可更新", "SystemFillColorSuccessBrush", ActualTheme));
            var update = new Button { Content = "更新", MinWidth = 68, Tag = p };
            AutomationProperties.SetName(update, $"更新插件 {p.Name}");
            update.Click += RowUpdate_Click;
            _actionButtons.Add(update);
            actions.Children.Add(update);
        }
        else if (p.HasGit && p.HasRequirements) actions.Children.Add(Badge("含依赖清单", "TextFillColorSecondaryBrush", ActualTheme));
        actions.Children.Add(toggle);
        actions.Children.Add(uninstall);

        return new Border
        {
            Style = (Style)Application.Current.Resources["GalleryCardStyle"],
            Padding = (Thickness)Application.Current.Resources["GallerySamplePadding"],
            Child = new StackPanel { Spacing = 12, Children = { header, actions } },
        };
    }

    private static string Describe(PluginService.PluginInfo p)
    {
        var bits = new List<string>();
        if (p.HasGit) bits.Add(p.Branch is null ? "git 仓库" : $"{p.Branch} {(p.Commit is null ? "" : p.Commit)}".TrimEnd());
        if (p.UpdatedAt != DateTimeOffset.MinValue)
            bits.Add("更新于 " + p.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
        return bits.Count > 0 ? string.Join(" · ", bits) : "—";
    }

    private static TextBlock HintText(string text) => new()
    {
        Text = text,
        Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(4, 8, 4, 8),
    };

    private static Border Badge(string text, string colorKey, ElementTheme theme) => new()
    {
        CornerRadius = (CornerRadius)Application.Current.Resources["ControlCornerRadius"],
        Padding = new Thickness(6, 2, 6, 2),
        VerticalAlignment = VerticalAlignment.Center,
        Background = ThemeHelper.Brush("CardBackgroundFillColorSecondaryBrush", theme),
        Child = new TextBlock { Text = text, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = ThemeHelper.Brush(colorKey, theme) },
    };

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (!GuardIdle() || sender is not Button { Tag: PluginService.PluginInfo p }) return;
        try
        {
            PluginService.Toggle(p);
            PluginOpText.Text = $"√ 「{p.Name}」已{(p.IsDisabled ? "启用" : "禁用")}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            PluginOpText.Text = "[错误] " + ex.Message;
        }
        Refresh();
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (!GuardIdle() || sender is not Button { Tag: PluginService.PluginInfo p }) return;

        var ok = await UiHelpers.ConfirmAsync(
            XamlRoot, "卸载插件",
            $"将把「{p.Name}」整体移入卸载备份目录：\n{BackupRoot}\n\n" +
            "移入后 ComfyUI 不再加载该插件，可在页面底部「卸载备份」一键恢复；" +
            "要彻底释放磁盘空间，请在备份列表里自行到资源管理器删除。\n\n" +
            "卸载期间请勿启动 ComfyUI、勿关闭启动器。",
            "卸载");
        if (!ok) return;

        var ran = await RunExclusiveAsync("卸载插件", async () =>
        {
            // 大插件跨盘复制不占 UI 线程；已开始的移动要完整收尾后才释放任务槽。
            var dir = await Task.Run(() => PluginService.Uninstall(p, BackupRoot), App.Services.Tasks.Token);
            PluginOpText.Text = $"√ 已卸载「{p.Name}」，备份在 {Path.GetFileName(dir)}";
        });
        if (ran) Refresh();
    }

    // ---------- 更新检测与批量操作（方案 C） ----------

    private enum UpdateChoice { Cancel, FastForward, Force }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (!GuardIdle()) return;
        var gitPlugins = _plugins.Count(p => p.IsDirectory && p.HasGit && p.RemoteUrl is not null);
        if (gitPlugins == 0)
        {
            PluginOpText.Text = "没有可检测的 git 插件（本地插件与单文件插件不参与更新检测）。";
            return;
        }

        await RunExclusiveAsync("检测更新", async () =>
        {
            _updates.Clear();
            Append($"[检测] git ls-remote 询问 {gitPlugins} 个插件的远端最新提交（只问不下载，4 路并发）…");
            var results = await PluginUpdateService.CheckAllAsync(App.Services.Tasks, Settings, _plugins, (name, r) =>
            {
                Append(r.Error is not null
                    ? $"      {name}：检测失败 — {r.Error}"
                    : $"      {name}：{(r.HasUpdate ? "可更新 → " + Short(r.RemoteHash) : "已是最新")}");
                return Task.CompletedTask;
            });
            foreach (var kv in results) _updates[kv.Key] = kv.Value;
            var updatable = results.Values.Count(r => r.HasUpdate);
            var failed = results.Values.Count(r => r.Error is not null);
            Append($"[检测] 完成：{updatable} 个可更新" + (failed > 0 ? $"，{failed} 个询问失败（网络或镜像不支持 info/refs）" : ""));
            UpdateSummaryText.Text = $"上次检测 {DateTime.Now:HH:mm}";
        });
        Refresh();
    }

    private async void BatchUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (!GuardIdle()) return;
        var targets = _plugins.Where(p => _updates.TryGetValue(p.Path, out var u) && u.HasUpdate).ToList();
        if (targets.Count == 0)
        {
            PluginOpText.Text = "没有可更新的插件——先点「检测更新」。";
            return;
        }
        await UpdatePluginsAsync(targets, batch: true);
    }

    private async void RowUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (!GuardIdle() || sender is not Button { Tag: PluginService.PluginInfo p }) return;
        await UpdatePluginsAsync([p], batch: false);
    }

    /// <summary>
    /// 更新流程：确认弹窗区分「快进」与「强制覆盖」——快进失败说明插件目录被改过或分支分叉，
    /// 此时只有用户显式选择强制覆盖才会丢弃本地改动（KK 的「最新」按钮是无条件 checkout -f，我们不照抄）。
    /// </summary>
    private async Task UpdatePluginsAsync(IReadOnlyList<PluginService.PluginInfo> targets, bool batch)
    {
        var choice = await ConfirmUpdateAsync(targets, batch);
        if (choice == UpdateChoice.Cancel) return;

        var force = choice == UpdateChoice.Force;
        var okCount = 0;
        await RunExclusiveAsync(batch ? "批量更新" : "更新插件", async () =>
        {
            foreach (var plugin in targets)
            {
                App.Services.Tasks.Token.ThrowIfCancellationRequested();
                var ok = await PluginUpdateService.UpdateAsync(
                    App.Services.Tasks, Settings, plugin, force, reinstallDeps: AutoDepsToggle.IsOn, Append);
                if (ok) okCount++;
            }
            Append($"{(batch ? "[批量更新]" : "[更新]")} 完成：成功 {okCount} / {targets.Count}");
            PluginUpdateService.ForgetAll();
        });
        Refresh();
    }

    private async Task<UpdateChoice> ConfirmUpdateAsync(IReadOnlyList<PluginService.PluginInfo> targets, bool batch)
    {
        var names = targets.Count <= 4
            ? string.Join("、", targets.Select(t => t.Name))
            : string.Join("、", targets.Take(4).Select(t => t.Name)) + $" 等 {targets.Count} 个";
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ThemeHelper.HostTheme(XamlRoot),
            Title = batch ? "批量更新插件" : "更新插件",
            Content = new TextBlock
            {
                Text = $"将更新：{names}\n\n" +
                    "「更新（快进）」只接受能直接前进的仓库，插件目录被本地改过或分支已分叉时会失败并保留原样；\n" +
                    "「强制覆盖」会 fetch 后 checkout -f，插件目录里的本地改动将被丢弃、不可恢复。\n\n" +
                    (AutoDepsToggle.IsOn ? "更新后若 requirements.txt 有变化会自动重装依赖（走已设的 PyPI 镜像）。\n\n" : "已关闭自动安装依赖：依赖变化不会自动处理。\n\n") +
                    "更新期间请勿启动 ComfyUI、勿关闭启动器。",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "更新（快进）",
            SecondaryButtonText = "强制覆盖",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        try
        {
            return await dialog.ShowAsync() switch
            {
                ContentDialogResult.Primary => UpdateChoice.FastForward,
                ContentDialogResult.Secondary => UpdateChoice.Force,
                _ => UpdateChoice.Cancel,
            };
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            Append("[错误] 无法显示更新确认框：" + ex.Message);
            return UpdateChoice.Cancel;
        }
    }

    // ---------- 多选与批量启用 / 禁用 / 卸载 ----------

    private void SelectMode_Click(object sender, RoutedEventArgs e)
    {
        _selectionMode = !_selectionMode;
        if (!_selectionMode) _selectedPaths.Clear();
        SelectModeButton.Label = _selectionMode ? "退出多选" : "多选";
        RebuildRows();
    }

    private List<PluginService.PluginInfo> SelectedPlugins() =>
        _plugins.Where(p => _checks.TryGetValue(p.Path, out var check) && check.IsChecked == true)
            .ToList();

    private void UpdateBatchBar()
    {
        BatchBar.Visibility = _selectionMode ? Visibility.Visible : Visibility.Collapsed;
        if (!_selectionMode) return;
        var n = SelectedPlugins().Count;
        SelectedCountText.Text = $"已选 {n} 项";
        var usable = n > 0 && App.Services.State == LaunchState.Idle;
        BatchEnableButton.IsEnabled = usable;
        BatchDisableButton.IsEnabled = usable;
        BatchUninstallButton.IsEnabled = usable;
    }

    private async void BatchEnable_Click(object sender, RoutedEventArgs e) => await BatchToggleAsync(toDisabled: false);

    private async void BatchDisable_Click(object sender, RoutedEventArgs e) => await BatchToggleAsync(toDisabled: true);

    private async Task BatchToggleAsync(bool toDisabled)
    {
        if (!GuardIdle()) return;
        var targets = SelectedPlugins()
            .Where(p => p.IsDisabled != toDisabled)
            .ToList();
        if (targets.Count == 0)
        {
            PluginOpText.Text = toDisabled ? "所选插件都已处于禁用状态。" : "所选插件都已处于启用状态。";
            return;
        }

        var failed = new List<string>();
        var changed = 0;
        var token = CancellationToken.None;
        var ran = await RunExclusiveAsync(toDisabled ? "批量禁用" : "批量启用", () =>
        {
            token = App.Services.Tasks.Token;
            return Task.Run(() =>
            {
                foreach (var plugin in targets)
                {
                    token.ThrowIfCancellationRequested();
                    try { PluginService.Toggle(plugin); changed++; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        failed.Add($"{plugin.Name}（{ex.Message}）");
                    }
                }
            }, token);
        });
        if (!ran) return;
        PluginOpText.Text = $"已{(toDisabled ? "禁用" : "启用")} {changed} / {targets.Count} 个插件"
            + (token.IsCancellationRequested ? "（已取消后续步骤）" : string.Empty)
            + (failed.Count > 0 ? $"，失败 {failed.Count} 个：{string.Join("；", failed)}" : string.Empty);
        Refresh();
    }

    private async void BatchUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (!GuardIdle()) return;
        var targets = SelectedPlugins();
        if (targets.Count == 0) return;

        var ok = await UiHelpers.ConfirmAsync(
            XamlRoot, "批量卸载插件",
            $"将把 {targets.Count} 个插件整体移入卸载备份目录：\n{BackupRoot}\n\n" +
            "移入后 ComfyUI 不再加载它们，可在「卸载备份」逐项恢复；跨磁盘的插件会先复制再删源，体积大时会慢一些。\n\n" +
            "卸载期间请勿启动 ComfyUI、勿关闭启动器。",
            "卸载所选");
        if (!ok) return;

        var moved = 0;
        var backupRoot = BackupRoot;
        var ran = await RunExclusiveAsync("批量卸载", async () =>
        {
            var token = App.Services.Tasks.Token;
            foreach (var plugin in targets)
            {
                token.ThrowIfCancellationRequested();
                Append($"[卸载] {plugin.Name} …");
                try
                {
                    await Task.Run(() => PluginService.Uninstall(plugin, backupRoot), token);
                    moved++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    Append($"[错误] {plugin.Name}：{ex.Message}");
                }
            }
            Append($"[批量卸载] 完成：移入备份 {moved} / {targets.Count}");
        });
        if (!ran) return;
        _selectionMode = false;
        _selectedPaths.Clear();
        SelectModeButton.Label = "多选";
        PluginOpText.Text = $"已移入备份 {moved} / {targets.Count} 项（详见任务输出）";
        Refresh();
    }

    // ---------- 卸载备份 ----------

    private void RebuildBackups()
    {
        _backupButtons.Clear();
        BackupItems.Children.Clear();
        IReadOnlyList<PluginService.BackupInfo> backups;
        try { backups = PluginService.ListBackups(BackupRoot); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            backups = Array.Empty<PluginService.BackupInfo>();
            PluginOpText.Text = "[错误] 读取备份失败：" + ex.Message;
        }
        BackupCountText.Text = backups.Count > 0 ? $"{backups.Count} 项" : "无";

        var open = new Button { Content = "打开" };
        open.Click += (_, _) =>
        {
            if (!UiHelpers.OpenFolder(BackupRoot)) PluginOpText.Text = $"备份目录还不存在：{BackupRoot}";
        };
        AddBackupRow("备份目录", BackupRoot, open);

        foreach (var backup in backups)
        {
            var restore = new Button { Content = "恢复", MinWidth = 76, Tag = backup };
            restore.Click += Restore_Click;
            _backupButtons.Add(restore);

            AddBackupRow(backup.PluginName, "卸载于 " + backup.UninstalledAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), restore);
        }
    }

    private void AddBackupRow(string title, string detail, Button action)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new StackPanel { Children =
        {
            new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = detail, Style = (Style)Application.Current.Resources["SecondaryTextStyle"] },
        } });
        Grid.SetColumn(action, 1);
        row.Children.Add(action);
        BackupItems.Children.Add(row);
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (!GuardIdle() || sender is not Button { Tag: PluginService.BackupInfo backup }) return;

        var ok = await UiHelpers.ConfirmAsync(
            XamlRoot, "恢复插件",
            $"将把「{backup.PluginName}」从备份移回插件目录。若同名插件已存在，会以 _restored 后缀落回，不覆盖现有目录。",
            "恢复");
        if (!ok) return;

        var customNodesDir = PluginService.CustomNodesDir(Settings);
        var ran = await RunExclusiveAsync("恢复插件", async () =>
        {
            await Task.Run(() => PluginService.Restore(backup, customNodesDir), App.Services.Tasks.Token);
            PluginOpText.Text = $"√ 已恢复「{backup.PluginName}」";
        });
        if (ran) Refresh();
    }

    private bool GuardIdle()
    {
        if (!App.Services.ShutdownToken.IsCancellationRequested && App.Services.State == LaunchState.Idle) return true;
        PluginOpText.Text = "ComfyUI 运行中或环境任务进行时不可操作。";
        return false;
    }
}
