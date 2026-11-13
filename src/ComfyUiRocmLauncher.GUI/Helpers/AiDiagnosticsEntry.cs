using ComfyUiRocmLauncher.Core.Ai;
using ComfyUiRocmLauncher.GUI.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ComfyUiRocmLauncher.GUI.Helpers;

/// <summary>
/// AI 智能分析入口（SRS v3.5 FR-5.6）：直接打开分析窗口，不做本机 CLI 定位、安装引导或阻塞式 API 探测。
/// 未配置 API 时窗口照常打开，由顶部「API 设置」按钮与状态栏引导完成配置（FR-5.13）。
/// </summary>
public static class AiDiagnosticsEntry
{
    private static AiAnalysisWindow? _window;

    public static async Task OpenAsync(Window owner)
    {
        var xamlRoot = (owner.Content as FrameworkElement)?.XamlRoot;
        if (xamlRoot is null) return;

        try
        {
            OpenWindow();
        }
        catch (Exception ex)
        {
            // 入口是 async void 事件处理器的延续，未捕获异常会直接崩溃（沿用 v2.0 审查 A1 的兜底）
            App.Services.Log.Append($"[AI诊断] 打开失败：{ex.Message}");
            await ShowProblemAsync(xamlRoot, $"准备 AI 智能分析时出错：{ex.Message}");
        }
    }

    private static void OpenWindow()
    {
        if (_window is not null)
        {
            _window.Activate();
            return;
        }

        var panel = new AiAnalysisDialog();
        void Seed() => panel.SeedErrorPreview(CaptureErrors());
        panel.RecaptureRequested += (_, _) => Seed();
        Seed();

        _window = new AiAnalysisWindow(panel, "AI 智能分析");
        _window.Closed += (_, _) => _window = null;
        _window.Activate();
    }

    private static async Task ShowProblemAsync(XamlRoot xamlRoot, string message) =>
        await new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "AI 智能分析未就绪",
            Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = message },
            CloseButtonText = "知道了",
        }.ShowAsync();

    private static ErrorLogExtraction CaptureErrors() =>
        ComfyUiAiService.ExtractErrors(App.Services.Log.Snapshot());
}
