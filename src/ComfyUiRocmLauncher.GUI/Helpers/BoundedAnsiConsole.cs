using System.Text;
using ComfyUiRocmLauncher.Core.Localization;
using ComfyUiRocmLauncher.Core.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace ComfyUiRocmLauncher.GUI.Helpers;

/// <summary>
/// 在一个可跨行选择的文档里批量追加 ANSI 日志，超出行数上限时一次裁掉旧行。
/// </summary>
public sealed class BoundedAnsiConsole(RichEditBox target, int maxLines)
{
    private readonly Queue<int> _lineLengths = new();
    private readonly AccessibilitySettings _accessibility = new();
    private int _textLength;
    private bool _configured;

    public void Clear()
    {
        if (_textLength == 0) return;
        target.IsReadOnly = false;
        try { target.Document.SetText(TextSetOptions.None, string.Empty); }
        finally { target.IsReadOnly = true; }
        _lineLengths.Clear();
        _textLength = 0;
    }

    public void AppendLines(string[] lines, bool autoScroll)
    {
        var retained = lines.AsSpan(Math.Max(0, lines.Length - maxLines));
        if (retained.IsEmpty) return;
        var isLight = target.ActualTheme == ElementTheme.Light;
        var useAnsi = !_accessibility.HighContrast;
        var foreground = (target.Foreground as SolidColorBrush)?.Color ??
            (isLight ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White);
        var text = new StringBuilder();
        var highlights = new List<(int Offset, int Length, Color Color)>();
        foreach (var line in retained)
        {
            var start = text.Length;
            // 保持整行翻译和 ANSI 片段翻译；原始日志仍留在 LogService 中。
            foreach (var run in AnsiParser.Parse(Localizer.T(line)))
            {
                // RichEdit 文档位置按 UTF-16 计算，段落换行是单个 CR。
                var content = Localizer.T(run.Text).Replace("\r\n", "\r").Replace('\n', '\r').Replace('\0', '\uFFFD');
                if (useAnsi && content.Length != 0 && AnsiColors.TryGet(run.Color, isLight, out var ansiColor))
                    highlights.Add((text.Length, content.Length, ansiColor));
                text.Append(content);
            }
            text.Append('\r');
            _lineLengths.Enqueue(text.Length - start);
        }

        var trim = 0;
        while (_lineLengths.Count > maxLines) trim += _lineLengths.Dequeue();

        var document = target.Document;
        if (!_configured)
        {
            document.UndoLimit = 0;
            _configured = true;
        }

        document.BatchDisplayUpdates();
        try
        {
            // RichEdit 的范围编辑也受只读约束；仅在 UI 线程同步写入期间解除。
            target.IsReadOnly = false;
            if (trim != 0) document.GetRange(0, trim).SetText(TextSetOptions.None, string.Empty);
            var start = _textLength - trim;
            var end = start + text.Length;
            document.GetRange(start, start).SetText(TextSetOptions.None, text.ToString());
            // 新文本会继承插入点的颜色；先全部恢复默认色，再应用 ANSI 片段。
            document.GetRange(start, end).CharacterFormat.ForegroundColor = foreground;
            foreach (var (offset, length, color) in highlights)
                document.GetRange(start + offset, start + offset + length).CharacterFormat.ForegroundColor = color;
            _textLength = end;
        }
        finally
        {
            target.IsReadOnly = true;
            document.ApplyDisplayUpdates();
        }

        if (autoScroll) document.GetRange(_textLength, _textLength).ScrollIntoView(PointOptions.NoHorizontalScroll);
    }
}
