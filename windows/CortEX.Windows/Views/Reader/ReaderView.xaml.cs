using CortEX.Services.Reader;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CortEX.Views.Reader;

/// The reader, shown full-window over the tabs by MainWindow (placeholder; reader area).
public sealed partial class ReaderView : UserControl
{
    /// Raised when the reader wants to close (MainWindow removes it).
    public event Action? CloseRequested;

    public ReaderView()
    {
        InitializeComponent();
    }

    /// Start reading `source` at 0-based `startPage`.
    public void Open(IReaderSource source, int startPage, LaunchRoute route)
    {
        Info.Text = $"{source.Title} — page {startPage + 1}/{source.PageCount}";
    }

    /// Called by MainWindow before removing the view (stop loads, translation, playback).
    public void Shutdown() { }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
