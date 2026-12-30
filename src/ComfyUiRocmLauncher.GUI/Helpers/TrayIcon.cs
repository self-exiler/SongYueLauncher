using System.Windows.Input;
using ComfyUiRocmLauncher.Core.Localization;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using Microsoft.UI.Xaml.Controls;
using DrawingIcon = System.Drawing.Icon;
using DrawingSystemIcons = System.Drawing.SystemIcons;

namespace ComfyUiRocmLauncher.GUI.Helpers;

/// <summary>
/// 系统托盘图标：图标、菜单、Explorer 重启恢复由 H.NotifyIcon 托管；
/// 本类只保留业务事件到 MainWindow 的转发（最小化收起由 MainWindow 在 AppWindow.Changed 中按 OverlappedPresenter.State 判定）。
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Action<string>? _log;
    private readonly TaskbarIcon _taskbarIcon;
    private readonly DrawingIcon? _icon;
    private bool _disposed;

    public event Action? ShowRequested;

    public event Action? OutputRequested;

    public event Action? ExitRequested;

    public TrayIcon(string iconPath, string tip, Action<string>? log = null)
    {
        _log = log;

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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
}
