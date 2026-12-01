using CortEX.Services.Nhentai;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Views.Nhentai;

/// Item of a page-thumbnail grid.
public sealed record NhThumbItem(NhGallery Gallery, int Index);

/// Page thumbnail (detail grid, preview flyout): image, page number label, failure icon.
/// DataContext = NhThumbItem. Index 0 shows the cover until its thumbnail loads.
public sealed class NhThumbCell : Grid
{
    private readonly Image _image = new() { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly FontIcon _failed = new() { Glyph = "", FontSize = 20, Visibility = Visibility.Collapsed, Opacity = 0.5 };
    private readonly ProgressRing _ring = new() { IsActive = true, Width = 20, Height = 20 };
    private readonly TextBlock _label = new() { FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = new SolidColorBrush(Colors.White) };
    private CancellationTokenSource? _cts;
    private NhThumbItem? _item;

    public NhThumbCell()
    {
        CornerRadius = new CornerRadius(4);
        Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
        Children.Add(_ring);
        Children.Add(_failed);
        Children.Add(_image);
        Children.Add(new Border
        {
            Child = _label,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(153, 0, 0, 0)),
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(4, 1, 4, 1),
            Margin = new Thickness(0, 0, 3, 3),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
        });
        DataContextChanged += (_, _) => Bind(DataContext as NhThumbItem);
        Unloaded += (_, _) => _cts?.Cancel();
    }

    public void Bind(NhThumbItem? item)
    {
        if (item == _item) return;
        _cts?.Cancel();
        _item = item;
        _image.Source = null;
        _failed.Visibility = Visibility.Collapsed;
        _ring.IsActive = true; _ring.Visibility = Visibility.Visible;
        if (item is null) return;
        _label.Text = (item.Index + 1).ToString();
        Load(item);
    }

    private async void Load(NhThumbItem item)
    {
        var cts = _cts = new CancellationTokenSource();
        var g = item.Gallery;
        if (item.Index == 0 && NhentaiClient.CardCoverURL(g) is { } coverKey && Services.ImageCache.Shared.Memory(coverKey) is { } cover)
        {
            var c = await NhImageLoader.DecodeAsync(cover, 300);
            if (!cts.IsCancellationRequested && item == _item && _image.Source is null) _image.Source = c;
        }
        byte[]? data;
        try { data = await NhentaiClient.LoadGridThumbAsync(g, item.Index, cts.Token); }
        catch { data = null; }
        if (cts.IsCancellationRequested || item != _item) return;
        _ring.IsActive = false; _ring.Visibility = Visibility.Collapsed;
        if (data is null)
        {
            if (_image.Source is null) _failed.Visibility = Visibility.Visible;
            return;
        }
        var src = await NhImageLoader.DecodeAsync(data, 300);
        if (cts.IsCancellationRequested || item != _item) return;
        if (src is not null) _image.Source = src;
        else if (_image.Source is null) _failed.Visibility = Visibility.Visible;
    }
}
