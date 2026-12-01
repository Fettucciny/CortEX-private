using CortEX.Services;
using CortEX.Services.Nhentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CortEX.Views.Nhentai;

/// One nhentai gallery in a list: grid card (cover 2:3 + title) or list card (80x110 cover + title +
/// languages). DataContext = NhListEntry (a skeleton when its gallery is null).
public sealed partial class NhGalleryCell : UserControl
{
    private CancellationTokenSource? _cts;
    private NhGallery? _shown;
    private bool _list;

    /// Set by the owning list: ids that get a green check (favorites confirmed by the last sync).
    public static Func<int, bool>? SyncedCheck { get; set; }

    public NhGalleryCell()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Bind(DataContext as NhListEntry);
        Unloaded += (_, _) => { _cts?.Cancel(); };
        Loaded += (_, _) => { if (_shown is not null && GridImage.Source is null && ListImage.Source is null) LoadCover(_shown); };
    }

    public bool IsListLayout
    {
        get => _list;
        set
        {
            if (_list == value) return;
            _list = value;
            GridRoot.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            ListRoot.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            if (_shown is { } g) { GridImage.Source = null; ListImage.Source = null; LoadCover(g); }
        }
    }

    /// Show the synced check mark (favorites list).
    public bool ShowsSyncedMark { get; set; }

    public void Bind(NhListEntry? entry)
    {
        var g = entry?.Gallery;
        if (ReferenceEquals(g, _shown) && g is not null) return;
        _cts?.Cancel();
        _shown = g;
        GridImage.Source = null;
        ListImage.Source = null;
        GridRainbowHost.Child = null;
        ListRainbowHost.Child = null;
        GridLangHost.Child = null;
        ListLangHost.Child = null;
        if (g is null)
        {
            Opacity = 0.55;
            GridTitle.Text = ""; ListTitle.Text = ""; ListLanguages.Text = "";
            GridPagesBadge.Visibility = ListPagesBadge.Visibility = Visibility.Collapsed;
            GridPlaceholder.Visibility = ListPlaceholder.Visibility = Visibility.Collapsed;
            SyncedMark.Visibility = Visibility.Collapsed;
            return;
        }
        GridPlaceholder.Visibility = ListPlaceholder.Visibility = Visibility.Visible;
        var dim = ReadHistoryStore.GrayOutRead && ReadHistoryStore.IsRead(ReadHistoryStore.NhKey(g.Id));
        Opacity = 1;
        GridTitle.Text = ListTitle.Text = g.DisplayTitle;
        var titleBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[dim ? "TextFillColorTertiaryBrush" : "TextFillColorPrimaryBrush"];
        GridTitle.Foreground = ListTitle.Foreground = titleBrush;
        ListLanguages.Text = string.Join(", ", g.LanguageNames);
        var pages = g.NumPages > 0 ? $"{g.NumPages}P" : "";
        GridPagesText.Text = ListPagesText.Text = pages;
        GridPagesBadge.Visibility = ListPagesBadge.Visibility = pages.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (FullColorTag.IsFullColor(g))
        {
            GridRainbowHost.Child = new RainbowCorner(34);
            ListRainbowHost.Child = new RainbowCorner(28);
        }
        if (NhLanguage.Of(g) is { } lang)
        {
            GridLangHost.Child = new CortEX.Views.Common.LanguageCorner(lang, 34);
            ListLangHost.Child = new CortEX.Views.Common.LanguageCorner(lang, 28);
        }
        SyncedMark.Visibility = ShowsSyncedMark && SyncedCheck?.Invoke(g.Id) == true ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(this, g.DisplayTitle);
        LoadCover(g);
    }

    private async void LoadCover(NhGallery g)
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        var key = NhentaiClient.CardCoverURL(g);
        if (key is null) return;
        var width = _list ? 160 : Math.Max(200, (int)(ActualWidth * 1.5));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            byte[]? data;
            try { data = await NhentaiClient.LoadCardCoverAsync(g, cts.Token); }
            catch { data = null; }
            if (cts.IsCancellationRequested || !ReferenceEquals(g, _shown)) return;
            if (data is not null)
            {
                var src = await NhImageLoader.DecodeAsync(data, width, trim: true, cacheKey: key);
                if (cts.IsCancellationRequested || !ReferenceEquals(g, _shown)) return;
                if (src is not null)
                {
                    if (_list) ListImage.Source = src; else GridImage.Source = src;
                    GridPlaceholder.Visibility = ListPlaceholder.Visibility = Visibility.Collapsed;
                    return;
                }
            }
            // one retry after a random 2-4 s
            try { await Task.Delay(Random.Shared.Next(2000, 4000), cts.Token); } catch { return; }
        }
    }
}
