using CortEX.Services.Nhentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace CortEX.Views.Nhentai;

/// "Sync log": the favorites / login diagnostics ring (names, lengths, statuses only).
public sealed class NhSyncLogDialog : ContentDialog
{
    private readonly TextBlock _text = new()
    {
        FontFamily = new FontFamily("Consolas"), FontSize = 11, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap,
    };

    public NhSyncLogDialog()
    {
        Title = "Sync log";
        PrimaryButtonText = "Copy";
        SecondaryButtonText = "Refresh";
        CloseButtonText = "Close";
        Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"];
        Resources["ContentDialogMaxWidth"] = 900.0;
        var clear = new HyperlinkButton { Content = "Clear", Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"] };
        clear.Click += (_, _) => { NhSyncLog.Clear(); Refresh(); };
        var root = new Grid { Width = 760, RowSpacing = 6 };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(new ScrollViewer { Content = _text, Height = 480, Padding = new Thickness(12) });
        Grid.SetRow(clear, 1);
        root.Children.Add(clear);
        Content = root;
        PrimaryButtonClick += (_, e) =>
        {
            e.Cancel = true;
            var pkg = new DataPackage();
            pkg.SetText(NhSyncLog.Snapshot());
            Clipboard.SetContent(pkg);
            PrimaryButtonText = "Copied";
        };
        SecondaryButtonClick += (_, e) => { e.Cancel = true; Refresh(); };
        Refresh();
    }

    private void Refresh()
    {
        _text.Text = NhSyncLog.Snapshot();
        PrimaryButtonText = "Copy";
    }
}
