using System.Collections.ObjectModel;
using ComfyUiRocmLauncher.Core.Localization;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;
using ComfyUiRocmLauncher.GUI.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ComfyUiRocmLauncher.GUI.Views;

public sealed partial class EnvUpdatePage
{
    private readonly ObservableCollection<WheelRow> _wheelRows = new();
    private bool _wheelsLoaded;

    private sealed record WheelRow(WheelCatalogEntry Entry)
    {
        public string Name => Entry.DisplayName;
        public string Sources => string.Join('\n', Entry.Sources().Select(rule =>
        {
            var source = rule.Spec;
            if (rule.GhRepo is { } repo)
            {
                var tag = rule.Tag ?? "latest";
                source = $"{repo} @ {tag}";
                if (!string.IsNullOrWhiteSpace(rule.AssetMatch)) source += $" · {rule.AssetMatch}";
            }
            return $"{rule.Arch}: {source}";
        }));

        public override string ToString() => Localizer.T(Name);
    }

    private void SpecialWheelsOpen_Click(object sender, RoutedEventArgs e)
    {
        if (!_wheelsLoaded)
        {
            foreach (var wheel in WheelCatalog.For(Settings.EnvUpdate)) _wheelRows.Add(new WheelRow(wheel));
            _wheelsLoaded = true;
        }

        CatalogVersionText.Text = DescribeWheelCatalog();
        ShowSubpage(SpecialWheelsPanel, "作者专用轮子", "管理轮子来源，批量安装或更新所选轮子。");
        ApplyGuards();
    }

    private bool CanEditWheels => IsLoaded && SpecialWheelsPanel.Visibility == Visibility.Visible &&
        App.Services.State == LaunchState.Idle && !App.Services.ShutdownToken.IsCancellationRequested;

    private async void AddWheel_Click(object sender, RoutedEventArgs e) => await EditWheelAsync(null);

    private async void EditWheel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: WheelRow row }) await EditWheelAsync(row);
    }

    private async Task EditWheelAsync(WheelRow? row)
    {
        if (!CanEditWheels) return;
        var edited = await WheelEditorDialog.ShowAsync(XamlRoot, row?.Entry);
        if (edited is null || !CanEditWheels) return;

        var replacement = new WheelRow(edited);
        if (row is null) _wheelRows.Add(replacement);
        else
        {
            var index = _wheelRows.IndexOf(row);
            if (index < 0) return;
            var wasSelected = SpecialWheelList.SelectedItems.Contains(row);
            _wheelRows[index] = replacement;
            if (wasSelected) SpecialWheelList.SelectedItems.Add(replacement);
        }
        SaveWheelList();
    }

    private async void DeleteWheel_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditWheels || sender is not Button { DataContext: WheelRow row }) return;
        if (!await UiHelpers.ConfirmAsync(XamlRoot, "删除轮子来源",
            $"将从清单删除「{row.Entry.DisplayName}」，已安装的包不会卸载。", "删除")) return;
        if (CanEditWheels && _wheelRows.Remove(row)) SaveWheelList();
    }

    private void SaveWheelList()
    {
        Settings.EnvUpdate.SpecialWheels = _wheelRows.Select(row => row.Entry).ToList();
        App.Services.Save();
        CatalogVersionText.Text = DescribeWheelCatalog();
        ApplyGuards();
    }

    private void SelectAllWheels_Click(object sender, RoutedEventArgs e)
    {
        if (SpecialWheelList.SelectedItems.Count == _wheelRows.Count) SpecialWheelList.SelectedItems.Clear();
        else SpecialWheelList.SelectAll();
    }

    private void SpecialWheelList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) ApplyGuards();
    }

    private async void InstallSelectedWheels_Click(object sender, RoutedEventArgs e) => await RunSpecialWheelsAsync(update: false);

    private async void UpdateSelectedWheels_Click(object sender, RoutedEventArgs e) => await RunSpecialWheelsAsync(update: true);

    private async Task RunSpecialWheelsAsync(bool update)
    {
        if (!CanEditWheels || _arch is null) return;
        var selected = SpecialWheelList.SelectedItems.OfType<WheelRow>().ToHashSet();
        var entries = _wheelRows.Where(selected.Contains).Select(row => row.Entry).ToArray();
        if (entries.Length == 0) return;

        var arch = _arch.Arch;
        var label = update ? "批量更新轮子" : "批量安装轮子";
        WheelBatchStatusText.Text = string.Empty;
        await RunOpAsync(label, async () =>
        {
            var (succeeded, skipped, failed) = await WheelService.InstallSpecialWheelsAsync(
                App.Services.Tasks, Settings, arch, entries, update, Append);
            var summary = $"{label}结束：成功 {succeeded} 项，跳过 {skipped} 项，失败 {failed} 项。";
            WheelBatchStatusText.Text = summary;
            Append(summary);
        });
    }

    private void ApplySpecialWheelGuards(bool idle, bool hasUv, bool venvReady)
    {
        if (SpecialWheelsPanel.Visibility != Visibility.Visible) return;

        var selected = SpecialWheelList.SelectedItems.Count;
        var hasWheels = _wheelRows.Count > 0;
        var canRun = idle && hasUv && venvReady && _arch is not null && selected > 0;
        AddWheelButton.IsEnabled = idle;
        SpecialWheelList.IsEnabled = idle;
        SelectAllWheelsButton.IsEnabled = idle && hasWheels;
        SelectAllWheelsButton.Content = hasWheels && selected == _wheelRows.Count ? "取消全选" : "全选";
        InstallSelectedWheelsButton.IsEnabled = canRun;
        UpdateSelectedWheelsButton.IsEnabled = canRun;
        WheelEmptyText.Visibility = hasWheels ? Visibility.Collapsed : Visibility.Visible;
        WheelGuardText.Text = (idle, hasUv, venvReady, _arch) switch
        {
            (false, _, _, _) => "ComfyUI 运行中或环境任务进行时不可操作。",
            (_, false, _, _) => "未找到 uv.exe：请在「环境与更新 → 工具链」安装 uv，或检查配置中的手动路径。",
            (_, _, false, _) => "venv 未就绪，请先创建 .venv 并确认 Python 解释器路径。",
            (_, _, _, null) => "正在检测 GPU 架构…",
            _ => string.Empty,
        };
    }

    private string DescribeWheelCatalog()
    {
        if (Settings.EnvUpdate.SpecialWheels is not null) return "用户清单（保存在配置中）";
        var catalog = WheelCatalog.Instance;
        var source = catalog.FromExternalFile ? "外部文件 wheel-catalog.json（编辑后重启生效）" : "程序内置";
        var text = $"轮子清单 v{catalog.Version}（{catalog.Updated}）· 来源：{source}";
        return catalog.ExternalError is null ? text : $"{text} ⚠ 外部清单解析失败已回落内置：{catalog.ExternalError}";
    }
}
