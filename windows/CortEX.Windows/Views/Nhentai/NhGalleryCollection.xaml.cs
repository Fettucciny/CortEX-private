using CortEX.Services;
using CortEX.Services.Nhentai;
using CortEX.Services.Reader;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Views.Nhentai;

/// Scrolling gallery list (grid or list cards) over an NhPagedList: infinite scroll with skeleton cells,
/// footer count, empty / loading states, click -> detail, right-click -> page preview flyout.
public sealed partial class NhGalleryCollection : UserControl
{
    private NhPagedList? _model;
    private bool _list;
    private ScrollViewer? _scroller;

    /// Reader route for pages opened from the preview flyout.
    public LaunchRoute PreviewRoute { get; set; } = LaunchRoute.NhList;
    /// Footer text when the list is complete (null = none). Arg: gallery count.
    public Func<int, string?>? FooterFormatter { get; set; }
    /// Raised by pull-to-refresh.
    public event Action? RefreshRequested;
    /// Favorites: show the synced check marks.
    public bool ShowsSyncedMarks { get; set; }
    /// Overrides the empty state (null = default "No galleries").
    public Func<(string Glyph, string Title, string? Detail)?>? EmptyStateProvider { get; set; }
    public string LoadingMessage { get => LoadingText.Text; set => LoadingText.Text = value; }

    public NhGalleryCollection()
    {
        InitializeComponent();
        Grid.Loaded += (_, _) => { _scroller ??= FindScroller(Grid); ApplyItemSize(); };
        ReadHistoryStore.Changed += OnReadChanged;
        Unloaded += (_, _) => ReadHistoryStore.Changed -= OnReadChanged;
        Loaded += (_, _) => ReadHistoryStore.Changed += OnReadChanged;
    }

    private void OnReadChanged() => DispatcherQueue.TryEnqueue(RebindVisible);

    public NhPagedList? Model
    {
        get => _model;
        set
        {
            if (_model is not null) { _model.StateChanged -= UpdateState; _model.ScrollReset -= ScrollToTop; }
            _model = value;
            Grid.ItemsSource = value?.Items;
            if (value is not null) { value.StateChanged += UpdateState; value.ScrollReset += ScrollToTop; }
            UpdateState();
        }
    }

    public bool IsListLayout
    {
        get => _list;
        set
        {
            if (_list == value) return;
            _list = value;
            ApplyItemSize();
            RebindVisible();
        }
    }

    /// Re-apply layout / read dimming to realized cells.
    public void RebindVisible()
    {
        if (Grid.ItemsPanelRoot is null) return;
        foreach (var child in Grid.ItemsPanelRoot.Children)
        {
            if (child is GridViewItem { ContentTemplateRoot: NhGalleryCell cell } item)
            {
                cell.IsListLayout = _list;
                cell.ShowsSyncedMark = ShowsSyncedMarks;
                cell.Bind(null);
                cell.Bind(item.Content as NhListEntry);
            }
        }
    }

    public void UpdateState()
    {
        if (_model is null) return;
        var count = _model.GalleryCount;
        FooterText.Text = !_model.HasMore && count > 0 ? FooterFormatter?.Invoke(count) ?? "" : "";
        LoadingState.Visibility = _model.IsLoading && count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var empty = count == 0 && !_model.IsLoading && !_model.HasMore ||
                    count == 0 && !_model.IsLoading && _model.ErrorMessage is not null;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty)
        {
            var custom = EmptyStateProvider?.Invoke();
            EmptyIcon.Glyph = custom?.Glyph ?? "";
            EmptyText.Text = custom?.Title ?? "No galleries";
            var detail = custom?.Detail ?? _model.ErrorMessage;
            EmptyDetail.Text = detail ?? "";
            EmptyDetail.Visibility = string.IsNullOrEmpty(detail) ? Visibility.Collapsed : Visibility.Visible;
        }
        Refresher.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ScrollToTop()
    {
        _scroller ??= FindScroller(Grid);
        _scroller?.ChangeView(null, 0, null, true);
    }

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is ScrollViewer sv) return sv;
            if (FindScroller(c) is { } found) return found;
        }
        return null;
    }

    private void Grid_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyItemSize();

    private void ApplyItemSize()
    {
        if (Grid.ItemsPanelRoot is not ItemsWrapGrid panel) return;
        var avail = Grid.ActualWidth - Grid.Padding.Left - Grid.Padding.Right - 2;
        if (avail <= 0) return;
        if (_list)
        {
            var cols = Math.Max(1, (int)(avail / 440));
            var w = Math.Floor(avail / cols);
            panel.ItemWidth = w;
            panel.ItemHeight = 110 + 16 + 2 + 8;
        }
        else
        {
            var cols = Math.Max(2, (int)(avail / 190));
            if (avail < 300) cols = 1;
            var w = Math.Floor(avail / cols);
            var cover = (w - 8) * 1.5;
            panel.ItemWidth = w;
            panel.ItemHeight = Math.Floor(cover + 66 + 8);
        }
    }

    private void Grid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is NhGalleryCell cell)
        {
            cell.IsListLayout = _list;
            cell.ShowsSyncedMark = ShowsSyncedMarks;
        }
        if (args.InRecycleQueue || _model is null) return;
        var entry = args.Item as NhListEntry;
        if (entry?.IsSkeleton == true || args.ItemIndex >= _model.GalleryCount - 4)
            if (_model.HasMore && !_model.IsLoading) _ = _model.LoadNextPageAsync();
    }

    private void Grid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is NhListEntry { Gallery: { } g }) OpenDetail(g);
    }

    public static void OpenDetail(NhGallery g) => Shell.Navigate(typeof(NhentaiDetailPage), g);

    private void Grid_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        var element = args.OriginalSource as FrameworkElement;
        while (element is not null && element is not GridViewItem) element = VisualTreeHelper.GetParent(element) as FrameworkElement;
        if (element is GridViewItem { Content: NhListEntry { Gallery: { } g } } item)
        {
            NhPreviewFlyout.Show(item, g, PreviewRoute);
            args.Handled = true;
        }
    }

    private void Refresher_RefreshRequested(RefreshContainer sender, RefreshRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        RefreshRequested?.Invoke();
        deferral.Complete();
    }
}
