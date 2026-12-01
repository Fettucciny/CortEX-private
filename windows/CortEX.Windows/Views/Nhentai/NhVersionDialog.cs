using CortEX.Services.Nhentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CortEX.Views.Nhentai;

/// "Translated versions": searches nhentai for a Chinese (then English) version of the work.
public sealed class NhVersionDialog : ContentDialog
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Grid _body = new() { Width = 560, MinHeight = 200 };

    public NhVersionDialog(NhGallery gallery)
    {
        Title = "Translated versions";
        CloseButtonText = "Close";
        Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"];
        Resources["ContentDialogMaxWidth"] = 720.0;
        Content = _body;
        Closed += (_, _) => _cts.Cancel();
        ShowSearching();
        Opened += async (_, _) =>
        {
            try
            {
                var (language, hits) = await NhVersionFinder.FindAsync(gallery, _cts.Token);
                ShowResults(language, hits);
            }
            catch (OperationCanceledException) { }
        };
    }

    private void ShowSearching()
    {
        var sp = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new ProgressRing { IsActive = true });
        sp.Children.Add(new TextBlock { Text = "Searching…" });
        _body.Children.Add(sp);
    }

    private void ShowResults(string language, List<NhGallery> hits)
    {
        _body.Children.Clear();
        if (hits.Count == 0)
        {
            var sp = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new FontIcon { Glyph = "", FontSize = 36 });
            sp.Children.Add(new TextBlock { Text = "No translated version found", HorizontalAlignment = HorizontalAlignment.Center, Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });
            sp.Children.Add(new TextBlock { Text = "Searched nhentai for a Chinese or English version of this work by its title.", TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center });
            _body.Children.Add(sp);
            return;
        }
        var panel = new Grid { RowSpacing = 8 };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        panel.Children.Add(new TextBlock
        {
            Text = language == "chinese" ? "Chinese versions" : "No Chinese version found. English versions:",
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
        });
        var list = new ListView { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true, MaxHeight = 520 };
        foreach (var g in hits)
        {
            var cell = new NhGalleryCell { IsListLayout = true, Margin = new Thickness(0, 2, 0, 2), Tag = g, HorizontalAlignment = HorizontalAlignment.Stretch };
            cell.DataContext = new NhListEntry(g);
            list.Items.Add(cell);
        }
        list.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is FrameworkElement { Tag: NhGallery g })
            {
                Hide();
                NhGalleryCollection.OpenDetail(g);
            }
        };
        Grid.SetRow(list, 1);
        panel.Children.Add(list);
        _body.Children.Add(panel);
    }
}
