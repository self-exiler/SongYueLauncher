using ComfyUiRocmLauncher.Core.Localization;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;
using ComfyUiRocmLauncher.GUI.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ComfyUiRocmLauncher.GUI.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsPage()
    {
        InitializeComponent();
        SelectPreference(LanguageOptions, Localizer.NormalizePreference(App.Services.Settings.Language));
        SelectPreference(ThemeOptions, App.Services.Settings.Theme);
        LanguageOptions.SelectionChanged += LanguageOptions_SelectionChanged;
        ThemeOptions.SelectionChanged += ThemeOptions_SelectionChanged;
        Loaded += (_, _) =>
        {
            App.Services.StateChanged += OnStateChanged;
            ApplyGuards();
        };
        Unloaded += (_, _) => App.Services.StateChanged -= OnStateChanged;
    }

    private static void SelectPreference(ComboBox options, string preference)
    {
        foreach (var item in options.Items.OfType<ComboBoxItem>())
        {
            if (item.Content is string text) item.Content = Localizer.T(text);
            if (Equals(item.Tag, preference)) options.SelectedItem = item;
        }
    }

    private void LanguageOptions_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LanguageOptions.SelectedItem is not ComboBoxItem { Tag: string language } ||
            language == Localizer.NormalizePreference(App.Services.Settings.Language)) return;

        App.Services.Settings.Language = language;
        App.Services.Save();
    }

    private void ThemeOptions_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeOptions.SelectedItem is ComboBoxItem { Tag: string theme }) App.Services.SetTheme(theme);
    }

    private static bool CanClear => App.Services.State == LaunchState.Idle && !App.Services.ShutdownToken.IsCancellationRequested;

    private void OnStateChanged(LaunchState state) => DispatcherQueue.TryEnqueue(ApplyGuards);

    private void ApplyGuards()
    {
        ClearComfyCacheButton.IsEnabled = CanClear;
        ClearLauncherDataButton.IsEnabled = CanClear;
    }

    private async void ClearComfyCache_Click(object sender, RoutedEventArgs e)
    {
        var services = App.Services;
        var directory = services.Settings.ComfyUiDir;
        await RunCleanupAsync("清理 ComfyUI 缓存",
            "将删除当前 ComfyUI 的默认 Triton 和 TunableOp 缓存。下次运行时可能需要重新编译。",
            token => CacheService.ClearProjectCaches(directory, token, services.Log.Append));
    }

    private async void ClearLauncherData_Click(object sender, RoutedEventArgs e)
    {
        var services = App.Services;
        await RunCleanupAsync("清理启动器 AppData",
            "将永久删除启动器 AppData 下的历史日志和残留临时文件。配置和插件备份会保留。",
            token => CacheService.ClearLauncherData(services.ConfigService, token, services.Log.Append));
    }

    private async Task RunCleanupAsync(string title, string message, Func<CancellationToken, (int Cleared, int Failed)> cleanup)
    {
        if (!CanClear || !await UiHelpers.ConfirmAsync(XamlRoot, title, message, title)) return;

        var services = App.Services;
        if (!CanClear || !services.Tasks.TryStart()) return;
        ApplyGuards();
        CleanupStatus.Visibility = Visibility.Visible;
        CancelClearButton.Visibility = Visibility.Visible;
        CancelClearButton.IsEnabled = true;
        CleanupStatusText.Text = title + " 进行中…";
        try
        {
            var token = services.Tasks.Token;
            var (cleared, failed) = await Task.Run(() => cleanup(token), token);
            var summary = cleared == 0 && failed == 0
                ? "没有需要清理的项目。"
                : $"{title}结束：已清理 {cleared} 项，失败 {failed} 项。";
            CleanupStatusText.Text = summary;
            services.Log.Append(summary);
        }
        catch (OperationCanceledException)
        {
            CleanupStatusText.Text = "[已取消] " + title;
            services.Log.Append(CleanupStatusText.Text);
        }
        catch (Exception ex)
        {
            CleanupStatusText.Text = "[错误] 清理失败：" + ex.Message;
            services.Log.Append(CleanupStatusText.Text);
        }
        finally
        {
            CancelClearButton.Visibility = Visibility.Collapsed;
            services.Tasks.Complete();
            ApplyGuards();
        }
    }

    private void CancelClear_Click(object sender, RoutedEventArgs e)
    {
        CancelClearButton.IsEnabled = false;
        App.Services.Tasks.Cancel();
    }
}
