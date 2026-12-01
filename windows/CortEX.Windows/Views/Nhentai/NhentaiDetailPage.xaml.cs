using CortEX.Services;
using CortEX.Services.Nhentai;
using CortEX.Services.Reader;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace CortEX.Views.Nhentai;

/// nhentai gallery detail. Parameter: NhGallery (often a list item without pages) or an int id.
public sealed partial class NhentaiDetailPage : Page
{
    private NhGallery _gallery = NhGallery.Stub(0);
    private bool _favorited;
    private CancellationTokenSource _cts = new();
    private int _thumbCountShown = -1;

    public NhentaiDetailPage()
    {
        InitializeComponent();
        SizeChanged += (_, e) => ApplyColumns(e.NewSize.Width);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var sameBack = e.NavigationMode == NavigationMode.Back && _gallery.Id > 0 &&
                       (e.Parameter is NhGallery pg && pg.Id == _gallery.Id || e.Parameter is int pid && pid == _gallery.Id);
        _cts.Cancel();
        _cts = new CancellationTokenSource();
        NhHooks.DownloadChanged += OnDownloadChanged;
        NhentaiCookieManager.LoginStateChanged += OnLoginChanged;
        if (!sameBack) _gallery = e.Parameter switch
        {
            NhGallery g => g,
            int id => NhGallery.Stub(id),
            long lid => NhGallery.Stub((int)lid),
            _ => _gallery,
        };
        if (_gallery.Id <= 0) return;
        ReadHistoryStore.MarkRead(ReadHistoryStore.NhKey(_gallery.Id));
        _favorited = NhentaiFavoritesCache.Contains(_gallery.Id);
        if (sameBack) { UpdateFavoriteButton(); UpdateDownloadButton(); return; }
        _thumbCountShown = -1;
        CoverImage.Source = null;
        CoverRing.IsActive = true; CoverRing.Visibility = Visibility.Visible;
        Scroller.ChangeView(null, 0, null, true);
        Render();
        _ = LoadAsync(_cts.Token);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _cts.Cancel();
        NhHooks.DownloadChanged -= OnDownloadChanged;
        NhentaiCookieManager.LoginStateChanged -= OnLoginChanged;
    }

    private void OnDownloadChanged(int id)
    {
        if (id == _gallery.Id) DispatcherQueue.TryEnqueue(UpdateDownloadButton);
    }

    private void OnLoginChanged() => DispatcherQueue.TryEnqueue(UpdateFavoriteButton);

    private void ApplyColumns(double width)
    {
        var wide = width >= 920;
        LeftColumn.Width = wide ? new GridLength(Math.Min(460, width * 0.4)) : new GridLength(1, GridUnitType.Star);
        RightColumn.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(RightPanel, wide ? 1 : 0);
        Grid.SetRow(RightPanel, wide ? 0 : 1);
        Grid.SetRowSpan(LeftPanel, wide ? 2 : 1);
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var g = _gallery;
        _ = LoadCoverAsync(g, ct);
        if (g.NumPages == 0 || g.Images?.Pages.Count is null or 0 || g.Tags is null)
        {
            try
            {
                var full = await NhentaiClient.FetchGalleryAsync(g.Id, ct);
                if (ct.IsCancellationRequested) return;
                _gallery = full;
                Render();
                if (CoverImage.Source is null) _ = LoadCoverAsync(full, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogManager.Shared.Log("nhLoad", $"detail load failed id={g.Id}: {e.Message}");
            }
            catch (OperationCanceledException) { }
        }
    }

    private async Task LoadCoverAsync(NhGallery g, CancellationToken ct)
    {
        var key = NhentaiClient.DetailCoverKey(g);
        byte[]? data = ImageCache.Shared.Memory(key)
                       ?? (NhentaiClient.CardCoverURL(g) is { } ck ? ImageCache.Shared.Memory(ck) : null);
        if (data is null && string.IsNullOrEmpty(g.MediaId)) return;
        data ??= await ImageCache.Shared.Get(key, async c =>
            await NhentaiClient.FetchCoverImageAsync(g.Id, g.MediaId, g.Images?.Cover?.Ext ?? "jpg", g.Images?.Cover?.Path ?? g.ThumbnailPath, c), ct);
        if (ct.IsCancellationRequested) return;
        CoverRing.IsActive = false;
        CoverRing.Visibility = Visibility.Collapsed;
        if (data is null) return;
        var src = await NhImageLoader.DecodeAsync(data, 400);
        if (!ct.IsCancellationRequested && src is not null) CoverImage.Source = src;
    }

    // MARK: rendering

    private void Render()
    {
        var g = _gallery;
        TitleText.Text = g.DisplayTitle;
        JapaneseTitle.Text = g.Title.Japanese ?? g.Title.English ?? g.Title.Pretty ?? g.Id.ToString();
        var en = g.Title.English ?? g.Title.Pretty;
        EnglishTitle.Text = en is not null && en != JapaneseTitle.Text ? en : "";
        EnglishTitle.Visibility = EnglishTitle.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        InfoRows.Children.Clear();
        void Row(string label, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock { Text = label, Style = Caption, Foreground = Secondary });
            var v = new TextBlock { Text = value, Style = Caption, TextAlignment = TextAlignment.Right, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetColumn(v, 1);
            row.Children.Add(v);
            InfoRows.Children.Add(row);
        }
        string Names(string type) => string.Join(", ", g.TagsOfType(type).Select(t => t.Name));
        Row("Language", Names("language"));
        Row("Pages", g.NumPages > 0 ? g.NumPages.ToString() : "");
        Row("Group", Names("group"));
        Row("Artist", Names("artist"));
        Row("Parody", Names("parody"));
        Row("Category", Names("category"));
        Row("ID", g.Id.ToString());

        RenderTags();
        FindChineseButton.Visibility = NhVersionFinder.IsChinese(g) ? Visibility.Collapsed : Visibility.Visible;
        PagesHeader.Text = $"Pages ({g.NumPages})";
        if (_thumbCountShown != g.NumPages || ThumbRepeater.ItemsSource is null)
        {
            _thumbCountShown = g.NumPages;
            ThumbRepeater.ItemsSource = Enumerable.Range(0, g.NumPages).Select(i => new NhThumbItem(g, i)).ToList();
            if (g.Images?.Pages.Count > 0) _ = PrefetchThumbsAsync(g, _cts.Token);
        }
        UpdateFavoriteButton();
        UpdateDownloadButton();
    }

    private static Style Caption => (Style)Application.Current.Resources["CaptionTextBlockStyle"];
    private static Brush Secondary => (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

    private static Windows.UI.Color TagColor(string type) => type switch
    {
        "artist" => Colors.MediumPurple,
        "group" => Colors.DarkOrange,
        "parody" => Colors.SeaGreen,
        "character" => Colors.HotPink,
        "tag" => Colors.DodgerBlue,
        "language" => Colors.Teal,
        "category" => Colors.SaddleBrown,
        _ => Colors.Gray,
    };

    private void RenderTags()
    {
        TagGroups.Children.Clear();
        var tags = _gallery.Tags;
        TagsBox.Visibility = tags is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        if (tags is null) return;
        var protocol = Services.Settings.GetBool(Keys.CortexProtocolUnlocked);
        var ages = protocol ? Services.Settings.Get<Dictionary<string, int>>(Keys.CortexCharacterAges, []) : [];
        foreach (var group in tags.GroupBy(t => t.Type).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var section = new StackPanel { Spacing = 4 };
            section.Children.Add(new TextBlock { Text = group.Key, Style = Caption, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Secondary });
            var wrap = new NhWrapPanel { Spacing = 4 };
            var color = TagColor(group.Key);
            foreach (var tag in group)
            {
                var chip = new Button
                {
                    Content = new TextBlock { Text = tag.Name, FontSize = 11, Foreground = new SolidColorBrush(color) },
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(31, color.R, color.G, color.B)),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(8, 3, 8, 3),
                    MinHeight = 0, MinWidth = 0,
                };
                ToolTipService.SetToolTip(chip, tag.Count is { } c ? $"{tag.Type}: {tag.Name} ({c:N0})" : $"{tag.Type}: {tag.Name}");
                var t = tag;
                chip.Click += (_, _) => Shell.Navigate(typeof(NhTagSearchPage), new NhTagSearch(t.Type, t.Name));
                wrap.Children.Add(chip);
                if (protocol && tag.Type == "character")
                {
                    if (FindAge(ages, tag.Name) is { } age)
                        wrap.Children.Add(new Border
                        {
                            Child = new TextBlock { Text = $"{age}", FontFamily = new FontFamily("Consolas"), FontSize = 11, Foreground = new SolidColorBrush(Colors.LimeGreen) },
                            Padding = new Thickness(6, 3, 6, 3), CornerRadius = new CornerRadius(6),
                            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(31, 50, 205, 50)),
                        });
                    var look = new Button { Content = new FontIcon { Glyph = "", FontSize = 11, Foreground = new SolidColorBrush(Colors.DarkCyan) }, Padding = new Thickness(5, 3, 5, 3), MinHeight = 0, MinWidth = 0, BorderThickness = new Thickness(0), Background = new SolidColorBrush(Colors.Transparent) };
                    look.Click += (_, _) => OpenUrl("https://www.google.com/search?q=" + Uri.EscapeDataString(t.Name + " Animecharacter Age"));
                    wrap.Children.Add(look);
                }
            }
            section.Children.Add(wrap);
            TagGroups.Children.Add(section);
        }
    }

    private static int? FindAge(Dictionary<string, int> ages, string name)
    {
        if (ages.TryGetValue(name, out var a)) return a;
        foreach (var (k, v) in ages) if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) return v;
        foreach (var (k, v) in ages)
            if (k.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(k, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }

    // MARK: thumbnails

    private static async Task PrefetchThumbsAsync(NhGallery g, CancellationToken ct)
    {
        var n = Math.Min(100, g.NumPages);
        try
        {
            await Task.Delay(100, ct);
            for (var i = 0; i < n; i += 3)
            {
                var batch = Enumerable.Range(i, Math.Min(3, n - i)).Select(idx => NhentaiClient.LoadGridThumbAsync(g, idx, ct));
                await Task.WhenAll(batch);
                await Task.Delay(300, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void ThumbRepeater_Tapped(object sender, TappedRoutedEventArgs e)
    {
        var el = e.OriginalSource as DependencyObject;
        while (el is not null && el is not NhThumbCell) el = VisualTreeHelper.GetParent(el);
        if (el is NhThumbCell { DataContext: NhThumbItem item }) OpenReader(item.Index, LaunchRoute.NhDetail);
    }

    private void OpenReader(int page, LaunchRoute route) => NhPreviewFlyout.OpenReader(_gallery, page, route);

    private void Read_Click(object sender, RoutedEventArgs e) => OpenReader(0, LaunchRoute.NhDetail);

    // MARK: favorite

    private void UpdateFavoriteButton()
    {
        FavoriteButton.Visibility = NhentaiCookieManager.CanUseAccount ? Visibility.Visible : Visibility.Collapsed;
        FavoriteText.Text = _favorited ? "Favorited" : "Favorites";
        FavoriteIcon.Glyph = _favorited ? "" : "";
        FavoriteIcon.Foreground = _favorited ? new SolidColorBrush(Colors.Red) : Secondary;
    }

    private async void FavoriteButton_Click(object sender, RoutedEventArgs e) =>
        await ToggleFavoriteAsync(_gallery, _favorited, v => { _favorited = v; UpdateFavoriteButton(); });

    /// Shared favorite logic (detail page, reader): optimistic local change, then the server.
    public static async Task ToggleFavoriteAsync(NhGallery g, bool currentlyFavorited, Action<bool> setState)
    {
        if (currentlyFavorited)
        {
            setState(false);
            NhentaiFavoritesCache.Remove(g.Id);
            if (!await NhentaiClient.SetFavoriteAsync(g.Id, false)) OpenUrl(NhentaiClient.GalleryPageURL(g.Id));
            return;
        }
        setState(true);
        NhentaiFavoritesCache.Add(g);
        if (await NhentaiClient.AddFavoriteAsync(g.Id)) return;
        if (Shell.Host?.XamlRoot is not { } root) return;
        var dialog = new ContentDialog
        {
            Title = "Failed to sync to server",
            Content = "Added locally. Either complete manually in your browser, or re-authenticate to nhentai from Services.Settings.",
            PrimaryButtonText = "Complete in browser",
            SecondaryButtonText = "Re-authenticate in Settings",
            CloseButtonText = "Cancel",
            XamlRoot = root,
        };
        ContentDialogResult result;
        try { result = await dialog.ShowAsync(); } catch { return; }
        switch (result)
        {
            case ContentDialogResult.Primary: OpenUrl(NhentaiClient.GalleryPageURL(g.Id)); break;
            case ContentDialogResult.Secondary: Shell.Host?.CloseReader(); Shell.SelectTab(AppTab.Settings); break;
        }
    }

    public static void OpenUrl(string url)
    {
        if (MainWindow.IsHiddenTestRun) { LogManager.Shared.Log("nhentai", "hidden test run: not opening browser"); return; }
        try { _ = Windows.System.Launcher.LaunchUriAsync(new Uri(url)); } catch { }
    }

    private void OpenInBrowser_Click(object sender, RoutedEventArgs e) => OpenUrl(NhentaiClient.GalleryPageURL(_gallery.Id));

    // MARK: Chinese version

    private async void FindChinese_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        try { await new NhVersionDialog(_gallery) { XamlRoot = XamlRoot }.ShowAsync(); }
        catch (Exception ex) { LogManager.Shared.Log("nhentai", $"version dialog failed: {ex.Message}"); }
    }

    // MARK: download (library area wires the hooks)

    private void UpdateDownloadButton()
    {
        var s = NhHooks.DownloadState?.Invoke(_gallery.Id) ?? NhDownloadState.None;
        CancelDownloadButton.Visibility = s.Downloading ? Visibility.Visible : Visibility.Collapsed;
        DownloadProgress.Visibility = s.Downloading ? Visibility.Visible : Visibility.Collapsed;
        DownloadProgress.Value = s.Total > 0 ? 100.0 * s.Current / s.Total : 0;
        if (s.Downloaded)
        {
            DownloadText.Text = "Downloaded"; DownloadIcon.Glyph = "";
            DownloadText.Foreground = DownloadIcon.Foreground = new SolidColorBrush(Colors.Green);
        }
        else if (s.Downloading)
        {
            DownloadText.Text = $"Downloading {s.Current}/{s.Total}"; DownloadIcon.Glyph = "";
            DownloadText.Foreground = DownloadIcon.Foreground = new SolidColorBrush(Colors.DarkOrange);
        }
        else
        {
            DownloadText.Text = "Download"; DownloadIcon.Glyph = "";
            DownloadText.Foreground = DownloadIcon.Foreground = new SolidColorBrush(Colors.DarkOrange);
        }
    }

    private void Download_Click(object sender, RoutedEventArgs e)
    {
        var s = NhHooks.DownloadState?.Invoke(_gallery.Id) ?? NhDownloadState.None;
        if (s.Downloaded || s.Downloading) return;
        if (NhHooks.StartDownload is { } start)
        {
            start(_gallery);
            Shell.SelectTab(AppTab.Library);
        }
        else Shell.ShowToast("Downloads aren't available yet");
    }

    private void CancelDownload_Click(object sender, RoutedEventArgs e) => NhHooks.CancelDownload?.Invoke(_gallery.Id);
}
