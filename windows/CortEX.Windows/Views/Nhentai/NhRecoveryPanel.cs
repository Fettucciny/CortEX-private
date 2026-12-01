using CortEX.Services;
using CortEX.Services.Nhentai;
using CortEX.Services.Reader;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace CortEX.Views.Nhentai;

/// Deleted-gallery recovery block for the E-Hentai detail page (the E-H area embeds it when a gallery
/// was removed): copy title, search nhentai (up to 5 hits open the reader), nyahentai and hitomi.la links.
/// Usage: `new NhRecoveryPanel(ehTitle)`.
public sealed class NhRecoveryPanel : StackPanel
{
    private readonly string _ehTitle;
    private readonly string _query;
    private readonly StackPanel _nhBlock = new() { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };

    public NhRecoveryPanel(string ehTitle)
    {
        _ehTitle = ehTitle;
        _query = NhentaiClient.BuildSearchQuery(ehTitle);
        Spacing = 16;
        Padding = new Thickness(16);
        HorizontalAlignment = HorizontalAlignment.Center;
        MaxWidth = 560;

        Children.Add(new FontIcon { Glyph = "", FontSize = 50, Foreground = new SolidColorBrush(Colors.Red) });
        Children.Add(new TextBlock
        {
            Text = "This gallery has been removed from E-Hentai", HorizontalAlignment = HorizontalAlignment.Center,
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"], TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        });
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        titleRow.Children.Add(new TextBlock
        {
            Text = ehTitle, MaxLines = 2, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 460, IsTextSelectionEnabled = true,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        });
        var copyIcon = new FontIcon { Glyph = "", FontSize = 14 };
        var copy = new Button { Content = copyIcon, Padding = new Thickness(6) };
        ToolTipService.SetToolTip(copy, "Copy title");
        copy.Click += async (_, _) =>
        {
            var p = new DataPackage();
            p.SetText(_ehTitle);
            Clipboard.SetContent(p);
            copyIcon.Glyph = ""; copyIcon.Foreground = new SolidColorBrush(Colors.Green);
            await Task.Delay(1500);
            copyIcon.Glyph = ""; copyIcon.ClearValue(FontIcon.ForegroundProperty);
        };
        titleRow.Children.Add(copy);
        Children.Add(titleRow);
        Children.Add(new InfoBar
        {
            IsOpen = true, IsClosable = false, Title = "Recover Removed Gallery",
            Message = "Auto-search across nhentai, nyahentai, hitomi.la. Copy title for manual search",
        });
        Children.Add(new MenuFlyoutSeparator());
        Children.Add(_nhBlock);
        ShowSearchButton();
        Children.Add(new MenuFlyoutSeparator());

        var nya = LinkButton("Search on nyahentai.one", Colors.MediumPurple, 280);
        nya.Click += (_, _) => { if (_query.Length > 0) NhentaiDetailPage.OpenUrl($"https://nyahentai.one/?s={Uri.EscapeDataString(_query)}"); };
        Children.Add(nya);
        var hitomi = LinkButton("Search on hitomi.la", Colors.HotPink, 280);
        hitomi.Click += (_, _) => { if (_query.Length > 0) NhentaiDetailPage.OpenUrl($"https://hitomi.la/search.html?{Uri.EscapeDataString(_query)}"); };
        Children.Add(hitomi);
    }

    private static Button LinkButton(string text, Windows.UI.Color color, double maxWidth) => new()
    {
        Content = text, HorizontalAlignment = HorizontalAlignment.Stretch, MaxWidth = maxWidth,
        Background = new SolidColorBrush(color), Foreground = new SolidColorBrush(Colors.White), CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 8, 12, 8),
    };

    private void ShowSearchButton()
    {
        _nhBlock.Children.Clear();
        var b = LinkButton("Search on nhentai", Colors.DarkOrange, 260);
        b.Click += async (_, _) => await SearchAsync();
        _nhBlock.Children.Add(b);
    }

    private async Task SearchAsync()
    {
        if (_query.Length == 0) return;
        _nhBlock.Children.Clear();
        _nhBlock.Children.Add(new TextBlock { Text = "Searching nhentai...", HorizontalAlignment = HorizontalAlignment.Center });
        List<NhGallery> hits;
        try { hits = (await NhentaiClient.SearchAsync(_query)).Result.Take(5).ToList(); }
        catch (Exception e)
        {
            LogManager.Shared.Log("nhentai", $"recovery search failed: {e.Message}");
            hits = [];
        }
        if (hits.Count == 0) { ShowSearchButton(); return; }
        _nhBlock.Children.Clear();
        _nhBlock.Children.Add(new TextBlock { Text = "Found on nhentai", FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = new SolidColorBrush(Colors.DarkOrange) });
        foreach (var g in hits) _nhBlock.Children.Add(ResultRow(g));
    }

    private Button ResultRow(NhGallery g)
    {
        var row = new Grid { ColumnSpacing = 10, Width = 420 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var cover = new Image { Width = 50, Height = 70, Stretch = Stretch.UniformToFill };
        row.Children.Add(new Border { Child = cover, CornerRadius = new CornerRadius(4), Width = 50, Height = 70 });
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = g.DisplayTitle, MaxLines = 2, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] });
        text.Children.Add(new TextBlock { Text = $"{g.NumPages} pages", FontSize = 11, Opacity = 0.7 });
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var book = new FontIcon { Glyph = "", Foreground = new SolidColorBrush(Colors.DarkOrange) };
        Grid.SetColumn(book, 2);
        row.Children.Add(book);
        if (g.Images?.Cover is { } c) _ = LoadCover(cover, g, c.Ext);
        else if (NhentaiClient.CardCoverURL(g) is not null) _ = LoadCardCover(cover, g);

        var button = new Button { Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(6) };
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            book.Glyph = "";
            NhGallery full;
            try { full = await NhentaiClient.FetchGalleryAsync(g.Id); }
            catch { full = g; }
            button.IsEnabled = true;
            book.Glyph = "";
            NhPreviewFlyout.OpenReader(full, 0, LaunchRoute.NhDetail);
        };
        return button;
    }

    private static async Task LoadCover(Image target, NhGallery g, string ext)
    {
        var url = NhentaiClient.CoverURL(g.MediaId, ext);
        var data = await ImageCache.Shared.Get(url, async ct => await NhentaiClient.FetchCoverImageAsync(g.Id, g.MediaId, ext, null, ct));
        if (data is not null) target.Source = await NhImageLoader.DecodeAsync(data, 100);
    }

    private static async Task LoadCardCover(Image target, NhGallery g)
    {
        var data = await NhentaiClient.LoadCardCoverAsync(g);
        if (data is not null) target.Source = await NhImageLoader.DecodeAsync(data, 100);
    }
}
