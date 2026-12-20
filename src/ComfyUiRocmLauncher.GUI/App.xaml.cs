using System.Threading;
using Microsoft.UI.Xaml;
using ComfyUiRocmLauncher.Core.Localization;
using ComfyUiRocmLauncher.GUI.Services;

namespace ComfyUiRocmLauncher.GUI;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\SongYueLauncher.SingleInstance";
    private static Mutex? _instanceMutex;

    public static Window Window { get; private set; } = null!;

    public static AppServices Services { get; private set; } = null!;

    /// <summary>原生窗口句柄，文件/目录选择器与 WinRT 互操作需要。</summary>
    public static nint WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(Window);

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Environment.Exit(0);
            return;
        }

        Services = new AppServices();
        // SRS v3.6 FR-12.1：必须在任何窗口/控件创建之前定语言——MainWindow 构造里就会
        // 读取窗口标题、托盘菜单与页面 XAML 文案。中文模式不改任何行为。
        Localizer.Initialize(Services.Settings.Language);
        Window = new MainWindow();
        Window.Activate();
    }

    internal static void ReleaseSingleInstance()
    {
        _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        _instanceMutex = null;
    }
}
