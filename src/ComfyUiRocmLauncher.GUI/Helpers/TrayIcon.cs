using System.Runtime.InteropServices;
using System.Windows.Input;
using ComfyUiRocmLauncher.Core.Localization;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using DrawingIcon = System.Drawing.Icon;
using DrawingSystemIcons = System.Drawing.SystemIcons;

namespace ComfyUiRocmLauncher.GUI.Helpers;

/// <summary>
/// 系统托盘图标：图标、菜单、Explorer 重启恢复由 H.NotifyIcon 托管；
/// 本类只保留最小化消息适配和业务事件到 MainWindow 的转发。
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const uint WmHideToTray = 0x8000 + 2; // WM_APP + 2：WM_SIZE 里不能同步隐藏窗口，转投递
    private const UIntPtr SubclassId = (UIntPtr)0xC0DE;

    private const int WmSize = 0x0005;
    private const int SizeMinimized = 1;

    private readonly IntPtr _hwnd;
    private readonly Action<string>? _log;
    private readonly SUBCLASSPROC _proc;
    private readonly TaskbarIcon _taskbarIcon;
    private readonly DrawingIcon? _icon;
    private bool _disposed;

    /// <summary>用户点了最小化（WM_SIZE/SIZE_MINIMIZED 已投递到消息循环之后）。</summary>
    public event Action? MinimizeRequested;

    public event Action? ShowRequested;

    public event Action? OutputRequested;

    public event Action? ExitRequested;

    public TrayIcon(IntPtr hwnd, string iconPath, string tip, Action<string>? log = null)
    {
        _hwnd = hwnd;
        _log = log;
        _proc = WndProc;

        _taskbarIcon = new TaskbarIcon
        {
            ToolTipText = tip,
            // 原实现只响应左键双击恢复；右键弹菜单，单击不动作。
            MenuActivation = PopupActivationMode.RightClick,
            DoubleClickCommand = new RelayCommand(() => Invoke(ShowRequested)),
            NoLeftClickDelay = true,
            // 默认 PopupMenu 模式由组件把 MenuFlyout 映射成原生菜单，兼容免打包 WinUI。
            ContextFlyout = BuildMenu(),
        };
        _icon = LoadIcon(iconPath);
        if (_icon is not null) _taskbarIcon.Icon = _icon;

        if (!SetWindowSubclass(hwnd, _proc, SubclassId, UIntPtr.Zero))
            _log?.Invoke("[启动器] 警告：托盘消息钩子安装失败，最小化收起将不可用");
    }

    private DrawingIcon? LoadIcon(string iconPath)
    {
        try
        {
            if (File.Exists(iconPath)) return new DrawingIcon(iconPath);
            _log?.Invoke($"[启动器] 警告：未找到托盘图标 {iconPath}，回退为系统默认图标");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[启动器] 警告：托盘图标加载失败，回退为系统默认图标：{ex.Message}");
        }

        try
        {
            return new DrawingIcon(DrawingSystemIcons.Application, 32, 32);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[启动器] 警告：系统默认托盘图标加载失败：{ex.Message}");
            return null;
        }
    }

    private MenuFlyout BuildMenu()
    {
        // PopupMenu 模式会把 MenuFlyout 映射成原生菜单，只执行 Command，不会触发 Click 事件。
        var show = new MenuFlyoutItem
        {
            Text = Localizer.T("显示主窗口"),
            Command = new RelayCommand(() => Invoke(ShowRequested)),
        };

        var output = new MenuFlyoutItem
        {
            Text = Localizer.T("任务输出"),
            Command = new RelayCommand(() => Invoke(OutputRequested)),
        };

        var exit = new MenuFlyoutItem
        {
            Text = Localizer.T("退出启动器"),
            Command = new RelayCommand(() => Invoke(ExitRequested)),
        };

        var menu = new MenuFlyout();
        menu.Items.Add(show);
        menu.Items.Add(output);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(exit);
        return menu;
    }

    private void Invoke(Action? handler)
    {
        try { handler?.Invoke(); }
        catch (Exception ex) { _log?.Invoke($"[启动器] 托盘菜单操作失败：{ex.Message}"); }
    }

    public void Show()
    {
        if (_disposed) return;
        try
        {
            if (!_taskbarIcon.IsCreated) _taskbarIcon.ForceCreate(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[启动器] 托盘图标注册失败：{ex.Message}");
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        // 原生回调里抛异常会直接终结进程（0xC000027B），所有分支必须兜住
        try
        {
            if (!_disposed)
            {
                if (msg == WmSize && (int)wParam.ToInt64() == SizeMinimized)
                {
                    PostMessage(hWnd, WmHideToTray, IntPtr.Zero, IntPtr.Zero);
                }
                else if (msg == WmHideToTray)
                {
                    MinimizeRequested?.Invoke();
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[启动器] 托盘消息处理失败：{ex.Message}");
        }

        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RemoveWindowSubclass(_hwnd, _proc, SubclassId);
        try { _taskbarIcon.Dispose(); }
        catch (Exception ex) { _log?.Invoke($"[启动器] 托盘图标释放失败：{ex.Message}"); }
        _icon?.Dispose();
    }

    private sealed class RelayCommand(Action execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => execute();
    }

    private delegate IntPtr SUBCLASSPROC(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SUBCLASSPROC proc, UIntPtr id, UIntPtr data);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SUBCLASSPROC proc, UIntPtr id);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
