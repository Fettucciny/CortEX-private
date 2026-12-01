using CortEX.Services;
using CortEX.Services.Library;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Views.Library;

/// Wishlist (iOS WishlistView): manual entries and ISBN lookups (openBD, then Google Books). The camera
/// barcode scanner of iOS isn't ported; ISBNs are typed in.
public sealed partial class WishlistPage : Page
{
    public WishlistPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            WishlistStore.Shared.Changed += OnChanged;
            Reload();
        };
        Unloaded += (_, _) => WishlistStore.Shared.Changed -= OnChanged;
    }

    private void OnChanged() => DispatcherQueue.TryEnqueue(Reload);

    private void Reload()
    {
        var items = WishlistStore.Shared.Items;
        List.ItemsSource = items;
        var empty = items.Count == 0;
        EmptyHost.Children.Clear();
        if (empty) EmptyHost.Children.Add(LibUi.EmptyState("", "Your wishlist is empty", "Add an ISBN or a title with + at the top right"));
        EmptyHost.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void List_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not WishlistItem item) return;
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(item.Title);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
        Shell.ShowToast($"Copy '{item.Title}'", TimeSpan.FromSeconds(1.3));
    }

    private void List_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not WishlistItem item) return;
        var sp = new StackPanel { Spacing = 2, Padding = new Thickness(4, 8, 4, 8) };
        sp.Children.Add(new TextBlock { Text = item.Title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(item.Author)) sp.Children.Add(new TextBlock { Text = item.Author, FontSize = 13, Foreground = LibUi.Secondary });
        var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        meta.Children.Add(new Border
        {
            Background = LibUi.Placeholder, CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1, 5, 1),
            Child = new TextBlock { Text = item.Source.ToUpperInvariant(), FontSize = 10 },
        });
        if (item.Isbn is { } isbn) meta.Children.Add(new TextBlock { Text = isbn, FontSize = 12, Foreground = LibUi.Tertiary });
        meta.Children.Add(new TextBlock { Text = item.AddedDate.LocalDateTime.ToString("d"), FontSize = 12, Foreground = LibUi.Tertiary });
        sp.Children.Add(meta);
        var menu = new MenuFlyout();
        menu.Items.Add(LibUi.Item("Delete", "", () => WishlistStore.Shared.Remove(item.Id), destructive: true));
        sp.ContextFlyout = menu;
        sp.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        args.ItemContainer.Content = sp;
        args.Handled = true;
    }

    private async void AddManual_Click(object sender, RoutedEventArgs e)
    {
        var box = new TextBox { PlaceholderText = "Title" };
        var d = new ContentDialog
        {
            Title = "Add manually", Content = box, PrimaryButtonText = "Add", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = XamlRoot,
        };
        if (await d.ShowAsync() == ContentDialogResult.Primary) WishlistStore.Shared.Add(box.Text, null, null, "manual");
    }

    private async void AddIsbn_Click(object sender, RoutedEventArgs e)
    {
        var box = new TextBox { PlaceholderText = "Enter ISBN manually (978…)", InputScope = new Microsoft.UI.Xaml.Input.InputScope { Names = { new Microsoft.UI.Xaml.Input.InputScopeName(Microsoft.UI.Xaml.Input.InputScopeNameValue.Number) } } };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = LibUi.Secondary };
        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(box);
        panel.Children.Add(status);
        var d = new ContentDialog
        {
            Title = "Add by ISBN", Content = panel, PrimaryButtonText = "Search", CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = XamlRoot, IsPrimaryButtonEnabled = false,
        };
        (string Title, string? Author)? found = null;
        string? isbn = null;
        box.TextChanged += (_, _) =>
        {
            found = null;
            d.PrimaryButtonText = "Search";
            d.IsPrimaryButtonEnabled = box.Text.Count(char.IsAsciiDigit) >= 10;
        };
        d.PrimaryButtonClick += async (_, args) =>
        {
            if (found is { } f && isbn is not null)
            {
                WishlistStore.Shared.Add(f.Title, f.Author, isbn, "isbn");
                return; // closes
            }
            args.Cancel = true;
            var deferral = args.GetDeferral();
            isbn = BookInfoFetcher.NormalizeIsbn(box.Text);
            if (isbn is null)
            {
                status.Text = "No book info found";
                deferral.Complete();
                return;
            }
            status.Text = "Fetching book info…";
            d.IsPrimaryButtonEnabled = false;
            found = await BookInfoFetcher.Fetch(isbn);
            if (found is { } r)
            {
                status.Text = r.Author is null ? r.Title : $"{r.Title}\n{r.Author}";
                status.Foreground = LibUi.Brush(LibUi.Green);
                d.PrimaryButtonText = "Add to wishlist";
            }
            else
            {
                status.Text = "No book info found";
                status.Foreground = LibUi.Secondary;
            }
            d.IsPrimaryButtonEnabled = true;
            deferral.Complete();
        };
        await d.ShowAsync();
    }
}
