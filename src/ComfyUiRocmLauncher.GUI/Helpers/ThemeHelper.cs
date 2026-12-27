using ComfyUiRocmLauncher.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace ComfyUiRocmLauncher.GUI.Helpers;

/// <summary>
/// 主题 brush 取值helper：代码侧取色按目标元素（或窗口根）的实际主题解析 ThemeDictionaries，
/// 不依赖 Application.Current.Resources 索引器（它只按应用级主题取值，在窗口主题覆写时会拿错深浅色）。
/// 同时负责跨窗口应用明暗主题，并同步各窗口自定义标题栏的系统按钮颜色。
/// </summary>
public static class ThemeHelper
{
    private static readonly object WindowSync = new();
    private static readonly List<Window> OpenWindows = new();
    private static readonly Dictionary<(string Key, ElementTheme Theme), Brush> BrushCache = new();

    /// <summary>
    /// 按指定主题取画刷。调用方应传所在元素的 ActualTheme（如 <c>ActualTheme</c>），
    /// 保证与 XAML 中 {ThemeResource} 的解析结果一致。
    /// </summary>
    public static Brush Brush(string key, ElementTheme theme = ElementTheme.Default)
    {
        if (theme == ElementTheme.Default) theme = AppElementTheme();

        lock (BrushCache)
        {
            if (BrushCache.TryGetValue((key, theme), out var cached)) return cached;
        }

        var names = ThemeKeyCandidates(theme);
        object? found = null;
        if (LookupInDictionary(Application.Current.Resources, key, names, out var value))
            found = value;
        else
        {
            // 兜底非主题资源（如根字典直接声明的固定色画刷），最后回退应用索引器
            LookupInDictionary(Application.Current.Resources, key, Array.Empty<string>(), out found);
        }

        var brush = found as Brush ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        if (found is not null)
        {
            lock (BrushCache) BrushCache[(key, theme)] = brush;
        }
        return brush;
    }

    private static string[] ThemeKeyCandidates(ElementTheme theme) => theme switch
    {
        ElementTheme.Light => ["Light", "Default"],
        ElementTheme.Dark => ["Dark", "Default"],
        _ => ["Default"],
    };

    /// <summary>按 WinUI 资源覆盖顺序查找指定主题字典（先当前字典、再后合并的 MergedDictionaries 倒序）。</summary>
    private static bool LookupInDictionary(ResourceDictionary dict, string key, string[] themeNames, out object? value)
    {
        foreach (var name in themeNames)
        {
            if (dict.ThemeDictionaries.ContainsKey(name) && dict.ThemeDictionaries[name] is ResourceDictionary td)
            {
                if (td.ContainsKey(key)) { value = td[key]; return true; }
                for (var i = td.MergedDictionaries.Count - 1; i >= 0; i--)
                {
                    if (LookupInDictionary(td.MergedDictionaries[i], key, themeNames, out value)) return true;
                }
            }
        }

        for (var i = dict.MergedDictionaries.Count - 1; i >= 0; i--)
        {
            if (LookupInDictionary(dict.MergedDictionaries[i], key, themeNames, out value)) return true;
        }

        if (themeNames.Length == 0 && dict.ContainsKey(key))
        {
            value = dict[key];
            return true;
        }

        value = null;
        return false;
    }

    /// <summary>从 XamlRoot 所在可视化树解析实际生效主题（Concrete Light/Dark，避免弹窗继承 Application 主题）。</summary>
    public static ElementTheme HostTheme(XamlRoot? xamlRoot)
    {
        if (xamlRoot?.Content is FrameworkElement root && root.ActualTheme is ElementTheme.Light or ElementTheme.Dark)
            return root.ActualTheme;
        return AppElementTheme();
    }

    private static ElementTheme AppElementTheme() =>
        Application.Current.RequestedTheme == ApplicationTheme.Light ? ElementTheme.Light : ElementTheme.Dark;

    /// <summary>让 ContentDialog（渲染在独立 Popup 树中）与宿主窗口当前主题保持一致。</summary>
    public static void ApplyDialogTheme(ContentDialog dialog, XamlRoot? xamlRoot) =>
        dialog.RequestedTheme = HostTheme(xamlRoot);

    /// <summary>登记窗口并立即应用当前主题；窗口关闭时自动移出列表并同步系统标题栏按钮配色。</summary>
    public static void RegisterWindow(Window window)
    {
        if (window.Content is FrameworkElement root)
        {
            void OnActualThemeChanged(FrameworkElement sender, object args) => SyncTitleBarColors(window, root.ActualTheme);
            root.ActualThemeChanged += OnActualThemeChanged;
            window.Closed += (_, _) => root.ActualThemeChanged -= OnActualThemeChanged;
        }

        lock (WindowSync)
        {
            if (!OpenWindows.Contains(window))
            {
                OpenWindows.Add(window);
                window.Closed += (sender, _) =>
                {
                    lock (WindowSync) OpenWindows.Remove((Window)sender);
                };
            }
        }
        ApplyTheme(App.Services.Settings.Theme);
    }

    /// <summary>把 default / light / dark 立即应用到所有已打开窗口的根元素，并同步标题栏系统按钮颜色。</summary>
    public static void ApplyTheme(string? theme)
    {
        var elementTheme = AppConfig.NormalizeTheme(theme) switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };

        lock (WindowSync)
        {
            foreach (var window in OpenWindows)
            {
                if (window.Content is not FrameworkElement root) continue;
                root.RequestedTheme = elementTheme;
                SyncTitleBarColors(window, root.ActualTheme);
            }
        }
    }

    /// <summary>
    /// 显式设置 AppWindow.TitleBar 的系统按钮颜色：ExtendsContentIntoTitleBar 下 Win32 非客户区按钮
    /// 不会随内容根元素 RequestedTheme 自动翻转（例如 OS 深色 + 应用浅色时白字白底），必须显式同步。
    /// </summary>
    private static void SyncTitleBarColors(Window window, ElementTheme actualTheme)
    {
        try
        {
            var titleBar = window.AppWindow.TitleBar;
            var transparent = Color.FromArgb(0, 0, 0, 0);
            titleBar.BackgroundColor = transparent;
            titleBar.InactiveBackgroundColor = transparent;
            titleBar.ButtonBackgroundColor = transparent;
            titleBar.ButtonInactiveBackgroundColor = transparent;

            if (actualTheme == ElementTheme.Dark)
            {
                titleBar.ButtonForegroundColor = Color.FromArgb(255, 255, 255, 255);
                titleBar.ButtonHoverForegroundColor = Color.FromArgb(255, 255, 255, 255);
                titleBar.ButtonHoverBackgroundColor = Color.FromArgb(31, 255, 255, 255);
                titleBar.ButtonPressedForegroundColor = Color.FromArgb(204, 255, 255, 255);
                titleBar.ButtonPressedBackgroundColor = Color.FromArgb(20, 255, 255, 255);
                titleBar.ButtonInactiveForegroundColor = Color.FromArgb(102, 255, 255, 255);
            }
            else
            {
                titleBar.ButtonForegroundColor = Color.FromArgb(255, 26, 26, 26);
                titleBar.ButtonHoverForegroundColor = Color.FromArgb(255, 0, 0, 0);
                titleBar.ButtonHoverBackgroundColor = Color.FromArgb(20, 0, 0, 0);
                titleBar.ButtonPressedForegroundColor = Color.FromArgb(160, 0, 0, 0);
                titleBar.ButtonPressedBackgroundColor = Color.FromArgb(10, 0, 0, 0);
                titleBar.ButtonInactiveForegroundColor = Color.FromArgb(102, 0, 0, 0);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // 窗口句柄尚未就绪或平台不支持时，由后续 ActualThemeChanged 事件重试，不影响主题应用
        }
    }

    public static bool IsCompact(double width) => width <= (double)Application.Current.Resources["GalleryCompactBreakpoint"];

    public static Thickness PagePadding(double width) =>
        (Thickness)Application.Current.Resources[IsCompact(width) ? "GalleryCompactPagePadding" : "GalleryPagePadding"];

    /// <summary>等宽字体（命令 / 路径 / 日志），单点取自应用资源 MonoFontFamily。</summary>
    public static FontFamily Mono =>
        Application.Current.Resources["MonoFontFamily"] as FontFamily ?? new FontFamily("Cascadia Mono, Consolas");

    /// <summary>
    /// 状态 → 强调色资源 key 的单点映射：运行=成功绿 / 启动=提示黄 / 停止=危险红 / 环境任务=强调蓝；
    /// 空闲返回 null（无强调色，调用方各自决定中性样式）。
    /// </summary>
    public static string? StateAccentKey(LaunchState state) => state switch
    {
        LaunchState.Running => "SystemFillColorSuccessBrush",
        LaunchState.Starting => "SystemFillColorCautionBrush",
        LaunchState.Stopping => "SystemFillColorCriticalBrush",
        LaunchState.BusyEnv => "AccentFillColorDefaultBrush",
        _ => null,
    };
}
