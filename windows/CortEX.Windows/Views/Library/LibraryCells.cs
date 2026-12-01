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

public enum LibSection { Saved, External, Incomplete, AutoSaved }

/// One gallery in a library section.
public sealed record LibItem(DownloadedGallery Meta, LibSection Section)
{
    /// Cover / page file of the item (external galleries resolve through the folder manager).
    public string? PagePath(int index)
    {
        if (Section == LibSection.External || Meta.ExternalPath is not null)
        {
            if (Meta.IsExternalZip) return ExternalFolderManager.Shared.CachedImagePath(Meta.Gid, index);
            return ExternalFolderManager.PagePath(Meta, index);
        }
        return DownloadManager.Shared.PagePath(Meta.Gid, index);
    }

    public Func<CancellationToken, Task<byte[]?>> PageLoader(int index) => async ct =>
    {
        string? p;
        if (Meta.IsExternalZip)
            p = ExternalFolderManager.Shared.CachedImagePath(Meta.Gid, index)
                ?? await ExternalFolderManager.Shared.MaterializedImagePath(Meta.Gid, index).ConfigureAwait(false);
        else p = PagePath(index);
        return p is not null && File.Exists(p) ? await File.ReadAllBytesAsync(p, ct).ConfigureAwait(false) : null;
    };

    public Func<CancellationToken, Task<byte[]?>> CoverLoader() => async ct =>
    {
        if (Section != LibSection.External && Meta.ExternalPath is null)
        {
            var c = DownloadManager.Shared.CoverPath(Meta.Gid);
            if (File.Exists(c)) return await File.ReadAllBytesAsync(c, ct).ConfigureAwait(false);
        }
        return await PageLoader(0)(ct).ConfigureAwait(false);
    };

    /// Image cache key: the file path where known (so LocalImage.Evict(folder) drops it), else gid:index.
    public string Key(int index) =>
        (index < 0 && Section != LibSection.External && Meta.ExternalPath is null ? DownloadManager.Shared.CoverPath(Meta.Gid) : null)
        ?? (index >= 0 && !Meta.IsExternalZip ? PagePath(index) : null)
        ?? $"{Meta.Gid}:{Meta.ExternalPath}:{index}";
}

/// Callbacks a cell needs from the page.
public interface ILibraryHost
{
    void Open(LibItem item, int page, bool explicitPage, LaunchRoute route);
    void ShowPreview(LibItem item);
    MenuFlyout ContextMenu(LibItem item);
}

/// Card of the Saved / External sections in list mode (header + 12 page tiles + "Show more").
public sealed partial class LibraryCardView : UserControl
{
    private readonly ILibraryHost _host;
    private LibItem? _item;
    private readonly LocalImage _jacket = new() { Width = 50, Height = 70, CornerRadius = new CornerRadius(8), DecodeWidth = 100 };
    private readonly Border _jacketPlay = LibUi.PlayBadge(5);
    private readonly TextBlock _title = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 14 };
    private readonly TextBlock _metaLine = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
    private readonly StackPanel _badges = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly Grid _tiles = new() { ColumnSpacing = 6, RowSpacing = 6 };
    private readonly Button _more = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 10, 0, 0) };
    private readonly Border _newBadge = LibUi.Capsule("NEW", LibUi.Green, 10, filled: true);
    private readonly Border _card = new() { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1) };
    private readonly List<(LocalImage Image, TextBlock Num, Grid Cell)> _tileCells = [];

    public LibraryCardView(ILibraryHost host)
    {
        _host = host;
        _metaLine.Foreground = LibUi.Secondary;
        _card.Background = LibUi.CardBackground;
        _card.BorderBrush = LibUi.CardStroke;

        var header = new Grid { ColumnSpacing = 12, Padding = new Thickness(12) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var jacketHost = new Grid { Width = 50, Height = 70 };
        jacketHost.Children.Add(_jacket);
        _jacketPlay.HorizontalAlignment = HorizontalAlignment.Right;
        _jacketPlay.VerticalAlignment = VerticalAlignment.Bottom;
        _jacketPlay.Margin = new Thickness(2);
        jacketHost.Children.Add(_jacketPlay);
        jacketHost.Tapped += (_, e) =>
        {
            e.Handled = true;
            if (_item is { } it && LibraryActions.CanShowDetails(it.Meta)) LibraryActions.ShowDetails(it.Meta);
        };
        ToolTipService.SetToolTip(jacketHost, "View page details for this gallery");
        header.Children.Add(jacketHost);

        var text = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(_title);
        var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        metaRow.Children.Add(_metaLine);
        metaRow.Children.Add(_badges);
        text.Children.Add(metaRow);
        Grid.SetColumn(text, 1);
        header.Children.Add(text);

        var read = new Button
        {
            Content = new TextBlock { Text = "Read", FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = LibUi.Brush(LibUi.Blue) },
            Background = LibUi.Brush(LibUi.Blue, 0.15), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(16),
            Padding = new Thickness(18, 6, 18, 6), MinHeight = 36, VerticalAlignment = VerticalAlignment.Center,
        };
        read.Click += (_, _) => { if (_item is { } it) _host.Open(it, 0, false, LaunchRoute.LibraryCardRead); };
        Grid.SetColumn(read, 2);
        header.Children.Add(read);

        _newBadge.HorizontalAlignment = HorizontalAlignment.Right;
        _newBadge.VerticalAlignment = VerticalAlignment.Top;
        _newBadge.Margin = new Thickness(0, 6, 8, 0);
        _newBadge.Visibility = Visibility.Collapsed;

        for (var c = 0; c < 3; c++) _tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < 12; i++)
        {
            var img = new LocalImage { Height = 108, CornerRadius = new CornerRadius(6), DecodeWidth = 240 };
            var num = new TextBlock();
            var cell = new Grid { Height = 108 };
            cell.Children.Add(img);
            var badge = LibUi.PageBadge((i + 1).ToString());
            num = (TextBlock)badge.Child;
            cell.Children.Add(badge);
            var index = i;
            cell.Tapped += (_, e) => { e.Handled = true; if (_item is { } it) _host.Open(it, index, true, LaunchRoute.LibraryCardTile); };
            Grid.SetColumn(cell, i % 3);
            Grid.SetRow(cell, i / 3);
            _tileCells.Add((img, num, cell));
        }
        for (var r = 0; r < 4; r++) _tiles.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var t in _tileCells) _tiles.Children.Add(t.Cell);

        var moreContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        moreContent.Children.Add(new TextBlock { Text = "Show more", Foreground = LibUi.Brush(LibUi.Blue) });
        moreContent.Children.Add(LibUi.Icon("", 10, LibUi.Brush(LibUi.Blue)));
        _more.Content = moreContent;
        _more.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _more.BorderThickness = new Thickness(0, 1, 0, 0);
        _more.BorderBrush = LibUi.CardStroke;
        _more.Click += (_, _) => { if (_item is { } it) _host.ShowPreview(it); };

        var body = new StackPanel();
        body.Children.Add(header);
        var tilesHost = new Border { Padding = new Thickness(12, 0, 12, 0), Child = _tiles };
        body.Children.Add(tilesHost);
        body.Children.Add(_more);
        var stack = new Grid();
        stack.Children.Add(body);
        stack.Children.Add(_newBadge);
        _card.Child = stack;
        Content = _card;
        Padding = new Thickness(0, 0, 0, 0);
        VerticalContentAlignment = VerticalAlignment.Top;
        RightTapped += (_, e) =>
        {
            if (_item is null) return;
            e.Handled = true;
            _host.ContextMenu(_item).ShowAt(this, e.GetPosition(this));
        };
    }

    public void Bind(LibItem item)
    {
        _item = item;
        var m = item.Meta;
        _title.Text = m.Title;
        _metaLine.Text = $"{m.PageCount} pages · {m.DownloadDate.LocalDateTime:d}";
        _badges.Children.Clear();
        if (m.IsNhentai) _badges.Children.Add(LibUi.Capsule("NH", LibUi.Orange));
        if (item.Section == LibSection.External) _badges.Children.Add(LibUi.Capsule("EXT", LibUi.Purple));
        _jacketPlay.Visibility = m.IsAnimatedGallery ? Visibility.Visible : Visibility.Collapsed;
        _jacket.SetSource(item.Key(-1), item.CoverLoader());
        var tileCount = Math.Min(m.PageCount, 12);
        for (var i = 0; i < 12; i++)
        {
            var (img, num, cell) = _tileCells[i];
            if (i < tileCount)
            {
                cell.Visibility = Visibility.Visible;
                img.SetSource(item.Key(i), item.PageLoader(i));
            }
            else
            {
                cell.Visibility = Visibility.Collapsed;
                img.Clear();
            }
        }
        _tiles.Visibility = tileCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        _more.Visibility = m.PageCount > tileCount ? Visibility.Visible : Visibility.Collapsed;
        _tiles.Margin = new Thickness(0, 0, 0, m.PageCount > tileCount ? 0 : 12);

        var isNew = DownloadManager.Shared.LastImportedGid == m.Gid && item.Section == LibSection.Saved;
        _newBadge.Visibility = isNew ? Visibility.Visible : Visibility.Collapsed;
        _card.Background = isNew ? LibUi.Brush(LibUi.Green, 0.12) : LibUi.CardBackground;
        if (isNew) _ = ClearNew(m.Gid);

        if (item.Section == LibSection.Saved && m.HasAnimatedWebp is null && !m.HasAnimatedTag)
            _ = DownloadManager.Shared.EnsureAnimatedWebpScanned(m.Gid);
    }

    private async Task ClearNew(long gid)
    {
        await Task.Delay(3000);
        if (DownloadManager.Shared.LastImportedGid == gid) DownloadManager.Shared.LastImportedGid = null;
        if (_item?.Meta.Gid != gid) return;
        _newBadge.Visibility = Visibility.Collapsed;
        _card.Background = LibUi.CardBackground;
    }

    /// Item height for the list layout.
    public const double ListHeight = 12 + 70 + 12 + 4 * 108 + 3 * 6 + 10 + 34 + 4;
}

/// Grid-mode cell: 2:3 cover, animated / page-count badges, title.
public sealed partial class LibraryGridCell : UserControl
{
    private readonly ILibraryHost _host;
    private LibItem? _item;
    private readonly LocalImage _cover = new() { DecodeWidth = 260 };
    private readonly Border _play = LibUi.PlayBadge(10);
    private readonly Border _pages = LibUi.PageBadge("", 10);
    private readonly TextBlock _title = new() { FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Medium, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, Height = 34 };
    private readonly TextBlock _sub = new() { FontSize = 11, Foreground = LibUi.Brush(LibUi.Orange) };
    private readonly Border _card = new() { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1) };

    public LibraryGridCell(ILibraryHost host)
    {
        _host = host;
        _card.Background = LibUi.CardBackground;
        _card.BorderBrush = LibUi.CardStroke;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var coverHost = new Grid { CornerRadius = new CornerRadius(12, 12, 0, 0) };
        coverHost.Children.Add(_cover);
        _play.HorizontalAlignment = HorizontalAlignment.Right;
        _play.VerticalAlignment = VerticalAlignment.Top;
        _play.Margin = new Thickness(6);
        coverHost.Children.Add(_play);
        _pages.Margin = new Thickness(6);
        coverHost.Children.Add(_pages);
        root.Children.Add(coverHost);
        var text = new StackPanel { Padding = new Thickness(8, 6, 8, 8), Spacing = 2 };
        text.Children.Add(_title);
        text.Children.Add(_sub);
        Grid.SetRow(text, 1);
        root.Children.Add(text);
        _card.Child = root;
        Content = _card;
        Tapped += (_, e) => { e.Handled = true; if (_item is { } it) _host.Open(it, 0, false, LaunchRoute.LibraryCardRead); };
        RightTapped += (_, e) =>
        {
            if (_item is null) return;
            e.Handled = true;
            _host.ContextMenu(_item).ShowAt(this, e.GetPosition(this));
        };
        PointerEntered += (_, _) => _card.BorderBrush = LibUi.Brush(LibUi.Blue, 0.6);
        PointerExited += (_, _) => _card.BorderBrush = LibUi.CardStroke;
    }

    public void Bind(LibItem item)
    {
        _item = item;
        var m = item.Meta;
        _title.Text = m.Title;
        _cover.SetSource(item.Key(-1), item.CoverLoader());
        _play.Visibility = m.IsAnimatedGallery ? Visibility.Visible : Visibility.Collapsed;
        _pages.Visibility = m.PageCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        ((TextBlock)_pages.Child).Text = $"{m.PageCount}P";
        _sub.Text = item.Section is LibSection.Incomplete || (item.Section == LibSection.AutoSaved && !m.IsComplete)
            ? $"{m.DownloadedPages.Count} / {m.PageCount} pages" : "";
        _sub.Visibility = _sub.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var isNew = DownloadManager.Shared.LastImportedGid == m.Gid && item.Section == LibSection.Saved;
        _card.Background = isNew ? LibUi.Brush(LibUi.Green, 0.15) : LibUi.CardBackground;
    }
}

/// Incomplete / auto-saved row: cover, title, "{n} / {total} pages", resume button.
public sealed partial class LibraryCompactRow : UserControl
{
    private readonly ILibraryHost _host;
    private LibItem? _item;
    private readonly LocalImage _cover = new() { Width = 50, Height = 70, CornerRadius = new CornerRadius(4), DecodeWidth = 100 };
    private readonly TextBlock _title = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _count = new() { FontSize = 12, Foreground = LibUi.Brush(LibUi.Orange) };
    private readonly Button _resume = new()
    {
        Content = new FontIcon { Glyph = "", FontSize = 16, Foreground = LibUi.Brush(LibUi.Blue) },
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
        VerticalAlignment = VerticalAlignment.Center,
    };

    public LibraryCompactRow(ILibraryHost host)
    {
        _host = host;
        var g = new Grid
        {
            ColumnSpacing = 10, Padding = new Thickness(10, 6, 10, 6), CornerRadius = new CornerRadius(10),
            Background = LibUi.CardBackground, BorderBrush = LibUi.CardStroke, BorderThickness = new Thickness(1),
        };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(_cover);
        var text = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(_title);
        text.Children.Add(_count);
        Grid.SetColumn(text, 1);
        g.Children.Add(text);
        Grid.SetColumn(_resume, 2);
        ToolTipService.SetToolTip(_resume, "Resume");
        _resume.Click += (_, _) => { if (_item is { } it) DownloadManager.Shared.Resume(it.Meta.Gid); };
        g.Children.Add(_resume);
        Content = g;
        DoubleTapped += (_, e) =>
        {
            // list mode: tapping the row does nothing on iOS; a double-click opens what's saved
            e.Handled = true;
            if (_item is { } it && it.Meta.DownloadedPages.Count > 0) _host.Open(it, 0, false, LaunchRoute.LibraryCardRead);
        };
        RightTapped += (_, e) =>
        {
            if (_item is null) return;
            e.Handled = true;
            _host.ContextMenu(_item).ShowAt(this, e.GetPosition(this));
        };
    }

    public void Bind(LibItem item)
    {
        _item = item;
        var m = item.Meta;
        _title.Text = m.Title;
        _count.Text = $"{m.DownloadedPages.Count} / {m.PageCount} pages";
        _cover.SetSource(item.Key(-1), item.CoverLoader());
        _resume.Visibility = item.Section == LibSection.Incomplete || !m.IsComplete ? Visibility.Visible : Visibility.Collapsed;
    }
}

/// Element factory with recycling for ItemsRepeater.
public sealed partial class LibFactory(Func<UIElement> create, Action<UIElement, object> bind) : IElementFactory
{
    private readonly Stack<UIElement> _pool = new();

    public UIElement GetElement(ElementFactoryGetArgs args)
    {
        var el = _pool.Count > 0 ? _pool.Pop() : create();
        bind(el, args.Data);
        return el;
    }

    public void RecycleElement(ElementFactoryRecycleArgs args) => _pool.Push(args.Element);
}
