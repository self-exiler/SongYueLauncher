using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using ComfyUiRocmLauncher.Core.Localization;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;
using ComfyUiRocmLauncher.GUI.Helpers;

namespace ComfyUiRocmLauncher.GUI.Views;

/// <summary>主页（SRS FR-1 + FR-7）：路径设置、启动控制（含 GPU 模板与导出脚本）、状态显示、快捷目录。</summary>
public sealed partial class HomePage : Page
{
    /// <summary>磁贴固定宽度：单行排布，超出可视宽度时由外层 ScrollViewer 左右滚动。</summary>
    private const double TileWidth = 264;

    private bool _syncing;
    private bool _verifying;
    private CancellationTokenSource? _quickDirsRefresh;
    private Task<string>? _versionRequest;

    public HomePage()
    {
        InitializeComponent();
        var tileStyle = (Style)Application.Current.Resources["GalleryTileButtonStyle"];
        var tileContent = (DataTemplate)FeatureTiles.Resources["FeatureTileContent"];
        foreach (var page in GalleryPageInfo.Features)
        {
            var tile = new Button { Content = page, ContentTemplate = tileContent, Style = tileStyle, Width = TileWidth };
            AutomationProperties.SetName(tile, page.Title);
            tile.Click += FeatureTile_Click;
            TileRow.Children.Add(tile);
        }
        SizeChanged += (_, e) =>
        {
            HeroContent.Padding = HomeBody.Padding = ThemeHelper.PagePadding(e.NewSize.Width);
            HeroArt.Visibility = ThemeHelper.IsCompact(e.NewSize.Width) ? Visibility.Collapsed : Visibility.Visible;
        };
        HomeTabs.SelectionChanged += (_, _) => RefreshSelectedTab();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private AppConfig Settings => App.Services.Settings;

    /// <summary>
    /// 标题栏「启动」前的草稿提交：把仍停在文本框里、尚未失焦的路径写进配置，并在解释器留空时补上默认 venv。
    /// 页面未加载（用户在其他页）时草稿已在 Unloaded 里提交过，不再重复回写，避免用过期文本覆盖配置。
    /// </summary>
    internal void CommitLaunchDrafts()
    {
        if (!IsLoaded) return;
        CommitPathDrafts(ensureDefaultPython: true);
    }

    private void CommitPathDrafts(bool ensureDefaultPython)
    {
        CommitProjectDirectory();
        if (ensureDefaultPython && string.IsNullOrWhiteSpace(PythonBox.Text))
            PythonBox.Text = VenvService.VenvPython(Settings.ComfyUiDir);
        CommitPython();
    }

    /// <summary>单行磁贴横向滚动：滚轮默认只滚纵向，这里把增量转给横向偏移；整行放得下时不拦截页面滚动。</summary>
    private void FeatureTiles_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (FeatureTiles.ScrollableWidth <= 0) return;
        var delta = e.GetCurrentPoint(FeatureTiles).Properties.MouseWheelDelta;
        if (delta == 0) return;
        FeatureTiles.ChangeView(FeatureTiles.HorizontalOffset - delta, null, null);
        e.Handled = true;
    }

    private void FeatureTile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Content: GalleryPageInfo page } && App.Window is MainWindow window)
            window.NavigateTo(page);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _syncing = true;
        try
        {
            ComfyDirBox.Text = Settings.ComfyUiDir;
            if (string.IsNullOrWhiteSpace(Settings.PythonExe) && !string.IsNullOrWhiteSpace(Settings.ComfyUiDir))
                VenvService.UseInterpreter(Settings, VenvService.VenvPython(Settings.ComfyUiDir));
            PythonBox.Text = Settings.PythonExe;
        }
        finally { _syncing = false; }

        App.Services.StateChanged += OnStateChanged;
        App.Services.BeforeFlushSave += CommitPendingPaths;
        RefreshState();
        RefreshSelectedTab();
    }

    private void RefreshSelectedTab()
    {
        if (!IsLoaded || App.Services.ShutdownToken.IsCancellationRequested) return;
        var tab = HomeTabs.SelectedItem ?? PathsTab;
        if (tab == PathsTab) _ = RefreshUvAsync();
        else if (tab == LaunchTab)
        {
            if (TemplateCombo.ItemsSource is null) RefreshTemplates();
            _ = RefreshGpuAsync();
        }
        else if (tab == StatusTab)
        {
            _ = RefreshVersionAsync();
            _ = RefreshGpuAsync();
        }
        else if (tab == FoldersTab)
        {
            // base-directory 也可在启动参数页编辑；每次进入重新解析生效目录。
            RefreshBaseDirCard();
            _ = RefreshQuickDirsAsync();
        }
    }

    private async Task RefreshUvAsync()
    {
        var path = Settings.UvExe;
        var token = App.Services.ShutdownToken;
        try
        {
            var uv = await Task.Run(() => ToolLocator.FindUv(new AppConfig { UvExe = path }), token);
            if (!IsLoaded || token.IsCancellationRequested || path != Settings.UvExe) return;

            var manual = !string.IsNullOrWhiteSpace(path);
            UvStatusText.Text = Localizer.T(uv is not null
                ? $"{(manual ? "已手动指定" : "已自动发现")} {uv}"
                : manual ? $"手动路径无效：{path}"
                    : "未找到，请在环境变量中安装 uv 或稍后手动指定（winget install astral-sh.uv）");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task RefreshGpuAsync()
    {
        var token = App.Services.ShutdownToken;
        try
        {
            var (name, arch) = await App.Services.DetectGpuAsync();
            if (!IsLoaded || token.IsCancellationRequested) return;

            GpuText.Text = Localizer.T(name);
            _detectedTemplateId = arch.TemplateId;
            // 等待检测时用户仍可手动选择；只在尚无选择时套用检测结果。
            if (HomeTabs.SelectedItem == LaunchTab && SelectedTemplate is null)
                TemplateCombo.SelectedItem = Catalog.BuiltinTemplates.FirstOrDefault(t => t.Id == _detectedTemplateId);
            RefreshTemplateActions();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task RefreshVersionAsync()
    {
        var directory = Settings.ComfyUiDir;
        var gitExe = Settings.GitExe;
        var token = App.Services.ShutdownToken;
        VersionHashText.Text = Localizer.T("检查中…");
        try
        {
            var request = _versionRequest = App.Services.RefreshVersionAsync(directory, gitExe);
            var version = await request;
            if (ReferenceEquals(_versionRequest, request) && IsLoaded && !token.IsCancellationRequested &&
                directory == Settings.ComfyUiDir && gitExe == Settings.GitExe)
                VersionHashText.Text = version;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        CommitPendingPaths();
        App.Services.BeforeFlushSave -= CommitPendingPaths;
        App.Services.StateChanged -= OnStateChanged;
        _quickDirsRefresh?.Cancel();
        _versionRequest = null;
    }

    private void OnStateChanged(LaunchState state) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!IsLoaded || App.Services.ShutdownToken.IsCancellationRequested) return;
        if (state == LaunchState.Idle && !PythonPathCard.IsEnabled)
            PythonBox.Text = Settings.PythonExe;
        RefreshState();
        if (state == LaunchState.Idle && HomeTabs.SelectedItem == StatusTab) _ = RefreshVersionAsync();
    });

    private void RefreshState()
    {
        var state = App.Services.State;
        RunStateText.Text = LaunchStates.Text(state);
        RefreshTemplateActions();
        ComfyPathCard.IsEnabled = state == LaunchState.Idle;
        PythonPathCard.IsEnabled = state == LaunchState.Idle;
        BaseDirCard.IsEnabled = state == LaunchState.Idle;
        // 状态点配色：强调状态取状态色，空闲用次级前景（disabled 刷子语义上是「控件禁用」）
        RunStateDot.Style = ThemeHelper.StateDotStyle(state);
    }

    /// <summary>FR-1.4：快捷目录按生效路径解析（base-directory / 各 *-directory 参数改写后指向外置数据根）；目录不存在时对应按钮禁用。</summary>
    private async Task RefreshQuickDirsAsync()
    {
        _quickDirsRefresh?.Cancel();
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(App.Services.ShutdownToken);
        _quickDirsRefresh = refresh;
        var token = refresh.Token;
        var buttons = new[] { QdOutput, QdModels, QdWorkflow, QdCustomNodes, QdInput };
        var paths = new string?[buttons.Length];
        try
        {
            for (var i = 0; i < buttons.Length; i++)
            {
                var button = buttons[i];
                button.IsEnabled = false;
                try
                {
                    paths[i] = ComfyDirResolver.Resolve(Settings, (string)button.Tag);
                    ToolTipService.SetToolTip(button, paths[i]);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
                {
                    ToolTipService.SetToolTip(button, Localizer.T("路径格式无效"));
                }
            }

            // 合并连续编辑，避免逐键探测网盘或其他慢目录。
            await Task.Delay(150, token);
            var exists = await Task.Run(() =>
            {
                var results = new bool[paths.Length];
                for (var i = 0; i < paths.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    results[i] = Directory.Exists(paths[i]);
                }
                return results;
            }, token);

            if (!IsLoaded || token.IsCancellationRequested) return;
            for (var i = 0; i < buttons.Length; i++) buttons[i].IsEnabled = exists[i];
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_quickDirsRefresh, refresh)) _quickDirsRefresh = null;
        }
    }

    /// <summary>页面卸载或应用立即落盘前，提交仍停留在文本框里的路径草稿。</summary>
    private void CommitPendingPaths()
    {
        if (_syncing || App.Services.State != LaunchState.Idle) return;
        try
        {
            CommitPathDrafts(ensureDefaultPython: false);
        }
        catch (Exception ex)
        {
            // 提交钩子不能阻断窗口关闭或配置落盘；错误仍进入统一日志。
            App.Services.Log.Append("[错误] " + ex.Message);
        }
    }

    private void ComfyDirBox_LostFocus(object sender, RoutedEventArgs e) => CommitProjectDirectory();

    private void PythonBox_LostFocus(object sender, RoutedEventArgs e) => CommitPython();

    private void CommitProjectDirectory()
    {
        if (_syncing) return;
        var directory = ComfyDirBox.Text.Trim();
        if (directory == Settings.ComfyUiDir) return;
        // 以文本框草稿判断解释器是否仍由项目目录管理；否则关闭/卸载时提交目录会覆盖尚未失焦的自定义解释器。
        var draftedPython = PythonBox.Text.Trim();
        var useDefaultPython = string.IsNullOrWhiteSpace(draftedPython) ||
            VenvService.IsProjectPython(Settings.ComfyUiDir, draftedPython);
        Settings.ComfyUiDir = directory;
        if (useDefaultPython)
        {
            PythonBox.Text = directory.Length == 0 ? string.Empty : VenvService.VenvPython(directory);
            VenvService.UseInterpreter(Settings, PythonBox.Text);
        }
        App.Services.Save();
        if (TemplatePreview.IsExpanded) PopulateTemplatePreview();
    }

    private void CommitPython()
    {
        if (_syncing) return;
        var python = PythonBox.Text.Trim();
        if (python == Settings.PythonExe) return;
        VenvService.UseInterpreter(Settings, python);
        App.Services.Save();
        if (TemplatePreview.IsExpanded) PopulateTemplatePreview();
    }

    private async void BrowseComfyDir_Click(object sender, RoutedEventArgs e)
    {
        var path = await UiHelpers.PickFolderAsync();
        if (path is null || !IsLoaded || App.Services.State != LaunchState.Idle) return;
        ComfyDirBox.Text = path;
        CommitProjectDirectory();
    }

    private async void BrowsePython_Click(object sender, RoutedEventArgs e)
    {
        var path = await UiHelpers.PickFileAsync(".exe");
        if (path is null || !IsLoaded || App.Services.State != LaunchState.Idle) return;
        PythonBox.Text = path;
        CommitPython();
    }

    private async void VerifyPython_Click(object sender, RoutedEventArgs e)
    {
        if (_verifying || App.Services.ShutdownToken.IsCancellationRequested) return;
        var pythonExe = Settings.PythonExe;
        bool IsCurrent() => IsLoaded && !App.Services.ShutdownToken.IsCancellationRequested
            && string.Equals(pythonExe, Settings.PythonExe, StringComparison.OrdinalIgnoreCase);
        if (!File.Exists(pythonExe))
        {
            PythonVerifyText.Text = "× 文件不存在";
            return;
        }

        PythonVerifyText.Text = "验证中…";
        _verifying = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(App.Services.ShutdownToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var captured = new List<string>();
            // 工作目录无效（如 ComfyUI 目录未填/已删）时退回当前目录，避免 Process.Start 抛异常
            var workDir = PathHelpers.ExistingDirOrCurrent(Settings.ComfyUiDir);
            var code = await ProcessService.RunCommandAsync(
                pythonExe, "--version", workDir,
                line => { if (captured.Count < 10) captured.Add(line); }, timeout.Token);

            if (!IsCurrent()) return;
            PythonVerifyText.Text = code == 0
                ? "✓ " + string.Join(' ', captured).Trim()
                : "× 执行失败（退出码 " + code + "）";
        }
        catch (Exception ex)
        {
            if (IsCurrent()) PythonVerifyText.Text = "× 执行失败：" + ex.Message;
        }
        finally { _verifying = false; }
    }

    private void QuickDir_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string relative) return;
        try { UiHelpers.OpenFolder(ComfyDirResolver.Resolve(Settings, relative)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            App.Services.Log.Append($"[启动器] 打开目录失败：{ex.Message}");
        }
    }

    // ---------- 目录外置（FR-1.5，纯启动参数） ----------

    private const string BaseDirArg = "base-directory";

    private void BaseDirBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;
        var value = BaseDirBox.Text.Trim().Trim('"');
        if (value.Length == 0)
        {
            // 清空文本框不算「清除」：值留空但开关保持，真正移除参数走「清除」按钮
            Settings.Args.SetValue(BaseDirArg, string.Empty);
        }
        else
        {
            Settings.Args.Enable(BaseDirArg, true);
            Settings.Args.SetValue(BaseDirArg, value);
        }
        App.Services.Save();
        RefreshBaseDirCard(syncText: false);
        _ = RefreshQuickDirsAsync();
    }

    private async void BrowseBaseDir_Click(object sender, RoutedEventArgs e)
    {
        var path = await UiHelpers.PickFolderAsync();
        if (path is not null && IsLoaded && App.Services.State == LaunchState.Idle) BaseDirBox.Text = path;
    }

    private void ClearBaseDir_Click(object sender, RoutedEventArgs e)
    {
        Settings.Args.Enable(BaseDirArg, false);
        Settings.Args.SetValue(BaseDirArg, string.Empty);
        App.Services.Save();
        RefreshBaseDirCard();
        _ = RefreshQuickDirsAsync();
    }

    /// <summary>回显 base-directory 参数状态与生效推导；只读参数，不做任何文件系统操作。</summary>
    private void RefreshBaseDirCard(bool syncText = true)
    {
        var arg = Settings.Args;
        var value = arg.Value(BaseDirArg).Trim().Trim('"');
        if (syncText)
        {
            var previous = _syncing;
            _syncing = true;
            try { BaseDirBox.Text = value; }
            finally { _syncing = previous; }
        }

        if (!arg.IsEnabled(BaseDirArg) || value.Length == 0)
        {
            BaseDirStatusText.Text = "未启用：ComfyUI 使用整合包内的 models / input / output / temp 目录。";
            return;
        }

        var warning = string.Empty;
        try
        {
            var full = NormPath(value);
            if (!Path.IsPathRooted(value))
                warning = "；相对路径按 ComfyUI 目录解析";
            else if (!string.IsNullOrWhiteSpace(Settings.ComfyUiDir) &&
                     full.StartsWith(NormPath(Settings.ComfyUiDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                warning = "；警告：该目录位于整合包内，删除整合包时数据仍会丢失";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            warning = "；路径格式无效，ComfyUI 可能启动失败";
        }

        BaseDirStatusText.Text =
            $"已启用：模型/输入/输出/临时目录按 {value} 解析（其下 models、output 等子目录）{warning}";
    }

    private static string NormPath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    // ---------- GPU 架构模板（原配置管理页，SRS FR-7） ----------

    private static TemplateCatalog Catalog => TemplateCatalog.Instance;

    private GpuTemplate? SelectedTemplate => TemplateCombo.SelectedItem as GpuTemplate;

    private string? _detectedTemplateId;

    private void RefreshTemplates(GpuTemplate? select = null)
    {
        var list = Catalog.AllTemplates(Settings);
        var keep = select ?? SelectedTemplate;
        TemplateCombo.ItemsSource = list;
        TemplateCombo.SelectedItem = keep is not null && list.Contains(keep) ? keep
            : Catalog.BuiltinTemplates.FirstOrDefault(t => t.Id == _detectedTemplateId);
        RefreshTemplateActions();
    }

    private void RefreshTemplateActions()
    {
        var idle = App.Services.State == LaunchState.Idle;
        var tpl = SelectedTemplate;
        TemplateCombo.IsEnabled = SaveAsButton.IsEnabled = idle;
        ApplyButton.IsEnabled = idle && tpl is not null;
        UpdateTemplateButton.Visibility = DeleteButton.Visibility = tpl?.IsCustom == true ? Visibility.Visible : Visibility.Collapsed;
        UpdateTemplateButton.IsEnabled = DeleteButton.IsEnabled = idle && tpl?.IsCustom == true;
        TemplatePreview.Visibility = tpl is null ? Visibility.Collapsed : Visibility.Visible;
        TemplatePreview.Header = Localizer.T(tpl?.IsCustom == true ? "预览自定义模板" :
            tpl is not null && tpl.Id == _detectedTemplateId ? "预览内置模板（匹配本机 GPU）" : "预览内置模板");
    }

    private void TemplateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RefreshTemplateActions();
        SetTemplateStatus(string.Empty);
        if (TemplatePreview.IsExpanded) PopulateTemplatePreview();
    }

    private void TemplatePreview_Expanding(Expander sender, ExpanderExpandingEventArgs args) => PopulateTemplatePreview();

    private void PopulateTemplatePreview()
    {
        if (SelectedTemplate is not { } tpl) return;
        var (env, args) = Catalog.Preview(tpl, Settings);
        var tokens = ArgsPreviewFormatter.Format(args, CliArgsCatalog.Instance, null);
        PreviewArgs.Text = tokens.Count == 0 ? Localizer.T("无") : string.Join(' ', tokens.Select(t => t.Text));
        PreviewEnv.Text = env.Count == 0 ? Localizer.T("无") : string.Join(Environment.NewLine,
            env.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(kv => $"{kv.Key}={kv.Value}"));
    }

    private void SetTemplateStatus(string message)
    {
        TemplateStatusText.Text = Localizer.T(message);
        TemplateStatusText.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedTemplate is not { } tpl) return;
        if (App.Services.State != LaunchState.Idle) return;

        // 应用模板会整体替换环境变量与启动参数：这是不可撤销的面状修改，必须先确认
        var ok = await UiHelpers.ConfirmAsync(
            XamlRoot,
            "应用 GPU 架构模板",
            $"将用「{tpl.Title}」替换全部自定义环境变量和结构化启动参数。手填的额外参数会保留。",
            "应用模板");
        if (ok) ApplyTemplate(tpl);
    }

    private void ApplyTemplate(GpuTemplate tpl)
    {
        if (!IsLoaded || App.Services.ShutdownToken.IsCancellationRequested || App.Services.State != LaunchState.Idle) return;
        Catalog.ApplyTo(tpl, Settings);
        App.Services.Save();
        SetTemplateStatus($"已应用「{tpl.Title}」：环境变量与启动参数已整体替换");
    }

    private async void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (App.Services.State != LaunchState.Idle) return;

        var nameBox = new TextBox { Header = "模板名称", PlaceholderText = "例如：我的 RDNA3 调优" };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ThemeHelper.RequestedTheme,
            Title = "另存为自定义模板",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = "把当前的环境变量与启动参数保存为可复用的自定义模板。",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    nameBox,
                },
            },
            PrimaryButtonText = "保存",
            IsPrimaryButtonEnabled = false,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        nameBox.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(nameBox.Text);
        try { if (await dialog.ShowAsync() != ContentDialogResult.Primary) return; }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            if (IsLoaded && !App.Services.ShutdownToken.IsCancellationRequested)
                SetTemplateStatus("无法打开模板保存对话框：" + ex.Message);
            return;
        }
        if (!IsLoaded || App.Services.ShutdownToken.IsCancellationRequested || App.Services.State != LaunchState.Idle) return;

        var title = nameBox.Text.Trim();
        var id = TemplateCatalog.CaptureId(title, Settings);
        var template = Catalog.CaptureAsTemplate(Settings, title, id);
        Settings.CustomTemplates.Add(template);
        App.Services.Save();
        RefreshTemplates(template);
        SetTemplateStatus($"已保存自定义模板「{title}」");
    }

    private async void UpdateTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (App.Services.State != LaunchState.Idle || SelectedTemplate is not { IsCustom: true } tpl) return;
        if (!await UiHelpers.ConfirmAsync(XamlRoot, "更新模板",
            $"用当前的自定义环境变量和结构化启动参数覆盖模板「{tpl.Title}」？", "更新")) return;
        if (!IsLoaded || App.Services.ShutdownToken.IsCancellationRequested || App.Services.State != LaunchState.Idle
            || SelectedTemplate != tpl || !Catalog.TryUpdateCustomTemplate(Settings, tpl)) return;

        App.Services.Save();
        if (TemplatePreview.IsExpanded) PopulateTemplatePreview();
        SetTemplateStatus($"已更新自定义模板「{tpl.Title}」");
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedTemplate is { IsCustom: true } tpl) await DeleteTemplateAsync(tpl);
    }

    private async Task DeleteTemplateAsync(GpuTemplate tpl)
    {
        if (!await UiHelpers.ConfirmAsync(XamlRoot, "删除自定义模板",
            $"确定删除「{tpl.Title}」？该操作不影响已应用的环境变量与参数。", "删除")) return;
        if (!IsLoaded || App.Services.State != LaunchState.Idle || App.Services.ShutdownToken.IsCancellationRequested) return;
        Settings.CustomTemplates.Remove(tpl);
        App.Services.Save();
        RefreshTemplates();
        SetTemplateStatus("已删除自定义模板");
    }

    // ---------- 导出启动脚本 ----------

    private async void ExportPs1_Click(object sender, RoutedEventArgs e)
    {
        if (App.Services.ShutdownToken.IsCancellationRequested) return;
        try
        {
            var script = Ps1ScriptBuilder.Build(Settings, DateTime.Now);
            var picker = new Windows.Storage.Pickers.FileSavePicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                SuggestedFileName = Ps1ScriptBuilder.SuggestedFileName,
            };
            picker.FileTypeChoices.Add("PowerShell 脚本", new List<string> { ".ps1" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSaveFileAsync();
            if (file is null || !IsLoaded || App.Services.ShutdownToken.IsCancellationRequested) return;

            // 必须带 BOM：Windows PowerShell 5.1 读无 BOM 文件时按 ANSI 解码，中文注释与警告会乱码
            File.WriteAllText(file.Path, script, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            ExportStatusText.Text = $"已导出：{file.Path}（右键「使用 PowerShell 运行」即可启动）";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            if (IsLoaded && !App.Services.ShutdownToken.IsCancellationRequested)
                ExportStatusText.Text = $"导出失败：{ex.Message}";
        }
    }
}
