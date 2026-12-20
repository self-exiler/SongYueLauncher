using System.Collections.ObjectModel;
using ComfyUiRocmLauncher.Core.Ai;
using ComfyUiRocmLauncher.GUI.Helpers;
using ComfyUiRocmLauncher.GUI.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ComfyUiRocmLauncher.GUI.Views;

/// <summary>
/// AI 智能分析窗口内容（SRS FR-5.6~5.13）：模型选择、问题日志、分析回答与状态行。
/// 左栏为指纹归并后的分组视图（FR-5.11，替代旧可编辑预览框）；发送 / 取消 / 复制 / 重新抓取全部内聚在本控件；
/// 正文增量进回答区，工具/思考状态只进底部状态栏。由 <see cref="AiAnalysisWindow"/> 承载，关闭走标题栏 X。
/// </summary>
public sealed partial class AiAnalysisDialog : UserControl
{
    private enum StatusKind { Idle, Busy, Ok, Err }

    private readonly ComfyUiAiService _client;
    private readonly ObservableCollection<AiModelOption> _models = new();
    private readonly DispatcherQueue _queue;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _modelCts;
    private AiApiSettingsDialog? _settingsDialog;
    private bool _closed;
    private bool _answering;
    private bool _streaming;
    private bool _deltaQueued;
    private string _lastAnswer = string.Empty;
    private readonly System.Text.StringBuilder _answerChunks = new();
    private ErrorLogExtraction _extraction = new([], 0, false);

    /// <summary>分组卡与「发送」复选框的对应关系（勾选集即发送给模型的材料集）。</summary>
    private readonly List<(ErrorGroupView Group, CheckBox Send)> _groupChecks = [];

    public AiAnalysisDialog()
    {
        InitializeComponent();
        SizeChanged += (_, e) => AnalysisLayout.Padding = ThemeHelper.PagePadding(e.NewSize.Width);
        _client = App.Services.Ai;
        _queue = DispatcherQueue.GetForCurrentThread();
        ModelCombo.ItemsSource = _models;
        AnswerMarkdown.Text = "配置 API 并选择模型后点击「发送分析」。";
        Loaded += async (_, _) => await LoadModelsAsync();
        Unloaded += (_, _) => CancelPendingRequests();
    }

    /// <summary>宿主关闭时一起取消分析、模型列表与连接测试；请求各自在 finally 释放令牌源。</summary>
    internal void CancelPendingRequests()
    {
        if (_closed) return;
        _closed = true;
        _cts?.Cancel();
        _modelCts?.Cancel();
        _settingsDialog?.Close();
    }

    /// <summary>抓取到的错误材料以分组卡片形式填入左栏（FR-5.11）；每卡带「发送」勾选，默认解释器/error 勾选、warning 不勾。</summary>
    public void SeedErrorPreview(ErrorLogExtraction extraction)
    {
        _extraction = extraction;
        _groupChecks.Clear();
        GroupPanel.Children.Clear();
        GroupHintText.Visibility = Visibility.Collapsed;

        if (extraction.Groups.Count == 0)
        {
            GroupHintText.Text = "未在当前日志缓冲区中识别到 error 级日志、Python 报错或 warning。";
            GroupHintText.Visibility = Visibility.Visible;
            UpdateSummary();
            return;
        }
        if (extraction.Truncated)
        {
            GroupHintText.Text = $"部分分组因长度预算被丢弃（{extraction.DroppedBlockCount} 组）；超长 Traceback 已截断保留，同类重复已归并计数。";
            GroupHintText.Visibility = Visibility.Visible;
        }

        foreach (var group in extraction.Groups)
        {
            var (card, send) = BuildGroupCard(group);
            _groupChecks.Add((group, send));
            GroupPanel.Children.Add(card);
        }
        UpdateSummary();
    }

    /// <summary>KPI 行：三类计数 + 当前勾选态。</summary>
    private void UpdateSummary()
    {
        var selected = _groupChecks.Count(p => p.Send.IsChecked == true);
        var total = _groupChecks.Count;
        ErrorSummaryText.Text = total == 0
            ? _extraction.ToSummaryText()
            : $"{_extraction.ToSummaryText()}；已勾选 {selected}/{total} 组";
    }

    /// <summary>宿主重新从日志缓冲抓取错误。</summary>
    public event EventHandler? RecaptureRequested;

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        if (_answering)
        {
            _cts?.Cancel();
            return;
        }
        if (_modelCts is not null || _settingsDialog is not null) return;

        if (!AiApiOptionsFactory.IsConfigured(App.Services.Settings))
        {
            SetStatus("尚未配置 AI API，请先点击「API 设置」填写地址与 API Key。", StatusKind.Err);
            return;
        }

        var model = ModelCombo.SelectedItem as AiModelOption;
        if (model is null)
        {
            SetStatus("请先选择一个 AI 模型。", StatusKind.Err);
            return;
        }
        if (_extraction.Groups.Count == 0)
        {
            SetStatus("没有可发送的错误材料，请先在日志中制造一次报错或点击「重新抓取」。", StatusKind.Err);
            return;
        }

        // 只把勾选的分组组装进提示词（FR-5.11）
        var selected = _groupChecks
            .Where(p => p.Send.IsChecked == true)
            .Select(p => p.Group)
            .ToList();
        if (selected.Count == 0)
        {
            SetStatus("未勾选任何错误组：请至少勾选一组，或点击「重新抓取」恢复默认勾选。", StatusKind.Err);
            return;
        }

        App.Services.Settings.AiApi.Model = model.Id;
        App.Services.Save();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(App.Services.ShutdownToken);
        lock (_answerChunks)
        {
            _cts = cts;
            _answerChunks.Clear();
            _deltaQueued = false;
        }
        SetAnswerText(string.Empty);
        _lastAnswer = string.Empty;
        _streaming = false;
        SetAnswering(true);
        SetStatus($"已提交 {selected.Count} 组给 {model.Id}，正在等待模型回应…", StatusKind.Busy);

        try
        {
            // 故意不 ConfigureAwait(false)：WinUI 3 在 UI 线程装了 DispatcherQueueSynchronizationContext，
            // 恢复点回到 UI 线程，后面就能直接改控件。后台线程的回调（OnDelta/OnStatus）仍自己 Enqueue。
            await RunAnalysisAsync(_extraction with { Groups = selected }, model.Id, cts);
        }
        finally
        {
            lock (_answerChunks)
            {
                if (ReferenceEquals(_cts, cts)) _cts = null;
            }
            if (!_closed) SetAnswering(false);
            else _answering = false;
        }
    }

    private async Task RunAnalysisAsync(ErrorLogExtraction extraction, string modelId, CancellationTokenSource cts)
    {
        var cancellationToken = cts.Token;
        try
        {
            var answer = await _client.AskAsync(
                extraction,
                modelId,
                App.Services.Settings.ComfyUiDir,
                App.Services.Settings.PythonExe,
                chunk => OnDelta(chunk, cts),
                message => OnStatus(message, cts),
                cancellationToken);

            if (!IsCurrentAnalysis(cts)) return;
            if (cancellationToken.IsCancellationRequested)
            {
                ShowCancelledWithPartial();
            }
            else
            {
                SetAnswerText(answer.Text);
                _lastAnswer = answer.Text;
                SetStatus(answer.Success
                    ? "分析完成，可点击「复制回答」保存。"
                    : "分析失败，请检查 API 地址 / Key / 模型配置或更换模型后重试。",
                    answer.Success ? StatusKind.Ok : StatusKind.Err);
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentAnalysis(cts)) ShowCancelledWithPartial();
        }
        catch (Exception ex)
        {
            if (!IsCurrentAnalysis(cts)) return;
            _lastAnswer = PartialAnswer();
            SetAnswerText(_lastAnswer.Length > 0 ? _lastAnswer + "\n\n" + ex.Message : ex.Message);
            SetStatus("调用 AI API 出错。", StatusKind.Err);
        }
    }

    private bool IsCurrentAnalysis(CancellationTokenSource cts) => !_closed && ReferenceEquals(_cts, cts);

    private string PartialAnswer()
    {
        lock (_answerChunks) return _answerChunks.ToString();
    }

    private void SetAnswerText(string text) => AnswerMarkdown.Text = text;

    /// <summary>取消时保留已流式显示的半截回答，只追加取消标记（tmp#16），不再整段覆盖。</summary>
    private void ShowCancelledWithPartial()
    {
        var partial = PartialAnswer();
        _lastAnswer = partial;
        SetAnswerText(partial.Length > 0 ? partial + "\n\n（已取消本次分析）" : "已取消本次分析。");
        SetStatus("已取消。", StatusKind.Err);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_lastAnswer.Length == 0) return;
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(_lastAnswer);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            SetStatus("已复制回答到剪贴板。", StatusKind.Ok);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            SetStatus("复制失败：" + ex.Message, StatusKind.Err);
        }
    }

    private void OnDelta(string chunk, CancellationTokenSource cts)
    {
        // 先在回调线程累计，取消/完成不依赖 UI 队列是否已冲刷；每次最多排一个渲染回调。
        lock (_answerChunks)
        {
            if (!ReferenceEquals(_cts, cts)) return;
            _answerChunks.Append(chunk);
            if (_deltaQueued) return;
            _deltaQueued = true;
        }
        if (_queue.TryEnqueue(() =>
        {
            if (!IsCurrentAnalysis(cts) || !_answering) return;
            string text;
            lock (_answerChunks)
            {
                _deltaQueued = false;
                text = _answerChunks.ToString();
            }
            _streaming = true;
            SetAnswerText(text);
            _lastAnswer = text;
            AnswerScroll.ChangeView(null, double.MaxValue, null);
        })) return;
        lock (_answerChunks)
        {
            if (ReferenceEquals(_cts, cts)) _deltaQueued = false;
        }
    }

    private void OnStatus(string message, CancellationTokenSource cts)
    {
        // 进度提示只进底部状态栏——写进回答区会覆盖已流式出现的正文，看起来像永远卡「处理中」
        _queue.TryEnqueue(() =>
        {
            if (IsCurrentAnalysis(cts) && _answering && !_streaming) SetStatus(message, StatusKind.Busy);
        });
    }

    private void SetAnswering(bool answering)
    {
        _answering = answering;
        ModelCombo.IsEnabled = !answering && _modelCts is null;
        ApiSettingsButton.IsEnabled = !answering && _settingsDialog is null;
        RecaptureButton.IsEnabled = !answering;
        SendButton.IsEnabled = answering || (_modelCts is null && _settingsDialog is null);
        SendButtonText.Text = answering ? "取消分析" : "发送分析";
        CopyButton.IsEnabled = !answering && _lastAnswer.Length > 0;
    }

    private void SetStatus(string text, StatusKind kind)
    {
        StatusText.Text = text;
        StatusDot.Style = (Style)Application.Current.Resources[kind switch
        {
            StatusKind.Busy => "GalleryBusyDotStyle",
            StatusKind.Ok => "GallerySuccessDotStyle",
            StatusKind.Err => "GalleryCriticalDotStyle",
            // 空闲用次级前景：disabled 刷子语义上是「控件禁用」
            _ => "GalleryIdleDotStyle",
        }];
    }

    /// <summary>模型卡按钮改为 API 配置页入口（FR-5.13）；保存成功后自动刷新模型下拉。</summary>
    private async void ApiSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || _answering || _settingsDialog is not null) return;
        var wasLoading = _modelCts is not null;
        _modelCts?.Cancel();
        var dialog = new AiApiSettingsDialog(XamlRoot);
        _settingsDialog = dialog;
        SetAnswering(false);
        try { await dialog.ShowAsync(); }
        catch (Exception ex)
        {
            if (!_closed) SetStatus("无法打开 API 设置：" + ex.Message, StatusKind.Err);
        }
        finally
        {
            if (ReferenceEquals(_settingsDialog, dialog)) _settingsDialog = null;
            if (!_closed) SetAnswering(false);
        }
        if (!_closed && (dialog.Saved || wasLoading)) await LoadModelsAsync();
    }

    private async Task LoadModelsAsync()
    {
        if (_closed || _answering) return;
        _modelCts?.Cancel();
        _modelCts = null;
        var cfg = App.Services.Settings.AiApi;
        if (!AiApiOptionsFactory.IsConfigured(App.Services.Settings))
        {
            _models.Clear();
            ModelCombo.PlaceholderText = "尚未配置 API";
            SetStatus("尚未配置 AI API：请点击「API 设置」填写 BaseUrl 与 API Key。", StatusKind.Err);
            SetAnswering(false);
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(App.Services.ShutdownToken);
        _modelCts = cts;
        _models.Clear();
        ModelCombo.IsEnabled = false;
        SendButton.IsEnabled = false;
        SetStatus("正在读取 API 模型…", StatusKind.Busy);
        try
        {
            var models = await _client.ListModelsAsync(cts.Token);
            if (_closed || cts.IsCancellationRequested || !ReferenceEquals(_modelCts, cts)) return;
            foreach (var m in models) _models.Add(m);
            if (_models.Count == 0)
            {
                SetStatus("API 未返回可用模型：请确认该 Key 有模型权限，或点击「API 设置」测试连接。", StatusKind.Err);
                ModelCombo.PlaceholderText = "暂无可用模型";
                return;
            }

            // 上次选中的模型优先；模型 id 落盘供下次打开还原（FR-5.8）
            var preferred = _models.FirstOrDefault(m => string.Equals(m.Id, cfg.Model, StringComparison.Ordinal));
            ModelCombo.SelectedItem = preferred ?? _models[0];
            cfg.Model = ((AiModelOption)ModelCombo.SelectedItem).Id;
            App.Services.Save();
            SetStatus($"共读取到 {_models.Count} 个模型。", StatusKind.Ok);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_closed || !ReferenceEquals(_modelCts, cts)) return;
            _models.Clear();
            ModelCombo.PlaceholderText = "模型读取失败";
            var reason = ex is OperationCanceledException ? "读取模型超时（API 无响应）" : ex.Message;
            SetStatus($"模型读取失败：{reason}", StatusKind.Err);
        }
        finally
        {
            if (ReferenceEquals(_modelCts, cts))
            {
                _modelCts = null;
                if (!_closed) SetAnswering(_answering);
            }
        }
    }

    private void Recapture_Click(object sender, RoutedEventArgs e) => RecaptureRequested?.Invoke(this, EventArgs.Empty);

    // ---------- 分组卡片（FR-5.11） ----------

    /// <summary>分组可展开查看原文；发送勾选独立于展开状态，始终可操作。</summary>
    private (Grid Card, CheckBox Send) BuildGroupCard(ErrorGroupView group)
    {
        var (label, brushKey) = group.Kind switch
        {
            ErrorGroupKind.PythonInterpreter => ("解释器", "SystemFillColorCriticalBrush"),
            ErrorGroupKind.Error => ("ERROR", "SystemFillColorCriticalBrush"),
            _ => ("WARN", "SystemFillColorCautionBrush"),
        };

        var send = new CheckBox
        {
            IsChecked = group.Kind != ErrorGroupKind.Warning,
            MinWidth = 0, VerticalAlignment = VerticalAlignment.Top,
        };
        // 复选框只有 ToolTip 时读屏读不到用途与对象，补自动化名称
        AutomationProperties.SetName(send, $"发送分组「{group.Title}」给 AI");
        ToolTipService.SetToolTip(send, "勾选后该组材料将包含在发送给 AI 的提问中");
        send.Checked += (_, _) => UpdateSummary();
        send.Unchecked += (_, _) => UpdateSummary();

        var header = new StackPanel { Spacing = 4 };
        header.Children.Add(new TextBlock { Text = label, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = ThemeHelper.Brush(brushKey) });
        header.Children.Add(new TextBlock
        {
            Text = group.Title,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        header.Children.Add(new TextBlock
        {
            Text = group.Count > 1 ? $"×{group.Count} · 第 {group.FirstLine + 1}~{group.LastLine + 1} 行" : $"第 {group.FirstLine + 1} 行",
            Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        });
        var expander = new Expander
        {
            Header = header, Style = (Style)Application.Current.Resources["GalleryExpanderStyle"],
            Content = new ScrollViewer
            {
                MaxHeight = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = group.RepresentativeText,
                    FontFamily = (FontFamily)Application.Current.Resources["MonoFontFamily"],
                    FontSize = 12,
                    IsTextSelectionEnabled = true,
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };

        var card = new Grid { ColumnSpacing = 8 };
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(expander, 1);
        card.Children.Add(send);
        card.Children.Add(expander);
        return (card, send);
    }
}
