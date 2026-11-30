using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace ComfyUiRocmLauncher.GUI.Controls;

/// <summary>按钮按其实际本地化宽度换行，保持 XAML 顺序和键盘顺序一致。</summary>
public sealed class ActionWrapPanel : Panel
{
    private const double Gap = 8;

    protected override Size MeasureOverride(Size availableSize) => Layout(availableSize.Width, measure: true);

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width, measure: false);
        return finalSize;
    }

    private Size Layout(double width, bool measure)
    {
        double x = 0, y = 0, rowHeight = 0, usedWidth = 0;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            if (measure) child.Measure(new Size(width, double.PositiveInfinity));
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width)
            {
                x = 0;
                y += rowHeight + Gap;
                rowHeight = 0;
            }
            if (!measure) child.Arrange(new Rect(x, y, size.Width, size.Height));
            usedWidth = Math.Max(usedWidth, x + size.Width);
            rowHeight = Math.Max(rowHeight, size.Height);
            x += size.Width + Gap;
        }
        return new Size(usedWidth, y + rowHeight);
    }
}
