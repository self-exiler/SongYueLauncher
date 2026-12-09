using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ComfyUiRocmLauncher.Core.Localization;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.GUI.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ComfyUiRocmLauncher.GUI.Views;

internal sealed class WheelEditorDialog
{
    private const double DialogMaxWidth = 720;
    private readonly TextBox _name = new() { Header = "轮子名称" };
    private readonly CheckBox _optional = new() { Content = "可选组件，失败时跳过" };
    private readonly CheckBox _force = new() { Content = "强制重装且不安装依赖" };
    private readonly StackPanel _sourceList = new() { Spacing = 8 };
    private readonly List<SourceEditor> _sources = new();
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly WheelCatalogEntry? _entry;
    private readonly ContentDialog _dialog;
    private WheelCatalogEntry? _result;

    private WheelEditorDialog(XamlRoot root, WheelCatalogEntry? entry)
    {
        _entry = entry;
        _name.Text = entry?.DisplayName ?? string.Empty;
        _optional.IsChecked = entry?.Optional ?? false;
        _force.IsChecked = entry?.ForceReinstall ?? false;
        _error.Style = (Style)Application.Current.Resources["GalleryErrorTextStyle"];

        if (entry is not null)
            foreach (var rule in entry.Sources()) AddSource(rule, expand: _sources.Count == 0);
        if (_sources.Count == 0) AddSource(NewSource(), expand: true);

        var add = new Button { Content = "添加安装来源" };
        add.Click += (_, _) => AddSource(NewSource(), expand: true);
        var hint = new TextBlock
        {
            Text = "可填写具体架构（gfx1031）、架构前缀（gfx103*）或兜底规则（*）。",
            Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
        };
        var form = new StackPanel { Spacing = 8, Children = { _name, _optional, _force, hint, _sourceList, add } };
        _dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = ThemeHelper.RequestedTheme,
            Title = entry is null ? "添加轮子" : "编辑轮子",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new ScrollViewer { Content = form, MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                    _error,
                },
            },
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        _dialog.Resources["ContentDialogMaxWidth"] = DialogMaxWidth;
        _dialog.PrimaryButtonClick += Save;
    }

    public static async Task<WheelCatalogEntry?> ShowAsync(XamlRoot? root, WheelCatalogEntry? entry)
    {
        if (root is null || App.Services.ShutdownToken.IsCancellationRequested) return null;
        var editor = new WheelEditorDialog(root, entry);
        var content = (FrameworkElement)editor._dialog.Content;
        void Resize(XamlRoot sender, XamlRootChangedEventArgs? _) =>
            content.Width = Math.Clamp(sender.Size.Width - 80, 0, DialogMaxWidth - 48);

        Resize(root, null);
        root.Changed += Resize;
        try
        {
            return await editor._dialog.ShowAsync() == ContentDialogResult.Primary ? editor._result : null;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            App.Services.Log.Append("[错误] 无法显示轮子编辑窗口：" + ex.Message);
            return null;
        }
        finally { root.Changed -= Resize; }
    }

    private static WheelArchRule NewSource() => new() { UseGhMirror = true };

    private void AddSource(WheelArchRule rule, bool expand)
    {
        var source = new SourceEditor(rule, RemoveSource);
        source.View.IsExpanded = expand;
        _sources.Add(source);
        _sourceList.Children.Add(source.View);
    }

    private void RemoveSource(SourceEditor source)
    {
        _sources.Remove(source);
        _sourceList.Children.Remove(source.View);
    }

    private void Save(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        var name = _name.Text.Trim();
        if (name.Length == 0)
        {
            ShowError("请填写轮子名称。");
            return;
        }
        if (_sources.Count == 0)
        {
            ShowError("至少保留一个安装来源。");
            return;
        }

        var rules = new List<WheelArchRule>();
        var architectures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var editor in _sources)
        {
            var rule = editor.ReadRule();
            var error = rule.Arch switch
            {
                var arch when !Regex.IsMatch(arch, @"\A(?:\*|gfx[0-9a-z]+\*?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                    => "请填写 GPU 架构、架构前缀或 *。",
                var arch when !architectures.Add(arch) => "同一个轮子不能为同一架构配置多个来源。",
                _ when !rule.HasValidSource() => rule.GhRepo is not null
                    ? "GitHub 仓库须使用 owner/repo 格式。"
                    : "请填写有效的 PyPI 规格、.whl URL 或文件路径。",
                _ => null,
            };
            if (error is not null)
            {
                editor.View.IsExpanded = true;
                ShowError(error);
                return;
            }
            rules.Add(rule);
        }

        _result = new WheelCatalogEntry
        {
            Key = _entry?.Key ?? Guid.NewGuid().ToString("N"),
            DisplayName = name,
            Optional = _optional.IsChecked == true,
            ForceReinstall = _force.IsChecked == true,
            ArchRules = rules,
        };
        args.Cancel = false;
    }

    private void ShowError(string text)
    {
        _error.Text = Localizer.T(text);
        _error.Visibility = Visibility.Visible;
    }

    private sealed class SourceEditor
    {
        private readonly TextBox _arch = new() { Header = "适用 GPU 架构" };
        private readonly ComboBox _type = new() { Header = "来源类型" };
        private readonly TextBox _spec = new() { Header = "包名、版本规格或 .whl URL / 路径", PlaceholderText = "triton-windows==3.7.0.post26" };
        private readonly TextBox _repo = new() { Header = "GitHub 仓库", PlaceholderText = "owner/repo" };
        private readonly TextBox _tag = new() { Header = "Release 标签（留空取最新）" };
        private readonly TextBox _match = new() { Header = "资产名称包含（可选）", PlaceholderText = "win_amd64" };
        private readonly CheckBox _mirror = new() { Content = "下载使用 GitHub 镜像" };

        public Expander View { get; }

        public SourceEditor(WheelArchRule rule, Action<SourceEditor> remove)
        {
            _arch.Text = rule.Arch;
            _spec.Text = rule.Spec ?? string.Empty;
            _repo.Text = rule.GhRepo ?? string.Empty;
            _tag.Text = rule.Tag ?? string.Empty;
            _match.Text = rule.AssetMatch ?? string.Empty;
            _mirror.IsChecked = rule.UseGhMirror;
            _type.Items.Add(Localizer.T("PyPI 规格或 .whl"));
            _type.Items.Add("GitHub Release");
            _type.SelectedIndex = rule.GhRepo is null ? 0 : 1;

            var release = new StackPanel { Spacing = 8, Children = { _repo, _tag, _match, _mirror } };
            void UpdateFields()
            {
                _spec.Visibility = _type.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
                release.Visibility = _type.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            }
            _type.SelectionChanged += (_, _) => UpdateFields();
            UpdateFields();

            var delete = new Button { Content = "删除此来源" };
            delete.Click += (_, _) => remove(this);
            View = new Expander
            {
                Style = (Style)Application.Current.Resources["GalleryExpanderStyle"],
                Header = _arch.Text,
                Content = new StackPanel { Spacing = 8, Children = { _arch, _type, _spec, release, delete } },
            };
            _arch.TextChanged += (_, _) => View.Header = ReadArchitecture();
        }

        private string ReadArchitecture() => string.IsNullOrWhiteSpace(_arch.Text) ? "*" : _arch.Text.Trim();

        public WheelArchRule ReadRule() => _type.SelectedIndex == 1
            ? new WheelArchRule
            {
                Arch = ReadArchitecture(),
                GhRepo = _repo.Text.Trim(),
                Tag = string.IsNullOrWhiteSpace(_tag.Text) ? null : _tag.Text.Trim(),
                AssetMatch = string.IsNullOrWhiteSpace(_match.Text) ? null : _match.Text.Trim(),
                UseGhMirror = _mirror.IsChecked == true,
            }
            : new WheelArchRule { Arch = ReadArchitecture(), Spec = _spec.Text.Trim() };
    }
}
