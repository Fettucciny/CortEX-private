using CortEX.Services;
using CortEX.Services.EHentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace CortEX.Views.EHentai;

/// E-H favourites in the Favorites tab (FavoritesView, E-H part): cached list, search, sort, refresh.
public sealed partial class EhFavoritesView : UserControl
{
    private readonly EhFavoritesModel _model = EhFavoritesModel.Shared;
    private readonly UniformGridLayout _layout = new() { MinColumnSpacing = 10, MinRowSpacing = 8, ItemsStretch = UniformGridLayoutItemsStretch.None };
    private int _shownVersion = -1;
    private readonly EhElementFactory _factory = new(() => new EhGalleryRow { ShowChrome = true }, (el, d) => ((EhGalleryRow)el).Gallery = (EhGallery)d);

    public EhFavoritesView()
    {
        InitializeComponent();
        Repeater.Layout = _layout;
        Repeater.ItemTemplate = _factory;
        BuildSortMenu();
        var f5 = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F5 };
        f5.Invoked += (s, e) => { if (Visibility == Visibility.Visible) { e.Handled = true; _ = _model.RefreshFromServerAsync(); } };
        KeyboardAccelerators.Add(f5);
        Loaded += (_, _) =>
        {
            _model.StateChanged += Render;
            EhFavoritesCache.Changed += OnCacheChanged;
            _model.LoadFromCacheOnly();
            _shownVersion = EhFavoritesCache.Version;
        };
        Unloaded += (_, _) =>
        {
            _model.StateChanged -= Render;
            EhFavoritesCache.Changed -= OnCacheChanged;
        };
    }

    private void OnCacheChanged()
    {
        // re-load from cache whenever the cache version changes (not while a server load is publishing)
        if (_model.IsLoading || EhFavoritesCache.Version == _shownVersion) return;
        _shownVersion = EhFavoritesCache.Version;
        _model.LoadFromCacheOnly();
    }

    private void BuildSortMenu()
    {
        SortMenu.Items.Clear();
        foreach (var s in Enum.GetValues<EhFavoritesSort>())
        {
            var sort = s;
            var item = new ToggleMenuFlyoutItem { Text = s.Label(), IsChecked = _model.Sort == s };
            item.Click += (_, _) => { _model.Sort = sort; BuildSortMenu(); Render(); };
            SortMenu.Items.Add(item);
        }
    }

    private void Render()
    {
        var list = _model.DisplayGalleries;
        Repeater.ItemsSource = list;

        var hasAny = _model.AllGalleries.Count > 0;
        CountPanel.Visibility = hasAny || _model.IsFromCache ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = $"{list.Count} items";
        CacheText.Visibility = _model.IsFromCache ? Visibility.Visible : Visibility.Collapsed;
        UpdatedText.Text = $"Updated: {_model.LastUpdatedText}";
        LoadingPanel.Visibility = _model.IsLoading ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.IsEnabled = !_model.IsLoading;
        Overlay.Visibility = _model.IsLoading && list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        OverlayText.Text = _model.TotalLoaded > 0 ? $"Fetching favorites... {_model.TotalLoaded}" : "Loading from server...";

        EmptyHost.Children.Clear();
        if (!_model.IsLoading && list.Count == 0)
        {
            var searching = _model.SearchText.Trim().Length > 0;
            var desc = _model.ErrorMessage
                       ?? (!EhCredentials.IsLoggedIn ? "Please log in"
                           : _model.TotalLoaded == 0 ? "Tap ↻ to fetch from server"
                           : $"No favorites matching \"{_model.SearchText}\"");
            EmptyHost.Children.Add(searching
                ? EhUi.EmptyState("", "No results", desc)
                : EhUi.EmptyState("", "No favorites", desc));
            if (!EhCredentials.IsLoggedIn && !searching)
            {
                var login = new Button { Content = "Login", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
                login.Click += async (_, _) => await EhNav.ShowLoginAsync();
                ((StackPanel)EmptyHost.Children[0]).Children.Add(login);
            }
        }
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        _model.SearchText = sender.Text;
        Render();
    }

    private void Scroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var (_, w) = EhNav.GridColumns(e.NewSize.Width - 28, 420, 10, 1);
        _factory.SetCellSize(Repeater, _layout, w, 132);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = _model.RefreshFromServerAsync();

    private async void Refresher_RefreshRequested(RefreshContainer sender, RefreshRequestedEventArgs args)
    {
        using var d = args.GetDeferral();
        await _model.RefreshFromServerAsync();
    }
}
