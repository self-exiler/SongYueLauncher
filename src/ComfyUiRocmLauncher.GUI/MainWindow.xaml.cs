using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Windowing;
using ComfyUiRocmLauncher.Core.Localization;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.QqBot;
using ComfyUiRocmLauncher.Core.Services;
using ComfyUiRocmLauncher.GUI.Helpers;
using ComfyUiRocmLauncher.GUI.Views;

namespace ComfyUiRocmLauncher.GUI;

public sealed partial class MainWindow : Window
{
    private GalleryPageInfo _page = GalleryPageInfo.Home;

    public MainWindow()
    {
        InitializeComponent();
        ThemeHelper.RegisterWindow(this);
        // Window.Title 不在可视化树里（任务栏/Alt-Tab 显示），单独翻译一次
        Title = Localizer.T(Title);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // 窗口最小尺寸与状态记忆的 640×480 下限保持一致（此前只有记忆侧过滤，窗口本身仍可缩得更小）。
        // WinAppSDK 1.7+ 内建最小尺寸属性，取代 75 行 P/Invoke 子类化的 WindowMinSize（审查 A9）
        if (AppWindow.Presenter is OverlappedPresenter windowPresenter)
        {
            windowPresenter.PreferredMinimumWidth = 640;
            windowPresenter.PreferredMinimumHeight = 480;
        }

        // 免打包运行时需显式设置窗口图标（标题栏 + 任务栏 + Alt-Tab；exe 内嵌的 ApplicationIcon 只覆盖
        // 资源管理器里的文件图标）。图标随程序发布（csproj 的 CopyToPublishDirectory），缺失时记日志而非静默。
        var appIcon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        try
        {
            if (File.Exists(appIcon)) AppWindow.SetIcon(appIcon);
            else App.Services.Log.Append($"[启动器] 警告：未找到窗口图标 {appIcon}，将回退为 exe 内嵌图标");
        }
        catch (Exception ex)
        {
            // 平台不支持或图标损坏时不阻断启动
            App.Services.Log.Append($"[启动器] 警告：设置窗口图标失败：{ex.Message}");
        }

        RestoreWindowState();
        foreach (var page in GalleryPageInfo.All)
        {
            if (page == GalleryPageInfo.Settings) continue; // 设置放在侧栏底部原生齿轮项
            if (page == GalleryPageInfo.CoreFeatures[0])
                NavView.MenuItems.Add(new NavigationViewItemHeader { Content = Localizer.T("启动器工具") });
            else if (page == GalleryPageInfo.ExtensionFeatures[0])
                NavView.MenuItems.Add(new NavigationViewItemHeader { Content = Localizer.T("扩展功能") });
            NavView.MenuItems.Add(new NavigationViewItem
            {
                Content = page.Title, Icon = new FontIcon { Glyph = page.Glyph }, Tag = page,
            });
        }
        if (NavView.SettingsItem is NavigationViewItem settingsItem)
        {
            settingsItem.Content = Localizer.T("设置");
            settingsItem.Icon = new FontIcon { Glyph = GalleryPageInfo.Settings.Glyph };
            settingsItem.Tag = GalleryPageInfo.Settings;
        }
        NavigateTo(GalleryPageInfo.Home);
        NavView.SizeChanged += (_, _) => { if (_drawerOpen) PositionOutputDrawer(); };
        RootLayout.ActualThemeChanged += (_, _) => RefreshHeader();
        RefreshHeader();
        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnClosed;
        App.Services.StateChanged += OnAppStateChanged;
        App.Services.Log.LineAppended += OnLogLineAppended;
        RegisterDrawerAccelerators();
        InitTray();
        // 英文界面：挂上显示层翻译（中文模式为空操作），也会覆盖后续打开的 Popup。
        UiLocalizer.Attach(this, RootLayout);
        RootLayout.Loaded += (_, _) => ApplyTitleBarAutomationNames();
    }

    /// <summary>Esc 只收抽屉（Ctrl+` 走 RootLayout.KeyDown：反引号不是 VirtualKey 枚举值）。</summary>
    private void RegisterDrawerAccelerators()
    {
        var escape = new KeyboardAccelerator { Key = Windows.System.VirtualKey.Escape };
        escape.Invoked += EscapeAccelerator_Invoked;
        RootLayout.KeyboardAccelerators.Add(escape);

        // KeyboardAccelerator 只接受 VirtualKey 枚举能映射的键，(VirtualKey)0xC0（VK_OEM_3）会让
        // XAML 加速器注册在首帧渲染时直接 fail-fast（0xC000027B），因此反引号改走路由事件。
        RootLayout.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnRootKeyDown), handledEventsToo: true);
        RootLayout.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnRootPointerPressed), handledEventsToo: true);
    }

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(RootLayout).Properties.IsXButton1Pressed && GoBackUnified()) e.Handled = true;
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Alt+Left 与标题栏返回按钮共用 GoBackUnified：二级页退回父视图而不是跳过它退 Frame 历史
        if ((int)e.Key == 0x25)
        {
            var alt = Microsoft.UI.Input.InputKeyboardSource
                .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu);
            if ((alt & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0 && GoBackUnified())
                e.Handled = true;
            return;
        }

        if ((int)e.Key != 0xC0) return;
        var ctrl = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
        if ((ctrl & Windows.UI.Core.CoreVirtualKeyStates.Down) == 0) return;

        e.Handled = true;
        ToggleOutputDrawer();
    }

    // ---------- 窗口尺寸 / 位置记忆（FR-9） ----------

    /// <summary>恢复上次的窗口位置、大小与最大化状态；随后监听变化以便随时记住。</summary>
    private void RestoreWindowState()
    {
        var cfg = App.Services.Settings;
        try
        {
            if (cfg.WindowWidth >= 640 && cfg.WindowHeight >= 480)
                AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(
                    cfg.WindowX, cfg.WindowY, cfg.WindowWidth, cfg.WindowHeight));

            if (cfg.WindowMaximized && AppWindow.Presenter is OverlappedPresenter presenter)
                presenter.Maximize();
        }
        catch (Exception ex)
        {
            // 显示器改分辨率/拔掉外接屏时旧坐标可能非法：保持系统默认，不阻断启动
            App.Services.Log.Append($"[启动器] 警告：恢复窗口位置失败：{ex.Message}");
        }

        AppWindow.Changed += OnAppWindowChanged;
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        // 最小化即收起：最小化时窗口位置/尺寸变化会触发 Changed，此时不记录窗口状态
        if (!_closed && AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
        {
            if (!DispatcherQueue.TryEnqueue(HideToTray)) HideToTray();
            return;
        }

        if (!args.DidPositionChange && !args.DidSizeChange) return;
        CaptureWindowState();
        App.Services.Save();
    }

    /// <summary>
    /// 记录窗口状态。最大化时不覆盖还原尺寸——否则取消最大化会回到全屏大小。
    /// </summary>
    private void CaptureWindowState()
    {
        var cfg = App.Services.Settings;
        var maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        cfg.WindowMaximized = maximized;
        if (maximized) return;

        var position = AppWindow.Position;
        var size = AppWindow.Size;
        if (size.Width < 640 || size.Height < 480) return; // 最小化/异常态不记录

        cfg.WindowX = position.X;
        cfg.WindowY = position.Y;
        cfg.WindowWidth = size.Width;
        cfg.WindowHeight = size.Height;
    }

    /// <summary>确认与清理期间拦截重入；只有清理成功后才允许最终关闭。</summary>
    private bool _closing;
    private bool _allowClose;
    private bool _closed;

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // 无论最终是否关闭，先立即落盘窗口状态与待写配置。
        CaptureWindowState();
        App.Services.FlushSave();
        if (_allowClose) return;
        if (_closing) { args.Cancel = true; return; }

        var leftovers = FindLeftoverPython();
        var count = leftovers.Length;
        foreach (var process in leftovers) process.Dispose(); // 只取数量，不能把句柄留到确认框关闭后。
        var botActive = App.Services.QqBot.State is BotState.Starting or BotState.Running;
        if (count == 0 && App.Services.State == LaunchState.Idle && !App.Services.Tasks.IsBusy && !botActive) return;

        args.Cancel = true;
        var xamlRoot = (Content as FrameworkElement)?.XamlRoot;
        if (xamlRoot is null)
        {
            App.Services.Log.Append("[启动器] 窗口尚未就绪，无法确认结束任务，请稍后重试关闭");
            return;
        }

        _closing = true;
        _ = ShowCloseWarningAsync(xamlRoot, count);
    }

    /// <summary>
    /// 扫出由本环境 venv 拉起的残留 Python 进程。
    /// 关闭流程要在「弹窗之前」和「结束后兜底」各扫一次，因此抽成一处，避免两处各自推导 venv 根目录。
    /// </summary>
    private static System.Diagnostics.Process[] FindLeftoverPython()
    {
        var pythonExe = App.Services.Settings.PythonExe;
        if (string.IsNullOrWhiteSpace(pythonExe)) return [];

        try
        {
            var venvRoot = LaunchEnvBuilder.VenvDirFrom(pythonExe);
            // 系统 Python 的两级父目录可能是盘根，必须验证 venv 布局，不能按盘根前缀误杀。
            if (!File.Exists(Path.Combine(venvRoot, "Scripts", "python.exe"))) return [];
            return ProcessService.FindPythonProcesses(venvRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            App.Services.Log.Append($"[启动器] 警告：无法检查 Python 残留进程：{ex.Message}");
            return [];
        }
    }

    private async Task ShowCloseWarningAsync(Microsoft.UI.Xaml.XamlRoot xamlRoot, int leftoverCount)
    {
        try
        {
            var busyEnv = App.Services.Tasks.IsBusy;
            var running = App.Services.Machine.LaunchState != LaunchState.Idle;
            var botRunning = App.Services.QqBot.State is BotState.Starting or BotState.Running;
            string message;
            if (running)
                message = $"ComfyUI 正在启动、运行或停止，且检测到 {leftoverCount} 个 Python 进程。关闭前需要结束任务。";
            else if (busyEnv)
                message = "环境任务（安装/更新）仍在进行。结束并关闭将取消任务并等待清理，已完成的修改会保留。";
            else
                message = $"启动器未跟踪到运行中的 ComfyUI，但仍检测到 {leftoverCount} 个由该环境拉起的 Python 进程。";

            if (botRunning)
                message = running || busyEnv || leftoverCount > 0
                    ? message + "\nQQ 机器人也在运行，关闭前会一并停止并断开 QQ 网关。"
                    : "QQ 机器人正在运行。关闭启动器将停止机器人并断开 QQ 网关。";
            var primaryText = !running && !busyEnv && leftoverCount == 0 && botRunning
                ? "停止机器人并关闭" : "结束并关闭";

            if (!await UiHelpers.ConfirmAsync(xamlRoot, "关闭启动器", message, primaryText, "取消关闭")) return;

            NavView.IsEnabled = false;
            // 不能用 IsEnabled=false 禁用 TitleBar：WinUI 1.8 的 TitleBar 禁用态模板会解析缺失的
            // 主题资源 TitleBarPaneToggleButtonForegroundDisabled，窗口随即销毁时抛 XamlParseException 崩溃。
            AppTitleBar.IsHitTestVisible = false;
            if (_outputDrawer is not null) _outputDrawer.IsEnabled = false;
            _drawerAutoOpenTimer?.Stop();
            App.Services.Log.Append("[启动器] 关闭前取消任务并等待收尾…");
            // 弹窗等待时状态可能变化：确认后重新操作当前任务，不使用弹窗前缓存的 running/busyEnv。
            App.Services.QqBot.CancelSimulation();
            await Task.WhenAll(
                App.Services.Tasks.CancelAndWaitAsync(),
                App.Services.Launch.StopAsync(),
                App.Services.QqBot.StopAsync());
            await ProcessService.KillProcessesAsync(FindLeftoverPython());

            var remaining = FindLeftoverPython();
            var remainingCount = remaining.Length;
            foreach (var process in remaining) process.Dispose();
            if (remainingCount > 0) throw new InvalidOperationException($"仍有 {remainingCount} 个 Python 进程未能结束，请重试或手动结束。");

            App.Services.Log.Append("[启动器] 关闭前任务与 Python 进程已结束");
            _allowClose = true;
            Close();
        }
        catch (Exception ex)
        {
            App.Services.Log.Append($"[错误] 关闭前清理失败：{ex.Message}");
            await UiHelpers.ShowErrorAsync(xamlRoot, "未能安全关闭", ex.Message + "\n\n启动器将保持打开，可重试停止或关闭。");
        }
        finally
        {
            _closing = false;
            if (!_closed)
            {
                NavView.IsEnabled = true;
                AppTitleBar.IsHitTestVisible = true;
                if (_outputDrawer is not null) _outputDrawer.IsEnabled = true;
            }
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        AppWindow.Closing -= OnAppWindowClosing;
        AppWindow.Changed -= OnAppWindowChanged;
        App.Services.StateChanged -= OnAppStateChanged;
        App.Services.Log.LineAppended -= OnLogLineAppended;
        _drawerAutoOpenTimer?.Stop();
        if (_outputDrawer is not null)
        {
            _outputDrawer.Dismissed -= OnOutputDrawerDismissed;
            _outputDrawer.Dispose();
        }
        _tray?.Dispose();
        App.Services.Dispose();
    }

    // ---------- 系统托盘（最小化收起，FR-9.6） ----------

    private TrayIcon? _tray;

    private void InitTray()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        _tray = new TrayIcon(iconPath,
            Localizer.T("松月启动器"), App.Services.Log.Append);
        _tray.ShowRequested += RestoreFromTray;
        _tray.OutputRequested += OnTrayOutputRequested;
        _tray.ExitRequested += OnTrayExitRequested;
        // 托盘图标常驻：与窗口是否隐藏无关，仅在进程退出时随 Closed 注销
        _tray.Show();
    }

    /// <summary>最小化即收起：窗口与任务栏按钮一起隐藏，托盘图标始终保留。</summary>
    private void HideToTray()
    {
        // 入队期间窗口可能已被恢复，状态不是最小化就不处理
        if (AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;

        AppWindow.Hide();
        _tray?.Show(); // 幂等：兜住启动时图标注册失败的情况，避免收起后无图标可恢复
    }

    private void RestoreFromTray()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.Restore();
        AppWindow.Show();
        Activate();
    }

    private void OnTrayOutputRequested()
    {
        RestoreFromTray();
        ShowOutputDrawer(focus: true);
    }

    /// <summary>退出走正常关闭流程：窗口先恢复，运行中任务仍会弹既有确认框。</summary>
    private void OnTrayExitRequested()
    {
        RestoreFromTray();
        Close();
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.IsSettingsSelected)
        {
            NavigateTo(GalleryPageInfo.Settings);
            return;
        }
        if (args.SelectedItem is NavigationViewItem { Tag: GalleryPageInfo page }) NavigateTo(page);
    }

    internal void NavigateTo(GalleryPageInfo page)
    {
        if (RootFrame.CurrentSourcePageType != page.PageType) RootFrame.Navigate(page.PageType);
    }

    private void RootFrame_Navigated(object sender, NavigationEventArgs e)
    {
        _page = GalleryPageInfo.All.First(p => p.PageType == e.SourcePageType);
        NavView.SelectedItem = _page == GalleryPageInfo.Settings
            ? NavView.SettingsItem
            : NavView.MenuItems.OfType<NavigationViewItem>().First(i => Equals(i.Tag, _page));
        if (NavView.DisplayMode != NavigationViewDisplayMode.Expanded) NavView.IsPaneOpen = false;
        PageTitle.Text = _page.Title;
        HideBreadcrumb();
        ApplyPageLayout();
    }

    private void PageLayout_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyPageLayout();

    private void ApplyPageLayout()
    {
        var home = _page == GalleryPageInfo.Home;
        var resources = Application.Current.Resources;
        PageHeader.Visibility = home ? Visibility.Collapsed : Visibility.Visible;
        PageLayout.Padding = home ? new Thickness(0) : ThemeHelper.PagePadding(PageLayout.ActualWidth);
        PageColumn.MaxWidth = home ? double.PositiveInfinity : (double)resources["GalleryContentMaxWidth"];
    }

    private async void LaunchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || _closed || _launchActionPending || App.Services.ShutdownToken.IsCancellationRequested) return;
        var state = App.Services.State;
        if (state == LaunchState.Idle)
        {
            try
            {
                var settings = App.Services.Settings;
                if (string.IsNullOrWhiteSpace(settings.PythonExe) && !string.IsNullOrWhiteSpace(settings.ComfyUiDir))
                {
                    settings.PythonExe = VenvService.VenvPython(settings.ComfyUiDir);
                    App.Services.Save();
                }
                var startTask = App.Services.Launch.StartAsync(settings, TimeSpan.FromSeconds(180), App.Services.ShutdownToken);
                RefreshLaunchControls();
                await startTask;
            }
            catch (Exception ex)
            {
                App.Services.Log.Append($"[错误] 启动失败：{ex.Message}");
                await UiHelpers.ShowErrorAsync((Content as FrameworkElement)?.XamlRoot, "启动失败", ex.Message);
            }
            finally
            {
                if (!_closed) RefreshLaunchControls();
            }
        }
        else if (state is LaunchState.Starting or LaunchState.Running)
        {
            _launchActionPending = true;
            RefreshLaunchControls();
            try { await App.Services.Launch.StopAsync(); }
            catch (Exception ex)
            {
                App.Services.Log.Append($"[错误] 停止失败：{ex.Message}");
                await UiHelpers.ShowErrorAsync((Content as FrameworkElement)?.XamlRoot, "停止失败", ex.Message);
            }
            finally
            {
                _launchActionPending = false;
                if (!_closed) RefreshLaunchControls();
            }
        }
    }

    private void OpenBrowser_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || _closed) return;
        UiHelpers.OpenUrl(ArgsBuilder.DeriveBrowserUrl(App.Services.Settings.Args, App.Services.Settings.ExtraArgs));
    }

    private void RootLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 900;
        AppTitleBar.Title = compact ? string.Empty : Title;
        StateBadge.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        LaunchButtonText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        BrowserButtonText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshLaunchControls()
    {
        var state = App.Services.State;
        var canStart = state == LaunchState.Idle;
        var canStop = state is LaunchState.Starting or LaunchState.Running;
        var startAction = state is LaunchState.Idle or LaunchState.BusyEnv;
        var action = startAction ? "启动" : "停止";
        LaunchButtonText.Text = Localizer.T(action);
        LaunchButtonIcon.Glyph = startAction ? "\uE768" : "\uE71A";
        AutomationProperties.SetName(LaunchButton, Localizer.T(action));
        LaunchButton.IsEnabled = !_launchActionPending && (canStart || canStop);
        BrowserButton.IsEnabled = state == LaunchState.Running;
        AutomationProperties.SetName(BrowserButton, Localizer.T("打开浏览器"));
        AutomationProperties.SetHelpText(LaunchButton, Localizer.T(LaunchStates.Text(state)));
    }

    private bool _launchActionPending;

    private void RefreshHeader()
    {
        var state = App.Services.State;
        var text = LaunchStates.Text(state);
        StateTextBlock.Text = text;

        StateDot.Fill = ThemeHelper.Brush(ThemeHelper.StateAccentKey(state) ?? "TextFillColorSecondaryBrush", RootLayout.ActualTheme);

        // 徽章对读屏只是「已停止」这样的裸文本，补上语义前缀
        AutomationProperties.SetName(StateBadge, "运行状态：" + text);
        RefreshLaunchControls();

        _outputDrawer?.SetState(state);
        RefreshOutputIndicator();
    }

    // ---------- 任务输出抽屉（覆盖式，右侧滑出） ----------

    private OutputDrawer? _outputDrawer;
    private bool _drawerOpen;
    private bool _focusDrawerOnOpen;
    private bool _hasUnseenTaskError;
    private DispatcherQueueTimer? _drawerAutoOpenTimer;

    private void OnAppStateChanged(LaunchState state) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed) return;
        RefreshHeader();
        ScheduleDrawerAutoOpen(state);
    });

    /// <summary>环境任务开始后延迟片刻再弹出：包列表刷新这类亚秒级任务不为它闪一次抽屉。</summary>
    private void ScheduleDrawerAutoOpen(LaunchState state)
    {
        if (_closing) { _drawerAutoOpenTimer?.Stop(); return; }
        if (state != LaunchState.BusyEnv)
        {
            _drawerAutoOpenTimer?.Stop();
            return;
        }
        if (_drawerOpen) return;

        _drawerAutoOpenTimer ??= CreateDrawerAutoOpenTimer();
        _drawerAutoOpenTimer.Stop();
        _drawerAutoOpenTimer.Start();
    }

    private DispatcherQueueTimer CreateDrawerAutoOpenTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(700);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (App.Services.State == LaunchState.BusyEnv) ShowOutputDrawer();
        };
        return timer;
    }

    /// <summary>失败/取消只在入口按钮上标红点，不强制弹出打断用户。</summary>
    private void OnLogLineAppended(string line)
    {
        if (!line.StartsWith("[错误]", StringComparison.Ordinal)
            && !line.StartsWith("[已取消]", StringComparison.Ordinal)) return;

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed) return;
            _hasUnseenTaskError = true;
            if (!_drawerOpen) RefreshOutputIndicator();
        });
    }

    private void RefreshOutputIndicator()
    {
        if (App.Services.State == LaunchState.BusyEnv)
        {
            OutputIndicator.Fill = ThemeHelper.Brush("AccentFillColorDefaultBrush", RootLayout.ActualTheme);
            OutputIndicator.Visibility = Visibility.Visible;
        }
        else if (_hasUnseenTaskError)
        {
            OutputIndicator.Fill = ThemeHelper.Brush("SystemFillColorCriticalBrush", RootLayout.ActualTheme);
            OutputIndicator.Visibility = Visibility.Visible;
        }
        else
        {
            OutputIndicator.Visibility = Visibility.Collapsed;
        }
    }

    private void OutputDrawerButton_Click(object sender, RoutedEventArgs e) => ToggleOutputDrawer();

    private void EscapeAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_drawerOpen) return;
        args.Handled = true;
        CloseOutputDrawer();
    }

    private void ToggleOutputDrawer()
    {
        if (_closing || _closed) return;
        if (_drawerOpen) CloseOutputDrawer();
        else ShowOutputDrawer(focus: true);
    }

    public void ShowOutputDrawer(bool focus = false)
    {
        if (_closed || OutputDrawerPopup.IsOpen) return;
        _focusDrawerOnOpen = focus;
        if (_outputDrawer is null)
        {
            _outputDrawer = new OutputDrawer();
            _outputDrawer.Dismissed += OnOutputDrawerDismissed;
            OutputDrawerPopup.Child = _outputDrawer;
        }
        _hasUnseenTaskError = false;
        PositionOutputDrawer();
        OutputDrawerPopup.IsOpen = true;
    }

    public void CloseOutputDrawer()
    {
        if (_drawerOpen && _outputDrawer is not null) _ = _outputDrawer.CloseAsync();
    }

    private void OutputDrawerPopup_Opened(object? sender, object e)
    {
        _drawerOpen = true;
        _outputDrawer?.Open(_focusDrawerOnOpen);
        _focusDrawerOnOpen = false;
        RefreshOutputIndicator();
    }

    private void OnOutputDrawerDismissed(object? sender, EventArgs e)
    {
        _drawerOpen = false;
        OutputDrawerPopup.IsOpen = false;
        RefreshOutputIndicator();
        if (!_closed && !_closing) OutputDrawerButton.Focus(FocusState.Programmatic);
    }

    /// <summary>抽屉只覆盖 NavigationView 区域，标题栏保持可拖动；位置按 NavView 在根布局中的原点换算。</summary>
    private void PositionOutputDrawer()
    {
        if (Content is not FrameworkElement root || NavView.ActualWidth <= 0) return;
        var origin = NavView.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point(0, 0));
        OutputDrawerPopup.HorizontalOffset = origin.X;
        OutputDrawerPopup.VerticalOffset = origin.Y;
        _outputDrawer?.SetHostSize(NavView.ActualWidth, NavView.ActualHeight);
    }

    // ---------- 层级导航：先返回二级页，再回退 Frame 历史 ----------
    private Action? _crumbBack;

    /// <summary>大标题切换为「父级 › 当前页」面包屑，点父级段执行 onBack；同时显示并启用导航返回按钮。</summary>
    public void ShowBreadcrumb(string parent, string current, Action onBack, string? description = null)
    {
        _crumbBack = onBack;
        PageBreadcrumb.ItemsSource = new[] { Localizer.T(parent), Localizer.T(current) };
        PageDescription.Text = Localizer.T(description ?? "查看已装列表、按包名 / 版本 / whl URL 安装与卸载");
        SubPageHeading.Text = Localizer.T(current);
        SubPageHeading.Visibility = Visibility.Visible;
        PageTitle.Visibility = Visibility.Collapsed;
        PageBreadcrumb.Visibility = Visibility.Visible;
        AppTitleBar.IsBackButtonVisible = true;
    }

    public void HideBreadcrumb()
    {
        _crumbBack = null;
        PageBreadcrumb.Visibility = Visibility.Collapsed;
        SubPageHeading.Visibility = Visibility.Collapsed;
        PageTitle.Visibility = Visibility.Visible;
        PageDescription.Text = _page.Description;
        AppTitleBar.IsBackButtonVisible = RootFrame.CanGoBack;
    }

    private void Breadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index == 0) _crumbBack?.Invoke();
    }

    private void TitleBar_BackRequested(TitleBar sender, object args) => GoBackUnified();

    /// <summary>统一回退入口：二级页优先退回本页主视图，其次才退 Frame 历史，供标题栏返回、Alt+Left、鼠标后退键共用。</summary>
    private bool GoBackUnified()
    {
        if (_crumbBack is not null) { _crumbBack(); return true; }
        if (RootFrame.CanGoBack) { RootFrame.GoBack(); return true; }
        return false;
    }

    private void ApplyTitleBarAutomationNames()
    {
        if (!Localizer.IsEnglish) return;
        var stack = new Stack<DependencyObject>();
        stack.Push(AppTitleBar);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            foreach (var child in DirectChildrenOf(node))
            {
                if (child is Microsoft.UI.Xaml.Controls.Button btn)
                {
                    var id = AutomationProperties.GetAutomationId(btn) ?? btn.Name ?? string.Empty;
                    var autoName = AutomationProperties.GetName(btn);
                    if (id.Contains("BackButton", StringComparison.OrdinalIgnoreCase))
                        AutomationProperties.SetName(btn, Localizer.T("返回", allowFragmentFallback: false));
                    else if (id.Contains("PaneToggle", StringComparison.OrdinalIgnoreCase) || autoName == "切换导航")
                        AutomationProperties.SetName(btn, Localizer.T("切换导航", allowFragmentFallback: false));
                }
                stack.Push(child);
            }
        }
    }

    private static IEnumerable<DependencyObject> DirectChildrenOf(DependencyObject node)
    {
        int count;
        try { count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(node); }
        catch { yield break; }
        for (var i = 0; i < count; i++)
        {
            DependencyObject? child;
            try { child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(node, i); }
            catch { continue; }
            if (child is not null) yield return child;
        }
    }

    private void TitleBar_PaneToggleRequested(TitleBar sender, object args) => NavView.IsPaneOpen = !NavView.IsPaneOpen;
}
