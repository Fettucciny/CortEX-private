using CortEX.Services;
using CortEX.Services.Nhentai;
using CortEX.Services.Reader;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace CortEX.Views.Nhentai;

/// Gallery tab, nhentai source: sort bar, search (form dialog + history), grid/list layout, infinite
/// scroll, right-click preview.
public sealed partial class NhentaiBrowseView : UserControl
{
    public NhentaiListViewModel Model { get; } = new();
    private bool _started;
    private bool _syncingSortBar;

    public NhentaiBrowseView()
    {
        InitializeComponent();
        NhSyncLog.Start();
        NhentaiFavoritesCache.WarmUp();

        List.Model = Model;
        List.PreviewRoute = LaunchRoute.NhList;
        List.FooterFormatter = n => Model.IsSearchActive ? $"Found {n}" : $"{n} total";
        List.RefreshRequested += () => _ = Model.RefreshAsync();
        Model.StateChanged += UpdateState;

        foreach (var m in NhSortModeExt.All) SortBar.Items.Add(new SelectorBarItem { Text = m.ShortLabel(), Tag = m });
        SelectSortItem(Model.SortMode);
        ApplyLayout();
        SearchTip.IsOpen = !Services.Settings.GetBool(NhKeys.SearchTipDismissed);

        AddAccelerator(Windows.System.VirtualKey.F5, Windows.System.VirtualKeyModifiers.None, () => _ = Model.RefreshAsync());
        AddAccelerator(Windows.System.VirtualKey.F, Windows.System.VirtualKeyModifiers.Control, () => _ = OpenSearchAsync());

        Services.Settings.Changed += OnSettingChanged;
        Loaded += OnLoaded;
    }

    private void AddAccelerator(Windows.System.VirtualKey key, Windows.System.VirtualKeyModifiers mods, Action action)
    {
        var acc = new KeyboardAccelerator { Key = key, Modifiers = mods, ScopeOwner = this };
        acc.Invoked += (_, e) => { if (Visibility == Visibility.Visible) { action(); e.Handled = true; } };
        KeyboardAccelerators.Add(acc);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_started) return;
        _started = true;
        if (Model.GalleryCount == 0 && !Model.IsLoading) _ = Model.LoadAsync();
    }

    private void OnSettingChanged(string key)
    {
        if (key == Keys.ExcludeAIGenerated) DispatcherQueue.TryEnqueue(() => _ = Model.RefreshAsync());
        else if (key == Keys.GalleryListLayout) DispatcherQueue.TryEnqueue(ApplyLayout);
        else if (key == Keys.GrayOutReadGalleries) DispatcherQueue.TryEnqueue(List.RebindVisible);
    }

    private void UpdateState()
    {
        ErrorBar.Message = Model.ErrorMessage ?? "";
        ErrorBar.Title = "nhentai";
        ErrorBar.IsOpen = Model.ErrorMessage is not null && Model.GalleryCount > 0;
        SearchChip.Visibility = Model.IsSearchActive ? Visibility.Visible : Visibility.Collapsed;
        SearchChipText.Text = Model.SearchText;
    }

    // MARK: layout

    private static bool IsList => Services.Settings.GetString(Keys.GalleryListLayout, "grid") == "list";

    private void ApplyLayout()
    {
        List.IsListLayout = IsList;
        // icon shows the layout you switch to
        LayoutIcon.Glyph = IsList ? "" : "";
        ToolTipService.SetToolTip(LayoutButton, IsList ? "Grid layout" : "List layout");
    }

    private void LayoutButton_Click(object sender, RoutedEventArgs e) =>
        Services.Settings.Set(Keys.GalleryListLayout, IsList ? "grid" : "list");

    // MARK: sort

    private void SelectSortItem(NhSortMode mode)
    {
        _syncingSortBar = true;
        foreach (var item in SortBar.Items) if (item.Tag is NhSortMode m && m == mode) SortBar.SelectedItem = item;
        _syncingSortBar = false;
    }

    private void SortBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingSortBar || sender.SelectedItem?.Tag is not NhSortMode mode || mode == Model.SortMode) return;
        Model.SortMode = mode;
        _ = Model.SwitchSortAsync();
    }

    // MARK: search

    private void SearchButton_Click(object sender, RoutedEventArgs e) => _ = OpenSearchAsync();

    private bool _searchOpen;

    private async Task OpenSearchAsync()
    {
        if (XamlRoot is null || _searchOpen) return;
        _searchOpen = true;
        var dialog = new NhSearchDialog(Model.Form, Model.SortMode) { XamlRoot = XamlRoot };
        try { await dialog.ShowAsync(); }
        catch (Exception e) { LogManager.Shared.Log("nhentai", $"search dialog failed: {e.Message}"); return; }
        finally { _searchOpen = false; }
        if (!dialog.Applied) return;
        ApplySearch(dialog.Form, dialog.Sort);
    }

    /// Apply a search (also used by other screens): empty query = browse.
    public void ApplySearch(NhSearchForm form, NhSortMode sort)
    {
        Model.Form = form;
        var query = form.Query;
        Model.SearchText = query;
        Model.IsSearchActive = query.Length > 0;
        UpdateState();
        if (sort != Model.SortMode)
        {
            Model.SortMode = sort;
            SelectSortItem(sort);
            _ = Model.SwitchSortAsync();
        }
        else if (query.Length == 0) _ = Model.RefreshAsync();
        else _ = Model.SearchAsync();
    }

    private void SearchChip_Click(object sender, RoutedEventArgs e)
    {
        _ = Model.ClearSearchAsync();
        UpdateState();
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _ = Model.RefreshAsync();

    private void SearchTip_Closed(InfoBar sender, InfoBarClosedEventArgs args) => Services.Settings.Set(NhKeys.SearchTipDismissed, true);
}
