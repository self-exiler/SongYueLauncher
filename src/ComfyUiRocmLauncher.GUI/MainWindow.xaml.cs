using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Windowing;
using ComfyUiRocmLauncher.Core.Localization;
using ComfyUiRocmLauncher.Core.Models;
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
        // Window.Title 不在可视化树里（任务栏/Alt-Tab 显示），单独翻译一次
        Title = Localizer.T(Title);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        var preference = Localizer.NormalizePreference(App.Services.Settings.Language);
        LanguageOptions.SelectedItem = LanguageOptions.Items.OfType<RadioButton>().First(item => Equals(item.Tag, preference));
        LanguageOptions.SelectionChanged += (_, _) =>
        {
            if (LanguageOptions.SelectedItem is not RadioButton { Tag: string language } ||
                language == Localizer.NormalizePreference(App.Services.Settings.Language)) return;
            App.Services.Settings.Language = language;
            App.Services.Save();
        };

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
            if (page == GalleryPageInfo.Features[0])
                NavView.MenuItems.Add(new NavigationViewItemHeader { Content = Localizer.T("启动器工具") });
            NavView.MenuItems.Add(new NavigationViewItem
            {
                Content = page.Title, Icon = new FontIcon { Glyph = page.Glyph }, Tag = page,
            });
        }
        NavigateTo(GalleryPageInfo.Home);
        NavView.SizeChanged += (_, _) => { if (_drawerOpen) PositionOutputDrawer(); };
        RefreshHeader();

        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnClosed;
        App.Services.StateChanged += OnAppStateChanged;
        App.Services.Log.LineAppended += OnLogLineAppended;
        RegisterDrawerAccelerators();
        InitTray();
        // 英文界面：挂上显示层翻译（中文模式为空操作），也会覆盖后续打开的 Popup。
        UiLocalizer.Attach(this, RootLayout);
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
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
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
        if (count == 0 && App.Services.State == LaunchState.Idle && !App.Services.Tasks.IsBusy) return;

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
            var message = running
                ? $"ComfyUI 正在启动、运行或停止，且检测到 {leftoverCount} 个 Python 进程。关闭前需要结束任务。"
                : busyEnv
                    ? "环境任务（安装/更新）仍在进行。结束并关闭将取消任务并等待清理，已完成的修改会保留。"
                    : $"启动器未跟踪到运行中的 ComfyUI，但仍检测到 {leftoverCount} 个由该环境拉起的 Python 进程。";

            if (!await UiHelpers.ConfirmAsync(xamlRoot, "关闭启动器", message, "结束并关闭", "取消关闭")) return;

            NavView.IsEnabled = false;
            AppTitleBar.IsEnabled = false;
            if (_outputDrawer is not null) _outputDrawer.IsEnabled = false;
            _drawerAutoOpenTimer?.Stop();
            App.Services.Log.Append("[启动器] 关闭前取消任务并等待收尾…");
            // 弹窗等待时状态可能变化：确认后重新操作当前任务，不使用弹窗前缓存的 running/busyEnv。
            await Task.WhenAll(App.Services.Tasks.CancelAndWaitAsync(), App.Services.Launch.StopAsync());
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
                AppTitleBar.IsEnabled = true;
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
        _tray = new TrayIcon(WinRT.Interop.WindowNative.GetWindowHandle(this), iconPath,
            Localizer.T("松月启动器"), App.Services.Log.Append);
        _tray.MinimizeRequested += HideToTray;
        _tray.ShowRequested += RestoreFromTray;
        _tray.OutputRequested += OnTrayOutputRequested;
        _tray.ExitRequested += OnTrayExitRequested;
        // 托盘图标常驻：与窗口是否隐藏无关，仅在进程退出时随 Closed 注销
        _tray.Show();
    }

    /// <summary>最小化即收起：窗口与任务栏按钮一起隐藏，托盘图标始终保留。</summary>
    private void HideToTray()
    {
        // 投递的收起消息可能对上已经还原的窗口，状态不是最小化就不处理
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
        ShowOutputDrawer();
    }

    /// <summary>退出走正常关闭流程：窗口先恢复，运行中任务仍会弹既有确认框。</summary>
    private void OnTrayExitRequested()
    {
        RestoreFromTray();
        Close();
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: GalleryPageInfo page }) NavigateTo(page);
    }

    internal void NavigateTo(GalleryPageInfo page)
    {
        if (RootFrame.CurrentSourcePageType != page.PageType) RootFrame.Navigate(page.PageType);
    }

    private void RootFrame_Navigated(object sender, NavigationEventArgs e)
    {
        _page = GalleryPageInfo.All.First(p => p.PageType == e.SourcePageType);
        NavView.SelectedItem = NavView.MenuItems.OfType<NavigationViewItem>().First(i => Equals(i.Tag, _page));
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

    private static IEnumerable<GalleryPageInfo> FindPages(string query) => GalleryPageInfo.All.Where(p =>
        p.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        p.Description.Contains(query, StringComparison.CurrentCultureIgnoreCase));

    private void RootLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 720;
        AppTitleBar.Title = compact ? string.Empty : Title;
        PageSearch.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactSearchButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        if (!compact && CompactSearchFlyout.IsOpen) CompactSearchFlyout.Hide();
    }

    private void PageSearch_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            sender.ItemsSource = FindPages(sender.Text.Trim()).ToList();
    }

    private void PageSearch_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var query = args.QueryText.Trim();
        if (query.Length == 0 || (args.ChosenSuggestion as GalleryPageInfo ?? FindPages(query).FirstOrDefault()) is not { } page) return;
        NavigateTo(page);
        sender.Text = string.Empty;
        sender.IsSuggestionListOpen = false;
        if (sender == CompactPageSearch) CompactSearchFlyout.Hide();
    }

    private void SearchAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (CompactSearchButton.Visibility == Visibility.Visible)
        {
            CompactSearchFlyout.ShowAt(CompactSearchButton);
            args.Handled = true;
        }
        else args.Handled = PageSearch.Focus(FocusState.Keyboard);
    }

    private void CompactSearchFlyout_Opened(object sender, object e) => CompactPageSearch.Focus(FocusState.Keyboard);

    private void RefreshHeader()
    {
        var state = App.Services.State;
        var text = LaunchStates.Text(state);
        StateTextBlock.Text = text;

        StateDot.Fill = ThemeHelper.Brush(ThemeHelper.StateAccentKey(state) ?? "TextFillColorSecondaryBrush");

        // 徽章对读屏只是「已停止」这样的裸文本，补上语义前缀
        AutomationProperties.SetName(StateBadge, "运行状态：" + text);

        _outputDrawer?.SetState(state);
        RefreshOutputIndicator();
    }

    // ---------- 任务输出抽屉（覆盖式，右侧滑出） ----------

    private OutputDrawer? _outputDrawer;
    private bool _drawerOpen;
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
            OutputIndicator.Fill = ThemeHelper.Brush("AccentFillColorDefaultBrush");
            OutputIndicator.Visibility = Visibility.Visible;
        }
        else if (_hasUnseenTaskError)
        {
            OutputIndicator.Fill = ThemeHelper.Brush("SystemFillColorCriticalBrush");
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
        if (_drawerOpen) CloseOutputDrawer();
        else ShowOutputDrawer();
    }

    public void ShowOutputDrawer()
    {
        if (_closed || OutputDrawerPopup.IsOpen) return;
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
        _outputDrawer?.Open();
        RefreshOutputIndicator();
    }

    private void OnOutputDrawerDismissed(object? sender, EventArgs e)
    {
        _drawerOpen = false;
        OutputDrawerPopup.IsOpen = false;
        RefreshOutputIndicator();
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
    public void ShowBreadcrumb(string parent, string current, Action onBack)
    {
        _crumbBack = onBack;
        PageBreadcrumb.ItemsSource = new[] { Localizer.T(parent), Localizer.T(current) };
        PageDescription.Text = Localizer.T("查看已装列表、按包名 / 版本 / whl URL 安装与卸载");
        PageTitle.Visibility = Visibility.Collapsed;
        PageBreadcrumb.Visibility = Visibility.Visible;
        AppTitleBar.IsBackButtonVisible = true;
    }

    public void HideBreadcrumb()
    {
        _crumbBack = null;
        PageBreadcrumb.Visibility = Visibility.Collapsed;
        PageTitle.Visibility = Visibility.Visible;
        PageDescription.Text = _page.Description;
        AppTitleBar.IsBackButtonVisible = RootFrame.CanGoBack;
    }

    private void Breadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index == 0) _crumbBack?.Invoke();
    }

    private void TitleBar_BackRequested(TitleBar sender, object args)
    {
        if (_crumbBack is not null) _crumbBack();
        else if (RootFrame.CanGoBack) RootFrame.GoBack();
    }

    private void TitleBar_PaneToggleRequested(TitleBar sender, object args) => NavView.IsPaneOpen = !NavView.IsPaneOpen;
}
