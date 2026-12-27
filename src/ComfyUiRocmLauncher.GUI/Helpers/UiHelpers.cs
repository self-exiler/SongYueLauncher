using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ComfyUiRocmLauncher.Core.Services;
using Windows.Storage.Pickers;

namespace ComfyUiRocmLauncher.GUI.Helpers;

public static class UiHelpers
{
    /// <summary>在资源管理器中打开目录（目录不存在时返回 false）。</summary>
    public static bool OpenFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return false;
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = Path.GetFullPath(path),
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException
            or ArgumentException or NotSupportedException)
        {
            App.Services.Log.Append($"[启动器] 打开目录失败：{ex.Message}");
            return false;
        }
    }

    public static bool OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            App.Services.Log.Append($"[启动器] 打开浏览器失败：{ex.Message}");
            return false;
        }
    }

    public static async Task<string?> PickFolderAsync()
    {
        if (App.Services.ShutdownToken.IsCancellationRequested) return null;
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var folder = await picker.PickSingleFolderAsync();
            return App.Services.ShutdownToken.IsCancellationRequested ? null : folder?.Path;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            App.Services.Log.Append($"[启动器] 无法打开目录选择器：{ex.Message}");
            return null;
        }
    }

    public static async Task<string?> PickFileAsync(params string[] extensions)
    {
        if (App.Services.ShutdownToken.IsCancellationRequested) return null;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            foreach (var extension in extensions) picker.FileTypeFilter.Add(extension);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            return App.Services.ShutdownToken.IsCancellationRequested ? null : file?.Path;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            App.Services.Log.Append($"[启动器] 无法打开文件选择器：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 危险操作确认（Windows 设置风格）：默认按钮恒为“取消”，主按钮是显式破坏性动作。
    /// 覆盖更新、卸载包、模板全量替换等不可撤销或影响面大的操作都必须先走这里。
    /// </summary>
    public static async Task<bool> ConfirmAsync(XamlRoot? xamlRoot, string title, string message,
        string primaryText, string closeText = "取消")
    {
        if (xamlRoot is null || App.Services.ShutdownToken.IsCancellationRequested) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = ThemeHelper.HostTheme(xamlRoot),
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText,
            DefaultButton = ContentDialogButton.Close,
        };
        try
        {
            var result = await dialog.ShowAsync();
            return !App.Services.ShutdownToken.IsCancellationRequested && result == ContentDialogResult.Primary;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            App.Services.Log.Append($"[启动器] 无法显示确认框，请关闭其他对话框后重试：{ex.Message}");
            return false;
        }
    }

    public static async Task ShowErrorAsync(XamlRoot? xamlRoot, string title, string message)
    {
        if (xamlRoot is null || App.Services.ShutdownToken.IsCancellationRequested) return;
        try
        {
            await new ContentDialog
            {
                XamlRoot = xamlRoot,
                RequestedTheme = ThemeHelper.HostTheme(xamlRoot),
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "确定",
            }.ShowAsync();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            App.Services.Log.Append($"[启动器] 无法显示错误提示：{ex.Message}");
        }
    }

    /// <summary>
    /// 短时状态文本：复制、导出这类轻量操作需要结果反馈，但不应弹窗打断。
    /// 时间到后只清除「仍是最新一次写入」的提示，避免覆盖后续新状态。
    /// 归属用 <see cref="FlashState"/> 的版本号判断，不回读显示文本——显示层本地化会把
    /// 中文替换成英文，若仍比较「当前 Text == 写入时的中文」，英文模式下提示永远清不掉。
    /// </summary>
    public static async Task FlashAsync(TextBlock target, string message, int milliseconds = 2000)
    {
        var token = App.Services.ShutdownToken;
        if (token.IsCancellationRequested) return;
        var queue = target.DispatcherQueue;
        var version = FlashState.Begin(target);
        queue.TryEnqueue(() => { if (!token.IsCancellationRequested) target.Text = message; });
        try { await Task.Delay(milliseconds, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        queue.TryEnqueue(() =>
        {
            if (token.IsCancellationRequested || !FlashState.IsCurrent(target, version)) return;
            target.Text = string.Empty;
            FlashState.Clear(target);
        });
    }
}
