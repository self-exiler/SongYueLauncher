using System.Collections.ObjectModel;
using ComfyUiRocmLauncher.Core.Ai;
using ComfyUiRocmLauncher.GUI.Controls;
using ComfyUiRocmLauncher.GUI.Helpers;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace ComfyUiRocmLauncher.GUI.Views;

/// <summary>
/// AI 提示词编写页：配置 Skill 目录与生图/读图技能，支持文字与图像反推双模式；
/// 输出中英文成对标签（点 × 同步删除）与本轮全局批注。
/// </summary>
public sealed partial class PromptComposerPage : Page
{
    private enum StatusKind { Idle, Busy, Ok, Err }

    private readonly ObservableCollection<AiModelOption> _models = new();
    private readonly DispatcherQueue _queue;
    private readonly HashSet<string> _excludedPairIds = new(StringComparer.Ordinal);
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _modelCts;
    private ImageAttachment? _image;
    private PromptDraftView? _draft;
    private bool _closed;
    private bool _loadingSkills;

    public PromptComposerPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        ModelCombo.ItemsSource = _models;
        SkillDirBox.Text = App.Services.Settings.PromptComposer.SkillDirectory;
        InputModeOptions.SelectedIndex = 0;
        Loaded += async (_, _) =>
        {
            _closed = false;
            await InitializeAsync();
        };
        // NavigationCacheMode=Required 下切走页面会触发 Unloaded，但不能把页面永久标记为关闭
        Unloaded += (_, _) => CancelPending();
    }

    protected override void OnNavigatedFrom(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        CancelPending();
    }

    private bool IsImageMode =>
        (InputModeOptions.Items.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string) == "image";

    private void CancelPending()
    {
        _cts?.Cancel();
        _modelCts?.Cancel();
    }

    private async Task InitializeAsync()
    {
        LoadSkills();
        await LoadModelsAsync();
    }

    private void LoadSkills()
    {
        if (_closed) return;
        _loadingSkills = true;
        try
        {
            var result = App.Services.PromptComposer.ReloadSkills();
            var previousGen = (GenerationSkillCombo.SelectedItem as PromptSkillView)?.Id;
            var previousRead = (ReadSkillCombo.SelectedItem as PromptSkillView)?.Id;

            var gens = App.Services.PromptComposer.GenerationSkills;
            var reads = App.Services.PromptComposer.ReadSkills;
            GenerationSkillCombo.ItemsSource = gens;
            ReadSkillCombo.ItemsSource = reads;
            GenerationSkillCombo.SelectedItem = gens.FirstOrDefault(s => s.Id == previousGen) ?? gens.FirstOrDefault();
            ReadSkillCombo.SelectedItem = reads.FirstOrDefault(s => s.Id == previousRead) ?? reads.FirstOrDefault();

            SkillWarningText.Text = result.Warning ?? string.Empty;
            SkillWarningText.Visibility = string.IsNullOrEmpty(result.Warning) ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (Exception ex)
        {
            SetStatus($"加载技能清单失败：{ex.Message}", StatusKind.Err);
        }
        finally
        {
            _loadingSkills = false;
        }
    }

    private async Task LoadModelsAsync()
    {
        if (_closed) return;
        _modelCts?.Cancel();
        var cfg = App.Services.Settings.AiApi;
        if (!cfg.IsConfigured)
        {
            _models.Clear();
            ModelCombo.PlaceholderText = "尚未配置 API";
            SetStatus("尚未配置 AI API：请点击「API 设置」填写 BaseUrl 与 API Key。", StatusKind.Err);
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(App.Services.ShutdownToken);
        _modelCts = cts;
        _models.Clear();
        ModelCombo.IsEnabled = false;
        SetStatus("正在读取 API 模型…", StatusKind.Busy);
        try
        {
            var models = await App.Services.Ai.ListModelsAsync(cts.Token);
            if (_closed || cts.IsCancellationRequested) return;
            foreach (var m in models) _models.Add(m);
            if (_models.Count == 0)
            {
                ModelCombo.PlaceholderText = "暂无可用模型";
                SetStatus("API 未返回可用模型，请检查 API 设置。", StatusKind.Err);
                return;
            }
            ModelCombo.SelectedItem = _models.FirstOrDefault(m => m.Id == cfg.Model) ?? _models[0];
            cfg.Model = ((AiModelOption)ModelCombo.SelectedItem).Id;
            App.Services.Save();
            SetStatus($"共读取到 {_models.Count} 个模型。", StatusKind.Ok);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_closed) return;
            _models.Clear();
            ModelCombo.PlaceholderText = "模型读取失败";
            SetStatus($"模型读取失败：{ex.Message}", StatusKind.Err);
        }
        finally
        {
            if (ReferenceEquals(_modelCts, cts)) _modelCts = null;
            if (!_closed) ModelCombo.IsEnabled = true;
        }
    }

    private async void BrowseSkillDir_Click(object sender, RoutedEventArgs e)
    {
        var folder = await UiHelpers.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder)) return;
        SkillDirBox.Text = folder;
        ApplySkillDir();
    }

    private void ReloadSkills_Click(object sender, RoutedEventArgs e) => ApplySkillDir();

    private void ApplySkillDir()
    {
        App.Services.Settings.PromptComposer.SkillDirectory = SkillDirBox.Text.Trim();
        App.Services.Save();
        LoadSkills();
        var warning = App.Services.PromptComposer.CatalogWarning;
        SetStatus(warning ?? "技能清单已重新加载。", warning is null ? StatusKind.Ok : StatusKind.Err);
    }

    private void SkillCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingSkills) _excludedPairIds.Clear();
    }

    private void InputMode_SelectionChanged(object sender, RoutedEventArgs e)
    {
        var image = IsImageMode;
        ImagePanel.Visibility = image ? Visibility.Visible : Visibility.Collapsed;
        ReadSkillCombo.IsEnabled = image;
    }

    private async void PickImage_Click(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        var path = await UiHelpers.PickFileAsync(".png", ".jpg", ".jpeg", ".webp", ".bmp");
        if (string.IsNullOrWhiteSpace(path)) return;
        await LoadImageFileAsync(await StorageFile.GetFileFromPathAsync(path));
    }

    private async Task LoadImageFileAsync(StorageFile file)
    {
        try
        {
            var attachment = await ImageAttachmentService.LoadAsync(file, App.Services.ShutdownToken);
            _image = attachment;
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(attachment.Preview);
            ImagePreview.Source = source;
            SetStatus("图片已压缩并就绪。", StatusKind.Ok);
        }
        catch (OperationCanceledException) when (App.Services.ShutdownToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SetStatus("读取图片失败：" + ex.Message, StatusKind.Err);
        }
    }

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            if (e.DragUIOverride is { } ui)
            {
                ui.Caption = "导入图片用于反推";
                ui.IsCaptionVisible = true;
            }
        }
        else
        {
            e.AcceptedOperation = DataPackageOperation.None;
        }
        e.Handled = true;
    }

    private async void Page_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var items = await e.DataView.GetStorageItemsAsync();
            var file = items.OfType<StorageFile>().FirstOrDefault(IsImageFile);
            if (file is null)
            {
                SetStatus("请拖入图片文件（png / jpg / jpeg / webp / bmp）。", StatusKind.Err);
                return;
            }
            // 拖到窗口任意位置都自动切到图像反推模式
            var imageRadio = InputModeOptions.Items.OfType<RadioButton>()
                .FirstOrDefault(r => Equals(r.Tag, "image"));
            if (imageRadio is not null && !IsImageMode)
            {
                imageRadio.IsChecked = true;
                InputMode_SelectionChanged(this, new RoutedEventArgs());
            }
            await LoadImageFileAsync(file);
        }
        catch (Exception ex)
        {
            SetStatus("拖入文件加载失败：" + ex.Message, StatusKind.Err);
        }
    }

    private static bool IsImageFile(StorageFile file) =>
        file.FileType.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp";

    private void ClearImage_Click(object sender, RoutedEventArgs e)
    {
        _image = null;
        ImagePreview.Source = null;
        SetStatus("已清除图片。", StatusKind.Idle);
    }

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        if (_cts is not null)
        {
            _cts.Cancel();
            return;
        }
        if (!App.Services.PromptComposer.IsConfigured())
        {
            SetStatus("尚未配置 AI API：请点击「API 设置」。", StatusKind.Err);
            return;
        }
        var model = ModelCombo.SelectedItem as AiModelOption;
        if (model is null) { SetStatus("请先选择一个 AI 模型。", StatusKind.Err); return; }
        var genSkill = GenerationSkillCombo.SelectedItem as PromptSkillView;
        if (genSkill is null) { SetStatus("请先选择一个生图 Skill。", StatusKind.Err); return; }
        var readSkill = ReadSkillCombo.SelectedItem as PromptSkillView;
        if (IsImageMode && readSkill is null) { SetStatus("图像反推模式请先选择一个读图 Skill。", StatusKind.Err); return; }
        if (IsImageMode && _image is null) { SetStatus("请先导入一张图片。", StatusKind.Err); return; }
        if (!IsImageMode && string.IsNullOrWhiteSpace(FragmentBox.Text))
        {
            SetStatus("请输入碎片化提示词。", StatusKind.Err);
            return;
        }

        App.Services.Settings.AiApi.Model = model.Id;
        App.Services.Save();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(App.Services.ShutdownToken);
        _cts = cts;
        SetGenerating(true);
        _excludedPairIds.Clear();
        SetStatus("正在提交提示词合成请求…", StatusKind.Busy);
        try
        {
            var request = new PromptComposeRequest(
                genSkill,
                IsImageMode ? readSkill : null,
                FragmentBox.Text.Trim(),
                model.Id,
                IsImageMode ? _image!.DataUrl : null,
                SupplementBox.Text.Trim(),
                Array.Empty<string>());

            var result = await App.Services.PromptComposer.ComposeAsync(
                request,
                message => _queue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_cts, cts) && !_closed) SetStatus(message, StatusKind.Busy);
                }),
                cts.Token);

            if (_closed || !ReferenceEquals(_cts, cts)) return;
            if (result.Success && result.Draft is not null)
            {
                RenderDraft(result.Draft);
                SetStatus("生成完成。点击标签上的 × 可同步删除中英文词条。", StatusKind.Ok);
            }
            else
            {
                SetStatus(result.Error ?? "生成失败，请检查 API 与模型配置。", StatusKind.Err);
            }
        }
        catch (OperationCanceledException)
        {
            if (!_closed && ReferenceEquals(_cts, cts)) SetStatus("已取消。", StatusKind.Idle);
        }
        catch (Exception ex)
        {
            if (!_closed && ReferenceEquals(_cts, cts)) SetStatus("调用 AI API 出错：" + ex.Message, StatusKind.Err);
        }
        finally
        {
            if (ReferenceEquals(_cts, cts)) _cts = null;
            if (!_closed) SetGenerating(false);
        }
    }

    private void SetGenerating(bool busy)
    {
        GenerateButton.Content = busy ? "取消生成" : "生成提示词";
        GenerateButton.IsEnabled = true;
        ModelCombo.IsEnabled = !busy && _modelCts is null;
        GenerationSkillCombo.IsEnabled = !busy;
        ReadSkillCombo.IsEnabled = !busy && IsImageMode;
        ReloadSkillsButton.IsEnabled = !busy;
        BrowseSkillDirButton.IsEnabled = !busy;
    }

    /// <summary>同一份草稿投影到中文区与英文区；两区按 group + pairId 对齐，删除同步。</summary>
    private void RenderDraft(PromptDraftView draft)
    {
        _draft = draft;
        ChinesePanel.Children.Clear();
        EnglishPanel.Children.Clear();
        foreach (var group in draft.Groups)
        {
            ChinesePanel.Children.Add(BuildGroupHeader(group.LabelZh, group.Pairs.Count));
            ChinesePanel.Children.Add(BuildChipPanel(group, chinese: true));
            EnglishPanel.Children.Add(BuildGroupHeader(group.LabelEn, group.Pairs.Count));
            EnglishPanel.Children.Add(BuildChipPanel(group, chinese: false));
        }
        AnnotationText.Text = string.IsNullOrWhiteSpace(draft.Annotation) ? "（本轮无批注）" : draft.Annotation;
        CopyEnglishButton.IsEnabled = draft.Groups.Any(g => g.Pairs.Count > 0 && !IsNegativeGroup(g.Id));
        CopyAnnotationButton.IsEnabled = !string.IsNullOrWhiteSpace(draft.Annotation);
    }

    private static TextBlock BuildGroupHeader(string label, int count) => new()
    {
        Text = $"{label}（{count}）",
        Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
    };

    private ActionWrapPanel BuildChipPanel(PromptGroupView group, bool chinese)
    {
        var panel = new ActionWrapPanel();
        foreach (var pair in group.Pairs)
        {
            var text = chinese ? pair.Zh : pair.En;
            var chip = new Border
            {
                Style = (Style)Application.Current.Resources["GalleryCardStyle"],
                Padding = new Thickness(8, 4, 4, 4),
                CornerRadius = new CornerRadius(6),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = pair.Source == PromptPairSourceView.Inferred ? text + "（推断）" : text,
                            TextWrapping = TextWrapping.Wrap,
                            MaxWidth = 260,
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                        new Button
                        {
                            Content = "×",
                            Padding = new Thickness(4, 0, 4, 0),
                            MinWidth = 24,
                            MinHeight = 24,
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                    },
                },
            };
            var remove = (Button)((StackPanel)chip.Child).Children[1];
            AutomationProperties.SetName(remove, $"删除词条「{text}」");
            remove.Click += (_, _) => DeletePair(pair.Id);
            panel.Children.Add(chip);
        }
        return panel;
    }

    private void DeletePair(string pairId)
    {
        if (_draft is null) return;
        _excludedPairIds.Add(pairId);
        RenderDraft(_draft.WithoutPairs(new[] { pairId }));
        SetStatus("已同步删除中英文对应标签。", StatusKind.Idle);
    }

    private void ClearOutput_Click(object sender, RoutedEventArgs e)
    {
        _draft = null;
        _excludedPairIds.Clear();
        ChinesePanel.Children.Clear();
        EnglishPanel.Children.Clear();
        AnnotationText.Text = "尚未生成。";
        CopyEnglishButton.IsEnabled = false;
        CopyAnnotationButton.IsEnabled = false;
        SetStatus("已清空输出。", StatusKind.Idle);
    }

    private void CopyEnglish_Click(object sender, RoutedEventArgs e) => CopyToClipboard(_draft?.RenderEnglishPrompt(), "英文提示词");

    private void CopyAnnotation_Click(object sender, RoutedEventArgs e) => CopyToClipboard(_draft?.Annotation, "批注");

    private static void CopyToClipboard(string? text, string label)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            // 剪贴板不可用时静默忽略，避免影响主流程
        }
    }

    private void ApiSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null) return;
        Frame?.Navigate(typeof(SettingsPage), "api");
    }

    private void SetStatus(string text, StatusKind kind)
    {
        StatusText.Text = text;
        StatusDot.Fill = ThemeHelper.Brush(kind switch
        {
            StatusKind.Busy => "AccentFillColorDefaultBrush",
            StatusKind.Ok => "SystemFillColorSuccessBrush",
            StatusKind.Err => "SystemFillColorCriticalBrush",
            _ => "TextFillColorSecondaryBrush",
        }, ActualTheme);
    }

    private static bool IsNegativeGroup(string id) =>
        id.Equals("negative", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("negatives", StringComparison.OrdinalIgnoreCase);
}
