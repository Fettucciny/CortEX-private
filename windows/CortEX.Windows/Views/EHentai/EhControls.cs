using System.Runtime.InteropServices.WindowsRuntime;
using CortEX.Services;
using CortEX.Services.EHentai;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace CortEX.Views.EHentai;

/// Small shared UI helpers for the E-H screens.
public static class EhUi
{
    public static Brush Res(string key) => (Brush)Application.Current.Resources[key];
    public static Brush Secondary => Res("TextFillColorSecondaryBrush");
    public static Brush Primary => Res("TextFillColorPrimaryBrush");
    public static Brush CardBackground => Res("CardBackgroundFillColorDefaultBrush");
    public static Brush CardStroke => Res("CardStrokeColorDefaultBrush");
    public static Brush Placeholder => Res("SubtleFillColorSecondaryBrush");

    public static SolidColorBrush Brush(Windows.UI.Color c, double opacity = 1) => new(c) { Opacity = opacity };
    public static readonly Windows.UI.Color Blue = Windows.UI.Color.FromArgb(255, 0, 122, 255);
    public static readonly Windows.UI.Color Red = Windows.UI.Color.FromArgb(255, 232, 17, 35);
    public static readonly Windows.UI.Color Green = Windows.UI.Color.FromArgb(255, 16, 160, 70);
    public static readonly Windows.UI.Color Orange = Windows.UI.Color.FromArgb(255, 245, 130, 20);
    public static readonly Windows.UI.Color Yellow = Windows.UI.Color.FromArgb(255, 255, 196, 0);

    /// Category pill (TintedBadge): coloured text on the same colour at 16 %.
    public static Border CategoryBadge(EhCategory? cat, double fontSize = 11, bool shortName = false)
    {
        var color = cat?.Color ?? Colors.Gray;
        return new Border
        {
            Background = Brush(color, 0.16),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = cat is null ? "?" : shortName ? cat.ShortName : cat.Raw,
                FontSize = fontSize, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Brush(color), MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
            },
        };
    }

    /// Encoded bytes → BitmapImage (UI thread). decodeHeight in logical px (0 = full size).
    public static async Task<BitmapImage?> DecodeAsync(byte[] bytes, int decodeHeight = 0, int decodeWidth = 0)
    {
        try
        {
            var bmp = new BitmapImage { DecodePixelType = DecodePixelType.Logical };
            if (decodeHeight > 0) bmp.DecodePixelHeight = decodeHeight;
            else if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            using var s = new InMemoryRandomAccessStream();
            await s.WriteAsync(bytes.AsBuffer());
            s.Seek(0);
            await bmp.SetSourceAsync(s);
            return bmp;
        }
        catch { return null; }
    }

    private static readonly SemaphoreSlim CoverSlots = new(20, 20);

    /// Cover / list thumbnail bytes (memory → disk → network; ≤ 20 at once with Safety Mode).
    public static Task<byte[]?> CoverBytes(string url, CancellationToken ct)
    {
        if (ImageCache.Shared.Memory(url) is { } m) return Task.FromResult<byte[]?>(m);
        return ImageCache.Shared.Get(url, async c =>
        {
            var gated = EhSafety.IsEnabled;
            if (gated) await CoverSlots.WaitAsync(c).ConfigureAwait(false);
            try { return await EhClient.FetchThumbData(url, EhHost.ExHentai, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException) { return null; }
            finally { if (gated) CoverSlots.Release(); }
        }, ct);
    }

    public static void Copy(string text)
    {
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
        Shell.ShowToast("Copied");
    }

    public static FontIcon Icon(string glyph, double size = 16, Brush? fg = null)
    {
        var i = new FontIcon { Glyph = glyph, FontSize = size };
        if (fg is not null) i.Foreground = fg;
        return i;
    }

    /// Empty-state block (ContentUnavailableView).
    public static StackPanel EmptyState(string glyph, string title, string? description)
    {
        var p = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 420 };
        p.Children.Add(new FontIcon { Glyph = glyph, FontSize = 40, Foreground = Secondary });
        p.Children.Add(new TextBlock { Text = title, HorizontalAlignment = HorizontalAlignment.Center, Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });
        if (!string.IsNullOrEmpty(description))
            p.Children.Add(new TextBlock { Text = description, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Foreground = Secondary });
        return p;
    }

    /// Card container (GroupBox look): padding 14, corner 12, optional title.
    public static Border Card(string? title, UIElement content)
    {
        var sp = new StackPanel { Spacing = 10 };
        if (title is not null)
            sp.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 14 });
        sp.Children.Add(content);
        return new Border
        {
            Background = CardBackground, BorderBrush = CardStroke, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(14), Child = sp,
        };
    }
}

/// Image that loads encoded bytes asynchronously; safe with recycled list cells (stale loads are dropped).
public sealed partial class EhAsyncImage : Grid
{
    private readonly Image _image = new() { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private string? _key;
    private int _version;
    private CancellationTokenSource? _cts;

    /// Decode height in logical px (0 = use DecodeWidth / full size).
    public int DecodeHeight { get; set; } = 330;
    public int DecodeWidth { get; set; }
    public Stretch Stretch { get => _image.Stretch; set => _image.Stretch = value; }
    public bool HasImage => _image.Source is not null;
    public event Action<bool>? ImageChanged;

    public EhAsyncImage()
    {
        Children.Add(_image);
        Unloaded += (_, _) => { _cts?.Cancel(); };
        Loaded += (_, _) =>
        {
            // reload if a cancelled load left the cell empty
            if (_key is not null && _image.Source is null && _loader is not null) Start(_loader);
        };
    }

    private Func<CancellationToken, Task<byte[]?>>? _loader;

    public void SetCover(string? url) => SetSource(url, url is null ? null : ct => EhUi.CoverBytes(url, ct));

    public void SetSource(string? key, Func<CancellationToken, Task<byte[]?>>? loader)
    {
        if (key == _key && (_image.Source is not null || _cts is { IsCancellationRequested: false })) return;
        _key = key;
        _loader = loader;
        _cts?.Cancel();
        _image.Source = null;
        ImageChanged?.Invoke(false);
        if (key is null || loader is null) return;
        Start(loader);
    }

    private void Start(Func<CancellationToken, Task<byte[]?>> loader)
    {
        var v = ++_version;
        var cts = _cts = new CancellationTokenSource();
        _ = Load(v, loader, cts.Token);
    }

    private async Task Load(int v, Func<CancellationToken, Task<byte[]?>> loader, CancellationToken ct)
    {
        try
        {
            var bytes = await Task.Run(() => loader(ct), ct);
            if (v != _version || bytes is null || ct.IsCancellationRequested) return;
            var bmp = await EhUi.DecodeAsync(bytes, DecodeHeight, DecodeWidth);
            if (v != _version || bmp is null) return;
            _image.Source = bmp;
            ImageChanged?.Invoke(true);
        }
        catch { }
    }
}

/// 5 stars, filled continuously to rating/5 (StarRatingBar).
public sealed partial class EhStarBar : Grid
{
    private readonly StackPanel _back = new() { Orientation = Orientation.Horizontal, Spacing = 1 };
    private readonly StackPanel _front = new() { Orientation = Orientation.Horizontal, Spacing = 1 };
    private double _size = 10;
    private double _rating;

    public EhStarBar()
    {
        Children.Add(_back);
        Children.Add(_front);
        VerticalAlignment = VerticalAlignment.Center;
        Build();
    }

    public double StarSize { get => _size; set { _size = value; Build(); } }
    public double Rating { get => _rating; set { _rating = value; UpdateClip(); } }

    private void Build()
    {
        _back.Children.Clear(); _front.Children.Clear();
        for (var i = 0; i < 5; i++)
        {
            _back.Children.Add(new FontIcon { Glyph = "", FontSize = _size, Foreground = EhUi.Secondary, Opacity = 0.35 });
            _front.Children.Add(new FontIcon { Glyph = "", FontSize = _size, Foreground = EhUi.Brush(EhUi.Yellow) });
        }
        Width = 5 * _size + 4;
        Height = _size + 2;
        UpdateClip();
    }

    private void UpdateClip() =>
        _front.Clip = new RectangleGeometry { Rect = new Rect(0, 0, Math.Clamp(_rating / 5, 0, 1) * (5 * _size + 4), _size + 4) };
}

/// Rainbow wedge in a cover's top-right corner (full-colour galleries).
public sealed partial class EhRainbowCorner : Grid
{
    public EhRainbowCorner(double size)
    {
        Width = size; Height = size;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        IsHitTestVisible = false;
        var gradient = new LinearGradientBrush { StartPoint = new Point(0, 1), EndPoint = new Point(1, 0) };
        string[] hex = ["FF3B30", "FF9500", "FFCC00", "34C759", "007AFF", "AF52DE"];
        for (var i = 0; i < hex.Length; i++)
            gradient.GradientStops.Add(new GradientStop
            {
                Color = Windows.UI.Color.FromArgb(255, Convert.ToByte(hex[i][..2], 16), Convert.ToByte(hex[i][2..4], 16), Convert.ToByte(hex[i][4..], 16)),
                Offset = i / (double)(hex.Length - 1),
            });
        var tri = new Polygon { Fill = gradient, Points = { new Point(0, 0), new Point(size, 0), new Point(size, size) } };
        var edge = new Line { X1 = 0, Y1 = 0, X2 = size, Y2 = size, Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(217, 255, 255, 255)), StrokeThickness = 1 };
        Children.Add(tri);
        Children.Add(edge);
    }
}

/// Simple wrapping panel (tag chips, category chips).
public sealed partial class EhWrapPanel : Panel
{
    public double HorizontalSpacing { get; set; } = 6;
    public double VerticalSpacing { get; set; } = 6;

    protected override Size MeasureOverride(Size availableSize)
    {
        double x = 0, y = 0, lineH = 0, maxW = 0;
        foreach (var c in Children)
        {
            c.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            var d = c.DesiredSize;
            if (x > 0 && x + d.Width > availableSize.Width) { y += lineH + VerticalSpacing; x = 0; lineH = 0; }
            x += d.Width + HorizontalSpacing;
            lineH = Math.Max(lineH, d.Height);
            maxW = Math.Max(maxW, x - HorizontalSpacing);
        }
        return new Size(double.IsInfinity(availableSize.Width) ? maxW : Math.Min(maxW, availableSize.Width), y + lineH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0, y = 0, lineH = 0;
        foreach (var c in Children)
        {
            var d = c.DesiredSize;
            if (x > 0 && x + d.Width > finalSize.Width) { y += lineH + VerticalSpacing; x = 0; lineH = 0; }
            c.Arrange(new Rect(x, y, Math.Min(d.Width, finalSize.Width), d.Height));
            x += d.Width + HorizontalSpacing;
            lineH = Math.Max(lineH, d.Height);
        }
        return finalSize;
    }
}

/// Code-only element factory for ItemsRepeater (creates / recycles cells and hands them the data item).
/// Cells get an explicit size (UniformGridLayout otherwise sizes every slot from the first cell's
/// unconstrained desired size).
public sealed partial class EhElementFactory(Func<UIElement> create, Action<UIElement, object> bind) : IElementFactory
{
    private readonly Stack<UIElement> _pool = new();
    private double _w, _h;

    /// Set the cell size (and the layout's slot size) and resize the realized cells.
    public void SetCellSize(ItemsRepeater? repeater, UniformGridLayout layout, double w, double h)
    {
        if (w <= 0 || h <= 0 || (Math.Abs(w - _w) < 0.25 && Math.Abs(h - _h) < 0.25)) return;
        _w = w; _h = h;
        layout.MinItemWidth = w;
        layout.MinItemHeight = h;
        if (repeater is null) return;
        var n = VisualTreeHelper.GetChildrenCount(repeater);
        for (var i = 0; i < n; i++)
            if (VisualTreeHelper.GetChild(repeater, i) is FrameworkElement fe) { fe.Width = w; fe.Height = h; }
    }

    public UIElement GetElement(ElementFactoryGetArgs args)
    {
        var el = _pool.Count > 0 ? _pool.Pop() : create();
        if (el is FrameworkElement fe && _w > 0) { fe.Width = _w; fe.Height = _h; }
        bind(el, args.Data);
        return el;
    }

    public void RecycleElement(ElementFactoryRecycleArgs args) => _pool.Push(args.Element);
}

/// Automation peer for clickable cards: exposes Invoke (screen readers, UI automation) as a button.
public sealed partial class EhInvokePeer(FrameworkElement owner, Action invoke)
    : Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer(owner), Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider
{
    protected override object? GetPatternCore(Microsoft.UI.Xaml.Automation.Peers.PatternInterface p) =>
        p == Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke ? this : base.GetPatternCore(p);

    protected override Microsoft.UI.Xaml.Automation.Peers.AutomationControlType GetAutomationControlTypeCore() =>
        Microsoft.UI.Xaml.Automation.Peers.AutomationControlType.Button;

    protected override string GetClassNameCore() => owner.GetType().Name;

    public void Invoke() => invoke();
}
