using CortEX.Services;
using CortEX.Services.Nhentai;
using CortEX.Services.Reader;
using CortEX.Views.Nhentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Views.Library;

/// For You tab (iOS ForYouView): 16 nhentai recommendations (4 rows of 4) from favourites and searches (ForYouRecommender).
public sealed partial class ForYouPage : Page
{
    // view model state survives page re-creation
    private static List<NhGallery> _items = [];
    private static List<string> _seeds = [];
    private static string? _language;
    private static string? _error;
    private static readonly List<HashSet<int>> RecentHistory = [];
    private static Task? _running;

    private readonly DispatcherTimer _rateTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBlock _rateText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };

    public ForYouPage()
    {
        InitializeComponent();
        _rateTimer.Tick += (_, _) => Render();
        Loaded += (_, _) =>
        {
            NhRateLimiter.StatusChanged += OnRateStatus;
            if (_items.Count == 0 && _running is null && _error is null) _ = Refresh();
            else Render();
        };
        Unloaded += (_, _) =>
        {
            NhRateLimiter.StatusChanged -= OnRateStatus;
            _rateTimer.Stop();
        };
        SizeChanged += (_, _) => Render();
        var f5 = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = Windows.System.VirtualKey.F5 };
        f5.Invoked += (s, e) => { e.Handled = true; _ = Refresh(); };
        KeyboardAccelerators.Add(f5);
    }

    private void OnRateStatus() => DispatcherQueue.TryEnqueue(Render);

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = Refresh();

    private void Gacha_Click(object sender, RoutedEventArgs e) => Shell.Navigate(typeof(GachaPage));

    private async Task Refresh()
    {
        if (_running is { } r) { await r; return; }
        _running = Load();
        Render();
        try { await _running; }
        finally
        {
            _running = null;
            Render();
        }
    }

    private static async Task Load()
    {
        try
        {
            var recent = RecentHistory.SelectMany(s => s).ToHashSet();
            var res = await ForYouRecommender.RecommendAsync(recent);
            _items = res.Galleries;
            _seeds = res.SeedTags;
            _language = res.Language;
            _error = res.Galleries.Count == 0 ? "Nothing matched this time. Pull down to try other tags." : null;
            RecentHistory.Add(res.Galleries.Select(g => g.Id).ToHashSet());
            while (RecentHistory.Count > 4) RecentHistory.RemoveAt(0);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            _error = $"Couldn't load recommendations: {e.Message}";
            LogManager.Shared.Log("ForYou", _error);
        }
    }

    private void Render()
    {
        var loading = _running is not null;
        Spinner.IsActive = loading;
        Spinner.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        Body.Children.Clear();

        if (_seeds.Count > 0 || _language is not null)
        {
            Body.Children.Add(new TextBlock { Text = "Based on your favorites and searches", FontSize = 12, Foreground = LibUi.Secondary });
            var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (_language is { } lang) chips.Children.Add(Chip("", char.ToUpper(lang[0]) + lang[1..]));
            foreach (var s in _seeds) chips.Children.Add(Chip("", s));
            Body.Children.Add(new ScrollViewer
            {
                Content = chips, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled,
            });
        }

        if (loading && NhRateLimiter.Status is { } st && st.WaitingUntil > DateTime.UtcNow)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(LibUi.Icon("", 12, LibUi.Secondary));
            _rateText.Text = $"Waiting for nhentai's request limit (about {Math.Ceiling((st.WaitingUntil - DateTime.UtcNow).TotalSeconds)}s)…";
            _rateText.Foreground = LibUi.Secondary;
            row.Children.Add(_rateText);
            Body.Children.Add(row);
            if (!_rateTimer.IsEnabled) _rateTimer.Start();
        }
        else _rateTimer.Stop();

        var width = Math.Max(300, ActualWidth - 40);
        var cols = CortEX.Views.Common.GalleryGridSizing.Columns(width, 10);
        var cell = Math.Floor((width - 10 * (cols - 1)) / cols);
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 14 };
        for (var c = 0; c < cols; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (_items.Count == 0 && loading)
        {
            for (var i = 0; i < ForYouRecommender.Count; i++) Place(grid, i, cols, new Border { Height = cell / 0.7, CornerRadius = new CornerRadius(10), Background = LibUi.Placeholder });
            Body.Children.Add(grid);
            return;
        }
        if (_items.Count == 0)
        {
            var empty = LibUi.EmptyState("", "No recommendations yet",
                _error ?? "Favorite some works or search by tag on nhentai, then pull down to refresh.");
            empty.Margin = new Thickness(0, 60, 0, 0);
            Body.Children.Add(empty);
            return;
        }
        for (var i = 0; i < _items.Count; i++) Place(grid, i, cols, Tile(_items[i], cell));
        Body.Children.Add(grid);
        if (_error is not null) Body.Children.Add(new TextBlock { Text = _error, FontSize = 12, Foreground = LibUi.Secondary, TextWrapping = TextWrapping.Wrap });
    }

    private static void Place(Grid grid, int i, int cols, FrameworkElement el)
    {
        while (grid.RowDefinitions.Count <= i / cols) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumn(el, i % cols);
        Grid.SetRow(el, i / cols);
        grid.Children.Add(el);
    }

    private static Border Chip(string glyph, string text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        sp.Children.Add(LibUi.Icon(glyph, 11));
        sp.Children.Add(new TextBlock { Text = text, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Medium });
        return new Border
        {
            Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"], Opacity = 1,
            CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 4, 10, 4), Child = new Border { Child = sp },
            BackgroundSizing = BackgroundSizing.InnerBorderEdge,
        }.WithAccentTint();
    }

    private static FrameworkElement Tile(NhGallery g, double width)
    {
        var sp = new StackPanel { Spacing = 6 };
        var cover = new Grid { Height = width / 0.7, CornerRadius = new CornerRadius(10) };
        var img = new LocalImage { DecodeWidth = 300 };
        if (NhentaiClient.CardCoverURL(g) is { } key) img.SetSource(key, ct => NhentaiClient.LoadCardCoverAsync(g, ct));
        cover.Children.Add(img);
        var pages = LibUi.PageBadge($"{g.NumPages}P", 11);
        pages.CornerRadius = new CornerRadius(8);
        pages.Margin = new Thickness(6);
        cover.Children.Add(pages);
        if (g.TagIDs?.Contains(NhTagIds.FullColor) == true || g.Tags?.Any(t => t.Name == "full color") == true)
            cover.Children.Add(new RainbowCorner(34));
        if (NhLanguage.Of(g) is { } lang) cover.Children.Add(new CortEX.Views.Common.LanguageCorner(lang, 34));
        sp.Children.Add(cover);
        sp.Children.Add(new TextBlock { Text = g.EnglishTitle, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
        var host = new Button
        {
            Content = sp, Padding = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        host.Click += (_, _) => Shell.Navigate(typeof(NhentaiDetailPage), g);
        host.RightTapped += (_, e) => { e.Handled = true; NhPreviewFlyout.Show(host, g, LaunchRoute.NhList); };
        return host;
    }
}

internal static class ForYouUiExt
{
    /// Accent at 14% behind the chip content.
    public static Border WithAccentTint(this Border b)
    {
        if (Application.Current.Resources["AccentFillColorDefaultBrush"] is SolidColorBrush accent)
            b.Background = new SolidColorBrush(accent.Color) { Opacity = 0.14 };
        return b;
    }
}
