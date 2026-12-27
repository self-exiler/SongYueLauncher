using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using System.Text.RegularExpressions;
using ComfyUiRocmLauncher.Core.Localization;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;
using ComfyUiRocmLauncher.GUI.Helpers;

namespace ComfyUiRocmLauncher.GUI.Views;

/// <summary>环境与更新页（SRS FR-8）：工具链 / ComfyUI 项目 / Python 轮子 三标签 + 共享任务控制台。全局单任务互斥。</summary>
public sealed partial class EnvUpdatePage : Page
{
    private bool _mirrorsReady;
    private CancellationTokenSource? _detectCts;
    private IReadOnlyList<ToolStatus> _tools = Array.Empty<ToolStatus>();
    private ArchInfo? _arch;

    public EnvUpdatePage()
    {
        InitializeComponent();
        GithubMirrorBox.ItemsSource = MirrorCatalog.GithubMirrors;
        PypiMirrorBox.ItemsSource = MirrorCatalog.PypiMirrors;
        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            App.Services.StateChanged -= OnStateChanged;
            _detectCts?.Cancel();
            _mirrorsReady = false;
            // 离开页面时退回主视图，下次进入不从二级页中间状态续起
            ShowSpecialWheels(false);
            ShowPackages(false);
        };
    }

    private AppConfig Settings => App.Services.Settings;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        App.Services.StateChanged += OnStateChanged;
        _mirrorsReady = false;
        RepoUrlBox.Text = Settings.EnvUpdate.RepoUrl;

        // 清单外的历史自定义镜像地址回落首项（直连 / 官方），并把归一化结果写回配置
        GithubMirrorBox.SelectedIndex = MirrorCatalog.IndexOf(MirrorCatalog.GithubMirrors, Settings.EnvUpdate.GithubMirror);
        PypiMirrorBox.SelectedIndex = MirrorCatalog.IndexOf(MirrorCatalog.PypiMirrors, Settings.EnvUpdate.PypiMirror);
        var gh = SelectedMirrorUrl(GithubMirrorBox);
        var py = SelectedMirrorUrl(PypiMirrorBox);
        if (gh != Settings.EnvUpdate.GithubMirror || py != Settings.EnvUpdate.PypiMirror)
        {
            Settings.EnvUpdate.GithubMirror = gh;
            Settings.EnvUpdate.PypiMirror = py;
            App.Services.Save();
        }
        _mirrorsReady = true;

        EnsureSpecialWheelsInitialized();
        WheelCatalogInfoText.Text = DescribeWheelCatalog();
        BuildSpecialWheelList();

        RefreshStatus();
        ApplyGuards();
        if (_arch is null) _ = RefreshArchAsync();
        // 页面复用时也读取最新的手动工具路径，不保留上次检测的过期结论。
        await DetectToolsAsync();
    }

    private async Task RefreshArchAsync()
    {
        var token = App.Services.ShutdownToken;
        ArchText.Text = Localizer.T("检查中…");
        try
        {
            var (_, arch) = await App.Services.DetectGpuAsync();
            if (!IsLoaded || token.IsCancellationRequested) return;
            _arch = arch;
            ArchText.Text = DescribeArch(arch);
            BuildSpecialWheelList();
            ApplyGuards();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void OnStateChanged(LaunchState state) =>
        DispatcherQueue.TryEnqueue(ApplyGuards);

    // ---------- 任务输出 ----------
    /// <summary>输出统一写入全局日志缓冲，由右侧抽屉渲染（本页只保留状态行与取消按钮）。</summary>
    private static void Append(string line) => App.Services.Log.Append(line);

    private void Cancel_Click(object sender, RoutedEventArgs e) => App.Services.Tasks.Cancel();

    // ---------- 通用任务执行 ----------
    private async Task RunOpAsync(string label, Func<Task> body)
    {
        if (App.Services.ShutdownToken.IsCancellationRequested || App.Services.State != LaunchState.Idle)
        {
            Append("[提示] 当前状态不可发起环境任务（ComfyUI 运行中或已有任务）");
            return;
        }
        if (!App.Services.Tasks.TryStart())
        {
            Append("[提示] 已有任务在运行");
            return;
        }

        CancelButton.IsEnabled = true;
        UpdateFooterVisibility();
        ConsoleHintText.Text = label + " 进行中…";
        ApplyGuards();
        try
        {
            await body();
        }
        catch (OperationCanceledException)
        {
            Append("[已取消] " + label);
        }
        catch (Exception ex)
        {
            Append("[错误] " + ex.Message);
        }
        finally
        {
            App.Services.Tasks.Complete();
            CancelButton.IsEnabled = false;
            UpdateFooterVisibility();
            ConsoleHintText.Text = label + " 结束";
            RefreshStatus();
            ApplyGuards();
        }
    }

    // ---------- 标签一：工具链 ----------
    private async Task DetectToolsAsync(CancellationToken cancellationToken = default)
    {
        if (!IsLoaded || App.Services.ShutdownToken.IsCancellationRequested) return;
        _detectCts?.Cancel();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, App.Services.ShutdownToken);
        _detectCts = cts;
        ConsoleHintText.Text = "检测工具链…";
        ApplyGuards();
        try
        {
            var tools = await ToolchainService.DetectAsync(cts.Token, Settings);
            if (!IsLoaded || cts.IsCancellationRequested || !ReferenceEquals(_detectCts, cts)) return;
            _tools = tools;
            BuildToolList();
            ConsoleHintText.Text = string.Empty;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            if (IsLoaded && ReferenceEquals(_detectCts, cts))
            {
                Append("[错误] 工具链检测失败：" + ex.Message);
                ConsoleHintText.Text = "工具链检测失败，可重新检测。";
            }
        }
        finally
        {
            if (ReferenceEquals(_detectCts, cts))
            {
                _detectCts = null;
                if (IsLoaded) ApplyGuards();
            }
            cts.Dispose();
        }
    }

    private void BuildToolList()
    {
        ToolList.Children.Clear();
        foreach (var tool in _tools)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new TextBlock
            {
                Text = tool.Name,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                VerticalAlignment = VerticalAlignment.Center,
            });

            // 版本与路径分行；路径用省略号裁剪，避免长路径把行撑破窗体
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 0 };
            text.Children.Add(new TextBlock
            {
                Text = tool.Installed ? (tool.Version ?? "已安装") : "未安装",
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (tool.Installed && !string.IsNullOrEmpty(tool.Path))
                text.Children.Add(new TextBlock
                {
                    Text = tool.Path,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
                });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);

            if (!tool.Installed && tool.Name != "winget")
            {
                var btn = new Button { Content = "安装", Tag = tool.Name, VerticalAlignment = VerticalAlignment.Center };
                AutomationProperties.SetName(btn, $"安装 {tool.Name}");
                btn.Click += InstallTool_Click;
                Grid.SetColumn(btn, 2);
                row.Children.Add(btn);
            }
            ToolList.Children.Add(row);
        }
    }

    private async void Redetect_Click(object sender, RoutedEventArgs e) => await DetectToolsAsync();

    private async void InstallTool_Click(object sender, RoutedEventArgs e)
    {
        var name = (sender as Button)?.Tag as string;
        if (name is null) return;
        var winget = ToolLocator.FindWinget();
        if (winget is null)
        {
            Append($"[引导] winget 不可用：{name} 请手动安装（uv 可用 PowerShell 用户级脚本免 UAC，git 见官网）");
            return;
        }

        var id = name == "git" ? ToolchainService.GitWingetId : ToolchainService.UvWingetId;
        await RunOpAsync($"安装 {name}", async () =>
        {
            // winget 机器级安装会自行弹 UAC；完成后回到普通权限。
            // 故意不 ConfigureAwait(false)：后续 BuildToolList 要操作 XAML 控件，
            // 延续落回线程池会抛 RPC_E_WRONG_THREAD，被 RunOpAsync 收走成「安装成功却显示 [错误]」（审查 #6）
            EnsureCommandSucceeded(await App.Services.Tasks.Run(winget, ToolchainService.WingetInstallArgs(id),
                Environment.CurrentDirectory, Append), $"winget 安装 {name}");
            await DetectToolsAsync(App.Services.Tasks.Token);
        });
    }

    private void GithubMirrorBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_mirrorsReady) return;
        Settings.EnvUpdate.GithubMirror = SelectedMirrorUrl(GithubMirrorBox);
        App.Services.Save();
    }

    private void PypiMirrorBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_mirrorsReady) return;
        Settings.EnvUpdate.PypiMirror = SelectedMirrorUrl(PypiMirrorBox);
        App.Services.Save();
    }

    private static string SelectedMirrorUrl(ComboBox box) => (box.SelectedItem as MirrorOption)?.Url ?? string.Empty;

    // ---------- 标签二：ComfyUI 项目 ----------
    private void RepoUrlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_mirrorsReady) return;
        Settings.EnvUpdate.RepoUrl = RepoUrlBox.Text.Trim();
        App.Services.Save();
        ApplyGuards();
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        string? result = null;
        await RunOpAsync("检查更新", async () =>
        {
            var remote = await RepoService.QueryRemoteHashAsync(App.Services.Tasks, Settings, Append);
            var local = RepoService.ReadLocalHash(Settings.ComfyUiDir);
            // remote 为 null = 查询失败（镜像不通 / 仓库私有 / 网络中断），不能当成「有更新」
            result = remote is null
                ? $"本地 {RepoService.ShortHash(local)} · 远端版本未知（检查失败）"
                : $"本地 {RepoService.ShortHash(local)} · 远端 {RepoService.ShortHash(remote)}"
                  + (remote == local ? "（已最新）" : "（有更新）");
        });
        // RunOpAsync 的 finally 会用 RefreshStatus 重写状态行，比较结果必须等它结束后再写。
        if (result is not null) ProjectStatusText.Text = result;
    }

    private async void Clone_Click(object sender, RoutedEventArgs e)
    {
        await RunOpAsync("克隆安装", () => RepoService.CloneAsync(App.Services.Tasks, Settings, Append));
    }

    private async void Pull_Click(object sender, RoutedEventArgs e)
    {
        await RunOpAsync("拉取更新", () => RepoService.UpdateAsync(App.Services.Tasks, Settings, false, Append));
    }

    private async void Force_Click(object sender, RoutedEventArgs e)
    {
        // 强制覆盖会丢弃本地改动，属于不可撤销的环境操作：弹确认，默认按钮为「取消」
        var ok = await UiHelpers.ConfirmAsync(
            XamlRoot,
            "强制覆盖更新",
            "将用远端仓库内容强制覆盖本地文件，本地未提交的修改与新增文件可能被丢弃。确定继续？",
            "强制覆盖更新");
        if (!ok) return;

        await RunOpAsync("强制覆盖更新", () => RepoService.UpdateAsync(App.Services.Tasks, Settings, true, Append));
    }

    // ---------- 标签三：Python 轮子 ----------
    private async void CreateVenv_Click(object sender, RoutedEventArgs e)
    {
        await RunOpAsync("创建 venv", async () =>
        {
            var previousPython = Settings.PythonExe;
            try
            {
                if (await VenvService.CreateAsync(App.Services.Tasks, Settings, Append))
                    Append($"解释器已写入配置：{Settings.PythonExe}");
            }
            finally
            {
                // 后续构建工具安装即使被取消，也要保存已经成功创建的解释器。
                if (Settings.PythonExe != previousPython) App.Services.Save();
            }
        });
    }

    private void OpenTerminal_Click(object sender, RoutedEventArgs e)
    {
        TerminalService.OpenVenvTerminal(Settings.ComfyUiDir, Append);
    }

    private async void TorchUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_arch is not { } arch) return;
        await RunOpAsync("torch 更新", async () =>
        {
            await WheelService.TorchUpdateAsync(App.Services.Tasks, Settings, arch, Append);
        });
    }

    private async void Rollback_Click(object sender, RoutedEventArgs e)
    {
        if (_arch is not { } arch) return;
        var snapshot = WheelService.SnapshotPath(Settings);
        await RunOpAsync("回滚", async () =>
            await WheelService.RollbackAsync(App.Services.Tasks, Settings, snapshot, arch, Append));
    }

    private async void SyncDeps_Click(object sender, RoutedEventArgs e)
    {
        await RunOpAsync("安装项目依赖", async () =>
        {
            var changes = await WheelService.SyncRequirementsAsync(App.Services.Tasks, Settings, Append);
            Append("变更包：");
            foreach (var c in changes) Append("  " + c);
        });
    }

    // ---------- 二级页：作者专用轮子（可编辑依赖列表） ----------
    private readonly List<(Button Button, WheelCatalogEntry Entry)> _specialWheelInstallButtons = new();
    private readonly List<Control> _specialWheelEditControls = new();

    private List<WheelCatalogEntry> SpecialWheels
    {
        get
        {
            EnsureSpecialWheelsInitialized();
            return Settings.EnvUpdate.SpecialWheels!;
        }
    }

    private void EnsureSpecialWheelsInitialized()
    {
        if (Settings.EnvUpdate.SpecialWheels is not null) return;
        Settings.EnvUpdate.SpecialWheels = WheelService.FlattenEditableWheels(WheelCatalog.Instance.Wheels);
        App.Services.Save();
    }

    private void SpecialWheelsOpen_Click(object sender, RoutedEventArgs e)
    {
        ShowSpecialWheels(true);
        BuildSpecialWheelList();
        ApplyGuards();
    }

    private void BuildSpecialWheelList()
    {
        var list = SpecialWheels;
        SpecialWheelList.Children.Clear();
        _specialWheelInstallButtons.Clear();
        _specialWheelEditControls.Clear();

        foreach (var entry in list)
        {
            var card = new Border
            {
                Background = ThemeHelper.Brush("CardBackgroundFillColorSecondaryBrush", ActualTheme),
                BorderBrush = ThemeHelper.Brush("CardStrokeColorDefaultBrush", ActualTheme),
                BorderThickness = new Thickness(1),
                CornerRadius = (CornerRadius)Application.Current.Resources["ControlCornerRadius"],
                Padding = (Thickness)Application.Current.Resources["GallerySamplePadding"],
            };
            var body = new StackPanel { Spacing = 8 };

            var headerGrid = new Grid { ColumnSpacing = 12 };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.Key : entry.DisplayName,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var matchText = new TextBlock
            {
                Text = entry.MatchesArch(_arch?.Arch) ? "适用当前架构" : "不适用当前架构",
                Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(matchText, 1);
            headerGrid.Children.Add(matchText);
            body.Children.Add(headerGrid);

            body.Children.Add(new TextBlock
            {
                Text = DescribeSpecialWheelSource(entry),
                FontFamily = ThemeHelper.Mono,
                Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
                TextWrapping = TextWrapping.Wrap,
            });

            // 逐条翻译后再拼接：避免「适用架构：(.+?)」贪婪吞掉后面的中文标签形成半中半英句
            var tags = new List<string> { Localizer.T(FormatArchScope(entry.Archs), allowFragmentFallback: false) };
            if (entry.Optional) tags.Add(Localizer.T("可选（失败仅警告跳过）", allowFragmentFallback: false));
            if (entry.ForceReinstall) tags.Add(Localizer.T("强制重装（--no-deps）", allowFragmentFallback: false));
            body.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", tags),
                Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
                TextWrapping = TextWrapping.Wrap,
            });

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var name = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.Key : entry.DisplayName;
            var installBtn = new Button { Content = "安装", Tag = entry, MinWidth = 72 };
            AutomationProperties.SetName(installBtn, $"安装专用轮子 {name}");
            installBtn.Click += InstallOneSpecialWheel_Click;
            var editBtn = new Button { Content = "编辑", Tag = entry, MinWidth = 72 };
            AutomationProperties.SetName(editBtn, $"编辑专用轮子 {name}");
            editBtn.Click += EditSpecialWheel_Click;
            var deleteBtn = new Button { Content = "删除", Tag = entry, MinWidth = 72 };
            AutomationProperties.SetName(deleteBtn, $"删除专用轮子 {name}");
            deleteBtn.Click += DeleteSpecialWheel_Click;

            actions.Children.Add(installBtn);
            actions.Children.Add(editBtn);
            actions.Children.Add(deleteBtn);
            body.Children.Add(actions);

            _specialWheelInstallButtons.Add((installBtn, entry));
            _specialWheelEditControls.Add(editBtn);
            _specialWheelEditControls.Add(deleteBtn);

            card.Child = body;
            SpecialWheelList.Children.Add(card);
        }

        SpecialWheelEmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var applicableCount = list.Count(e => e.MatchesArch(_arch?.Arch));
        SpecialWheelsSubtitle.Text = $"共 {list.Count} 项 · 当前架构适用 {applicableCount} 项（点击进入编辑）";
        SpecialWheelArchText.Text = _arch?.Arch is { } a
            ? $"当前显卡架构：{a}（仅安装或高亮适用该架构及全部架构的条目）"
            : "当前显卡架构：未识别（建议先确认工具链页的显卡架构检测）";
    }

    private static string DescribeSpecialWheelSource(WheelCatalogEntry entry)
    {
        if (entry.Spec is not null) return $"规格 / URL：{entry.Spec}";
        var rule = entry.ArchRules.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.GhRepo));
        if (rule is null) return "未配置来源（编辑后指定包名规格或 GitHub 仓库）";
        var tag = string.IsNullOrEmpty(rule.Tag) ? "latest" : rule.Tag;
        var asset = string.IsNullOrEmpty(rule.AssetMatch) ? "any .whl" : rule.AssetMatch;
        return $"GitHub：{rule.GhRepo} · Release：{tag} · 资产匹配：{asset}";
    }

    private static string FormatArchScope(string? archs)
    {
        var tokens = WheelCatalogEntry.SplitArchTokens(archs).ToArray();
        return tokens.Length == 0 || tokens.Contains("*") ? "适用架构：全部" : $"适用架构：{string.Join(", ", tokens)}";
    }

    private async void InstallAllSpecialWheels_Click(object sender, RoutedEventArgs e)
    {
        if (_arch is not { } arch) return;
        var snapshot = SpecialWheels.Select(w => w.Clone()).ToList();
        SpecialWheelInfoBar.IsOpen = false;
        await RunOpAsync("安装专用轮子", async () =>
        {
            await WheelService.InstallSpecialWheelsAsync(App.Services.Tasks, Settings, arch, snapshot, Append);
        });
    }

    private async void InstallOneSpecialWheel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WheelCatalogEntry entry } || _arch is not { } arch) return;
        SpecialWheelInfoBar.IsOpen = false;
        await RunOpAsync($"安装 {entry.DisplayName}", async () =>
            await WheelService.InstallSpecialWheelAsync(App.Services.Tasks, Settings, arch, entry.Clone(), Append));
    }

    private async void AddSpecialWheel_Click(object sender, RoutedEventArgs e)
    {
        var created = await EditSpecialWheelDialogAsync(null);
        if (created is null) return;
        SpecialWheels.Add(created);
        App.Services.Save();
        BuildSpecialWheelList();
        ApplyGuards();
        ShowSpecialWheelMessage($"已添加「{created.DisplayName}」", InfoBarSeverity.Success);
    }

    private async void EditSpecialWheel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WheelCatalogEntry entry }) return;
        var updated = await EditSpecialWheelDialogAsync(entry);
        if (updated is null) return;

        // 原位替换，保留列表位置与 Key
        var index = SpecialWheels.IndexOf(entry);
        if (index >= 0) SpecialWheels[index] = updated;
        App.Services.Save();
        BuildSpecialWheelList();
        ApplyGuards();
        ShowSpecialWheelMessage($"已保存「{updated.DisplayName}」的修改", InfoBarSeverity.Success);
    }

    private async void DeleteSpecialWheel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WheelCatalogEntry entry }) return;
        var name = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.Key : entry.DisplayName;
        var ok = await UiHelpers.ConfirmAsync(
            XamlRoot,
            "删除依赖项",
            $"将从专用轮子列表中移除「{name}」（只移除清单配置，不卸载环境中已安装的包）。确定删除？",
            "删除");
        if (!ok) return;

        SpecialWheels.Remove(entry);
        App.Services.Save();
        BuildSpecialWheelList();
        ApplyGuards();
        ShowSpecialWheelMessage($"已从列表移除「{name}」", InfoBarSeverity.Informational);
    }

    private async void ResetSpecialWheels_Click(object sender, RoutedEventArgs e)
    {
        var ok = await UiHelpers.ConfirmAsync(
            XamlRoot,
            "恢复默认清单",
            "将用程序内置清单覆盖当前专用轮子列表，你的增删改会被重置。确定继续？",
            "恢复默认");
        if (!ok) return;

        Settings.EnvUpdate.SpecialWheels = WheelService.FlattenEditableWheels(WheelCatalog.Instance.Wheels);
        App.Services.Save();
        BuildSpecialWheelList();
        ApplyGuards();
        ShowSpecialWheelMessage("已恢复为内置默认清单", InfoBarSeverity.Success);
    }

    private void ShowSpecialWheelMessage(string message, InfoBarSeverity severity)
    {
        SpecialWheelInfoBar.Message = message;
        SpecialWheelInfoBar.Severity = severity;
        SpecialWheelInfoBar.IsOpen = true;
    }

    /// <summary>弹出新增 / 编辑专用轮子对话框；取消或校验未通过（未保存）时返回 null。</summary>
    private async Task<WheelCatalogEntry?> EditSpecialWheelDialogAsync(WheelCatalogEntry? existing)
    {
        if (XamlRoot is null) return null;
        var isGithubInit = existing is not null && existing.Spec is null;
        var existingRule = existing?.ArchRules.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.GhRepo))
                           ?? existing?.ArchRules.FirstOrDefault();

        var panel = new StackPanel { Spacing = 12, MaxWidth = 520, MinWidth = 260, HorizontalAlignment = HorizontalAlignment.Stretch };
        var nameBox = new TextBox
        {
            Header = "名称",
            Text = existing?.DisplayName ?? string.Empty,
            PlaceholderText = "例如：comfy-kitchen RDNA2",
        };
        var sourceBox = new ComboBox
        {
            Header = "来源类型",
            ItemsSource = new[] { "PyPI 包 / 规格 / whl 直链", "GitHub Release 动态解析" },
            SelectedIndex = isGithubInit ? 1 : 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var specBox = new TextBox
        {
            Header = "安装规格 / URL",
            Text = existing?.Spec ?? string.Empty,
            PlaceholderText = "包名==版本 或 https://.../*.whl",
        };
        var ghPanel = new StackPanel { Spacing = 12 };
        var repoBox = new TextBox
        {
            Header = "GitHub 仓库（owner/repo，也可粘贴仓库地址）",
            Text = existingRule?.GhRepo ?? string.Empty,
            PlaceholderText = "patientx/comfy-kitchen",
        };
        var tagBox = new TextBox
        {
            Header = "Release Tag（留空 = 最新 release）",
            Text = existingRule?.Tag ?? string.Empty,
            PlaceholderText = "latest",
        };
        var assetBox = new TextBox
        {
            Header = "轮子文件名匹配子串（留空 = 首个 .whl）",
            Text = existingRule?.AssetMatch ?? string.Empty,
            PlaceholderText = "win_amd64",
        };
        ghPanel.Children.Add(repoBox);
        ghPanel.Children.Add(tagBox);
        ghPanel.Children.Add(assetBox);

        var archsBox = new TextBox
        {
            Header = "适用架构（逗号分隔，支持 gfx103* 通配；留空或 * 为全部架构）",
            Text = existing?.Archs ?? string.Empty,
            PlaceholderText = "*",
        };
        var mirrorCheck = new CheckBox
        {
            Content = "GitHub 下载使用 GitHub 加速镜像",
            IsChecked = existingRule?.UseGhMirror ?? true,
        };
        var optionalCheck = new CheckBox
        {
            Content = "可选组件（安装失败仅警告，不阻断其它项）",
            IsChecked = existing?.Optional ?? false,
        };
        var forceCheck = new CheckBox
        {
            Content = "强制重装（--force-reinstall --no-deps，不替换 torch）",
            IsChecked = existing?.ForceReinstall ?? false,
        };
        var dialogInfo = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };

        void SyncVisibility()
        {
            var gh = sourceBox.SelectedIndex == 1;
            specBox.Visibility = gh ? Visibility.Collapsed : Visibility.Visible;
            ghPanel.Visibility = gh ? Visibility.Visible : Visibility.Collapsed;
            mirrorCheck.Visibility = gh ? Visibility.Visible : Visibility.Collapsed;
        }
        SyncVisibility();
        sourceBox.SelectionChanged += (_, _) => SyncVisibility();

        panel.Children.Add(nameBox);
        panel.Children.Add(sourceBox);
        panel.Children.Add(specBox);
        panel.Children.Add(ghPanel);
        panel.Children.Add(archsBox);
        panel.Children.Add(mirrorCheck);
        panel.Children.Add(optionalCheck);
        panel.Children.Add(forceCheck);
        panel.Children.Add(dialogInfo);

        WheelCatalogEntry? result = null;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ThemeHelper.HostTheme(XamlRoot),
            Title = existing is null ? "添加依赖" : "编辑依赖",
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = Math.Max(200, XamlRoot.Size.Height - 210),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        dialog.PrimaryButtonClick += (_, args) =>
        {
            var name = nameBox.Text.Trim();
            var isGh = sourceBox.SelectedIndex == 1;
            var spec = specBox.Text.Trim();
            var repo = NormalizeGhRepo(repoBox.Text);
            var archTokens = WheelCatalogEntry.SplitArchTokens(archsBox.Text).ToArray();

            string? error = null;
            if (name.Length == 0) error = "名称不能为空。";
            else if (!isGh && spec.Length == 0) error = "请填写安装规格、包名==版本或 whl URL。";
            else if (isGh && !Regex.IsMatch(repo, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$"))
                error = "GitHub 仓库格式应为 owner/repo（例如 patientx/comfy-kitchen）。";
            else if (archTokens.Any(t => !Regex.IsMatch(t, @"^[A-Za-z0-9._*-]+$") || (t.Trim('*').Length == 0 && t != "*")))
                error = "适用架构格式不正确：只能包含字母、数字、-、_、*，多个用逗号分隔（如 gfx103* 或 gfx1030,gfx1031）。";

            if (error is not null)
            {
                dialogInfo.Message = error;
                dialogInfo.IsOpen = true;
                args.Cancel = true;
                return;
            }

            var archs = archTokens.Length == 0 || archTokens.Contains("*") ? null : string.Join(",", archTokens);
            var tag = tagBox.Text.Trim();
            var asset = assetBox.Text.Trim();
            result = new WheelCatalogEntry
            {
                Key = existing?.Key ?? $"custom-{Guid.NewGuid():N}"[..16],
                DisplayName = name,
                Optional = optionalCheck.IsChecked == true,
                ForceReinstall = forceCheck.IsChecked == true,
                Archs = archs,
                Spec = isGh ? null : spec,
                ArchRules = isGh
                    ? new List<WheelArchRule>
                    {
                        new()
                        {
                            Arch = "*",
                            GhRepo = repo,
                            Tag = tag.Length == 0 ? null : tag,
                            AssetMatch = asset.Length == 0 ? null : asset,
                            UseGhMirror = mirrorCheck.IsChecked == true,
                        },
                    }
                    : new List<WheelArchRule>(),
            };
        };

        await dialog.ShowAsync();
        return result;
    }

    private static string NormalizeGhRepo(string raw)
    {
        var s = raw.Trim();
        foreach (var prefix in new[] { "https://github.com/", "http://github.com/", "github.com/" })
        {
            if (!s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            s = s[prefix.Length..];
            break;
        }
        s = s.TrimEnd('/');
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        return s.TrimEnd('/');
    }

    private void ApplySpecialWheelGuards(bool idle, bool hasUv, bool venv)
    {
        var archReady = _arch?.Arch is not null;
        var canInstall = idle && hasUv && venv && archReady;
        InstallAllSpecialWheelsButton.IsEnabled = canInstall && SpecialWheels.Count > 0;
        AddSpecialWheelButton.IsEnabled = idle;
        ResetSpecialWheelsButton.IsEnabled = idle;
        foreach (var (button, entry) in _specialWheelInstallButtons)
            button.IsEnabled = canInstall && entry.MatchesArch(_arch?.Arch);
        foreach (var control in _specialWheelEditControls)
            control.IsEnabled = idle;
    }

    // ---------- 二级页：通用 PyPI 包 ----------
    // 二级页同时支持 Gallery 页头面包屑和标题栏返回。
    private void ShowPackages(bool on)
    {
        PackagesPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on) SpecialWheelsPanel.Visibility = Visibility.Collapsed;
        UpdateSecondaryChrome();
    }

    private void ShowSpecialWheels(bool on)
    {
        SpecialWheelsPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on) PackagesPanel.Visibility = Visibility.Collapsed;
        UpdateSecondaryChrome();
    }

    private void UpdateSecondaryChrome()
    {
        var pkgOn = PackagesPanel.Visibility == Visibility.Visible;
        var whlOn = SpecialWheelsPanel.Visibility == Visibility.Visible;
        MainScroll.Visibility = pkgOn || whlOn ? Visibility.Collapsed : Visibility.Visible;
        UpdateFooterVisibility();
        var header = (MainWindow)App.Window;
        if (whlOn)
            header.ShowBreadcrumb("环境与更新", "作者专用轮子", () => ShowSpecialWheels(false),
                "维护可编辑的专用轮子依赖列表，支持增删改与按架构安装");
        else if (pkgOn)
            header.ShowBreadcrumb("环境与更新", "通用 PyPI 包", () => ShowPackages(false));
        else
            header.HideBreadcrumb();
    }

    /// <summary>二级页空闲时收起底部任务栏（避免常驻灰「取消任务」和无关提示），任务运行期间再展开供取消。</summary>
    private void UpdateFooterVisibility()
    {
        var subView = PackagesPanel.Visibility == Visibility.Visible || SpecialWheelsPanel.Visibility == Visibility.Visible;
        TaskFooter.Visibility = !subView || CancelButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void PackagesOpen_Click(object sender, RoutedEventArgs e)
    {
        ShowPackages(true);
        // 进入即刷新一次已装列表（前置不满足时按钮本就禁用）
        if (RefreshListButton.IsEnabled) await RefreshPackagesAsync();
    }

    private async void RefreshPackages_Click(object sender, RoutedEventArgs e) => await RefreshPackagesAsync();

    private async Task RefreshPackagesAsync()
    {
        await RunOpAsync("刷新已装列表", async () =>
        {
            var lines = await WheelService.ListInstalledAsync(App.Services.Tasks, Settings);
            ShowPackageTable(lines);
        });
    }

    /// <summary>已装包表格的一行。</summary>
    private sealed record PackageRow(string Name, string Version);

    // ---------- 行内操作（更新 / 卸载） ----------

    /// <summary>行操作前置校验：空闲 + 有 .venv（与底部安装/卸载按钮同一约束）。</summary>
    private bool RowOpsAllowed()
    {
        if (App.Services.State != LaunchState.Idle) return false;
        if (ToolLocator.FindUv(Settings) is null) return false;
        if (!VenvService.VenvExists(Settings.ComfyUiDir))
        {
            PackageListHint.Text = "未创建 .venv，无法执行包操作。";
            PackageListHint.Visibility = Visibility.Visible;
            return false;
        }
        return true;
    }

    // ---------- 行内更新悬浮框（XAML 声明式 Flyout，行模板内每行各一份实例） ----------

    /// <summary>当前打开的更新悬浮框：确认执行后用它收起；只有一份打开，后被打开者覆盖。</summary>
    private Flyout? _updateFlyout;

    /// <summary>悬浮框每次打开时清空版本框（该行 Flyout 实例会复用上次的输入）。</summary>
    private void PackageUpdateFlyout_Opening(object sender, object e)
    {
        _updateFlyout = sender as Flyout;
        if (_updateFlyout?.Content is StackPanel panel)
            foreach (var box in panel.Children.OfType<TextBox>())
                box.Text = string.Empty;
    }

    /// <summary>行内「更新」确认：文本框右侧按钮，可指定版本号（留空 = 最新），确认后安装并刷新列表。</summary>
    private async void PackageUpdateConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PackageRow row } confirm) return;
        var versionBox = (confirm.Parent as StackPanel)?.Children.OfType<TextBox>().FirstOrDefault();
        if (versionBox is null) return;

        _updateFlyout?.Hide();
        if (!RowOpsAllowed()) return;

        var spec = string.IsNullOrWhiteSpace(versionBox.Text) ? row.Name : $"{row.Name}=={versionBox.Text.Trim()}";
        await RunOpAsync($"更新 {row.Name}", async () =>
        {
            EnsureCommandSucceeded(await WheelService.InstallGenericAsync(App.Services.Tasks, Settings, spec, Append), $"更新 {row.Name}");
            var lines = await WheelService.ListInstalledAsync(App.Services.Tasks, Settings);
            ShowPackageTable(lines);
        });
    }

    /// <summary>行内「卸载」：危险操作确认后卸载该包。</summary>
    private async void PackageRowUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PackageRow row }) return;
        if (!RowOpsAllowed()) return;

        var ok = await UiHelpers.ConfirmAsync(
            XamlRoot,
            "卸载 PyPI 包",
            $"将从当前 .venv 卸载「{row.Name} {row.Version}」。依赖它的组件可能因此无法运行，卸载不可撤销。",
            "卸载");
        if (!ok) return;

        await RunOpAsync($"卸载 {row.Name}", async () =>
        {
            EnsureCommandSucceeded(await WheelService.UninstallAsync(App.Services.Tasks, Settings, row.Name, Append), $"卸载 {row.Name}");
            var lines = await WheelService.ListInstalledAsync(App.Services.Tasks, Settings);
            ShowPackageTable(lines);
        });
    }

    /// <summary>
    /// 把 uv pip list 的表格输出解析为行记录并填充 ListView。
    /// 跳过表头（Package / Version）与分隔线；解析不出两列的行（异常输出）原样进「包名」列并给出提示。
    /// </summary>
    private static IReadOnlyList<PackageRow> ParsePackageList(IEnumerable<string> lines)
    {
        var rows = new List<PackageRow>();
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            if (Regex.IsMatch(line, @"^Package\s+Version\b", RegexOptions.IgnoreCase)) continue;
            if (line.All(c => c == '-' || c == ' ')) continue; // ---- 分隔线

            var m = Regex.Match(line, @"^(\S+)\s{2,}(\S.*)$");
            if (m.Success) rows.Add(new PackageRow(m.Groups[1].Value, m.Groups[2].Value.Trim()));
            else rows.Add(new PackageRow(line.Trim(), string.Empty)); // 单列行兜底，不丢数据
        }
        return rows;
    }

    private void ShowPackageTable(IReadOnlyList<string> lines)
    {
        var rows = ParsePackageList(lines);
        PackageList.ItemsSource = rows;
        PackageCountText.Text = rows.Count > 0 ? $"共 {rows.Count} 个包" : string.Empty;
        var unparseable = rows.Count(r => r.Version.Length == 0);
        PackageListHint.Text = rows.Count == 0
            ? "未获取到已装包（环境未创建或 pip list 无输出）。"
            : unparseable > 0 ? $"{unparseable} 行未能解析出版本列，已原样显示在包名列。" : string.Empty;
        PackageListHint.Visibility = string.IsNullOrEmpty(PackageListHint.Text)
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void InstallPackage_Click(object sender, RoutedEventArgs e)
    {
        var spec = PackageInputBox.Text.Trim();
        if (spec.Length == 0) return;
        await RunOpAsync("安装包", async () =>
            EnsureCommandSucceeded(await WheelService.InstallGenericAsync(App.Services.Tasks, Settings, spec, Append), "安装包"));
    }

    private async void UninstallPackage_Click(object sender, RoutedEventArgs e)
    {
        var pkg = PackageInputBox.Text.Trim();
        if (pkg.Length == 0) return;

        var ok = await UiHelpers.ConfirmAsync(
            XamlRoot,
            "卸载 PyPI 包",
            $"将从当前 .venv 卸载「{pkg}」。依赖它的组件可能因此无法运行，卸载不可撤销。",
            "卸载");
        if (!ok) return;

        await RunOpAsync("卸载包", async () =>
            EnsureCommandSucceeded(await WheelService.UninstallAsync(App.Services.Tasks, Settings, pkg, Append), "卸载包"));
    }

    private static void EnsureCommandSucceeded(int exitCode, string label)
    {
        if (exitCode != 0) throw new InvalidOperationException($"{label}失败（退出码 {exitCode}），详见任务输出。");
    }

    // ---------- 状态 / 前置校验 ----------
    private void RefreshStatus()
    {
        var dir = Settings.ComfyUiDir;
        var installed = RepoService.IsInstalled(dir);
        var local = RepoService.ReadLocalHash(dir);
        var venv = VenvService.VenvExists(dir);
        ProjectStatusText.Text = installed
            ? $"已安装于 {dir}（本地版本 {RepoService.ShortHash(local)}）"
            : "未检测到 main.py，尚未安装";
        VenvStatusText.Text = venv
            ? $"已就绪：{VenvService.VenvPython(dir)}"
            : "未创建（所有轮子操作前需先创建 .venv）";
    }

    private void ApplyGuards()
    {
        var idle = App.Services.State == LaunchState.Idle;
        var hasGit = ToolLocator.FindGit(Settings) is not null;
        var hasUv = ToolLocator.FindUv(Settings) is not null;
        var installed = RepoService.IsInstalled(Settings.ComfyUiDir);
        var venv = VenvService.VenvExists(Settings.ComfyUiDir);
        var arch = _arch;

        RedetectButton.IsEnabled = idle && _detectCts is null;
        foreach (var button in ToolList.Children.OfType<Grid>().SelectMany(row => row.Children.OfType<Button>()))
            button.IsEnabled = idle;
        CloneButton.IsEnabled = idle && hasGit && !installed && !string.IsNullOrWhiteSpace(Settings.EnvUpdate.RepoUrl);
        CheckButton.IsEnabled = idle && hasGit && installed && !string.IsNullOrWhiteSpace(Settings.EnvUpdate.RepoUrl);
        PullButton.IsEnabled = idle && hasGit && installed;
        ForceButton.IsEnabled = idle && hasGit && installed;
        CreateVenvButton.IsEnabled = idle && hasUv && installed;
        OpenTerminalButton.IsEnabled = venv;

        TorchUpdateButton.IsEnabled = idle && hasUv && venv && arch is { Known: true, IsAvailable: true };
        RollbackButton.IsEnabled = idle && hasUv && venv && arch is not null && File.Exists(WheelService.SnapshotPath(Settings));
        ApplySpecialWheelGuards(idle, hasUv, venv);
        DepsButton.IsEnabled = idle && hasUv && venv && installed;
        RefreshListButton.IsEnabled = idle && hasUv && venv;
        PkgInstallButton.IsEnabled = idle && hasUv && venv;
        PkgUninstallButton.IsEnabled = idle && hasUv && venv;

        if (idle && !venv) ConsoleHintText.Text = "提示：请先创建 .venv";
        else if (idle && arch is { Known: true, IsAvailable: false }) ConsoleHintText.Text = "当前架构暂无可用 torch 构建";
        UpdateFooterVisibility();
    }

    /// <summary>轮子清单来源提示：外部文件优先（可替换更新），解析失败回落内嵌时附上原因。</summary>
    private static string DescribeWheelCatalog()
    {
        var catalog = WheelCatalog.Instance;
        // source 先各自精确翻译，再套整句模板；避免整串走片段替换留下中文来源标签
        var source = catalog.FromExternalFile
            ? Localizer.T("外部文件 wheel-catalog.json（编辑后重启生效）", allowFragmentFallback: false)
            : Localizer.T("程序内置", allowFragmentFallback: false);
        var text = Localizer.T($"轮子清单 v{catalog.Version}（{catalog.Updated}）· 来源：{source}", allowFragmentFallback: false);
        if (catalog.ExternalError is null) return text;
        var warn = Localizer.T("外部清单解析失败已回落内置：", allowFragmentFallback: false);
        var detail = Localizer.T(catalog.ExternalError, allowFragmentFallback: false);
        return $"{text} ⚠ {warn}{detail}";
    }

    private static string DescribeArch(ArchInfo arch)
    {
        if (!arch.Known) return "未能识别 AMD 显卡架构（请确认驱动 / 显卡）";
        var tags = new List<string>();
        if (arch.IsLegacy) tags.Add("legacy 专用源");
        if (!arch.IsAvailable) tags.Add("暂无可用 PyTorch 构建");
        return $"{arch.Arch}" + (tags.Count > 0 ? $"（{string.Join("，", tags)}）" : string.Empty);
    }
}
