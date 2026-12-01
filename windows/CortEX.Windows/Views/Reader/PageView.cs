using CortEX.Services.Reader;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace CortEX.Views.Reader;

/// What a page view asks of the reader.
public interface IPageHost
{
    double EstimatedAspect { get; }
    void Reload(int index);
    void TogglePlay(int index);
}

/// One page: image, download progress (ring + percent, or a capsule over the thumbnail), error state
/// with Reload, "Translating..." badge and the ▶ button of animated WebP pages (spec §2.2).
/// FitWidth = vertical mode: the view is as wide as offered and as tall as the page's aspect needs
/// (estimated aspect until known, so the list doesn't jump). Otherwise it fills the given rect.
public sealed partial class PageView : Grid
{
    private static readonly SolidColorBrush Dim60 = new(Windows.UI.Color.FromArgb(0x99, 0, 0, 0));
    private static readonly SolidColorBrush Dim50 = new(Windows.UI.Color.FromArgb(0x80, 0, 0, 0));
    private static readonly SolidColorBrush White = new(Colors.White);
    private static readonly SolidColorBrush Gray = new(Windows.UI.Color.FromArgb(0xFF, 0xA0, 0xA0, 0xA0));

    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly StackPanel _loading;
    private readonly ProgressRing _loadingRing = new() { Width = 40, Height = 40, Foreground = White };
    private readonly TextBlock _loadingText = new() { Foreground = Gray, HorizontalAlignment = HorizontalAlignment.Center, FontSize = 13 };
    private readonly StackPanel _failed;
    private readonly TextBlock _failedTitle = new() { Foreground = White, FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _failedReason = new()
    {
        Foreground = Gray, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 320,
        TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
    };
    private readonly Border _capsule;
    private readonly ProgressBar _capsuleBar = new() { Width = 130, Maximum = 1, Foreground = White, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _capsuleText = new() { Foreground = White, FontSize = 11, FontFamily = new FontFamily("Consolas"), VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _placeholderSpinner;
    private readonly Border _translating;
    private readonly Button _play;
    private readonly Button _stop;

    private ReaderPage? _page;

    /// Vertical-list layout (fit width, height from aspect).
    public bool FitWidth { get; set; }
    public IPageHost? Host { get; set; }
    public ReaderPage? Page => _page;

    public PageView()
    {
        Background = new SolidColorBrush(Colors.Transparent);
        Children.Add(_image);

        _loading = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _loading.Children.Add(_loadingRing);
        _loading.Children.Add(_loadingText);
        Children.Add(_loading);

        var reload = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(20, 8, 20, 8),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { new FontIcon { Glyph = "", FontSize = 14 }, new TextBlock { Text = "Reload" } },
            },
        };
        reload.Click += (_, _) => { if (_page is { } p) Host?.Reload(p.Index); };
        _failed = new StackPanel
        {
            Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Children =
            {
                new FontIcon { Glyph = "", FontSize = 28, Foreground = new SolidColorBrush(Colors.Orange) },
                _failedTitle, _failedReason, reload,
            },
        };
        Children.Add(_failed);

        _capsule = new Border
        {
            Background = Dim60, CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 7, 12, 7),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 14), IsHitTestVisible = false, Visibility = Visibility.Collapsed,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { new ProgressRing { Width = 14, Height = 14, Foreground = White }, _capsuleBar, _capsuleText },
            },
        };
        Children.Add(_capsule);

        _placeholderSpinner = new Border
        {
            Background = Dim50, CornerRadius = new CornerRadius(16), Padding = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 8), IsHitTestVisible = false, Visibility = Visibility.Collapsed,
            Child = new ProgressRing { Width = 16, Height = 16, Foreground = White },
        };
        Children.Add(_placeholderSpinner);

        _translating = new Border
        {
            Background = Dim50, CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 5, 10, 5),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 0, 0), IsHitTestVisible = false, Visibility = Visibility.Collapsed,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children =
                {
                    new ProgressRing { Width = 12, Height = 12, Foreground = White },
                    new TextBlock { Text = "Translating...", FontSize = 11, Foreground = White },
                },
            },
        };
        Children.Add(_translating);

        _play = new Button
        {
            Width = 76, Height = 76, CornerRadius = new CornerRadius(38), Padding = new Thickness(0),
            Background = Dim50, BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Content = new FontIcon { Glyph = "", FontSize = 34, Foreground = White },
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(_play, "Play");
        ToolTipService.SetToolTip(_play, "Play (P)");
        _play.Click += (_, _) => { if (_page is { } p) Host?.TogglePlay(p.Index); };
        Children.Add(_play);

        _stop = new Button
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(18), Padding = new Thickness(0),
            Background = Dim50, BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 10, 10),
            Content = new FontIcon { Glyph = "", FontSize = 14, Foreground = White },
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(_stop, "Stop");
        ToolTipService.SetToolTip(_stop, "Stop (P)");
        _stop.Click += (_, _) => { if (_page is { } p) Host?.TogglePlay(p.Index); };
        Children.Add(_stop);
    }

    public void Bind(ReaderPage? page)
    {
        if (ReferenceEquals(page, _page)) { Update(); return; }
        if (_page is not null) _page.Changed -= OnChanged;
        _page = page;
        if (_page is not null) _page.Changed += OnChanged;
        Update();
        InvalidateMeasure();
    }

    private double _lastAspect;

    private void OnChanged(ReaderPage p)
    {
        if (!ReferenceEquals(p, _page)) return;
        Update();
        var aspect = p.Aspect ?? 0;
        if (aspect != _lastAspect) { _lastAspect = aspect; InvalidateMeasure(); }
    }

    /// Estimated aspect changed (pages whose size isn't known yet).
    public void Remeasure() => InvalidateMeasure();

    private void Update()
    {
        var p = _page;
        if (p is null)
        {
            _image.Source = null;
            _loading.Visibility = Visibility.Collapsed;
            _failed.Visibility = _capsule.Visibility = _placeholderSpinner.Visibility = Visibility.Collapsed;
            _translating.Visibility = _play.Visibility = _stop.Visibility = Visibility.Collapsed;
            return;
        }
        var source = p.Player is { Surface: { } s } && p.PlayerStarted ? s : p.Image;
        if (!ReferenceEquals(_image.Source, source)) _image.Source = source;

        var hasImage = source is not null;
        var downloading = p.Progress > 0 && p.Progress < 1;
        if (p.IsFailed && !hasImage)
        {
            _failed.Visibility = Visibility.Visible;
            _failedTitle.Text = $"Failed to load page {p.Index + 1}";
            _failedReason.Text = p.FailReason ?? "";
            _loading.Visibility = Visibility.Collapsed;
        }
        else
        {
            _failed.Visibility = Visibility.Collapsed;
            _loading.Visibility = hasImage ? Visibility.Collapsed : Visibility.Visible;
            if (!hasImage)
            {
                if (downloading)
                {
                    _loadingRing.IsIndeterminate = false;
                    _loadingRing.Value = p.Progress * 100;
                    _loadingText.Text = $"Page {p.Index + 1} · {(int)(p.Progress * 100)}%";
                }
                else
                {
                    _loadingRing.IsIndeterminate = true;
                    _loadingText.Text = $"Page {p.Index + 1}";
                }
            }
        }
        // over a thumbnail: download capsule, or the small "full image loading" spinner
        _capsule.Visibility = hasImage && downloading ? Visibility.Visible : Visibility.Collapsed;
        if (hasImage && downloading)
        {
            _capsuleBar.Value = p.Progress;
            _capsuleText.Text = $"{(int)(p.Progress * 100)}%";
        }
        _placeholderSpinner.Visibility = hasImage && !downloading && p.IsPlaceholder && p.IsLoading ? Visibility.Visible : Visibility.Collapsed;
        _translating.Visibility = p.IsTranslating ? Visibility.Visible : Visibility.Collapsed;
        _play.Visibility = p.CanPlay && p.Player is null && hasImage ? Visibility.Visible : Visibility.Collapsed;
        _stop.Visibility = p.Player is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// Displayed pixel aspect (h/w) of the page, or the estimate.
    public double Aspect => _page?.Aspect ?? Host?.EstimatedAspect ?? 1.42;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!FitWidth) return base.MeasureOverride(availableSize);
        var w = double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width;
        var h = Math.Max(1, w * Aspect);
        base.MeasureOverride(new Size(w, h));
        return new Size(w, h);
    }

    protected override Size ArrangeOverride(Size finalSize) => base.ArrangeOverride(finalSize);
}

/// Lays out one page (fills the area, the image fits inside) or a two-page spread (equal heights,
/// widths by aspect, the pair fitted and centred) for the paged reader (spec §3.6).
public sealed partial class SpreadPanel : Panel
{
    private List<(PageView view, Rect rect)> Layout(Size size)
    {
        var views = Children.OfType<PageView>().Where(v => v.Visibility == Visibility.Visible).ToList();
        var result = new List<(PageView, Rect)>();
        if (views.Count == 0) return result;
        if (views.Count == 1)
        {
            result.Add((views[0], new Rect(0, 0, size.Width, size.Height)));
            return result;
        }
        // width per unit height
        var a = views.Select(v => 1 / Math.Max(0.05, v.Aspect)).ToArray();
        var h = Math.Min(size.Height, size.Width / a.Sum());
        var x = (size.Width - a.Sum() * h) / 2;
        var y = (size.Height - h) / 2;
        for (var i = 0; i < views.Count; i++)
        {
            result.Add((views[i], new Rect(x, y, a[i] * h, h)));
            x += a[i] * h;
        }
        return result;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = new Size(double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width,
                            double.IsInfinity(availableSize.Height) ? 600 : availableSize.Height);
        foreach (var child in Children) if (child.Visibility != Visibility.Visible) child.Measure(new Size(0, 0));
        foreach (var (view, rect) in Layout(size)) view.Measure(new Size(rect.Width, rect.Height));
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children) if (child.Visibility != Visibility.Visible) child.Arrange(new Rect(0, 0, 0, 0));
        foreach (var (view, rect) in Layout(finalSize)) view.Arrange(rect);
        return finalSize;
    }
}
