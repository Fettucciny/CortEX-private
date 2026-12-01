using System.Globalization;
using CortEX.Services;
using CortEX.Services.Downloads;
using CortEX.Services.Library;
using CortEX.Services.Reader;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Views.Library;

using Settings = CortEX.Services.Settings;

/// Library tab (iOS DownloadsView): Downloading, Saved, External, Incomplete and Auto-saved sections,
/// list (cards) or grid layout, search, sort, context menus, import / export, local preview.
public sealed partial class LibraryPage : Page, ILibraryHost
{
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Dictionary<long, DownloadRowView> _rows = [];
    private readonly StackPanel _downloading = new() { Spacing = 8 };
    private readonly TextBlock _downloadingHeader = Header("Downloading");
    private readonly StackPanel _downloadingSection = new() { Spacing = 8 };
    private readonly Section _saved, _external, _incomplete, _autoSaved;
    private readonly StackPanel _externalWarning = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly StackPanel _warming = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock _warmingText = new() { FontSize = 12 };
    private string _query = "";
    private bool _exporting;
    private bool _refreshQueued;

    private bool IsGrid => Settings.GetString(Keys.LibraryListLayout, "list") == "grid";

    public LibraryPage()
    {
        InitializeComponent();
        _saved = new Section(this, "Saved", LibSection.Saved);
        _external = new Section(this, "External", LibSection.External);
        _incomplete = new Section(this, "Incomplete", LibSection.Incomplete);
        _autoSaved = new Section(this, "Auto-saved", LibSection.AutoSaved);

        _downloadingSection.Children.Add(_downloadingHeader);
        _downloadingSection.Children.Add(_downloading);
        Body.Children.Add(_downloadingSection);
        Body.Children.Add(_saved.Root);

        _externalWarning.Children.Add(LibUi.Icon("", 14, LibUi.Brush(LibUi.Orange)));
        _externalWarning.Children.Add(new TextBlock { FontSize = 12 });
        _warming.Children.Add(new ProgressRing { Width = 14, Height = 14, IsActive = true });
        _warming.Children.Add(_warmingText);
        _external.Root.Children.Insert(0, _externalWarning);
        _external.Root.Children.Insert(2, _warming);
        Body.Children.Add(_external.Root);

        var resumeAll = new HyperlinkButton { Padding = new Thickness(4, 0, 4, 0) };
        var ra = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        ra.Children.Add(LibUi.Icon("", 11));
        ra.Children.Add(new TextBlock { Text = "Resume All", FontSize = 12 });
        resumeAll.Content = ra;
        resumeAll.Click += (_, _) => DownloadManager.Shared.ResumeAllIncomplete();
        _incomplete.HeaderRow.Children.Add(resumeAll);
        Body.Children.Add(_incomplete.Root);

        _autoSaved.Root.Children.Add(new TextBlock
        {
            Text = "Works whose read pages were saved automatically. To keep one in the library, right-click it and choose 'Register as download'.",
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = LibUi.Secondary,
        });
        Body.Children.Add(_autoSaved.Root);

        _tick.Tick += (_, _) => TickRows();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => ApplyLayouts();

        var f5 = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F5 };
        f5.Invoked += (_, e) => { e.Handled = true; Refresh_Click(this, new RoutedEventArgs()); };
        KeyboardAccelerators.Add(f5);
        UpdateLayoutIcon();
    }

    private static TextBlock Header(string text) => new()
    {
        Text = text, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = LibUi.Secondary,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        DownloadManager.Shared.Changed += QueueRefresh;
        ExternalFolderManager.Shared.Changed += QueueRefresh;
        ExternalFolderManager.Shared.ImageReady += OnExternalImageReady;
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DownloadManager.Shared.Changed -= QueueRefresh;
        ExternalFolderManager.Shared.Changed -= QueueRefresh;
        ExternalFolderManager.Shared.ImageReady -= OnExternalImageReady;
        _tick.Stop();
    }

    private void OnExternalImageReady(long gid, int page)
    {
        if (page == 0) QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _refreshQueued = false;
            Refresh();
        });
    }

    // MARK: data

    private bool Matches(DownloadedGallery m) =>
        _query.Length == 0 || CultureInfo.CurrentCulture.CompareInfo.IndexOf(m.Title, _query, CompareOptions.IgnoreCase) >= 0;

    private static IEnumerable<DownloadedGallery> DedupeByTitle(IEnumerable<DownloadedGallery> items) =>
        items.GroupBy(m => m.Title.Trim().ToLowerInvariant()).Select(g => g.OrderByDescending(m => m.DownloadDate).First());

    private void Refresh()
    {
        var dm = DownloadManager.Shared;
        var all = dm.Snapshot();
        var active = dm.ActiveSnapshot();

        // Downloading (not filtered)
        var activeIds = active.Keys.Order().ToList();
        foreach (var gid in _rows.Keys.Except(activeIds).ToList())
        {
            _downloading.Children.Remove(_rows[gid]);
            _rows.Remove(gid);
        }
        foreach (var gid in activeIds)
        {
            if (_rows.ContainsKey(gid)) continue;
            var row = new DownloadRowView(gid);
            _rows[gid] = row;
        }
        _downloading.Children.Clear();
        foreach (var gid in activeIds) _downloading.Children.Add(_rows[gid]);
        _downloadingHeader.Text = IsGrid ? $"Downloading ({activeIds.Count})" : "Downloading";
        _downloadingSection.Visibility = activeIds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (activeIds.Count > 0) { if (!_tick.IsEnabled) _tick.Start(); TickRows(); }
        else _tick.Stop();

        var savedOrder = LibrarySortOrderExt.Parse(Settings.GetString(Keys.DownloadsCompletedSortOrderRaw, "dateAdded"));
        var saved = DedupeByTitle(all.Where(m => m.IsComplete && m.AutoSaveOnly != true)).Where(Matches).Sorted(savedOrder).ToList();
        var ext = ExternalFolderManager.Shared;
        var external = DedupeByTitle(ext.Galleries.Where(m => !ext.IsHidden(m.Gid))).Where(Matches).Sorted(ext.SortOrder).ToList();
        var incomplete = all.Where(m => !m.IsComplete && !active.ContainsKey(m.Gid) && m.AutoSaveOnly != true).Where(Matches)
            .OrderByDescending(m => m.DownloadDate).ToList();
        var autoSaved = all.Where(m => m.AutoSaveOnly == true && !active.ContainsKey(m.Gid)).Where(Matches)
            .OrderByDescending(m => m.DownloadDate).ToList();

        _saved.Set(saved, $"Saved ({saved.Count})", show: saved.Count > 0);
        _external.Set(external, $"External ({external.Count})", show: external.Count > 0 || ext.DisconnectedCount > 0);
        _incomplete.Set(incomplete, IsGrid ? $"Incomplete ({incomplete.Count})" : "Incomplete", show: incomplete.Count > 0);
        _autoSaved.Set(autoSaved, $"Auto-saved ({autoSaved.Count})", show: autoSaved.Count > 0);

        var disc = ext.DisconnectedCount;
        _externalWarning.Visibility = disc > 0 ? Visibility.Visible : Visibility.Collapsed;
        ((TextBlock)_externalWarning.Children[1]).Text = $"NAS not connected: {disc} folder(s) unavailable";
        _warming.Visibility = ext.IsWarmingCovers ? Visibility.Visible : Visibility.Collapsed;
        _warmingText.Text = $"Loading... {ext.WarmCoverCurrent} / {ext.WarmCoverTotal}";

        var empty = all.Count == 0 && active.Count == 0 && external.Count == 0 && _query.Length == 0;
        EmptyHost.Children.Clear();
        if (empty) EmptyHost.Children.Add(LibUi.EmptyState("", "No saved galleries", "Download from gallery detail page"));
        EmptyHost.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        Scroller.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void TickRows()
    {
        foreach (var row in _rows.Values) row.Update();
    }

    private void ApplyLayouts()
    {
        foreach (var s in new[] { _saved, _external, _incomplete, _autoSaved }) s.ApplyLayout(IsGrid);
    }

    // MARK: toolbar

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        _query = sender.Text.Trim();
        Refresh();
    }

    private void Layout_Click(object sender, RoutedEventArgs e)
    {
        Settings.Set(Keys.LibraryListLayout, IsGrid ? "list" : "grid");
        UpdateLayoutIcon();
        ApplyLayouts();
        Refresh();
    }

    private void UpdateLayoutIcon()
    {
        // icon shows the layout a click switches to
        LayoutIcon.Glyph = IsGrid ? "" : "";
        ToolTipService.SetToolTip(LayoutButton, IsGrid ? "List" : "Grid");
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var (picked, gid) = await LibraryActions.ImportPicked(() => Shell.ShowToast("Importing..."));
            if (!picked) return;
            await Shell.Alert("Import", gid is not null ? "Import complete" : "Import failed");
        }
        catch (Exception ex) { await Shell.Alert("Import", $"Import failed: {ex.Message}"); }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await ExternalFolderManager.Shared.RescanAll();
        Refresh();
    }

    // MARK: ILibraryHost

    public void Open(LibItem item, int page, bool explicitPage, LaunchRoute route) =>
        _ = LibraryActions.OpenLocal(item.Meta, page, explicitPage, route);

    public MenuFlyout ContextMenu(LibItem item)
    {
        var m = item.Meta;
        var dm = DownloadManager.Shared;
        var menu = new MenuFlyout();
        switch (item.Section)
        {
            case LibSection.External:
                menu.Items.Add(LibUi.Item("Show Preview", "", () => ShowPreview(item)));
                if (LibraryActions.CanShowDetails(m))
                    menu.Items.Add(LibUi.Item("View page details for this gallery", "", () => LibraryActions.ShowDetails(m)));
                else
                    menu.Items.Add(LibUi.Item("View page details (not supported for old .cortex)", "", () => { }, enabled: false));
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(LibUi.Item("Remove from list (keep on NAS)", "", () => ExternalFolderManager.Shared.Hide(m.Gid), destructive: true));
                break;
            case LibSection.Incomplete when !IsGrid:
                menu.Items.Add(LibUi.Item("Resume", "", () => dm.Resume(m.Gid)));
                menu.Items.Add(LibUi.Item("Force Complete (ignore missing pages)", "", () => dm.MarkAsCompleteIgnoringMissing(m.Gid)));
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(LibUi.Item("Delete", "", () => _ = ConfirmDelete(m), destructive: true));
                break;
            case LibSection.AutoSaved when !IsGrid:
                menu.Items.Add(LibUi.Item("Register as download", "", () => dm.PromoteAutoSavedToDownload(m.Gid)));
                if (m.DownloadedPages.Count > 0) menu.Items.Add(LibUi.Item("Show Preview", "", () => ShowPreview(item)));
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(LibUi.Item("Delete", "", () => _ = ConfirmDelete(m), destructive: true));
                break;
            default:
                if (m.AutoSaveOnly == true) menu.Items.Add(LibUi.Item("Register as download", "", () => dm.PromoteAutoSavedToDownload(m.Gid)));
                if (item.Section == LibSection.Incomplete)
                {
                    menu.Items.Add(LibUi.Item("Resume", "", () => dm.Resume(m.Gid)));
                    menu.Items.Add(LibUi.Item("Force Complete (ignore missing pages)", "", () => dm.MarkAsCompleteIgnoringMissing(m.Gid)));
                }
                menu.Items.Add(LibUi.Item("Show Preview", "", () => ShowPreview(item)));
                menu.Items.Add(LibUi.Item("View page details for this gallery", "", () => LibraryActions.ShowDetails(m)));
                menu.Items.Add(LibUi.Item("Export", "", () => _ = Export(m), enabled: !_exporting));
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(LibUi.Item("Delete", "", () => _ = ConfirmDelete(m), destructive: true));
                break;
        }
        return menu;
    }

    private async Task ConfirmDelete(DownloadedGallery m)
    {
        if (!await Shell.Confirm("Delete", $"Delete \"{m.Title}\" and its saved pages?", "Delete")) return;
        LocalImage.Evict(DownloadManager.Shared.GalleryDir(m.Gid));
        DownloadManager.Shared.DeleteDownload(m.Gid);
    }

    // MARK: export overlay

    private async Task Export(DownloadedGallery m)
    {
        if (_exporting) return;
        _exporting = true;
        var bar = new ProgressBar { Width = 240, Maximum = 1 };
        var label = new TextBlock { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "Exporting…", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        panel.Children.Add(bar);
        panel.Children.Add(label);
        var cts = new CancellationTokenSource();
        var cancel = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => cts.Cancel();
        panel.Children.Add(cancel);
        try
        {
            await LibraryActions.Export(m, (done, total) =>
            {
                if (OverlayLayer.Visibility != Visibility.Visible) ShowOverlay(Card(panel, 24), dismissOnTap: false);
                bar.Value = total > 0 ? (double)done / total : 0;
                label.Text = $"{done} / {total} pages ({(total > 0 ? done * 100 / total : 0)}%)";
            }, cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { await Shell.Alert("Export Failed", e.Message); }
        finally
        {
            _exporting = false;
            HideOverlay();
        }
    }

    // MARK: preview overlay (LocalPreviewOverlay)

    public void ShowPreview(LibItem item)
    {
        var m = item.Meta;
        var panel = new Grid { MaxWidth = 600, MaxHeight = 600, RowSpacing = 8 };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(new TextBlock { Text = m.Title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Bold, TextWrapping = TextWrapping.Wrap, MaxLines = 2 });
        var close = new Button { Content = LibUi.Icon("", 12), Padding = new Thickness(6) };
        close.Click += (_, _) => HideOverlay();
        Grid.SetColumn(close, 1);
        head.Children.Add(close);
        panel.Children.Add(head);

        var grid = new GridView
        {
            SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true,
            ItemsSource = Enumerable.Range(0, m.PageCount).ToList(),
        };
        var size = Math.Min(560, Math.Max(280, (XamlRoot?.Size.Width ?? 800) - 80));
        panel.Width = size;
        panel.Height = Math.Min(600, Math.Max(320, (XamlRoot?.Size.Height ?? 800) - 80));
        grid.ContainerContentChanging += (s, args) =>
        {
            if (args.InRecycleQueue || args.Item is not int index) return;
            if (args.ItemContainer.ContentTemplateRoot is not Grid cell)
            {
                cell = new Grid { Width = 100, Height = 140, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(2) };
                cell.Children.Add(new LocalImage { DecodeWidth = 200 });
                cell.Children.Add(new FontIcon { Glyph = "", FontSize = 22, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), Visibility = Visibility.Collapsed });
                var badge = LibUi.PageBadge("", 10);
                badge.HorizontalAlignment = HorizontalAlignment.Right;
                badge.VerticalAlignment = VerticalAlignment.Top;
                cell.Children.Add(badge);
                args.ItemContainer.Content = cell;
            }
            var img = (LocalImage)cell.Children[0];
            var play = (FontIcon)cell.Children[1];
            ((TextBlock)((Border)cell.Children[2]).Child).Text = (index + 1).ToString();
            cell.BorderBrush = null;
            play.Visibility = Visibility.Collapsed;
            var loader = item.PageLoader(index);
            img.SetSource(item.Key(index), async ct =>
            {
                var bytes = await loader(ct).ConfigureAwait(false);
                if (bytes is not null && ImageSniff.IsAnimatedWebP(bytes))
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        cell.BorderBrush = LibUi.Brush(LibUi.Purple);
                        play.Visibility = Visibility.Visible;
                    });
                return bytes;
            });
        };
        grid.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is not int index) return;
            HideOverlay();
            Open(item, index, true, LaunchRoute.LibraryPreviewOverlay);
        };
        Grid.SetRow(grid, 1);
        panel.Children.Add(grid);
        ShowOverlay(Card(panel, 12), dismissOnTap: true);
    }

    private static Border Card(UIElement child, double padding) => new()
    {
        Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"],
        BorderBrush = LibUi.CardStroke, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(16), Padding = new Thickness(padding),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Child = child,
    };

    private void ShowOverlay(UIElement content, bool dismissOnTap)
    {
        OverlayLayer.Children.Clear();
        var dim = new Grid { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(128, 0, 0, 0)) };
        if (dismissOnTap) dim.Tapped += (_, _) => HideOverlay();
        OverlayLayer.Children.Add(dim);
        OverlayLayer.Children.Add(content);
        OverlayLayer.Visibility = Visibility.Visible;
    }

    private void HideOverlay()
    {
        OverlayLayer.Children.Clear();
        OverlayLayer.Visibility = Visibility.Collapsed;
    }

    /// One library section: header (+ sort menu) and a virtualized repeater of cells.
    private sealed class Section
    {
        private readonly LibraryPage _page;
        private readonly LibSection _kind;
        private readonly TextBlock _header;
        private readonly ItemsRepeater _repeater = new();
        private readonly UniformGridLayout _layout = new() { MinColumnSpacing = 10, MinRowSpacing = 10, ItemsJustification = UniformGridLayoutItemsJustification.Start };
        private string _signature = "";
        private bool? _grid;
        public StackPanel Root { get; } = new() { Spacing = 8 };
        public StackPanel HeaderRow { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 8 };

        public Section(LibraryPage page, string title, LibSection kind)
        {
            _page = page;
            _kind = kind;
            _header = Header(title);
            HeaderRow.Children.Add(_header);
            if (kind is LibSection.Saved or LibSection.External)
            {
                var sort = new Button
                {
                    Content = LibUi.Icon("", 14), Padding = new Thickness(6, 2, 6, 2),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
                };
                ToolTipService.SetToolTip(sort, "Sort");
                sort.Click += (_, _) => ShowSortMenu(sort);
                HeaderRow.Children.Add(sort);
            }
            Root.Children.Add(HeaderRow);
            _repeater.Layout = _layout;
            Root.Children.Add(_repeater);
        }

        private void ShowSortMenu(FrameworkElement anchor)
        {
            var current = _kind == LibSection.External
                ? ExternalFolderManager.Shared.SortOrder
                : LibrarySortOrderExt.Parse(Settings.GetString(Keys.DownloadsCompletedSortOrderRaw, "dateAdded"));
            var menu = new MenuFlyout();
            foreach (var o in new[] { LibrarySortOrder.DateAdded, LibrarySortOrder.NameAsc, LibrarySortOrder.NameDesc })
            {
                var item = new ToggleMenuFlyoutItem { Text = o.Label(), IsChecked = o == current };
                item.Click += (_, _) =>
                {
                    if (_kind == LibSection.External) ExternalFolderManager.Shared.SortOrder = o;
                    else Settings.Set(Keys.DownloadsCompletedSortOrderRaw, o.Raw());
                    _page.Refresh();
                };
                menu.Items.Add(item);
            }
            menu.ShowAt(anchor);
        }

        public void Set(List<DownloadedGallery> items, string header, bool show)
        {
            _header.Text = header;
            Root.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            ApplyLayout(_page.IsGrid);
            var sig = string.Join(";", items.Select(m =>
                $"{m.Gid}|{m.Title}|{m.PageCount}|{m.DownloadedPages.Count}|{m.IsComplete}|{m.HasAnimatedWebp}|{m.AutoSaveOnly}|{m.ExternalPath}"))
                + $"#{_page.IsGrid}#{DownloadManager.Shared.LastImportedGid}";
            if (sig == _signature) return;
            _signature = sig;
            _repeater.ItemsSource = items.Select(m => new LibItem(m, _kind)).ToList();
        }

        public void ApplyLayout(bool grid)
        {
            var width = Math.Max(200, _page.Scroller.ActualWidth - 32);
            if (_grid != grid)
            {
                _grid = grid;
                _signature = "";
                LibFactory factory;
                if (grid)
                    factory = new LibFactory(() => new LibraryGridCell(_page), (el, d) => ((LibraryGridCell)el).Bind((LibItem)d));
                else if (_kind is LibSection.Saved or LibSection.External)
                    factory = new LibFactory(() => new LibraryCardView(_page), (el, d) => ((LibraryCardView)el).Bind((LibItem)d));
                else
                    factory = new LibFactory(() => new LibraryCompactRow(_page), (el, d) => ((LibraryCompactRow)el).Bind((LibItem)d));
                _repeater.ItemTemplate = factory;
            }
            if (grid)
            {
                // adaptive columns, min 180 px, 2:3 covers + two title lines
                var cols = Math.Max(2, (int)Math.Floor((width + 10) / 190));
                var w = Math.Floor((width - 10 * (cols - 1)) / cols) - 0.5;
                _layout.MinItemWidth = w;
                _layout.MinItemHeight = w * 1.5 + 56;
                _layout.ItemsStretch = UniformGridLayoutItemsStretch.None;
            }
            else
            {
                var min = _kind is LibSection.Saved or LibSection.External ? 420 : 360;
                var cols = Math.Max(1, (int)Math.Floor((width + 12) / (min + 12)));
                var w = Math.Floor((width - 12 * (cols - 1)) / cols) - 0.5;
                _layout.MinItemWidth = w;
                _layout.MinColumnSpacing = 12;
                _layout.MinItemHeight = _kind is LibSection.Saved or LibSection.External ? LibraryCardView.ListHeight : 86;
                _layout.ItemsStretch = UniformGridLayoutItemsStretch.None;
            }
        }
    }
}
