using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace ComfyUiRocmLauncher.UiaTest;

/// <summary>Windows UIA 黑盒驱动封装：只通过 UI Automation 与窗口消息与被测进程交互。</summary>
public sealed class UiaDriver
{
    public const string DataDirEnvVar = "SONGYUE_LAUNCHER_DATA_DIR";

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    public Action<string>? Log { get; set; }

    /// <summary>以隔离的数据根目录启动被测 GUI，返回进程与主窗口 AutomationElement。</summary>
    public (Process Process, AutomationElement Window) LaunchIsolated(string exePath, string dataRootDir)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
        };
        psi.Environment[DataDirEnvVar] = dataRootDir;
        var proc = Process.Start(psi) ?? throw new InvalidOperationException($"启动被测进程失败：{exePath}");
        Log?.Invoke($"已启动 PID {proc.Id}（隔离数据目录 {dataRootDir}）");

        AutomationElement? window = null;
        WaitFor(() =>
        {
            var candidates = AutomationElement.RootElement.FindAll(TreeScope.Children,
                new PropertyCondition(AutomationElement.ProcessIdProperty, proc.Id));
            foreach (AutomationElement candidate in candidates)
            {
                try
                {
                    if (candidate.Current.ControlType != ControlType.Window) continue;
                    // WinUI 启动瞬间会先创建隐藏的 InputSiteWindow，需等到真正带尺寸的主窗口
                    if (string.Equals(candidate.Current.ClassName, "InputSiteWindowClass", StringComparison.Ordinal)) continue;
                    if (candidate.Current.BoundingRectangle.Width <= 200) continue;
                    window = candidate;
                    return true;
                }
                catch (ElementNotAvailableException) { }
            }
            return false;
        }, TimeSpan.FromSeconds(40), "未找到主窗口 UIA 元素");
        Thread.Sleep(2000); // 等初始导航与首帧布局稳定
        BringToFront(window!);
        Log?.Invoke($"主窗口 Name='{window!.Current.Name}', ClassName='{window.Current.ClassName}'");
        return (proc, window!);
    }

    public AutomationElement OpenSettingsPage(AutomationElement window, string expectedHeader)
    {
        var gear = FindSettingsGear(window) ?? throw new InvalidOperationException("未找到侧栏底部设置入口");
        Log?.Invoke($"设置入口 UIA Name='{gear.Current.Name}', AutomationId='{gear.Current.AutomationId}'");
        SelectElement(gear);
        if (!WaitFor(() => HasElementNamed(window, expectedHeader), TimeSpan.FromSeconds(10), $"设置页标题 {expectedHeader} 未出现"))
            throw new TimeoutException($"设置页未在预期时间内加载：{expectedHeader}");
        return gear;
    }

    public AutomationElement? FindSettingsGear(AutomationElement window)
    {
        var byId = FindByAutomationId(window, "SettingsItem");
        if (byId is not null) return byId;

        foreach (var type in new[] { ControlType.ListItem, ControlType.Button })
        {
            var matches = window.FindAll(TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, type),
                    new OrCondition(
                        new PropertyCondition(AutomationElement.NameProperty, "设置"),
                        new PropertyCondition(AutomationElement.NameProperty, "Settings"))));
            if (matches.Count > 0) return matches[0];
        }
        return null;
    }

    public void SelectRadioByName(AutomationElement window, string name)
    {
        var el = FindByExact(window, ControlType.RadioButton, name)
            ?? throw new InvalidOperationException($"未找到单选按钮 '{name}'");
        SelectElement(el);
        if (!WaitFor(() => IsRadioSelected(window, name), TimeSpan.FromSeconds(5), $"单选按钮 '{name}' 未选中"))
            throw new TimeoutException($"单选按钮 '{name}' 选择超时");
    }

    public bool IsRadioSelected(AutomationElement window, string name)
    {
        var el = FindByExact(window, ControlType.RadioButton, name);
        if (el is null) return false;
        try { return ((SelectionItemPattern)el.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected; }
        catch
        {
            try { return ((TogglePattern)el.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On; }
            catch { return false; }
        }
    }

    public void SetCheckBoxByName(AutomationElement window, string name, bool targetOn)
    {
        var el = FindByExact(window, ControlType.CheckBox, name)
            ?? throw new InvalidOperationException($"未找到复选框 '{name}'");
        var tp = (TogglePattern)el.GetCurrentPattern(TogglePattern.Pattern);
        if ((targetOn && tp.Current.ToggleState != ToggleState.On) || (!targetOn && tp.Current.ToggleState != ToggleState.Off))
            tp.Toggle();
        Assert(tp.Current.ToggleState == (targetOn ? ToggleState.On : ToggleState.Off), $"复选框 '{name}' 状态不符合预期");
    }

    public void ClickButton(AutomationElement window, string name)
    {
        var el = FindButton(window, name) ?? throw new InvalidOperationException($"未找到按钮 '{name}'");
        ((InvokePattern)el.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        Thread.Sleep(600);
    }

    public AutomationElement? FindButton(AutomationElement root, string name) =>
        FindByExact(root, ControlType.Button, name);

    /// <summary>若侧栏处于紧凑收起态则点击标题栏汉堡按钮展开，直到分组标题在可视区出现。</summary>
    public void ExpandNavigationPane(AutomationElement window, string visibleGroupHeader)
    {
        if (IsVisibleNamed(window, visibleGroupHeader)) return;

        var buttons = window.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        foreach (AutomationElement b in buttons)
        {
            var id = b.Current.AutomationId ?? string.Empty;
            var name = b.Current.Name ?? string.Empty;
            if (id.Contains("PaneToggle", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("TogglePane", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("导航", StringComparison.Ordinal) && name.Contains("打开", StringComparison.Ordinal) ||
                name.Contains("navigation", StringComparison.OrdinalIgnoreCase) && name.Contains("open", StringComparison.OrdinalIgnoreCase))
            {
                if (b.GetCurrentPattern(InvokePattern.Pattern) is InvokePattern ip)
                {
                    ip.Invoke();
                    break;
                }
            }
        }

        Thread.Sleep(800);
        if (!IsVisibleNamed(window, visibleGroupHeader))
        {
            // 兜底：WinUI TitleBar 内建汉堡按钮可能没有含 PaneToggle 的 AutomationId，
            // 它位于窗口左上角标题栏区域，按几何位置点击。
            var left = window.Current.BoundingRectangle.Left;
            var top = window.Current.BoundingRectangle.Top;
            var candidates = new List<(double Score, AutomationElement Button)>();
            foreach (AutomationElement b in window.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))
            {
                try
                {
                    var r = b.Current.BoundingRectangle;
                    if (r.X - left is >= 0 and <= 80 && r.Y - top is >= 0 and <= 90)
                        candidates.Add((r.X + r.Y, b));
                }
                catch (ElementNotAvailableException) { /* 页面切换中被销毁的瞬时按钮跳过 */ }
            }
            candidates.Sort((a, b) => a.Score.CompareTo(b.Score));
            foreach (var (_, b) in candidates)
            {
                try
                {
                    if (b.GetCurrentPattern(InvokePattern.Pattern) is InvokePattern ip2)
                    {
                        ip2.Invoke();
                        break;
                    }
                }
                catch (Exception) { }
            }
            Thread.Sleep(900);
        }
        Assert(IsVisibleNamed(window, visibleGroupHeader), $"侧栏展开后仍未看到分组标题 '{visibleGroupHeader}'");
    }

    private static bool IsVisibleNamed(AutomationElement root, string exactName)
    {
        try
        {
            var el = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, exactName));
            return el is not null && !el.Current.IsOffscreen;
        }
        catch (ElementNotAvailableException) { return false; }
    }

    public AutomationElement? FindElementNamed(AutomationElement root, string exactName) =>
        root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, exactName));

    public bool HasElementNamed(AutomationElement root, string exactName) =>
        FindElementNamed(root, exactName) is not null;

    public bool HasText(AutomationElement root, string exactName)
    {
        var cond = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
            new PropertyCondition(AutomationElement.NameProperty, exactName));
        return root.FindFirst(TreeScope.Descendants, cond) is not null;
    }

    public List<string> GetAllTextValues(AutomationElement root)
    {
        var list = new List<string>();
        var all = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
        foreach (AutomationElement el in all)
        {
            var name = el.Current.Name;
            if (!string.IsNullOrEmpty(name)) list.Add(name);
        }
        return list;
    }

    public AutomationElement? FindByAutomationId(AutomationElement root, string id) =>
        root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));

    /// <summary>
    /// 在可滚动窗口里按 AutomationId 查找：WinUI ScrollViewer 会把视口外元素从 UIA ControlView 剔除，
    /// 因此找不到时遍历纵向可滚动面板分步滚动，找到后确保其不在视口外（必要时 ScrollIntoView）。
    /// </summary>
    public AutomationElement? FindInViewById(AutomationElement root, string id)
    {
        var immediate = FindByAutomationId(root, id);
        if (IsUsableInView(immediate)) return immediate;

        foreach (var (_, sp) in GetVerticalScrollers(root))
        {
            try
            {
                for (var percent = 0; percent <= 100; percent += 20)
                {
                    sp.SetScrollPercent(-1, percent);
                    Thread.Sleep(200);
                    AutomationElement? found = null;
                    try { found = FindByAutomationId(root, id); } catch (ElementNotAvailableException) { continue; }
                    if (IsUsableInView(found)) return found;
                }
                try { sp.SetScrollPercent(-1, 0); } catch { }
                Thread.Sleep(200);
            }
            catch (Exception) { }
            catch { }
        }
        try { return FindByAutomationId(root, id); } catch { return null; }
    }

    /// <summary>按按钮 Name 在可滚动视图中查找（会分步滚动直到进入 UIA 树）。</summary>
    public AutomationElement? FindButtonInView(AutomationElement root, string name)
    {
        var immediate = FindButton(root, name);
        if (IsUsableInView(immediate)) return immediate;
        foreach (var (_, sp) in GetVerticalScrollers(root))
        {
            try
            {
                for (var percent = 0; percent <= 100; percent += 20)
                {
                    sp.SetScrollPercent(-1, percent);
                    Thread.Sleep(200);
                    AutomationElement? found = null;
                    try { found = FindButton(root, name); } catch (ElementNotAvailableException) { continue; }
                    if (IsUsableInView(found)) return found;
                }
            }
            catch (Exception) { }
            catch { }
        }
        try { return FindButton(root, name); } catch { return null; }
    }

    private static List<(AutomationElement Pane, ScrollPattern Pattern)> GetVerticalScrollers(AutomationElement root)
    {
        var result = new List<(AutomationElement, ScrollPattern)>();
        AutomationElementCollection? panes = null;
        try
        {
            panes = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Pane));
        }
        catch { return result; }

        foreach (AutomationElement pane in panes)
        {
            try
            {
                if (pane.GetCurrentPattern(ScrollPattern.Pattern) is ScrollPattern sp && sp.Current.VerticallyScrollable)
                    result.Add((pane, sp));
            }
            catch (Exception) { }
        }
        // 外层页面 ScrollViewer 面积最大，排最前优先滚动
        result.Sort((a, b) => CompareArea(b.Item1, a.Item1));
        return result;
    }

    private static int CompareArea(AutomationElement a, AutomationElement b)
    {
        try { return a.Current.BoundingRectangle.Width.CompareTo(b.Current.BoundingRectangle.Width); }
        catch { return 0; }
    }

    private static bool IsUsableInView(AutomationElement? el)
    {
        if (el is null) return false;
        try { return !el.Current.IsOffscreen; }
        catch (ElementNotAvailableException) { return false; }
    }

    public bool WaitFor(Func<bool> predicate, TimeSpan timeout, string failMessage)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            try { if (predicate()) return true; } catch { /* 控件正在刷新时 UIA 可能短暂失效 */ }
            Thread.Sleep(250);
        }
        Log?.Invoke("等待超时：" + failMessage);
        return false;
    }

    public void CloseWindowGracefully(Process proc, AutomationElement window, int timeoutSeconds = 15)
    {
        ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern)).Close();
        Assert(proc.WaitForExit(timeoutSeconds * 1000), $"窗口在 {timeoutSeconds}s 内未通过 WindowPattern.Close() 关闭");
    }

    public void ScrollPageToBottom(AutomationElement window)
    {
        var panes = window.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Pane));
        foreach (AutomationElement el in panes)
        {
            try
            {
                if (el.GetCurrentPattern(ScrollPattern.Pattern) is ScrollPattern sp && sp.Current.VerticallyScrollable)
                    sp.SetScrollPercent(-1, 100);
            }
            catch { /* 不可滚动的面板忽略 */ }
        }
        Thread.Sleep(500);
    }

    public void BringToFront(AutomationElement window) => ResizeWindow(window, 1240, 880);

    public void ResizeWindow(AutomationElement window, double width, double height)
    {
        var hwnd = new IntPtr(window.Current.NativeWindowHandle);
        ShowWindow(hwnd, 9); // SW_RESTORE
        try
        {
            var tp = (TransformPattern)window.GetCurrentPattern(TransformPattern.Pattern);
            tp.Move(60, 40);
            tp.Resize(width, height);
        }
        catch { /* 某些窗口状态不支持变换时跳过 */ }
        SetForegroundWindow(hwnd);
        Thread.Sleep(500);
    }

    public void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>导航到指定页面：紧凑侧栏直接按名称选择；不可见时展开侧栏再选。</summary>
    public void NavigateToPage(AutomationElement window, string groupHeader, string itemName)
    {
        var direct = FindElementNamed(window, itemName);
        bool directVisible = false;
        try { directVisible = direct is not null && !direct.Current.IsOffscreen; }
        catch (ElementNotAvailableException) { }
        if (directVisible && direct is not null)
        {
            SelectElement(direct);
            Thread.Sleep(1000);
            return;
        }
        ExpandNavigationPane(window, groupHeader);
        SelectByName(window, itemName);
        Thread.Sleep(1000);
    }

    /// <summary>展开指定 ComboBox 并选择下拉项，返回选中后的 Name。</summary>
    public string? SelectComboItem(AutomationElement window, string comboAutomationId, string itemName)
    {
        var combo = FindByAutomationId(window, comboAutomationId)
            ?? throw new InvalidOperationException($"未找到下拉框 {comboAutomationId}");
        if (combo.GetCurrentPattern(ExpandCollapsePattern.Pattern) is ExpandCollapsePattern ecp)
        {
            ecp.Expand();
            Thread.Sleep(500);
        }
        var item = FindByExact(combo, ControlType.ListItem, itemName)
            ?? window.FindAll(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.NameProperty, itemName))).Cast<AutomationElement>().FirstOrDefault();
        Assert(item is not null, $"下拉框 {comboAutomationId} 中未找到项 {itemName}");
        SelectElement(item!);
        Thread.Sleep(500);
        try { if (combo.GetCurrentPattern(ExpandCollapsePattern.Pattern) is ExpandCollapsePattern ecp2) ecp2.Collapse(); }
        catch (ElementNotAvailableException) { }
        Thread.Sleep(300);

        if (combo.GetCurrentPattern(SelectionPattern.Pattern) is SelectionPattern sp)
            return sp.Current.GetSelection().FirstOrDefault()?.Current.Name;
        var selectedText = combo.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
        return selectedText?.Current.Name;
    }

    /// <summary>读取 ComboBox 当前选中项名称；未展开时若无 Selection 项则回退读取显示文本。</summary>
    public string? GetComboSelectionName(AutomationElement window, string comboAutomationId)
    {
        var combo = FindByAutomationId(window, comboAutomationId)
            ?? throw new InvalidOperationException($"未找到下拉框 {comboAutomationId}");
        try
        {
            if (combo.GetCurrentPattern(SelectionPattern.Pattern) is SelectionPattern sp)
            {
                var selected = sp.Current.GetSelection().FirstOrDefault();
                if (selected is not null) return selected.Current.Name;
            }
        }
        catch (ElementNotAvailableException) { }

        var text = combo.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
        return text?.Current.Name;
    }

    /// <summary>按 Name 选择侧栏项、单选或按钮（供页面导航使用）。</summary>
    public void SelectByName(AutomationElement window, string name)
    {
        var el = FindElementNamed(window, name) ?? throw new InvalidOperationException($"未找到 UIA 元素 '{name}'");
        SelectElement(el);
        Thread.Sleep(800);
    }

    private void SelectElement(AutomationElement el)
    {
        try
        {
            if (el.GetCurrentPattern(SelectionItemPattern.Pattern) is SelectionItemPattern sip)
            {
                sip.Select();
                return;
            }
        }
        catch (Exception ex) { Log?.Invoke("SelectionItemPattern 失败，尝试 Invoke：" + ex.Message); }

        try
        {
            if (el.GetCurrentPattern(InvokePattern.Pattern) is InvokePattern ip)
            {
                ip.Invoke();
                return;
            }
        }
        catch (Exception ex) { Log?.Invoke("InvokePattern 失败，尝试坐标点击：" + ex.Message); }

        var r = el.Current.BoundingRectangle;
        SetCursorPos((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2));
        Thread.Sleep(100);
        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN
        mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // LEFTUP
    }

    private static AutomationElement? FindByExact(AutomationElement root, ControlType type, string name) =>
        root.FindFirst(TreeScope.Descendants,
            new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, type),
                new PropertyCondition(AutomationElement.NameProperty, name)));
}
