using ComfyUiRocmLauncher.Core.Ai;
using ComfyUiRocmLauncher.GUI.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ComfyUiRocmLauncher.GUI.Views;

/// <summary>
/// AI API 配置页（SRS v3.5 FR-5.13）：由分析窗口模型卡的「API 设置」按钮弹出。
/// 表单用代码构建，避免 XAML 编译器在 Labs 控件上的已知静默崩溃坑。
/// API Key 只在内存中短暂存在，保存时立即用 DPAPI 加密写入 config.json。
/// </summary>
internal sealed class AiApiSettingsDialog
{
    private readonly ContentDialog _dialog;
    private readonly TextBox _baseUrl = new();
    private readonly PasswordBox _apiKey = new();
    private readonly TextBox _model = new();
    private readonly TextBox _searchEndpoint = new();
    private readonly PasswordBox _searchKey = new();
    private readonly ToggleSwitch _tools = new();
    private readonly TextBox _timeout = new();
    private readonly TextBlock _status = new();

    public AiApiSettingsDialog(XamlRoot xamlRoot)
    {
        var cfg = App.Services.Settings.AiApi;
        var hasKey = !string.IsNullOrWhiteSpace(cfg.ApiKeyCipher);
        var hasSearchKey = !string.IsNullOrWhiteSpace(cfg.SearchApiKeyCipher);

        _baseUrl.Text = cfg.BaseUrl;
        _baseUrl.PlaceholderText = "https://api.example.com/v1";
        _apiKey.PlaceholderText = hasKey ? "已保存，留空表示不修改" : "sk-...";
        _model.Text = cfg.Model;
        _model.PlaceholderText = "可留空，保存后从模型下拉中选择";
        _searchEndpoint.Text = cfg.SearchEndpoint;
        _searchEndpoint.PlaceholderText = "可选：SearXNG 兼容 JSON 端点（留空则只提供 webfetch）";
        _searchKey.PlaceholderText = hasSearchKey ? "已保存，留空表示不修改" : "可选";
        _tools.IsOn = cfg.EnableTools;
        _tools.Header = "允许联网查证（function calling 工具循环）";
        _timeout.Text = Math.Max(1, cfg.AnswerTimeoutMs / 60_000).ToString();
        _status.Text = "测试连接只读取 /v1/models，不会发送日志或消耗对话额度。";
        _status.TextWrapping = TextWrapping.Wrap;
        _status.FontSize = 12;
        _status.Opacity = 0.8;

        var panel = new StackPanel { Spacing = 12, Width = 460 };
        panel.Children.Add(Field("API 地址（BaseUrl）", "通常以 /v1 结尾；客户端会自动补全 /v1 并归一化末尾斜杠", _baseUrl));
        panel.Children.Add(Field("API Key", "用 Windows DPAPI 按当前用户加密后落盘，明文不写配置文件", _apiKey));
        panel.Children.Add(Field("默认模型", "可留空，保存后从模型下拉中选择；模型清单来自 /v1/models", _model));
        panel.Children.Add(Field("搜索端点（可选）", "SearXNG 兼容 JSON 端点；留空时模型只能用 webfetch 抓取已知 URL", _searchEndpoint));
        panel.Children.Add(Field("搜索端点 Key（可选）", "同样以 DPAPI 加密落盘", _searchKey));
        panel.Children.Add(Field("回答超时（分钟）", "默认 10 分钟；联网查证可能较慢", _timeout));
        panel.Children.Add(_tools);
        panel.Children.Add(_status);

        _dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "AI API 设置",
            Content = new ScrollViewer { Content = panel, MaxHeight = 460, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "保存",
            SecondaryButtonText = "测试连接",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        _dialog.PrimaryButtonClick += OnSave;
        _dialog.SecondaryButtonClick += OnTest;
    }

    /// <summary>本次是否成功保存（调用方据此刷新模型下拉）。</summary>
    public bool Saved { get; private set; }

    public async Task ShowAsync() => await _dialog.ShowAsync();

    private void OnSave(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true; // 校验通过后才手动 Hide，避免校验失败时对话框被关掉

        var url = _baseUrl.Text.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            SetStatus("请填写合法的 http/https API 地址（例如 https://api.example.com/v1）。", false);
            return;
        }

        var cfg = App.Services.Settings.AiApi;
        if (string.IsNullOrWhiteSpace(cfg.ApiKeyCipher) && string.IsNullOrWhiteSpace(_apiKey.Password))
        {
            SetStatus("请填写 API Key。", false);
            return;
        }

        var minutes = int.TryParse(_timeout.Text.Trim(), out var m) && m is >= 1 and <= 120 ? m : 10;

        cfg.BaseUrl = url;
        if (!string.IsNullOrWhiteSpace(_apiKey.Password))
        {
            cfg.ApiKeyCipher = DpapiProtector.Protect(_apiKey.Password);
        }
        cfg.Model = _model.Text.Trim();
        cfg.SearchEndpoint = _searchEndpoint.Text.Trim();
        if (!string.IsNullOrWhiteSpace(_searchKey.Password))
        {
            cfg.SearchApiKeyCipher = DpapiProtector.Protect(_searchKey.Password);
        }
        cfg.EnableTools = _tools.IsOn;
        cfg.AnswerTimeoutMs = minutes * 60_000;
        App.Services.Save();

        Saved = true;
        _dialog.Hide();
    }

    private async void OnTest(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var cfg = App.Services.Settings.AiApi;
            var key = !string.IsNullOrWhiteSpace(_apiKey.Password)
                ? _apiKey.Password
                : DpapiProtector.Unprotect(cfg.ApiKeyCipher);
            var (ok, message) = await ComfyUiAiService.TestConnectionAsync(_baseUrl.Text.Trim(), key);
            SetStatus(message, ok);
            if (ok) App.Services.Log.Append($"[AI诊断] API 连接测试成功：{message}");
        }
        catch (Exception ex)
        {
            SetStatus($"测试连接出错：{ex.Message}", false);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void SetStatus(string message, bool ok)
    {
        _status.Text = (ok ? "✓ " : "✗ ") + message;
        _status.Opacity = 1.0;
        _status.Foreground = ThemeHelper.Brush(ok ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
    }

    private static StackPanel Field(string label, string hint, FrameworkElement input)
    {
        input.HorizontalAlignment = HorizontalAlignment.Stretch;
        return new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = label },
                input,
                new TextBlock { Text = hint, FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap },
            },
        };
    }
}
