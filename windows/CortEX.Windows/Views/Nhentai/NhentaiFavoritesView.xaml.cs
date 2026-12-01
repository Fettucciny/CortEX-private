using CortEX.Services;
using CortEX.Services.Nhentai;
using CortEX.Services.Reader;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace CortEX.Views.Nhentai;

/// Favorites tab, nhentai source: cached favorites (instant), manual sync, search and sort.
public sealed partial class NhentaiFavoritesView : UserControl
{
    private readonly NhPagedList _model = new() { Enrich = false };
    private List<NhGallery> _all = [];
    private string _sort;

    public NhentaiFavoritesView()
    {
        InitializeComponent();
        NhSyncLog.Start();
        _sort = Services.Settings.GetString(NhKeys.FavoritesSort, "newest");
        List.Model = _model;
        List.PreviewRoute = LaunchRoute.NhFavorites;
        List.ShowsSyncedMarks = true;
        List.FooterFormatter = _ => null;
        List.RefreshRequested += () => _ = SyncAsync();
        NhGalleryCell.SyncedCheck = id => NhFavoritesSync.Shared.SyncedIds.Contains(id);
        SyncTip.IsOpen = !Services.Settings.GetBool(NhKeys.FavoritesTipDismissed);

        var acc = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F5, ScopeOwner = this };
        acc.Invoked += (s, e) => { if (Visibility == Visibility.Visible) { _ = SyncAsync(); e.Handled = true; } };
        KeyboardAccelerators.Add(acc);

        NhentaiFavoritesCache.Changed += Reload;
        NhFavoritesSync.Shared.StateChanged += UpdateStatus;
        NhentaiCookieManager.LoginStateChanged += () => DispatcherQueue.TryEnqueue(UpdateStatus);
        Services.Settings.Changed += key => { if (key == Keys.GalleryListLayout) DispatcherQueue.TryEnqueue(ApplyLayout); };
        Loaded += (_, _) => Reload();
        ApplyLayout();
        UpdateSortChecks();
    }

    private void Reload()
    {
        _all = NhentaiFavoritesCache.Load();
        Apply();
    }

    private void Apply()
    {
        IEnumerable<NhGallery> list = _all;
        var q = SearchBox.Text.Trim();
        if (q.Length > 0)
            list = list.Where(g => g.DisplayTitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                   g.EnglishTitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                   (g.Title.Pretty?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
        list = _sort switch
        {
            "oldest" => list.Reverse(),
            "title" => list.OrderBy(g => g.DisplayTitle, StringComparer.CurrentCultureIgnoreCase),
            _ => list,
        };
        _model.ReplaceAll(list.ToList(), false);
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        var sync = NhFavoritesSync.Shared;
        var cacheExists = NhentaiFavoritesCache.CacheExists;
        StatusBar.Visibility = _all.Count > 0 || cacheExists ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = $"{_all.Count} items";
        CacheText.Visibility = !sync.IsSyncing && cacheExists ? Visibility.Visible : Visibility.Collapsed;
        UpdatedText.Text = $"Updated: {NhentaiFavoritesCache.LastUpdatedText}";
        SyncingPanel.Visibility = sync.IsSyncing ? Visibility.Visible : Visibility.Collapsed;
        SyncButton.IsEnabled = !sync.IsSyncing;
        ErrorBar.Message = sync.Error ?? "";
        ErrorBar.IsOpen = sync.Error is not null && _all.Count > 0;

        var empty = _all.Count == 0;
        SyncingEmpty.Visibility = empty && sync.IsSyncing ? Visibility.Visible : Visibility.Collapsed;
        EmptyPanel.Visibility = empty && !sync.IsSyncing ? Visibility.Visible : Visibility.Collapsed;
        List.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (empty && !sync.IsSyncing)
        {
            if (NhentaiCookieManager.CanUseAccount)
            {
                EmptyIcon.Glyph = "";
                EmptyTitle.Text = "No nhentai favorites";
                EmptyDetail.Text = sync.Error ?? "";
                EmptySyncButton.Visibility = Visibility.Visible;
            }
            else
            {
                EmptyIcon.Glyph = "";
                EmptyTitle.Text = "nhentai Not Logged In";
                EmptyDetail.Text = "Please log in to nhentai from Settings";
                EmptySyncButton.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task SyncAsync()
    {
        await NhFavoritesSync.Shared.SyncAsync();
        Reload();
    }

    private void Sync_Click(object sender, RoutedEventArgs e) => _ = SyncAsync();

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => Apply();

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag }) _sort = tag;
        Services.Settings.Set(NhKeys.FavoritesSort, _sort);
        UpdateSortChecks();
        Apply();
    }

    private void UpdateSortChecks()
    {
        SortNewest.IsChecked = _sort == "newest";
        SortOldest.IsChecked = _sort == "oldest";
        SortTitle.IsChecked = _sort == "title";
    }

    private static bool IsList => Services.Settings.GetString(Keys.GalleryListLayout, "grid") == "list";

    private void ApplyLayout()
    {
        List.IsListLayout = IsList;
        LayoutIcon.Glyph = IsList ? "" : "";
        ToolTipService.SetToolTip(LayoutButton, IsList ? "Grid layout" : "List layout");
    }

    private void Layout_Click(object sender, RoutedEventArgs e) =>
        Services.Settings.Set(Keys.GalleryListLayout, IsList ? "grid" : "list");

    private async void Log_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        try { await new NhSyncLogDialog { XamlRoot = XamlRoot }.ShowAsync(); } catch { }
    }

    private void SyncTip_Closed(InfoBar sender, InfoBarClosedEventArgs args) => Services.Settings.Set(NhKeys.FavoritesTipDismissed, true);
}
