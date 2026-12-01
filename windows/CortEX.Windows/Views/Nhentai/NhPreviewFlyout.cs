using CortEX.Services;
using CortEX.Services.Nhentai;
using CortEX.Services.Reader;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace CortEX.Views.Nhentai;

/// Right-click preview (iOS long-press overlay): title + page thumbnail grid; clicking a page opens the
/// reader there.
public static class NhPreviewFlyout
{
    public static void Show(FrameworkElement anchor, NhGallery gallery, LaunchRoute route)
    {
        var flyout = new Flyout { Placement = FlyoutPlacementMode.Auto };
        var presenterStyle = new Style(typeof(FlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 640.0));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, 640.0));
        presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(12)));
        flyout.FlyoutPresenterStyle = presenterStyle;

        var win = Shell.Host?.XamlRoot?.Size ?? new Windows.Foundation.Size(800, 800);
        var side = Math.Max(260, Math.Min(560, Math.Min(win.Width, win.Height) - 80));
        var root = new Grid { Width = side, Height = side, RowSpacing = 8 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = gallery.DisplayTitle, FontWeight = Microsoft.UI.Text.FontWeights.Bold, TextWrapping = TextWrapping.Wrap,
            MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
        });
        var close = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 }, Padding = new Thickness(6) };
        close.Click += (_, _) => flyout.Hide();
        Grid.SetColumn(close, 1);
        header.Children.Add(close);
        root.Children.Add(header);

        var body = new Grid();
        Grid.SetRow(body, 1);
        root.Children.Add(body);
        flyout.Content = root;

        void ShowPages(NhGallery g)
        {
            body.Children.Clear();
            var grid = new GridView
            {
                SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true,
                ItemsSource = Enumerable.Range(0, g.NumPages).Select(i => new NhThumbItem(g, i)).ToList(),
                ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(
                    "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:local='using:CortEX.Views.Nhentai'>" +
                    "<local:NhThumbCell Width='100' Height='142' /></DataTemplate>"),
            };
            grid.ItemClick += (_, e) =>
            {
                if (e.ClickedItem is not NhThumbItem item) return;
                flyout.Hide();
                OpenReader(item.Gallery, item.Index, route);
            };
            body.Children.Add(grid);
        }

        if (gallery.NumPages > 0 && gallery.Images?.Pages.Count > 0) ShowPages(gallery);
        else
        {
            var loading = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            loading.Children.Add(new ProgressRing { IsActive = true });
            loading.Children.Add(new TextBlock { Text = "Fetching page info…" });
            body.Children.Add(loading);
            _ = LoadAsync();
            async Task LoadAsync()
            {
                try
                {
                    var full = await NhentaiClient.FetchGalleryAsync(gallery.Id);
                    ShowPages(full);
                }
                catch (Exception e)
                {
                    body.Children.Clear();
                    body.Children.Add(new TextBlock { Text = e.Message, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                }
            }
        }
        flyout.ShowAt(anchor);
    }

    /// Open the nhentai reader for `g` at the 0-based `page` (records history).
    public static void OpenReader(NhGallery g, int page, LaunchRoute route)
    {
        NhHooks.Record(g, page);
        ReadHistoryStore.MarkRead(ReadHistoryStore.NhKey(g.Id));
        Shell.OpenReader(new NhReaderSource(g), page, route);
    }
}
