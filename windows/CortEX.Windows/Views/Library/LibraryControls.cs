using System.Runtime.InteropServices.WindowsRuntime;
using CortEX.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace CortEX.Views.Library;

using Settings = CortEX.Services.Settings;

/// Colours and small building blocks of the library pages.
public static class LibUi
{
    public static readonly Windows.UI.Color Blue = Windows.UI.Color.FromArgb(255, 0, 122, 255);
    public static readonly Windows.UI.Color Orange = Windows.UI.Color.FromArgb(255, 245, 130, 20);
    public static readonly Windows.UI.Color Green = Windows.UI.Color.FromArgb(255, 30, 170, 80);
    public static readonly Windows.UI.Color Red = Windows.UI.Color.FromArgb(255, 232, 17, 35);
    public static readonly Windows.UI.Color Purple = Windows.UI.Color.FromArgb(255, 150, 80, 220);

    public static Brush Res(string key) => (Brush)Application.Current.Resources[key];
    public static Brush Secondary => Res("TextFillColorSecondaryBrush");
    public static Brush Tertiary => Res("TextFillColorTertiaryBrush");
    public static Brush CardBackground => Res("CardBackgroundFillColorDefaultBrush");
    public static Brush CardStroke => Res("CardStrokeColorDefaultBrush");
    public static Brush Placeholder => Res("SubtleFillColorSecondaryBrush");

    public static SolidColorBrush Brush(Windows.UI.Color c, double opacity = 1) => new(c) { Opacity = opacity };

    public static FontIcon Icon(string glyph, double size = 14, Brush? fg = null)
    {
        var i = new FontIcon { Glyph = glyph, FontSize = size };
        if (fg is not null) i.Foreground = fg;
        return i;
    }

    public static Border Capsule(string text, Windows.UI.Color color, double size = 10, bool filled = false) => new()
    {
        Background = Brush(color, filled ? 1 : 0.15),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(5, 1, 5, 1),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text, FontSize = size, FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = filled ? new SolidColorBrush(Microsoft.UI.Colors.White) : Brush(color),
        },
    };

    public static Border PageBadge(string text, double size = 9) => new()
    {
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(3), Padding = new Thickness(4, 1, 4, 1), CornerRadius = new CornerRadius(3),
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(140, 0, 0, 0)),
        Child = new TextBlock { Text = text, FontSize = size, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) },
    };

    public static Border PlayBadge(double size = 10) => new()
    {
        Width = size * 2.2, Height = size * 2.2, CornerRadius = new CornerRadius(size * 1.1),
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(166, 0, 0, 0)),
        Child = new FontIcon { Glyph = "", FontSize = size, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) },
    };

    public static StackPanel EmptyState(string glyph, string title, string? description)
    {
        var p = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 420 };
        p.Children.Add(new FontIcon { Glyph = glyph, FontSize = 44, Foreground = Secondary });
        p.Children.Add(new TextBlock { Text = title, HorizontalAlignment = HorizontalAlignment.Center, Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });
        if (!string.IsNullOrEmpty(description))
            p.Children.Add(new TextBlock { Text = description, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Foreground = Secondary });
        return p;
    }

    public static MenuFlyoutItem Item(string text, string glyph, Action click, bool destructive = false, bool enabled = true)
    {
        var i = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
        if (destructive) i.Foreground = Brush(Red);
        i.Click += (_, _) => click();
        return i;
    }

    /// Encoded bytes → BitmapImage (UI thread), decoded at most `decodeWidth` logical px wide.
    public static async Task<BitmapImage?> Decode(byte[] bytes, int decodeWidth = 0, int decodeHeight = 0)
    {
        try
        {
            var bmp = new BitmapImage { DecodePixelType = DecodePixelType.Logical };
            if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            else if (decodeHeight > 0) bmp.DecodePixelHeight = decodeHeight;
            using var s = new InMemoryRandomAccessStream();
            await s.WriteAsync(bytes.AsBuffer());
            s.Seek(0);
            await bmp.SetSourceAsync(s);
            return bmp;
        }
        catch { return null; }
    }
}

/// Image loaded asynchronously from a file path or a bytes loader; stale loads are dropped (recycled cells),
/// decoded images of local files are kept in a small LRU.
public sealed partial class LocalImage : Grid
{
    private readonly Image _image = new() { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly FontIcon _placeholder = new() { Glyph = "", FontSize = 18, Opacity = 0.5 };
    private string? _key;
    private Func<CancellationToken, Task<byte[]?>>? _loader;
    private int _version;
    private CancellationTokenSource? _cts;

    private static readonly object CacheGate = new();
    private static readonly LinkedList<(string Key, ImageSource Image)> Lru = new();
    private static readonly Dictionary<string, LinkedListNode<(string, ImageSource)>> Map = [];
    private const int CacheLimit = 400;

    public int DecodeWidth { get; set; } = 240;
    public Stretch Stretch { get => _image.Stretch; set => _image.Stretch = value; }
    public bool ShowPlaceholderIcon { get => _placeholder.Visibility == Visibility.Visible; set => _placeholder.Visibility = value ? Visibility.Visible : Visibility.Collapsed; }

    public LocalImage()
    {
        Background = LibUi.Placeholder;
        Children.Add(_placeholder);
        Children.Add(_image);
        _placeholder.Foreground = LibUi.Secondary;
        Unloaded += (_, _) => _cts?.Cancel();
        Loaded += (_, _) =>
        {
            if (_key is not null && _image.Source is null && _loader is not null) Start();
        };
    }

    public void Clear() => SetSource(null, null);

    public void SetFile(string? path) =>
        SetSource(path is null ? null : $"{path}|{DecodeWidth}", path is null ? null : async ct =>
        {
            if (!File.Exists(path)) return null;
            return await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        });

    /// Re-run the loader (a file appeared, e.g. a page extracted later).
    public void Reload()
    {
        if (_key is null || _loader is null || _image.Source is not null) return;
        Start();
    }

    public void SetSource(string? key, Func<CancellationToken, Task<byte[]?>>? loader)
    {
        if (key == _key && (_image.Source is not null || _cts is { IsCancellationRequested: false })) return;
        _key = key;
        _loader = loader;
        _cts?.Cancel();
        _image.Source = null;
        _image.Opacity = 1;
        if (key is null || loader is null) return;
        lock (CacheGate)
        {
            if (Map.TryGetValue(key, out var node))
            {
                Lru.Remove(node);
                Lru.AddFirst(node);
                _image.Source = node.Value.Item2;
                return;
            }
        }
        Start();
    }

    private void Start()
    {
        var v = ++_version;
        var cts = _cts = new CancellationTokenSource();
        _ = Load(v, _key!, _loader!, cts.Token);
    }

    private async Task Load(int v, string key, Func<CancellationToken, Task<byte[]?>> loader, CancellationToken ct)
    {
        try
        {
            var bytes = await Task.Run(() => loader(ct), ct);
            if (v != _version || ct.IsCancellationRequested) return;
            if (bytes is null) { _cts = null; return; } // not there yet: the next SetSource retries
            var bmp = await LibUi.Decode(bytes, DecodeWidth);
            if (v != _version || bmp is null) return;
            _image.Source = bmp;
            lock (CacheGate)
            {
                if (!Map.ContainsKey(key))
                {
                    Map[key] = Lru.AddFirst((key, bmp));
                    while (Lru.Count > CacheLimit && Lru.Last is { } last)
                    {
                        Lru.RemoveLast();
                        Map.Remove(last.Value.Key);
                    }
                }
            }
            if (!AnimationsDisabled)
            {
                _image.Opacity = 0;
                var sb = new Storyboard();
                var a = new DoubleAnimation { From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(150) };
                Storyboard.SetTarget(a, _image);
                Storyboard.SetTargetProperty(a, "Opacity");
                sb.Children.Add(a);
                sb.Begin();
            }
        }
        catch { }
    }

    private static readonly Lazy<bool> NoAnimations = new(() =>
    {
        try { return !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled; } catch { return false; }
    });

    private static bool AnimationsDisabled => NoAnimations.Value;

    /// Forget cached images of a gallery folder (after delete / re-download).
    public static void Evict(string folder)
    {
        lock (CacheGate)
        {
            foreach (var k in Map.Keys.Where(k => k.StartsWith(folder, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                Lru.Remove(Map[k]);
                Map.Remove(k);
            }
        }
    }
}
