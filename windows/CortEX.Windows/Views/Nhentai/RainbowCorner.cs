using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace CortEX.Views.Nhentai;

/// Full-color badge: a top-right rainbow wedge with a white diagonal stroke. Place it inside the clipped
/// cover so the rounded corner trims it.
public sealed class RainbowCorner : Grid
{
    public RainbowCorner() : this(22) { }

    public RainbowCorner(double size)
    {
        Width = size; Height = size;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        IsHitTestVisible = false;
        AutomationProperties.SetName(this, "Full color");
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 1), EndPoint = new Point(1, 0) };
        Windows.UI.Color[] colors = [Colors.Red, Colors.Orange, Colors.Yellow, Colors.Green, Colors.Blue, Colors.Indigo, Colors.Purple];
        for (var i = 0; i < colors.Length; i++) brush.GradientStops.Add(new GradientStop { Color = colors[i], Offset = i / (double)(colors.Length - 1) });
        Children.Add(new Polygon
        {
            Points = [new Point(0, 0), new Point(size, 0), new Point(size, size)],
            Fill = brush,
        });
        Children.Add(new Line
        {
            X1 = 0, Y1 = 0, X2 = size, Y2 = size,
            Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(217, 255, 255, 255)),
            StrokeThickness = Math.Max(1, size / 22),
        });
    }
}
