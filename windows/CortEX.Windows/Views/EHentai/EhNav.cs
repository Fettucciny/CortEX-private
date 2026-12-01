using System.Collections.ObjectModel;
using CortEX.Services;
using CortEX.Services.EHentai;
using CortEX.Services.Reader;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Views.EHentai;

/// Navigation from E-H cards and pages (iOS TagSearch / UploaderSearch / Gallery destinations).
public static class EhNav
{
    public static void OpenDetail(EhGallery g) => Shell.Navigate(typeof(EhGalleryDetailPage), g);

    public static void OpenSearch(EhSearchRequest r) => Shell.Navigate(typeof(EhTagSearchPage), r);

    public static void OpenReader(EhGalleryContext ctx, int page, LaunchRoute route)
    {
        EhHooks.RecordGalleryOpened(ctx.Gallery, ctx.Host);
        Shell.OpenReader(new EhReaderSource(ctx), page, route);
    }

    private static Style? _presenterStyle;

    private static Style PresenterStyle => _presenterStyle ??= new Style(typeof(FlyoutPresenter))
    {
        Setters =
        {
            new Setter(FrameworkElement.MaxWidthProperty, 640.0),
            new Setter(FrameworkElement.MaxHeightProperty, 680.0),
            new Setter(Control.PaddingProperty, new Thickness(16)),
            new Setter(Control.CornerRadiusProperty, new CornerRadius(16)),
            new Setter(ScrollViewer.VerticalScrollModeProperty, ScrollMode.Disabled),
            new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled),
        },
    };

    /// Long-press / right-click page preview (GalleryPreviewOverlay) as a flyout next to the card.
    public static void ShowPreview(FrameworkElement anchor, EhGallery g)
    {
        var panel = new EhPreviewPanel(g, EhCredentials.CurrentHost);
        var fly = new Flyout { Content = panel, Placement = FlyoutPlacementMode.Auto, FlyoutPresenterStyle = PresenterStyle };
        panel.CloseRequested += fly.Hide;
        fly.ShowAt(anchor);
    }

    public static async Task ShowLoginAsync()
    {
        if (Shell.Host?.XamlRoot is not { } root) return;
        try { await new EhLoginDialog { XamlRoot = root }.ShowAsync(); }
        catch (Exception e) { LogManager.Shared.Log("Auth", $"login dialog: {e.Message}"); }
    }

    /// Column count / cell width for a width-adaptive grid.
    public static (int Cols, double CellWidth) GridColumns(double width, double minCell, double spacing, int minCols = 2)
    {
        if (width <= 0) return (minCols, minCell);
        var cols = Math.Max(minCols, (int)Math.Floor((width + spacing) / (minCell + spacing)));
        return (cols, Math.Floor((width - spacing * (cols - 1)) / cols) - 0.5);
    }
}

/// One page thumbnail (ThumbnailCellView): cropped sprite, page-number badge; index 0 shows the cover
/// while loading.
public sealed partial class EhThumbCell : Grid
{
    private readonly EhAsyncImage _image = new() { DecodeHeight = 0 };
    private readonly EhAsyncImage _placeholder = new() { DecodeHeight = 240 };
    private readonly TextBlock _num = new() { FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
    private EhGalleryContext? _ctx;
    private int _index;
    private Action<int>? _open;

    public EhThumbCell()
    {
        CornerRadius = new CornerRadius(6);
        Background = EhUi.Placeholder;
        Children.Add(_placeholder);
        Children.Add(_image);
        Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(3), Padding = new Thickness(4, 1, 4, 1), CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(153, 0, 0, 0)), Child = _num,
        });
        _image.ImageChanged += has => _placeholder.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        Tapped += (_, e) => { e.Handled = true; _open?.Invoke(_index); };
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        KeyDown += (_, e) =>
        {
            if (e.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space) { e.Handled = true; _open?.Invoke(_index); }
        };
    }

    protected override Microsoft.UI.Xaml.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        new EhInvokePeer(this, () => _open?.Invoke(_index));

    public void Bind(EhGalleryContext ctx, int index, Action<int> open)
    {
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, $"Page {index + 1}");
        _ctx = ctx;
        _index = index;
        _open = open;
        _num.Text = (index + 1).ToString();
        _placeholder.Visibility = Visibility.Visible;
        if (index == 0 && ctx.Gallery.CoverURL is { } cover && ImageCache.Shared.Memory(cover) is not null) _placeholder.SetCover(cover);
        else _placeholder.SetSource(null, null);
        var local = EhHooks.LocalPagePath(ctx.Gallery.Gid, index);
        _image.SetSource($"ehthumb:{ctx.Gallery.Gid}:{ctx.Host}:{index}", ct => LoadAsync(ctx, index, local, ct));
    }

    private static async Task<byte[]?> LoadAsync(EhGalleryContext ctx, int index, string? local, CancellationToken ct)
    {
        if (local is not null && File.Exists(local))
        {
            try { return await File.ReadAllBytesAsync(local, ct); } catch { }
        }
        return await ctx.GetThumbAsync(index, ct);
    }
}

/// Content of the page-preview flyout.
public sealed partial class EhPreviewPanel : UserControl
{
    public event Action? CloseRequested;
    private readonly EhGalleryContext _ctx;
    private readonly Grid _body = new();
    private readonly ObservableCollection<int> _items = [];
    private bool _loading;

    public EhPreviewPanel(EhGallery gallery, EhHost host)
    {
        _ctx = EhGalleryContext.For(gallery, host);
        Width = 560;
        Height = 560;
        var root = new Grid { RowSpacing = 10 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock { Text = gallery.Title, FontWeight = Microsoft.UI.Text.FontWeights.Bold, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
        var close = new Button { Content = EhUi.Icon("", 12), Padding = new Thickness(6), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
        ToolTipService.SetToolTip(close, "Close");
        close.Click += (_, _) => CloseRequested?.Invoke();
        Grid.SetColumn(close, 1);
        header.Children.Add(close);
        root.Children.Add(header);
        Grid.SetRow(_body, 1);
        root.Children.Add(_body);
        Content = root;
        Loaded += async (_, _) => await LoadAsync();
    }

    private void ShowBody(UIElement e) { _body.Children.Clear(); _body.Children.Add(e); }

    private async Task LoadAsync()
    {
        if (_loading) return;
        _loading = true;
        ShowBody(new ProgressRing { IsActive = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        try
        {
            if (_ctx.KnownThumbCount == 0) await _ctx.EnsurePageAsync(0);
        }
        catch (Exception e)
        {
            var p = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            p.Children.Add(EhUi.Icon("", 32, EhUi.Brush(EhUi.Orange)));
            p.Children.Add(new TextBlock { Text = e.Message, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center });
            ShowBody(p);
            return;
        }
        finally { _loading = false; }

        if (_ctx.KnownThumbCount == 0)
        {
            var empty = EhUi.EmptyState("", "Failed to fetch thumbnail info", "May be an outdated gallery");
            var read = new Button { Content = "Read from page 1", HorizontalAlignment = HorizontalAlignment.Center, Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
            read.Click += (_, _) => Open(0);
            empty.Children.Add(read);
            ShowBody(empty);
            return;
        }

        var layout = new UniformGridLayout { MinItemWidth = 100, MinItemHeight = 120, MinColumnSpacing = 6, MinRowSpacing = 6, ItemsStretch = UniformGridLayoutItemsStretch.Fill };
        var factory = new EhElementFactory(() => new EhThumbCell(), (el, d) => ((EhThumbCell)el).Bind(_ctx, (int)d, Open));
        var repeater = new ItemsRepeater { Layout = layout, ItemsSource = _items, ItemTemplate = factory };
        repeater.ElementPrepared += (_, a) => Grow(a.Index);
        var scroll = new ScrollViewer { Content = repeater, Padding = new Thickness(0, 0, 12, 0) };
        scroll.SizeChanged += (_, e) =>
        {
            var (_, w) = EhNav.GridColumns(e.NewSize.Width - 12, 100, 6, 3);
            factory.SetCellSize(repeater, layout, w, 120);
        };
        _items.Clear();
        Grow(-1);
        ShowBody(scroll);
    }

    /// visible starts at 20 and grows by 20 near the end (ceiling = page count, or thumbs + 20 if unknown).
    private void Grow(int preparedIndex)
    {
        var ceiling = _ctx.PageCount > 0 ? _ctx.PageCount : _ctx.KnownThumbCount + 20;
        if (_items.Count > 0 && preparedIndex < _items.Count - 6) return;
        var target = Math.Min(ceiling, _items.Count == 0 ? Math.Min(20, Math.Max(_ctx.PageCount, _ctx.KnownThumbCount)) : _items.Count + 20);
        if (target <= _items.Count) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            for (var i = _items.Count; i < target; i++) _items.Add(i);
        });
    }

    private void Open(int index)
    {
        CloseRequested?.Invoke();
        EhNav.OpenReader(_ctx, index, LaunchRoute.OnlineList);
    }
}
