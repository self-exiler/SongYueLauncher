using System.Reflection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using ComfyUiRocmLauncher.Core.Localization;

namespace ComfyUiRocmLauncher.GUI.Helpers;

/// <summary>
/// 英文界面的显示层翻译（SRS v3.6 FR-12.2）。
///
/// 为什么不改 700 余条中文字符串：项目里有 292 条文案是在 code-behind 里动态构建的
/// （弹窗、状态行、动态按钮、InfoBar），x:Uid 覆盖不到；逐条包装会牵动日志前缀比较、
/// AI 提示词与 25+ 处中文断言单测。这里改为在「文本已经上屏」这一层统一替换：
///   · 中文模式 Attach 直接返回，零开销、零行为变化；
///   · 英文模式遍历可视化树 + 打开的 Popup，把 string 型文本属性换成译文；
///   · 幂等：只替换仍含中文的属性，替换后不会再触发二次布局。
/// 逻辑层拿到的始终是中文原文（日志缓冲、StartsWith("[错误]")、提示词、导出脚本），不受影响。
/// </summary>
public static class UiLocalizer
{
    /// <summary>会承载可见文案的属性名。object 型（Content/Header/Description）也要覆盖，值是 string 时才翻译。</summary>
    private static readonly HashSet<string> TextProperties = new(StringComparer.Ordinal)
    {
        "Text", "Content", "Header", "Description", "Title", "Message", "Subtitle",
        "PlaceholderText", "PrimaryButtonText", "SecondaryButtonText", "CloseButtonText",
        "Label", "OffContent", "OnContent", "ToolTip", "Watermark", "Hint",
    };

    private static readonly HashSet<string> AlwaysSkip = new(StringComparer.Ordinal)
    {
        "Name", "Tag", "Uid", "Password", "Language", "FlowDirection",
    };

    private static readonly Dictionary<Type, PropertyInfo[]> PropertyCache = new();
    private static readonly object CacheGate = new();

    /// <summary>
    /// 为一个 Window 建立独立的翻译会话。中文模式为空操作。
    /// 会话由 Window/根元素事件与 DispatcherQueueTimer 持有，窗口 Closed 时释放，
    /// 不需要调用方再保存 IDisposable；多个窗口不会共享定时器或重入状态。
    /// </summary>
    public static void Attach(Window window, FrameworkElement root)
    {
        if (!Localizer.IsEnglish) return;
        _ = new Session(window, root);
    }

    private sealed class Session
    {
        private readonly Window _window;
        private readonly FrameworkElement _root;
        private readonly DispatcherQueueTimer _debounce;
        private readonly DispatcherQueueTimer _poll;
        private readonly TranslationSession _state;

        public Session(Window window, FrameworkElement root)
        {
            _window = window;
            _root = root;

            // 动态文案（状态行、InfoBar、对话框、页面切换）在赋值后由 LayoutUpdated 触发，80ms 防抖
            _debounce = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _debounce.Interval = TimeSpan.FromMilliseconds(80);
            _debounce.IsRepeating = false;

            // 兜底：Popup 打开不一定触发根布局的 LayoutUpdated；仅在 dirty 时低频复查，
            // 静态界面不会持续遍历。
            _poll = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _poll.Interval = TimeSpan.FromSeconds(1);
            _poll.IsRepeating = true;

            // 先建立状态机（构造即首次刷新并启动兜底），再订阅根元素事件：
            // 首次刷新可能同步触发 LayoutUpdated，此时 _state 必须已经赋值。
            _state = new TranslationSession(Refresh,
                new TimerScheduler(_debounce), new TimerScheduler(_poll));
            var state = _state;
            _debounce.Tick += (_, _) => state.OnDebounceTick();
            _poll.Tick += (_, _) => state.OnPollTick();

            _root.Loaded += OnRootLoaded;
            _root.LayoutUpdated += OnLayoutUpdated;
            _window.Closed += OnWindowClosed;
        }

        private void OnRootLoaded(object sender, RoutedEventArgs e) => _state.Refresh();

        private void OnLayoutUpdated(object? sender, object e) => _state.OnLayoutUpdated();

        private void OnWindowClosed(object sender, WindowEventArgs args) => Dispose();

        private void Refresh()
        {
            if (!Localizer.IsEnglish) return;
            try
            {
                Walk(_root);
                if (_root.XamlRoot is not null)
                {
                    foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(_root.XamlRoot))
                        if (popup.Child is DependencyObject child) Walk(child);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                // 可视化树在窗口销毁/切换瞬间可能不可用，忽略本轮，下一轮兜底会再试
            }
        }

        private void Dispose()
        {
            if (_state.IsDisposed) return;
            _state.Dispose();
            _root.Loaded -= OnRootLoaded;
            _root.LayoutUpdated -= OnLayoutUpdated;
            _window.Closed -= OnWindowClosed;
        }
    }

    private sealed class TimerScheduler(DispatcherQueueTimer timer) : TranslationSession.IScheduler
    {
        public bool IsRunning => timer.IsRunning;
        public void Start() => timer.Start();
        public void Stop() => timer.Stop();
    }

    private static void Walk(DependencyObject node)
    {
        Apply(node);

        int count;
        try { count = VisualTreeHelper.GetChildrenCount(node); }
        catch (System.Runtime.InteropServices.COMException) { return; }

        for (var i = 0; i < count; i++)
        {
            DependencyObject? child;
            try { child = VisualTreeHelper.GetChild(node, i); }
            catch (System.Runtime.InteropServices.COMException) { continue; }
            if (child is not null) Walk(child);
        }
    }

    private static void Apply(DependencyObject node)
    {
        // TextBlock 的内联 Run 不在可视化树里（任务输出外的富文本也走这条）
        if (node is TextBlock textBlock && textBlock.Inlines is { } inlines) LocalizeInlines(inlines);

        foreach (var property in GetProperties(node.GetType()))
        {
            if (AlwaysSkip.Contains(property.Name)) continue;
            // 可编辑控件的 Text 是用户数据，不能翻译
            if (property.Name == "Text" && node is TextBox or PasswordBox or RichEditBox or AutoSuggestBox or NumberBox) continue;

            object? value;
            try { value = property.GetValue(node); }
            catch (Exception ex) when (ex is TargetInvocationException or InvalidOperationException) { continue; }
            if (value is not string text || text.Length == 0) continue;

            // UI 可见属性禁止短语片段兜底：宁可整句保留中文，也不输出「当前Status」这类混杂串
            var translated = Localizer.T(text, allowFragmentFallback: false);
            if (ReferenceEquals(translated, text) || string.Equals(translated, text, StringComparison.Ordinal)) continue;
            try { property.SetValue(node, translated); }
            catch (Exception ex) when (ex is TargetInvocationException or ArgumentException or InvalidOperationException) { }
        }

        if (node is FrameworkElement element)
        {
            if (ToolTipService.GetToolTip(element) is string tip && tip.Length > 0)
            {
                var translated = Localizer.T(tip, allowFragmentFallback: false);
                if (!string.Equals(translated, tip, StringComparison.Ordinal))
                    ToolTipService.SetToolTip(element, translated);
            }

            var name = AutomationProperties.GetName(element);
            if (!string.IsNullOrEmpty(name))
            {
                var translated = Localizer.T(name, allowFragmentFallback: false);
                if (!string.Equals(translated, name, StringComparison.Ordinal))
                    AutomationProperties.SetName(element, translated);
            }
        }
    }

    private static void LocalizeInlines(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is Run run && run.Text is { Length: > 0 } text)
            {
                var translated = Localizer.T(text, allowFragmentFallback: false);
                if (!string.Equals(translated, text, StringComparison.Ordinal)) run.Text = translated;
            }
            else if (inline is Span span)
            {
                LocalizeInlines(span.Inlines);
            }
        }
    }

    private static PropertyInfo[] GetProperties(Type type)
    {
        lock (CacheGate)
        {
            if (PropertyCache.TryGetValue(type, out var cached)) return cached;
            var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => TextProperties.Contains(p.Name)
                            && p.CanRead && p.CanWrite
                            && p.GetIndexParameters().Length == 0
                            && (p.PropertyType == typeof(string) || p.PropertyType == typeof(object)))
                .ToArray();
            PropertyCache[type] = properties;
            return properties;
        }
    }
}
