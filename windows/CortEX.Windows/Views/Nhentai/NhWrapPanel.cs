using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace CortEX.Views.Nhentai;

/// Simple flow layout (tag chips): children left to right, wrapping to new lines.
public sealed class NhWrapPanel : Panel
{
    public double Spacing { get; set; } = 4;

    protected override Size MeasureOverride(Size availableSize)
    {
        double x = 0, y = 0, lineH = 0, maxW = 0;
        foreach (var c in Children)
        {
            c.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            var s = c.DesiredSize;
            if (x > 0 && x + s.Width > availableSize.Width) { y += lineH + Spacing; x = 0; lineH = 0; }
            x += s.Width + Spacing;
            lineH = Math.Max(lineH, s.Height);
            maxW = Math.Max(maxW, x - Spacing);
        }
        return new Size(double.IsInfinity(availableSize.Width) ? maxW : Math.Min(maxW, availableSize.Width), y + lineH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0, y = 0, lineH = 0;
        foreach (var c in Children)
        {
            var s = c.DesiredSize;
            if (x > 0 && x + s.Width > finalSize.Width) { y += lineH + Spacing; x = 0; lineH = 0; }
            c.Arrange(new Rect(x, y, s.Width, s.Height));
            x += s.Width + Spacing;
            lineH = Math.Max(lineH, s.Height);
        }
        return finalSize;
    }
}
