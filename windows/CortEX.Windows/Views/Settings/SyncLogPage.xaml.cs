using CortEX.Services.AppShell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace CortEX.Views.Settings;

/// "Sync log" (iOS SyncLogView): the always-on sync diagnostics buffer. Open it from any tab with
/// `Shell.Navigate(typeof(SyncLogPage))` (Favorites toolbar, sync-error banner "Details").
public sealed partial class SyncLogPage : Page
{
    public SyncLogPage()
    {
        InitializeComponent();
        ClearButton.Foreground = Palette.Red;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e) => Snapshot();

    private void Snapshot()
    {
        Body.Text = SyncDiagnostics.Snapshot();
        SetCopied(false);
        Scroller.UpdateLayout();
        Scroller.ChangeView(null, Scroller.ScrollableHeight, null, true);
    }

    private void SetCopied(bool copied)
    {
        CopyText.Text = copied ? "Copied" : "Copy";
        CopyIcon.Glyph = copied ? "\uE73E" : "\uE8C8";
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var p = new DataPackage();
        p.SetText(Body.Text);
        Clipboard.SetContent(p);
        SetCopied(true);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Snapshot();

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        SyncDiagnostics.Clear();
        Snapshot();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }
}
