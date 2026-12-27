using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.GUI.Helpers;

namespace ComfyUiRocmLauncher.GUI.Views;

/// <summary>
/// 全局任务输出抽屉（覆盖式，右侧滑出）：渲染 <see cref="Core.Services.LogService"/> 的单一缓冲，
/// 环境任务、插件安装、ComfyUI 运行输出都汇到这里，取代原来各自页面里的定高控制台与独立日志页。
/// </summary>
public sealed partial class OutputDrawer : UserControl, IDisposable
{
    private const int MaxRenderedLines = 3000;
    private const int LogLinesPerRefresh = 256;

    /// <summary>抽屉宽度下限（DIP）；上限按宿主宽度的比例封顶（FR-5.1）。</summary>
    private const double MinDrawerWidth = 320;

    /// <summary>首次使用时的宽度比例：与旧版 560 DIP 在常见窗口宽度下的观感一致。</summary>
    private const double DefaultWidthRatio = 0.36;
    private const double MinWidthRatio = 0.1;
    private const double MaxWidthRatio = 0.85;

    private readonly BoundedAnsiConsole _console;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _logRefreshTimer;
    private readonly DispatcherQueueHandler _startLogRefresh;
    private readonly DispatcherQueueHandler _refreshLogBatch;
    private int _refreshRequested;
    private long _logPosition;
    private bool _open;
    private bool _closing;
    private bool _disposed;
    private TaskCompletionSource? _closeCompletion;
    private Storyboard? _animation;
    private double _hostWidth;
    private bool _resizing;
    private double _resizeStartX;
    private double _resizeStartWidth;

    /// <summary>滑出动画结束、Popup 可以收回时触发。</summary>
    public event EventHandler? Dismissed;

    public OutputDrawer()
    {
        InitializeComponent();
        _console = new BoundedAnsiConsole(LogText, MaxRenderedLines);
        _dispatcher = DispatcherQueue;
        _logRefreshTimer = _dispatcher.CreateTimer();
        _logRefreshTimer.Interval = TimeSpan.FromMilliseconds(33);
        _logRefreshTimer.IsRepeating = false;
        _logRefreshTimer.Tick += OnLogRefreshTick;
        _startLogRefresh = StartLogRefresh;
        _refreshLogBatch = RefreshLogs;
        AutomationProperties.SetName(AutoScrollToggle, "自动滚动");
        RetentionText.Text =
            $"磁盘保护：保留最近 {App.Services.Settings.LogRetainCount} 份，总大小超 {App.Services.Settings.LogRetainTotalMB} MB 从最旧开始删除";
    }

    /// <summary>窗口状态变化时同步工具条上的任务状态文字。</summary>
    public void SetState(LaunchState state)
    {
        if (!_disposed) TaskHintText.Text = LaunchStates.Text(state);
    }

    /// <summary>抽屉覆盖 NavigationView 区域：由宿主按窗口尺寸同步，宽度按记忆的比例跟随。</summary>
    public void SetHostSize(double width, double height)
    {
        if (_disposed || !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return;

        Host.Width = width;
        Host.Height = height;
        _hostWidth = width;

        var ratio = App.Services.Settings.TaskDrawerWidthRatio;
        if (!double.IsFinite(ratio) || ratio <= 0) ratio = DefaultWidthRatio;
        ApplyWidth(width * Math.Clamp(ratio, MinWidthRatio, MaxWidthRatio));
    }

    /// <summary>宽度按宿主尺寸与比例上限收敛；工具栏由 CommandBar 自动溢出。</summary>
    private void ApplyWidth(double width)
    {
        var lower = Math.Min(MinDrawerWidth, _hostWidth);
        var upper = Math.Min(_hostWidth, Math.Max(lower, _hostWidth * MaxWidthRatio));
        DrawerPanel.Width = Math.Clamp(width, lower, upper);
    }

    // ---------- 左缘拖拽调整宽度 ----------

    private void ResizeHandle_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var lower = Math.Min(MinDrawerWidth, _hostWidth);
        var upper = Math.Min(_hostWidth, Math.Max(lower, _hostWidth * MaxWidthRatio));
        switch (e.Key)
        {
            case Windows.System.VirtualKey.Left:
                ApplyWidth(DrawerPanel.Width - 24);
                break;
            case Windows.System.VirtualKey.Right:
                ApplyWidth(DrawerPanel.Width + 24);
                break;
            case Windows.System.VirtualKey.Home:
                ApplyWidth(lower);
                break;
            case Windows.System.VirtualKey.End:
                ApplyWidth(upper);
                break;
            default:
                return;
        }

        PersistWidthRatio();
        e.Handled = true;
    }

    private void ResizeHandle_GotFocus(object sender, RoutedEventArgs e) => ResizeVisual.Opacity = 0.8;

    private void ResizeHandle_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_resizing) ResizeVisual.Opacity = 0;
    }

    private void ResizeHandle_PointerEntered(object sender, PointerRoutedEventArgs e) => ResizeVisual.Opacity = 0.55;

    private void ResizeHandle_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_resizing) ResizeVisual.Opacity = 0;
    }

    private void ResizeHandle_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_open || !e.GetCurrentPoint(ResizeHandle).Properties.IsLeftButtonPressed) return;

        _resizing = true;
        _resizeStartX = e.GetCurrentPoint(Host).Position.X;
        _resizeStartWidth = DrawerPanel.Width;
        ResizeHandle.CapturePointer(e.Pointer);
        ResizeVisual.Opacity = 0.55;
        e.Handled = true;
    }

    private void ResizeHandle_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_resizing) return;

        // 抽屉右对齐：指针向左移动（X 变小）即加宽
        var x = e.GetCurrentPoint(Host).Position.X;
        ApplyWidth(_resizeStartWidth - (x - _resizeStartX));
        e.Handled = true;
    }

    private void ResizeHandle_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_resizing) return;

        _resizing = false;
        ResizeHandle.ReleasePointerCapture(e.Pointer);
        ResizeVisual.Opacity = 0;
        PersistWidthRatio();
        e.Handled = true;
    }

    private void ResizeHandle_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_resizing) return;

        _resizing = false;
        ResizeVisual.Opacity = 0;
        PersistWidthRatio();
    }

    /// <summary>宽度以「占宿主宽度的比例」落盘，窗口大小变化或下次启动时按比例还原（FR-5.1）。</summary>
    private void PersistWidthRatio()
    {
        if (_disposed || _hostWidth <= 0) return;
        App.Services.Settings.TaskDrawerWidthRatio = DrawerPanel.Width / _hostWidth;
        App.Services.Save();
    }

    /// <summary>Popup 已打开时调用：先滑入，再分批加载缓冲。重复调用为空操作。</summary>
    public void Open(bool focus = false)
    {
        if (_disposed || _open) return;
        _open = true;
        _closing = false;

        CopyStatusText.Text = string.Empty;
        SetState(App.Services.State);
        if (focus) CloseButton.Focus(FocusState.Programmatic);

        _logPosition = 0;
        App.Services.Log.LineAppended += OnLineAppended;
        App.Services.Log.Cleared += RequestLogRefresh;
        QueueLogRefresh(_refreshLogBatch);

        Slide.X = DrawerPanel.Width;
        Animate(toX: 0, toScrimOpacity: 1, milliseconds: 220, EasingMode.EaseOut, completed: null);
    }

    /// <summary>滑出后触发 <see cref="Dismissed"/>，宿主再收回 Popup。未打开时立即完成。</summary>
    public Task CloseAsync()
    {
        if (_closing) return _closeCompletion!.Task;
        if (_disposed || !_open) return Task.CompletedTask;

        _closing = true;
        StopLogRefresh();

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _closeCompletion = done;
        Animate(toX: DrawerPanel.Width, toScrimOpacity: 0, milliseconds: 160, EasingMode.EaseIn, () =>
        {
            _open = false;
            _closing = false;
            _closeCompletion = null;
            try
            {
                _console.Clear();
                if (!_disposed) Dismissed?.Invoke(this, EventArgs.Empty);
            }
            finally { done.TrySetResult(); }
        });
        return done.Task;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _open = false;
        _closing = false;
        try { _animation?.Stop(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        _animation = null;
        // 窗口销毁可能不再触发 Storyboard.Completed，等待者仍必须得到收尾通知。
        _closeCompletion?.TrySetResult();
        _closeCompletion = null;
        Dismissed = null;
        StopLogRefresh();
        _logRefreshTimer.Tick -= OnLogRefreshTick;
    }

    private void StopLogRefresh()
    {
        App.Services.Log.LineAppended -= OnLineAppended;
        App.Services.Log.Cleared -= RequestLogRefresh;
        _logRefreshTimer.Stop();
        Interlocked.Exchange(ref _refreshRequested, 0);
    }

    private void OnLineAppended(string _) => RequestLogRefresh();

    private void RequestLogRefresh() => QueueLogRefresh(_startLogRefresh);

    private void QueueLogRefresh(DispatcherQueueHandler callback)
    {
        // 后台线程只请求一次刷新。UI 从已有环形缓冲按顺序取数，不为每行排队或再存一份日志。
        if (Interlocked.CompareExchange(ref _refreshRequested, 1, 0) == 0 &&
            !_dispatcher.TryEnqueue(DispatcherQueuePriority.Low, callback))
            Interlocked.Exchange(ref _refreshRequested, 0);
    }

    private void StartLogRefresh()
    {
        if (_open && !_closing) _logRefreshTimer.Start();
        else Interlocked.Exchange(ref _refreshRequested, 0);
    }

    private void OnLogRefreshTick(DispatcherQueueTimer sender, object args) => RefreshLogs();

    private void RefreshLogs()
    {
        // 先允许后续通知，再读缓冲；读取期间或之后到达的日志仍能触发下一次刷新。
        Interlocked.Exchange(ref _refreshRequested, 0);
        if (!_open || _closing) return;

        var batch = App.Services.Log.ReadTail(_logPosition, MaxRenderedLines, LogLinesPerRefresh);
        _logPosition = batch.NextPosition;
        if (batch.Reset) _console.Clear();
        _console.AppendLines(batch.Lines, AutoScrollToggle.IsOn);
        // 回放已有历史时在批次间让出 UI，无需等待用于合并实时输出的定时器。
        if (batch.HasMore) QueueLogRefresh(_refreshLogBatch);
    }

    private void Animate(
        double toX,
        double toScrimOpacity,
        int milliseconds,
        EasingMode ease,
        Action? completed)
    {
        var fromX = Slide.X;
        var fromOpacity = Scrim.Opacity;
        _animation?.Stop();
        var duration = new Duration(TimeSpan.FromMilliseconds(milliseconds));
        var easing = new CubicEase { EasingMode = ease };

        var slide = new DoubleAnimation { From = fromX, To = toX, Duration = duration, EasingFunction = easing };
        Storyboard.SetTarget(slide, Slide);
        Storyboard.SetTargetProperty(slide, "X");

        var fade = new DoubleAnimation { From = fromOpacity, To = toScrimOpacity, Duration = duration, EasingFunction = easing };
        Storyboard.SetTarget(fade, Scrim);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var storyboard = new Storyboard();
        storyboard.Children.Add(slide);
        storyboard.Children.Add(fade);
        _animation = storyboard;
        if (completed is not null) storyboard.Completed += (_, _) =>
        {
            if (!_disposed && ReferenceEquals(_animation, storyboard)) completed();
        };
        try { storyboard.Begin(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            App.Services.Log.Append("[启动器] 抽屉动画不可用：" + ex.Message);
            completed?.Invoke();
        }
    }

    // ---------- 工具条 ----------

    private void Close_Click(object sender, RoutedEventArgs e) => _ = CloseAsync();

    private void Scrim_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(Scrim).Properties.IsLeftButtonPressed) return;
        _ = CloseAsync();
    }

    private void CopyAll_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(App.Services.Log.SnapshotPlainText());
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            _ = UiHelpers.FlashAsync(CopyStatusText, "已复制全部日志到剪贴板");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            _ = UiHelpers.FlashAsync(CopyStatusText, "复制失败：" + ex.Message);
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        App.Services.Log.Clear();
        CopyStatusText.Text = string.Empty;
    }

    private void OpenLogDir_Click(object sender, RoutedEventArgs e)
    {
        if (!UiHelpers.OpenFolder(App.Services.Log.LogDirectory))
            _ = UiHelpers.FlashAsync(CopyStatusText, "无法打开日志目录");
    }

    private async void AiAnalyze_Click(object sender, RoutedEventArgs e)
    {
        if (_disposed || App.Services.ShutdownToken.IsCancellationRequested || !AiAnalyzeButton.IsEnabled) return;
        AiAnalyzeButton.IsEnabled = false;
        try
        {
            // 先收起抽屉：AI 分析窗口是独立 Window，避免抽屉 Popup 与其抢层级。
            await CloseAsync();
            if (!_disposed && !App.Services.ShutdownToken.IsCancellationRequested)
                await AiDiagnosticsEntry.OpenAsync(App.Window);
        }
        finally
        {
            if (!_disposed && !App.Services.ShutdownToken.IsCancellationRequested) AiAnalyzeButton.IsEnabled = true;
        }
    }
}
