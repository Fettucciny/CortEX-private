using CortEX.Services;
using CortEX.Services.EHentai;
using CortEX.Views.EHentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace CortEX.Views.Library;

using Settings = CortEX.Services.Settings;

/// Gacha (iOS GachaView, unreachable there; here a button on For You): draw random E-H favourites.
/// The full-screen tile animation is simplified to a short cover shuffle ("Skip animation" skips it).
public sealed partial class GachaPage : Page
{
    private Grid _root => Host;
    private List<EhGallery> _pool = [];

    public GachaPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _pool = EhFavoritesCache.All;
            ShowIdle();
        };
    }

    private void ShowIdle()
    {
        _root.Children.Clear();
        var sp = new StackPanel { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 320 };
        sp.Children.Add(new TextBlock { Text = "Gacha", Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });
        if (_pool.Count == 0)
        {
            sp.Children.Add(LibUi.EmptyState("", "Add some favorites first,\nthen try again", null));
            _root.Children.Add(sp);
            return;
        }
        var card = new Border
        {
            Width = 280, Height = 260, CornerRadius = new CornerRadius(16), Background = LibUi.CardBackground,
            BorderBrush = LibUi.CardStroke, BorderThickness = new Thickness(1),
        };
        var inner = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Spacing = 8 };
        inner.Children.Add(new FontIcon { Glyph = "", FontSize = 80, Foreground = LibUi.Secondary });
        inner.Children.Add(new TextBlock { Text = "？？？", FontSize = 22, HorizontalAlignment = HorizontalAlignment.Center });
        card.Child = inner;
        sp.Children.Add(card);
        sp.Children.Add(GradientButton("Spin Gacha", "", LibUi.Purple, Windows.UI.Color.FromArgb(255, 240, 80, 160), () => _ = Spin(1)));
        sp.Children.Add(GradientButton("10x Gacha", "", LibUi.Orange, Windows.UI.Color.FromArgb(255, 250, 200, 40), () => _ = Spin(10)));
        sp.Children.Add(new TextBlock { Text = $"{_pool.Count} favorites to draw from", FontSize = 12, Foreground = LibUi.Secondary, HorizontalAlignment = HorizontalAlignment.Center });
        var skip = new CheckBox { Content = "Skip animation", IsChecked = Settings.GetBool(Keys.GachaSkipEffect), HorizontalAlignment = HorizontalAlignment.Center };
        skip.Click += (_, _) => Settings.Set(Keys.GachaSkipEffect, skip.IsChecked == true);
        sp.Children.Add(skip);
        _root.Children.Add(sp);
    }

    private static Button GradientButton(string text, string glyph, Windows.UI.Color a, Windows.UI.Color b, Action click)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        content.Children.Add(LibUi.Icon(glyph, 16, new SolidColorBrush(Microsoft.UI.Colors.White)));
        content.Children.Add(new TextBlock { Text = text, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) });
        var brush = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 0) };
        brush.GradientStops.Add(new GradientStop { Color = a, Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = b, Offset = 1 });
        var btn = new Button
        {
            Content = content, Background = brush, CornerRadius = new CornerRadius(16), Height = 48, MaxWidth = 280,
            HorizontalAlignment = HorizontalAlignment.Stretch, BorderThickness = new Thickness(0),
        };
        btn.Click += (_, _) => click();
        return btn;
    }

    private async Task Spin(int count)
    {
        var results = count == 1
            ? [_pool[Random.Shared.Next(_pool.Count)]]
            : _pool.OrderBy(_ => Random.Shared.Next()).Take(Math.Min(10, _pool.Count)).ToList();
        var cached = _pool.Where(g => g.CoverURL is { } u && (ImageCache.Shared.Memory(u) is not null)).ToList();
        if (!Settings.GetBool(Keys.GachaSkipEffect) && cached.Count > 0 && !EcoModeOn)
        {
            // short shuffle of cached covers
            _root.Children.Clear();
            var img = new LocalImage { Width = 200, Height = 280, CornerRadius = new CornerRadius(12), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            _root.Children.Add(img);
            for (var i = 0; i < 18; i++)
            {
                var g = cached[Random.Shared.Next(cached.Count)];
                img.SetSource(g.CoverURL!, ct => EhUi.CoverBytes(g.CoverURL!, ct));
                await Task.Delay(60 + i * 8);
            }
        }
        ShowResults(results, count);
    }

    private static bool EcoModeOn => Services.AppShell.EcoMode.IsEnabled;

    private void ShowResults(List<EhGallery> results, int requested)
    {
        _root.Children.Clear();
        var sp = new StackPanel { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Center };
        if (requested == 1)
        {
            var g = results[0];
            var cover = new LocalImage { Width = 200, Height = 280, CornerRadius = new CornerRadius(12), DecodeWidth = 400 };
            if (g.CoverURL is { } u) cover.SetSource(u, ct => EhUi.CoverBytes(u, ct));
            cover.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(cover);
            var title = new TextBlock { Text = g.Title, MaxWidth = 320, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextAlignment = TextAlignment.Center, FontWeight = Microsoft.UI.Text.FontWeights.Medium };
            if (ReadHistoryStore.GrayOutRead && ReadHistoryStore.IsRead(g.ReadKey)) title.Foreground = LibUi.Secondary;
            sp.Children.Add(title);
            if (g.Rating > 0)
            {
                var stars = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
                for (var i = 0; i < 5; i++)
                {
                    var r = g.Rating - i;
                    stars.Children.Add(LibUi.Icon(r >= 1 ? "" : r >= 0.5 ? "" : "", 12, LibUi.Brush(LibUi.Orange)));
                }
                sp.Children.Add(stars);
            }
            sp.Children.Add(new TextBlock { Text = $"{g.PageCount} pages", FontSize = 12, Foreground = LibUi.Secondary, HorizontalAlignment = HorizontalAlignment.Center });
            var read = new Button { Content = "Read / Details", HorizontalAlignment = HorizontalAlignment.Stretch, Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
            read.Click += (_, _) => EhNav.OpenDetail(g);
            sp.Children.Add(read);
        }
        else
        {
            sp.Children.Add(new TextBlock { Text = "10x Gacha Results", Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"], HorizontalAlignment = HorizontalAlignment.Center });
            if (_pool.Count < 10)
                sp.Children.Add(new TextBlock { Text = $"Not enough works, showing {results.Count}", Foreground = LibUi.Brush(LibUi.Orange), HorizontalAlignment = HorizontalAlignment.Center });
            var wrap = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 160, ItemHeight = 250, HorizontalAlignment = HorizontalAlignment.Center, MaximumRowsOrColumns = 5 };
            foreach (var g in results)
            {
                var cell = new StackPanel { Spacing = 4, Margin = new Thickness(5) };
                var img = new LocalImage { Height = 200, CornerRadius = new CornerRadius(8), DecodeWidth = 300 };
                if (g.CoverURL is { } u) img.SetSource(u, ct => EhUi.CoverBytes(u, ct));
                cell.Children.Add(img);
                cell.Children.Add(new TextBlock { Text = g.Title, FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
                cell.Tapped += (_, _) => EhNav.OpenDetail(g);
                wrap.Children.Add(cell);
            }
            sp.Children.Add(wrap);
        }
        var again = new Button { Content = requested == 1 ? "Again" : "Again (10x)", HorizontalAlignment = HorizontalAlignment.Stretch, MaxWidth = 320 };
        again.Click += (_, _) => _ = Spin(requested);
        sp.Children.Add(again);
        var top = new Button { Content = "Back to top", HorizontalAlignment = HorizontalAlignment.Stretch, MaxWidth = 320 };
        top.Click += (_, _) => ShowIdle();
        sp.Children.Add(top);
        sp.Opacity = 0;
        _root.Children.Add(sp);
        var sb = new Storyboard();
        var a = new DoubleAnimation { From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(300) };
        Storyboard.SetTarget(a, sp);
        Storyboard.SetTargetProperty(a, "Opacity");
        sb.Children.Add(a);
        sb.Begin();
    }
}
