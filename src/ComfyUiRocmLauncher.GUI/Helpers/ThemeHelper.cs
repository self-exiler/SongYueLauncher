using ComfyUiRocmLauncher.Core.Models;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace ComfyUiRocmLauncher.GUI.Helpers;

/// <summary>
/// 主题 brush 取值helper：统一从应用资源（含合并的 XamlControlsResources 主题字典）按 key 取色，
/// 避免各页散落裸色字面量与重复的类型转换。
/// </summary>
public static class ThemeHelper
{
    public static ElementTheme RequestedTheme => App.Services.Settings.Theme switch
    {
        "light" => ElementTheme.Light,
        "dark" => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    public static void Track(Window window, params FrameworkElement[] roots)
    {
        void Apply()
        {
            var theme = RequestedTheme;
            foreach (var root in roots) root.RequestedTheme = theme;
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                window.AppWindow.TitleBar.PreferredTheme = theme switch
                {
                    ElementTheme.Light => TitleBarTheme.Light,
                    ElementTheme.Dark => TitleBarTheme.Dark,
                    _ => TitleBarTheme.UseDefaultAppMode,
                };
            }
        }

        Apply();
        App.Services.ThemeChanged += Apply;
        window.Closed += (_, _) => App.Services.ThemeChanged -= Apply;
    }

    public static Brush Brush(string key) =>
        Application.Current.Resources[key] as Brush ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    public static bool IsCompact(double width) => width <= (double)Application.Current.Resources["GalleryCompactBreakpoint"];

    public static Thickness PagePadding(double width) =>
        (Thickness)Application.Current.Resources[IsCompact(width) ? "GalleryCompactPagePadding" : "GalleryPagePadding"];

    /// <summary>等宽字体（命令 / 路径 / 日志），单点取自应用资源 MonoFontFamily。</summary>
    public static FontFamily Mono =>
        Application.Current.Resources["MonoFontFamily"] as FontFamily ?? new FontFamily("Cascadia Mono, Consolas");

    /// <summary>
    /// 样式中的 ThemeResource 以状态点所在的元素主题取色，不依赖 Windows 默认主题。
    /// </summary>
    public static Style StateDotStyle(LaunchState state) => (Style)Application.Current.Resources[state switch
    {
        LaunchState.Running => "GallerySuccessDotStyle",
        LaunchState.Starting => "GalleryCautionDotStyle",
        LaunchState.Stopping => "GalleryCriticalDotStyle",
        LaunchState.BusyEnv => "GalleryBusyDotStyle",
        _ => "GalleryIdleDotStyle",
    }];
}
