using CortEX.Services;
using CortEX.Services.EHentai;
using AppSettings = CortEX.Services.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Views.EHentai;

/// E-Hentai / ExHentai browsing in the Gallery tab (GalleryListView, E-H page): grid or list,
/// advanced search, infinite scroll, preview on right-click.
public sealed partial class EhBrowseView : UserControl
{
    private readonly EhGalleryListModel _model = new();
    private readonly UniformGridLayout _gridLayout = new() { MinColumnSpacing = 10, MinRowSpacing = 10, ItemsStretch = UniformGridLayoutItemsStretch.None };
    private readonly UniformGridLayout _listLayout = new() { MinColumnSpacing = 10, MinRowSpacing = 8, ItemsStretch = UniformGridLayoutItemsStretch.None };
    private readonly EhElementFactory _gridFactory;
    private readonly EhElementFactory _listFactory;
    private bool _grid;
    private bool _started;
    private bool _searchActive;
    private List<string> _lastLanguages = [];

    public EhBrowseView()
    {
        InitializeComponent();
        _gridFactory = new EhElementFactory(() => new EhGalleryGridCell(), (el, d) => ((EhGalleryGridCell)el).Gallery = (EhGallery)d);
        _listFactory = new EhElementFactory(() => new EhGalleryRow { ShowChrome = true }, (el, d) => ((EhGalleryRow)el).Gallery = (EhGallery)d);
        _grid = AppSettings.GetString(Keys.GalleryListLayout, "grid") != "list";
        ApplyLayout();
        Repeater.ItemsSource = _model.Galleries;

        _model.StateChanged += UpdateState;
        _model.ScrollReset += () => Scroller.ChangeView(null, 0, null, true);

        var f5 = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F5 };
        f5.Invoked += (s, e) => { if (Visibility == Visibility.Visible) { e.Handled = true; _ = _model.RefreshAsync(); } };
        KeyboardAccelerators.Add(f5);

        Loaded += (_, _) =>
        {
            EhCredentials.Changed += OnLoginChanged;
            AppSettings.Changed += OnSettingChanged;
            UpdateLoginUi();
            if (Visibility == Visibility.Visible) Start();
        };
        Unloaded += (_, _) =>
        {
            EhCredentials.Changed -= OnLoginChanged;
            AppSettings.Changed -= OnSettingChanged;
        };
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility == Visibility.Visible && IsLoaded) Start();
        });
    }

    /// First appearance: pick the host and load once.
    private void Start()
    {
        if (_started) return;
        _started = true;
        _model.Host = EhCredentials.CurrentHost;
        UpdateLoginUi();
        _ = _model.RefreshAsync();
    }

    // MARK: login

    private void OnLoginChanged() => Shell.OnUi(() =>
    {
        UpdateLoginUi();
        _model.Host = EhCredentials.CurrentHost;
        ResetSearchState();
        _model.Clear();
        if (_started) _ = _model.RefreshAsync();
    });

    private void UpdateLoginUi()
    {
        var loggedIn = EhCredentials.IsLoggedIn;
        LoginButton.Visibility = loggedIn ? Visibility.Collapsed : Visibility.Visible;
        FindGalleryPage()?.SetEhTitle(loggedIn ? "EXhentai" : "E-Hentai");
    }

    private GalleryPage? FindGalleryPage()
    {
        DependencyObject? d = this;
        while (d is not null && d is not GalleryPage) d = VisualTreeHelper.GetParent(d);
        return d as GalleryPage;
    }

    private async void Login_Click(object sender, RoutedEventArgs e) => await EhNav.ShowLoginAsync();

    // MARK: settings

    private void OnSettingChanged(string key) => Shell.OnUi(() =>
    {
        if (key == Keys.ExcludeAIGenerated && _model.Galleries.Count > 0 && _started) _ = _model.RefreshAsync();
        else if (key == Keys.GalleryListLayout)
        {
            var g = AppSettings.GetString(Keys.GalleryListLayout, "grid") != "list";
            if (g != _grid) { _grid = g; ApplyLayout(); }
        }
    });

    // MARK: layout

    private void ApplyLayout()
    {
        Repeater.Layout = _grid ? _gridLayout : _listLayout;
        Repeater.ItemTemplate = _grid ? _gridFactory : _listFactory;
        LayoutIcon.Glyph = _grid ? "" : "";
        ToolTipService.SetToolTip(LayoutButton, _grid ? "List view" : "Grid view");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LayoutButton, _grid ? "List view" : "Grid view");
        UpdateCellSizes(Scroller.ActualWidth);
    }

    private void Layout_Click(object sender, RoutedEventArgs e)
    {
        _grid = !_grid;
        AppSettings.Set(Keys.GalleryListLayout, _grid ? "grid" : "list");
        ApplyLayout();
    }

    private void Scroller_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateCellSizes(e.NewSize.Width);

    private void UpdateCellSizes(double width)
    {
        var avail = width - 16 - 12; // padding + scrollbar
        if (avail <= 0) return;
        var (_, gw) = EhNav.GridColumns(avail, 180, 10);        _gridFactory.SetCellSize(_grid ? Repeater : null, _gridLayout, gw, Math.Round(gw * 1.5) + 70);
        var (_, lw) = EhNav.GridColumns(avail, 420, 10, 1);
        _listFactory.SetCellSize(_grid ? null : Repeater, _listLayout, lw, 132);
    }

    // MARK: state

    private void UpdateState()
    {
        var count = _model.Galleries.Count;
        LoadingOverlay.Visibility = _model.IsLoading && count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var more = _model.HasMore && count > 0;
        MoreRing.Visibility = more ? Visibility.Visible : Visibility.Collapsed;
        MoreRing.IsActive = more;
        var footer = !_model.HasMore && count > 0 && !_model.IsLoading && !_model.IsShowingPlaceholder;
        FooterText.Visibility = footer ? Visibility.Visible : Visibility.Collapsed;
        FooterText.Text = _searchActive ? $"Found {count}" : $"{count} total";
        InlineError.Visibility = _model.ErrorMessage is not null && count > 0 ? Visibility.Visible : Visibility.Collapsed;
        InlineError.Text = _model.ErrorMessage ?? "";

        EmptyHost.Children.Clear();
        if (!_model.IsLoading && count == 0 && _started)
        {
            var loggedIn = EhCredentials.IsLoggedIn;
            var desc = _model.ErrorMessage ?? (loggedIn ? "Press F5 or ↻ to refresh" : "Please log in");
            EmptyHost.Children.Add(loggedIn
                ? EhUi.EmptyState("", "No galleries", desc)
                : EhUi.EmptyState("", "Not logged in", _model.ErrorMessage ?? "Please log in"));
            if (!loggedIn)
            {
                // anonymous E-Hentai browsing still works; offer a retry next to the login hint
                var retry = new Button { Content = "Retry", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
                retry.Click += (_, _) => _ = _model.RefreshAsync();
                ((StackPanel)EmptyHost.Children[0]).Children.Add(retry);
            }
        }
        if (!_model.IsLoading) DispatcherQueue.TryEnqueue(CheckLoadMore);
    }

    private void Scroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => CheckLoadMore();

    private void CheckLoadMore()
    {
        if (!_model.HasMore || _model.IsLoading || _model.Galleries.Count == 0) return;
        if (Scroller.VerticalOffset >= Scroller.ScrollableHeight - Scroller.ViewportHeight * 1.5)
            _ = _model.LoadNextPageAsync();
    }

    // MARK: actions

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = _model.RefreshAsync();

    private async void Refresher_RefreshRequested(RefreshContainer sender, RefreshRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        await _model.RefreshAsync();
    }

    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        var dlg = new EhAdvancedSearchDialog(_model.Host, _lastLanguages) { XamlRoot = XamlRoot };
        try { await dlg.ShowAsync(); } catch { return; }
        if (!dlg.Applied) return;
        _lastLanguages = [.. dlg.Languages];
        _model.SearchText = dlg.Text;
        _model.CategoryFilter = dlg.CategoryFilter;
        _model.BaseQuery = dlg.BaseQuery;
        _model.MinRating = dlg.MinRating;
        _searchActive = dlg.Text.Length > 0 || dlg.CategoryFilter is not null || dlg.BaseQuery is not null || dlg.MinRating is not null;
        UpdateSearchChip();
        _model.Galleries.Clear();
        _started = true;
        _ = _model.RefreshAsync();
    }

    private void ResetSearchState()
    {
        _model.SearchText = "";
        _model.CategoryFilter = null;
        _model.BaseQuery = null;
        _model.MinRating = null;
        _searchActive = false;
        UpdateSearchChip();
    }

    private void UpdateSearchChip()
    {
        SearchChip.Visibility = _searchActive ? Visibility.Visible : Visibility.Collapsed;
        var label = _model.SearchText;
        if (label.Length == 0)
        {
            var parts = new List<string>();
            if (_model.CategoryFilter is not null) parts.Add("Category");
            if (_lastLanguages.Count > 0) parts.Add(string.Join("/", _lastLanguages));
            if (_model.MinRating is { } r) parts.Add($"★{r}+");
            label = string.Join(" · ", parts);
        }
        SearchChipText.Text = label;
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        ResetSearchState();
        _model.Galleries.Clear();
        _ = _model.RefreshAsync();
    }
}
