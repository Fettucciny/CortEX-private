using Microsoft.UI.Xaml.Controls;

namespace CortEX.Services.AppShell;

/// ContentDialogs one at a time (WinUI throws when a second one opens), and a gate that waits until the
/// lock screen is gone (update prompts and other launch alerts show only after unlocking).
public static class Dialogs
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static bool _lockScreenVisible;
    private static TaskCompletionSource? _unlocked;

    /// Shows the dialog after any open one closes. Returns None when there is no window.
    public static async Task<ContentDialogResult> Show(ContentDialog dialog)
    {
        if (Shell.Host?.XamlRoot is not { } root) return ContentDialogResult.None;
        await Gate.WaitAsync();
        try
        {
            dialog.XamlRoot ??= root;
            return await dialog.ShowAsync();
        }
        catch (Exception e)
        {
            LogManager.Shared.Log("App", $"dialog failed: {e.Message}");
            return ContentDialogResult.None;
        }
        finally { Gate.Release(); }
    }

    public static Task Alert(string title, string message, string close = "OK") =>
        Show(new ContentDialog { Title = title, Content = Body(message), CloseButtonText = close });

    public static async Task<bool> Confirm(string title, string message, string primary, string close = "Cancel",
                                           bool destructive = false)
    {
        var d = new ContentDialog
        {
            Title = title, Content = Body(message), PrimaryButtonText = primary, CloseButtonText = close,
            DefaultButton = destructive ? ContentDialogButton.Close : ContentDialogButton.Primary,
        };
        if (destructive) d.PrimaryButtonStyle = DestructiveButtonStyle();
        return await Show(d) == ContentDialogResult.Primary;
    }

    public static TextBlock Body(string message) =>
        new() { Text = message, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap, IsTextSelectionEnabled = true };

    /// Red-filled button for destructive primary actions.
    public static Microsoft.UI.Xaml.Style DestructiveButtonStyle()
    {
        var s = new Microsoft.UI.Xaml.Style(typeof(Button));
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("AccentButtonStyle", out var b) &&
            b is Microsoft.UI.Xaml.Style accent) s.BasedOn = accent;
        var red = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE0, 0x34, 0x2C));
        s.Setters.Add(new Microsoft.UI.Xaml.Setter(Microsoft.UI.Xaml.Controls.Control.BackgroundProperty, red));
        s.Setters.Add(new Microsoft.UI.Xaml.Setter(Microsoft.UI.Xaml.Controls.Control.ForegroundProperty,
            new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White)));
        return s;
    }

    // ---- lock-screen gate ----

    public static bool LockScreenVisible
    {
        get => _lockScreenVisible;
        set
        {
            _lockScreenVisible = value;
            if (!value) { _unlocked?.TrySetResult(); _unlocked = null; }
        }
    }

    public static Task WhenLockScreenDismissed()
    {
        if (!_lockScreenVisible) return Task.CompletedTask;
        _unlocked ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _unlocked.Task;
    }
}
