using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CortEX.Views;

/// Favorites tab: nhentai and E-Hentai favorites, switched by the source picker.
public sealed partial class FavoritesPage : Page
{
    public FavoritesPage()
    {
        InitializeComponent();
    }

    private void SourceBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var nh = sender.SelectedItem == NhItem;
        NhView.Visibility = nh ? Visibility.Visible : Visibility.Collapsed;
        EhView.Visibility = nh ? Visibility.Collapsed : Visibility.Visible;
    }
}
