using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CortEX.Views;

/// Gallery tab: nhentai and E-Hentai browsing, switched by the source picker.
public sealed partial class GalleryPage : Page
{
    public GalleryPage()
    {
        InitializeComponent();
    }

    /// Title of the E-Hentai item ("E-Hentai", or "EXhentai" when logged in). Called by the E-H area.
    public void SetEhTitle(string title) => EhItem.Text = title;

    private void SourceBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var nh = sender.SelectedItem == NhItem;
        NhView.Visibility = nh ? Visibility.Visible : Visibility.Collapsed;
        EhView.Visibility = nh ? Visibility.Collapsed : Visibility.Visible;
    }
}
