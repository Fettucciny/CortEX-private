using CortEX.Services.Reader;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CortEX.Services;

/// Tab indices, same numbering as the iOS app (notifications switch tabs by index).
public enum AppTab
{
    Gallery = 0, Favorites = 1, ForYou = 2, Library = 3, History = 4, Characters = 5, Settings = 6, Wishlist = 7,
}

/// App-wide navigation: switch tabs, push pages inside the current tab, open the reader, show
/// dialogs. Implemented by MainWindow; call from the UI thread.
public static class Shell
{
    public interface IHost
    {
        void SelectTab(AppTab tab);
        /// Push a page inside the given tab's own back stack (null = current tab).
        void Navigate(Type page, object? parameter, AppTab? tab = null);
        void OpenReader(IReaderSource source, int startPage, LaunchRoute route);
        void CloseReader();
        XamlRoot? XamlRoot { get; }
        Window Window { get; }
        void ShowToast(string text, TimeSpan? duration = null);
        void SetLibraryBadge(int count);
    }

    public static IHost? Host { get; set; }

    public static void SelectTab(AppTab tab) => Host?.SelectTab(tab);
    public static void Navigate(Type page, object? parameter = null, AppTab? tab = null) => Host?.Navigate(page, parameter, tab);

    public static void OpenReader(IReaderSource source, int startPage, LaunchRoute route)
    {
        LogManager.Shared.Log("Reader", $"ROUTE {route} id={source.Id} page={startPage}");
        Host?.OpenReader(source, startPage, route);
    }

    public static void ShowToast(string text, TimeSpan? duration = null) => Host?.ShowToast(text, duration);

    /// Simple OK dialog.
    public static async Task Alert(string title, string message, string close = "OK")
    {
        if (Host?.XamlRoot is not { } root) return;
        var d = new ContentDialog { Title = title, Content = message, CloseButtonText = close, XamlRoot = root };
        await d.ShowAsync();
    }

    /// Yes/No dialog; true = primary.
    public static async Task<bool> Confirm(string title, string message, string primary, string close = "Cancel")
    {
        if (Host?.XamlRoot is not { } root) return false;
        var d = new ContentDialog
        {
            Title = title, Content = message, PrimaryButtonText = primary, CloseButtonText = close,
            DefaultButton = ContentDialogButton.Primary, XamlRoot = root,
        };
        return await d.ShowAsync() == ContentDialogResult.Primary;
    }

    /// Run on the UI thread.
    public static void OnUi(Action a)
    {
        var q = App.Window?.DispatcherQueue;
        if (q is null || q.HasThreadAccess) a(); else q.TryEnqueue(() => a());
    }
}

/// Cross-tab messages (CommunityToolkit WeakReferenceMessenger payloads).
public sealed record CortexSearchMessage(string Query);
public sealed record LoginStateChangedMessage(string Site);
