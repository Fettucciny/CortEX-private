using CortEX.Services;
using CortEX.Services.EHentai;
using CortEX.Services.Library;
using CortEX.Services.Nhentai;
using CortEX.Services.Reader;
using CortEX.Views.EHentai;
using CortEX.Views.Nhentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Views.Library;

/// History tab (iOS HistoryView): E-H and nhentai browsing history merged, newest first.
public sealed partial class HistoryPage : Page
{
    private bool _queued;

    public HistoryPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            HistoryManager.Shared.Changed += Queue;
            Reload();
        };
        Unloaded += (_, _) => HistoryManager.Shared.Changed -= Queue;
        var f5 = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = Windows.System.VirtualKey.F5 };
        f5.Invoked += (_, e) => { e.Handled = true; Reload(); };
        KeyboardAccelerators.Add(f5);
    }

    private void Queue()
    {
        if (_queued) return;
        _queued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { _queued = false; Reload(); });
    }

    private void Reload()
    {
        var items = HistoryManager.Shared.Merged();
        List.ItemsSource = items;
        var empty = items.Count == 0;
        ClearButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        EmptyHost.Children.Clear();
        if (empty) EmptyHost.Children.Add(LibUi.EmptyState("", "No Browsing History", "Galleries you read will be recorded here"));
        EmptyHost.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        List.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        var d = new ContentDialog
        {
            Title = "Delete All History", Content = "Delete all browsing history. This action cannot be undone.",
            PrimaryButtonText = "Delete", CloseButtonText = "Cancel", XamlRoot = XamlRoot,
        };
        if (await d.ShowAsync() == ContentDialogResult.Primary) HistoryManager.Shared.ClearAll();
    }

    private void List_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not HistoryItem item) return;
        if (item.Eh is { } eh) EhNav.OpenDetail(eh.ToGallery());
        else if (item.Nh is { } nh) Shell.Navigate(typeof(NhentaiDetailPage), nh.Gallery);
    }

    private void List_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not HistoryItem item) return;
        if (args.ItemContainer.ContentTemplateRoot is not HistoryRow row)
        {
            row = new HistoryRow();
            args.ItemContainer.Content = row;
        }
        row.Bind(item);
        args.Handled = true;
    }
}

/// History row: cover, title, site badge, read progress, relative time; right-click = preview / remove.
public sealed partial class HistoryRow : UserControl
{
    private readonly LocalImage _cover = new() { Width = 80, Height = 110, CornerRadius = new CornerRadius(8), DecodeWidth = 160 };
    private readonly TextBlock _title = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ContentControl _badge = new();
    private readonly StackPanel _progress = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly TextBlock _time = new() { FontSize = 11 };
    private HistoryItem? _item;

    public HistoryRow()
    {
        var g = new Grid
        {
            ColumnSpacing = 12, Padding = new Thickness(10), CornerRadius = new CornerRadius(12),
            Background = LibUi.CardBackground, BorderBrush = LibUi.CardStroke, BorderThickness = new Thickness(1),
        };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(_cover);
        var text = new Grid { RowSpacing = 4 };
        text.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        text.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        text.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        text.Children.Add(_title);
        var bottom = new StackPanel { Spacing = 4 };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(_badge);
        line.Children.Add(_progress);
        bottom.Children.Add(line);
        _time.Foreground = LibUi.Secondary;
        bottom.Children.Add(_time);
        Grid.SetRow(bottom, 2);
        text.Children.Add(bottom);
        Grid.SetColumn(text, 1);
        g.Children.Add(text);
        Content = g;
        RightTapped += (_, e) =>
        {
            if (_item is null) return;
            e.Handled = true;
            var menu = new MenuFlyout();
            menu.Items.Add(LibUi.Item("Show Preview", "", ShowPreview));
            menu.Items.Add(LibUi.Item("Remove from history", "", () => HistoryManager.Shared.Remove(_item), destructive: true));
            menu.ShowAt(this, e.GetPosition(this));
        };
    }

    private void ShowPreview()
    {
        if (_item?.Eh is { } eh) EhNav.ShowPreview(this, eh.ToGallery());
        else if (_item?.Nh is { } nh) NhPreviewFlyout.Show(this, nh.Gallery, LaunchRoute.NhHistory);
    }

    public void Bind(HistoryItem item)
    {
        _item = item;
        _title.Text = item.Title;
        if (item.Eh is { } eh)
        {
            _badge.Content = EhUi.CategoryBadge(EhCategory.FromRaw(eh.Category), 11);
            _badge.Visibility = eh.Category is null ? Visibility.Collapsed : Visibility.Visible;
            if (eh.CoverURL is { } url) _cover.SetSource(url, ct => EhUi.CoverBytes(url, ct));
            else _cover.Clear();
        }
        else if (item.Nh is { } nh)
        {
            _badge.Content = LibUi.Capsule("NH", LibUi.Orange, 11);
            _badge.Visibility = Visibility.Visible;
            var key = NhentaiClient.CardCoverURL(nh.Gallery);
            if (key is not null) _cover.SetSource(key, ct => NhentaiClient.LoadCardCoverAsync(nh.Gallery, ct));
            else _cover.Clear();
        }
        _progress.Children.Clear();
        if (item.LastReadPage > 0)
        {
            _progress.Children.Add(LibUi.Icon("", 11, LibUi.Brush(LibUi.Orange)));
            _progress.Children.Add(new TextBlock { Text = $"{item.LastReadPage + 1}/{item.PageCount}P", FontSize = 12, Foreground = LibUi.Brush(LibUi.Orange) });
        }
        else if (item.PageCount > 0)
        {
            _progress.Children.Add(LibUi.Icon("", 11, LibUi.Secondary));
            _progress.Children.Add(new TextBlock { Text = $"{item.PageCount}P", FontSize = 12, Foreground = LibUi.Secondary });
        }
        _time.Text = Relative(item.ViewedDate) + " ago";
    }

    private static string Relative(DateTimeOffset d)
    {
        var s = DateTimeOffset.UtcNow - d;
        if (s.TotalMinutes < 1) return $"{Math.Max(0, (int)s.TotalSeconds)} sec.";
        if (s.TotalHours < 1) return $"{(int)s.TotalMinutes} min.";
        if (s.TotalDays < 1) return $"{(int)s.TotalHours} hr.";
        if (s.TotalDays < 7) return $"{(int)s.TotalDays} day{((int)s.TotalDays == 1 ? "" : "s")}";
        if (s.TotalDays < 30) return $"{(int)(s.TotalDays / 7)} wk.";
        if (s.TotalDays < 365) return $"{(int)(s.TotalDays / 30)} mo.";
        return $"{(int)(s.TotalDays / 365)} yr.";
    }
}
