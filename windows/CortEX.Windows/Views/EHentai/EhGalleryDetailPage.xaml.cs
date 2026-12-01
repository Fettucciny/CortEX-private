using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CortEX.Services;
using CortEX.Services.EHentai;
using CortEX.Services.Reader;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace CortEX.Views.EHentai;

/// Gallery detail (GalleryDetailView). Parameter: EhGallery. Two columns (info | pages) when wide.
public sealed partial class EhGalleryDetailPage : Page
{
    private EhGallery _gallery = new();
    private EhHost _host;
    private EhGalleryContext? _ctx;
    private EhGalleryDetail? _detail;
    private CancellationTokenSource _cts = new();
    private readonly ObservableCollection<int> _thumbItems = [];
    private readonly UniformGridLayout _thumbLayout = new() { MinColumnSpacing = 4, MinRowSpacing = 4, ItemsStretch = UniformGridLayoutItemsStretch.None };
    private bool _wide;
    private readonly EhElementFactory _thumbFactory;
    private bool _commentsExpanded;
    private int _commentsVisible = 10;

    public EhGalleryDetailPage()
    {
        InitializeComponent();
        ThumbRepeater.Layout = _thumbLayout;
        ThumbRepeater.ItemsSource = _thumbItems;
        ThumbRepeater.ItemTemplate = _thumbFactory = new EhElementFactory(() => new EhThumbCell(),
            (el, d) => { if (_ctx is not null) ((EhThumbCell)el).Bind(_ctx, (int)d, OpenAt); });
        ThumbRepeater.ElementPrepared += (_, a) => GrowThumbs(a.Index);
        SizeChanged += (_, e) => ApplyWidth(e.NewSize.Width);
        var f5 = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F5 };
        f5.Invoked += (s, e) => { e.Handled = true; _ = LoadAsync(); };
        KeyboardAccelerators.Add(f5);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not EhGallery g) return;
        if (_ctx is not null && g.Gid == _gallery.Gid) return; // back navigation: keep state
        _gallery = g;
        _host = EhCredentials.CurrentHost;
        _ctx = EhGalleryContext.For(g, _host);
        HeaderTitle.Text = g.Title;
        ReadHistoryStore.MarkRead(g.ReadKey);
        EhHooks.RecordGalleryOpened(g, _host);
        EhHooks.DownloadStateChanged += OnDownloadStateChanged;
        // coming back from a page pushed on top: reuse the detail already loaded (no refetch)
        if (e.NavigationMode == NavigationMode.Back && _ctx.Detail is { Gallery.PageCount: > 0 } d)
        {
            LoadingPanel.Visibility = Visibility.Collapsed;
            ShowLoaded(d);
        }
        else _ = LoadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        // page instances aren't cached (NavigationCacheMode.Disabled): stop everything
        _cts.Cancel();
        EhHooks.DownloadStateChanged -= OnDownloadStateChanged;
    }

    private void OnDownloadStateChanged(long gid)
    {
        if (gid == _gallery.Gid) Shell.OnUi(BuildDownloadArea);
    }

    // MARK: loading

    private async Task LoadAsync()
    {
        if (_ctx is null) return;
        _cts.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        LoadingPanel.Visibility = Visibility.Visible;
        StateHost.Visibility = Visibility.Collapsed;
        Body.Visibility = Visibility.Collapsed;
        try
        {
            var detail = await _ctx.LoadDetailAsync(ct);
            if (ct.IsCancellationRequested) return;
            if (detail.Gallery.PageCount == 0) { ShowRemoved(); return; }
            ShowLoaded(detail);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (EhException ex) when (ex.Kind == EhErrorKind.GalleryRemoved) { ShowRemoved(); }
        catch (Exception ex)
        {
            LogManager.Shared.Log("GalleryDetail", $"load failed gid={_gallery.Gid}: {ex.Message}");
            ShowError(ex.Message);
        }
        finally
        {
            if (!ct.IsCancellationRequested) LoadingPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadAsync();

    private void ShowState(UIElement content)
    {
        Body.Visibility = Visibility.Collapsed;
        FavButton.Visibility = Visibility.Collapsed;
        StatePanel.Children.Clear();
        StatePanel.Children.Add(content);
        StateHost.Visibility = Visibility.Visible;
    }

    private void ShowError(string message)
    {
        var p = EhUi.EmptyState("", "Error", message);
        p.Margin = new Thickness(0, 80, 0, 0);
        p.VerticalAlignment = VerticalAlignment.Top;
        var retry = new Button { Content = "Retry", HorizontalAlignment = HorizontalAlignment.Center };
        retry.Click += (_, _) => _ = LoadAsync();
        p.Children.Add(retry);
        ShowState(p);
    }

    // MARK: loaded content

    private void ShowLoaded(EhGalleryDetail d)
    {
        _detail = d;
        _gallery = d.Gallery;
        var g = d.Gallery;
        HeaderTitle.Text = g.Title;
        TitleText.Text = g.Title;
        TitleText.ContextFlyout = CopyMenu(("Copy title", g.Title), ("Copy Japanese title", d.JpnTitle));
        JpTitleText.Text = d.JpnTitle ?? "";
        JpTitleText.Visibility = d.JpnTitle is null ? Visibility.Collapsed : Visibility.Visible;
        JpTitleText.ContextFlyout = CopyMenu(("Copy", d.JpnTitle));
        Cover.SetCover(g.CoverURL);
        AnimatedIcon.Visibility = d.NormalizedTags.Any(kv => kv.Value.Any(t => t.Contains("animated", StringComparison.OrdinalIgnoreCase)))
            ? Visibility.Visible : Visibility.Collapsed;
        CategoryHost.Content = EhUi.CategoryBadge(g.Cat, 12);
        Stars.Rating = g.Rating;
        RatingText.Text = g.Rating.ToString("0.0", CultureInfo.InvariantCulture);

        BuildInfo(d);
        BuildTags(d);
        BuildDownloadArea();
        _commentsExpanded = false;
        _commentsVisible = 10;
        BuildComments();

        PagesTitle.Text = $"Pages ({g.PageCount})";
        _thumbItems.Clear();
        GrowThumbs(-1);
        UpdateFavorite();
        FavButton.Visibility = Visibility.Visible;
        StateHost.Visibility = Visibility.Collapsed;
        Body.Visibility = Visibility.Visible;
        ApplyWidth(ActualWidth);
        _ = QueueThumbPages(_cts.Token);
        MaybePrefetchAll(_cts.Token);
    }

    private static MenuFlyout CopyMenu(params (string Label, string? Text)[] items)
    {
        var m = new MenuFlyout();
        foreach (var (label, text) in items)
        {
            if (string.IsNullOrEmpty(text)) continue;
            var t = text;
            var i = new MenuFlyoutItem { Text = label, Icon = new FontIcon { Glyph = "" } };
            i.Click += (_, _) => EhUi.Copy(t);
            m.Items.Add(i);
        }
        return m;
    }

    private void BuildInfo(EhGalleryDetail d)
    {
        var g = d.Gallery;
        var grid = new Grid { RowSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var row = 0;
        void Add(string label, UIElement value)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = label, FontSize = 12, Foreground = EhUi.Secondary, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(l, row);
            Grid.SetRow((FrameworkElement)value, row);
            Grid.SetColumn((FrameworkElement)value, 1);
            ((FrameworkElement)value).HorizontalAlignment = HorizontalAlignment.Right;
            grid.Children.Add(l);
            grid.Children.Add(value);
            row++;
        }
        TextBlock V(string s) => new() { Text = s, FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right, IsTextSelectionEnabled = true };
        if (g.Uploader is { Length: > 0 } up)
        {
            var link = new HyperlinkButton { Content = up, FontSize = 12, Padding = new Thickness(2, 0, 2, 0) };
            link.Click += (_, _) => EhNav.OpenSearch(EhSearchRequest.Uploader(up));
            Add("Uploader", link);
        }
        if (d.Language is { Length: > 0 } lang) Add("Language", V(lang));
        Add("Pages", V(g.PageCount.ToString()));
        if (d.FileSize is { Length: > 0 } fs) Add("File Size", V(fs));
        if (g.PostedDate.Length > 0) Add("Posted", V(g.PostedDate));
        if (d.FavoritedCount is { } fc) Add("Favorites", V(fc.ToString()));
        InfoHost.Child = EhUi.Card("Info", grid);
    }

    private void BuildTags(EhGalleryDetail d)
    {
        if (d.NormalizedTags.Count == 0) { TagsHost.Child = null; return; }
        var sp = new StackPanel { Spacing = 10 };
        foreach (var (ns, tags) in d.NormalizedTags.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var block = new StackPanel { Spacing = 4 };
            block.Children.Add(new TextBlock { Text = ns, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = EhUi.Secondary });
            var wrap = new EhWrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
            foreach (var t in tags)
            {
                var tag = t;
                var chip = new Button
                {
                    Content = t, FontSize = 12, Padding = new Thickness(8, 3, 8, 3), CornerRadius = new CornerRadius(10),
                    Background = EhUi.Brush(EhUi.Blue, 0.12), Foreground = EhUi.Brush(EhUi.Blue), BorderThickness = new Thickness(0),
                };
                chip.Click += (_, _) => EhNav.OpenSearch(EhSearchRequest.Tag(ns, tag));
                wrap.Children.Add(chip);
            }
            block.Children.Add(wrap);
            sp.Children.Add(block);
        }
        TagsHost.Child = EhUi.Card("Tags", sp);
    }

    // MARK: download

    private void BuildDownloadArea()
    {
        var st = EhHooks.GetDownloadState(_gallery.Gid);
        if (st is { Completed: true })
        {
            DownloadHost.Child = new Border
            {
                Background = EhUi.Brush(EhUi.Green, 0.15), CornerRadius = new CornerRadius(14), Padding = new Thickness(12),
                Child = new TextBlock { Text = "Downloaded", HorizontalAlignment = HorizontalAlignment.Center, Foreground = EhUi.Brush(EhUi.Green), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
            };
            return;
        }
        if (st is not null)
        {
            var sp = new StackPanel { Spacing = 6 };
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = $"Downloading {st.Current}/{st.Total}", VerticalAlignment = VerticalAlignment.Center });
            var cancel = new Button { Content = "Cancel", Foreground = EhUi.Brush(EhUi.Red) };
            cancel.Click += (_, _) => EhHooks.CancelDownload(_gallery.Gid);
            Grid.SetColumn(cancel, 1);
            row.Children.Add(cancel);
            sp.Children.Add(row);
            sp.Children.Add(new ProgressBar { Maximum = Math.Max(1, st.Total), Value = st.Current });
            DownloadHost.Child = sp;
            return;
        }
        var b = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, Height = 44, CornerRadius = new CornerRadius(14),
            Background = EhUi.Brush(EhUi.Orange), Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
        };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(EhUi.Icon("", 16));
        content.Children.Add(new TextBlock { Text = "Download", FontWeight = Microsoft.UI.Text.FontWeights.Bold });
        b.Content = content;
        b.Click += Download_Click;
        DownloadHost.Child = b;
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        var pages = _gallery.PageCount;
        var screens = (int)Math.Ceiling(pages / 20.0);
        if (screens >= 70)
        {
            var cooldowns = Math.Max(0, (screens - 1) / 50);
            var minutes = (screens * 2 + cooldowns * 60) / 60;
            var ok = await Shell.Confirm("Large Download Confirmation",
                $"This gallery has {pages} pages (about {screens} screens). Over 100 screens may trigger a temporary E-Hentai ban (about 4 minutes).\n\n" +
                $"With Safety Mode on, a 60-second cooldown is added every 50 screens (estimated time: about {minutes} min).\n\n" +
                "Turning Safety Mode off skips the cooldown but raises the ban risk. Continue?", "Continue");
            if (!ok) return;
        }
        EhHooks.StartDownload(_gallery, _host);
        BuildDownloadArea();
    }

    // MARK: comments

    private void BuildComments()
    {
        var comments = _detail?.Comments ?? [];
        if (comments.Count == 0) { CommentsHost.Child = null; return; }
        var sp = new StackPanel { Spacing = 10 };
        sp.Children.Add(CommentRow(comments[0]));
        if (comments.Count > 1)
        {
            if (!_commentsExpanded)
            {
                var second = CommentRow(comments[1]);
                second.MaxHeight = 60;
                second.Opacity = 0.45;
                sp.Children.Add(second);
                var more = new Button { Content = $"Read more ({comments.Count - 1} items)", HorizontalAlignment = HorizontalAlignment.Center, CornerRadius = new CornerRadius(14) };
                more.Click += (_, _) => { _commentsExpanded = true; BuildComments(); };
                sp.Children.Add(more);
            }
            else
            {
                var end = Math.Min(_commentsVisible, comments.Count);
                for (var i = 1; i < end; i++)
                {
                    sp.Children.Add(new Border { Height = 1, Background = EhUi.CardStroke });
                    sp.Children.Add(CommentRow(comments[i]));
                }
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
                if (end < comments.Count)
                {
                    var lm = new Button { Content = $"Load more ({comments.Count - end} remaining)" };
                    lm.Click += (_, _) => { _commentsVisible += 20; BuildComments(); };
                    buttons.Children.Add(lm);
                }
                var collapse = new Button { Content = "Collapse" };
                collapse.Click += (_, _) => { _commentsExpanded = false; _commentsVisible = 10; BuildComments(); };
                buttons.Children.Add(collapse);
                sp.Children.Add(buttons);
            }
        }
        CommentsHost.Child = EhUi.Card($"Comments ({comments.Count})", sp);
    }

    private static FrameworkElement CommentRow(EhComment c)
    {
        var sp = new StackPanel { Spacing = 2 };
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(new TextBlock { Text = c.Author, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = EhUi.Brush(EhUi.Blue) });
        if (c.Score is { Length: > 0 } s)
        {
            var score = new TextBlock { Text = s, FontSize = 11, Foreground = EhUi.Brush(s.StartsWith('-') ? EhUi.Red : EhUi.Green) };
            Grid.SetColumn(score, 1);
            head.Children.Add(score);
        }
        sp.Children.Add(head);
        if (c.Date.Length > 0) sp.Children.Add(new TextBlock { Text = c.Date, FontSize = 11, Foreground = EhUi.Secondary });
        sp.Children.Add(new TextBlock { Text = c.Content, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxLines = 8, TextTrimming = TextTrimming.CharacterEllipsis, IsTextSelectionEnabled = true });
        return sp;
    }

    // MARK: pages grid

    private void GrowThumbs(int preparedIndex)
    {
        var total = _gallery.PageCount;
        if (_thumbItems.Count >= total) return;
        if (_thumbItems.Count > 0 && preparedIndex < _thumbItems.Count - 10) return;
        var target = Math.Min(total, _thumbItems.Count + 50);
        DispatcherQueue.TryEnqueue(() =>
        {
            for (var i = _thumbItems.Count; i < target; i++) _thumbItems.Add(i);
        });
    }

    private void ThumbRepeater_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateThumbLayout(e.NewSize.Width);

    private void UpdateThumbLayout(double width)
    {
        if (width <= 0) return;
        var (_, w) = EhNav.GridColumns(width, 110, 4, 3);
        _thumbFactory.SetCellSize(ThumbRepeater, _thumbLayout, w, Math.Round(w * 7 / 5));
    }

    /// Page 0 came with the detail; pages 1…4 are queued 150 ms apart, the rest load on demand.
    private async Task QueueThumbPages(CancellationToken ct)
    {
        if (_ctx is null) return;
        var pages = (int)Math.Ceiling(_gallery.PageCount / (double)Math.Max(1, _ctx.PerPage));
        for (var p = 1; p < Math.Min(5, pages); p++)
        {
            try { await Task.Delay(150, ct); } catch { return; }
            if (_ctx.HasFetchedPage(p)) continue;
            try { await _ctx.EnsurePageAsync(p, ct); } catch (OperationCanceledException) { return; } catch { }
        }
    }

    /// Safety Mode OFF only: resolve and cache every full image in the background.
    private void MaybePrefetchAll(CancellationToken ct)
    {
        if (EhSafety.IsEnabled || _ctx is null) return;
        var t = _gallery.Title;
        if (t.Contains("animated", StringComparison.OrdinalIgnoreCase) || t.Contains("gif", StringComparison.OrdinalIgnoreCase) || t.Contains("🎥")) return;
        var src = new EhReaderSource(_ctx);
        var count = _gallery.PageCount;
        _ = Task.Run(async () =>
        {
            using var gate = new SemaphoreSlim(4);
            var tasks = new List<Task>();
            for (var i = 0; i < count && i < 200 * 20; i++)
            {
                try { await gate.WaitAsync(ct); } catch { break; }
                var idx = i;
                tasks.Add(Task.Run(async () =>
                {
                    try { await src.LoadPageAsync(idx, null, ct); } catch { }
                    finally { gate.Release(); }
                }));
            }
            try { await Task.WhenAll(tasks); } catch { }
            src.OnReaderClosed(-1);
        });
    }

    // MARK: layout

    private void ApplyWidth(double width)
    {
        var wide = width >= 980;
        if (wide == _wide)
        {
            if (wide) LeftCol.Width = new GridLength(Math.Clamp(width * 0.42, 420, 560));
            return;
        }
        _wide = wide;
        if (wide)
        {
            LeftCol.Width = new GridLength(Math.Clamp(width * 0.42, 420, 560));
            RightCol.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(PagesCard, 0);
            Grid.SetColumn(PagesCard, 1);
        }
        else
        {
            LeftCol.Width = new GridLength(1, GridUnitType.Star);
            RightCol.Width = new GridLength(0);
            Grid.SetRow(PagesCard, 1);
            Grid.SetColumn(PagesCard, 0);
        }
    }

    // MARK: actions

    private void OpenAt(int index)
    {
        if (_ctx is null) return;
        EhNav.OpenReader(_ctx, index, LaunchRoute.OnlineDetail);
    }

    private void Read_Click(object sender, RoutedEventArgs e) => OpenAt(0);

    private void UpdateFavorite()
    {
        var fav = _detail?.IsFavorited == true;
        FavIcon.Glyph = fav ? "" : "";
        FavIcon.Foreground = fav ? EhUi.Brush(EhUi.Red) : EhUi.Primary;
        ToolTipService.SetToolTip(FavButton, fav ? "Remove from favorites" : "Add to favorites");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(FavButton, fav ? "Remove from favorites" : "Add to favorites");
    }

    private async void Fav_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        FavButton.IsEnabled = false;
        var result = await EhFavoritesModel.ToggleFavoriteAsync(_gallery, _host, _detail.IsFavorited);
        FavButton.IsEnabled = true;
        if (result is { } r) { _detail.IsFavorited = r; UpdateFavorite(); }
    }

    // MARK: removed

    private void ShowRemoved()
    {
        var title = _gallery.Title;
        var sp = new StackPanel { Spacing = 16, MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 40, 0, 0) };
        sp.Children.Add(new FontIcon { Glyph = "", FontSize = 50, Foreground = EhUi.Brush(EhUi.Red) });
        sp.Children.Add(new TextBlock { Text = "This gallery has been removed from E-Hentai", HorizontalAlignment = HorizontalAlignment.Center, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center });
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        titleRow.Children.Add(new TextBlock { Text = title, FontSize = 12, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, MaxWidth = 480, VerticalAlignment = VerticalAlignment.Center });
        var copy = new Button { Content = EhUi.Icon("", 13), Padding = new Thickness(6) };
        ToolTipService.SetToolTip(copy, "Copy title");
        copy.Click += async (_, _) =>
        {
            EhUi.Copy(title);
            copy.Content = EhUi.Icon("", 13, EhUi.Brush(EhUi.Green));
            await Task.Delay(1500);
            copy.Content = EhUi.Icon("", 13);
        };
        titleRow.Children.Add(copy);
        sp.Children.Add(titleRow);
        var tip = new StackPanel { Spacing = 2 };
        tip.Children.Add(new TextBlock { Text = "Recover Removed Gallery", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        tip.Children.Add(new TextBlock { Text = "Auto-search across nhentai, nyahentai, hitomi.la. Copy title for manual search", FontSize = 12, Foreground = EhUi.Secondary, TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(EhUi.Card(null, tip));

        var query = RecoveryQuery(title);
        Button Btn(string text, Windows.UI.Color color, Action click)
        {
            var b = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Stretch, Background = EhUi.Brush(color), Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), Height = 40, CornerRadius = new CornerRadius(12) };
            b.Click += (_, _) => click();
            return b;
        }
        sp.Children.Add(Btn("Search on nhentai", EhUi.Orange, () => EhHooks.SearchOnNhentai(query)));
        sp.Children.Add(Btn("Search on nyahentai.one", Windows.UI.Color.FromArgb(255, 150, 80, 200),
            () => _ = Windows.System.Launcher.LaunchUriAsync(new Uri("https://nyahentai.one/?s=" + Uri.EscapeDataString(query)))));
        sp.Children.Add(Btn("Search on hitomi.la", Windows.UI.Color.FromArgb(255, 230, 90, 150),
            () => _ = Windows.System.Launcher.LaunchUriAsync(new Uri("https://hitomi.la/search.html?" + Uri.EscapeDataString(query)))));
        ShowState(sp);
    }

    /// Title without [..] / (..) groups, cut at the first '|'.
    public static string RecoveryQuery(string title)
    {
        var q = Regex.Replace(title, @"\[[^\]]*\]", "");
        q = Regex.Replace(q, @"\([^)]*\)", "");
        var bar = q.IndexOf('|');
        if (bar >= 0) q = q[..bar];
        return q.Trim();
    }
}
