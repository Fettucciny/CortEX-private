using CortEX.Services;
using CortEX.Services.AppShell;
using CortEX.Services.Security;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Prefs = CortEX.Services.Settings;

namespace CortEX.Views.Settings;

/// Window-level shell behaviour wired into MainWindow: theme, lock screen, privacy screen, global
/// overlays, cellular prompt, launch update check. Lifecycle mapping (spec 4):
/// minimize / session lock / suspend = background (lock + privacy screen), restore / session unlock =
/// active (hide privacy, authenticate when locked).
public static class ShellChrome
{
    private static Window? _window;
    private static Control? _content;
    private static FrameworkElement? _readerLayer;
    private static Panel? _lockLayer;
    private static FrameworkElement? _privacyLayer;
    private static ShellOverlays? _overlays;
    private static LockScreenView? _lock;
    private static bool _minimized;
    private static bool _started;
    private static int _lockSeq;
    private static bool _unlocking;

    public static void Attach(Window window, Control content, FrameworkElement readerLayer, Panel lockLayer,
                              ShellOverlays overlays, FrameworkElement privacyLayer)
    {
        _window = window;
        _content = content;
        _readerLayer = readerLayer;
        _lockLayer = lockLayer;
        _overlays = overlays;
        _privacyLayer = privacyLayer;

        ThemeManager.Attach(window);
        BiometricAuth.Changed += OnAuthChanged;
        NetworkMonitor.Changed += OnNetworkChanged;
        window.AppWindow.Changed += OnAppWindowChanged;
        window.Activated += OnActivated;
        readerLayer.RegisterPropertyChangedCallback(UIElement.VisibilityProperty,
            (_, _) => overlays.SetSuppressed(readerLayer.Visibility == Visibility.Visible));

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        WindowMessages.Attach(hwnd);
        WindowMessages.Backgrounded += reason => window.DispatcherQueue.TryEnqueue(() => OnBackground(reason));
        WindowMessages.SessionUnlocked += () => window.DispatcherQueue.TryEnqueue(OnForeground);

        // lock before the first frame so nothing shows through
        if (BiometricAuth.IsLockActive && !BiometricAuth.IsUnlocked) ShowLockScreen();
        if (window.Content is FrameworkElement root) root.Loaded += (_, _) => OnFirstAppear();
    }

    private static async void OnFirstAppear()
    {
        if (_started) return;
        _started = true;
        LogManager.Shared.Log("App", "scene active");
        await Task.Delay(150); // let the window come up before Windows Hello's prompt
        BiometricAuth.Authenticate(); // unlocks at once when no lock is set
        if (NetworkMonitor.ShowCellularPrompt) OnNetworkChanged();
        try { await UpdateChecker.RunLaunchCheck(); }
        catch (Exception e) { LogManager.Shared.Log("App", $"update check error: {e.Message}"); }
    }

    // ---- lifecycle ----

    private static void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (MainWindow.IsHiddenTestRun) return; // the hidden test window is always minimized
        var minimized = sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if (minimized == _minimized) return;
        _minimized = minimized;
        // minimizing the main window while a reader window is open isn't leaving the app: hide the
        // main window's content, but don't lock (that would hide the readers too)
        if (minimized && CortEX.Views.Reader.ReaderWindow.AnyVisible) SetPrivacy(true);
        else if (minimized) OnBackground("minimize");
        else OnForeground();
    }

    private static void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            if (Prefs.GetBool(Keys.PrivacyOnDeactivate)) SetPrivacy(true);
        }
        else if (!_minimized) SetPrivacy(false);
    }

    private static void OnBackground(string reason)
    {
        if (MainWindow.IsHiddenTestRun) return;
        SetPrivacy(true);
        LogManager.Shared.Log("App", $"scene background ({reason})");
        if (!BiometricAuth.IsLockActive) return;
        BiometricAuth.Lock();
        ShowLockScreen();
    }

    private static void OnForeground()
    {
        SetPrivacy(false);
        LogManager.Shared.Log("App", "scene active");
        if (BiometricAuth.IsLockActive && !BiometricAuth.IsUnlocked) BiometricAuth.Authenticate();
    }

    private static void SetPrivacy(bool on)
    {
        if (MainWindow.IsHiddenTestRun) on = false;
        if (_privacyLayer is not null) _privacyLayer.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- lock screen ----

    private static void ShowLockScreen()
    {
        if (_lockLayer is null) return;
        _lockSeq++;
        _unlocking = false;
        if (_lock is null)
        {
            _lock = new LockScreenView();
            _lockLayer.Children.Add(_lock);
        }
        _lockLayer.Opacity = 1;
        _lockLayer.Visibility = Visibility.Visible;
        _lock.Visibility = Visibility.Visible;
        _lock.PrepareLocked();
        SetContentHidden(true);
        Dialogs.LockScreenVisible = true;
    }

    private static async void OnAuthChanged()
    {
        if (_lockLayer is null || _lock is null) return;
        if (!BiometricAuth.IsUnlocked)
        {
            // locked while the lock screen isn't up (e.g. lock turned on in Settings): nothing to do
            return;
        }
        if (_lockLayer.Visibility != Visibility.Visible || _unlocking) return;
        _unlocking = true;
        var seq = _lockSeq;
        _lock.PlayUnlock();
        // the sharp cover wall stays for ~1.8 s; without covers there's nothing to look at
        await Task.Delay(_lock.HasWall ? 1800 : 350);
        if (seq != _lockSeq || !BiometricAuth.IsUnlocked) return;
        SetContentHidden(false);
        var fade = new DoubleAnimation { To = 0, Duration = TimeSpan.FromSeconds(0.2) };
        Storyboard.SetTarget(fade, _lockLayer);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var sb = new Storyboard();
        sb.Children.Add(fade);
        sb.Begin();
        await Task.Delay(220);
        if (seq != _lockSeq || !BiometricAuth.IsUnlocked) { sb.Stop(); _lockLayer.Opacity = 1; return; }
        sb.Stop();
        _lockLayer.Visibility = Visibility.Collapsed;
        _lockLayer.Opacity = 1;
        _lock.StopAnimation();
        _unlocking = false;
        Dialogs.LockScreenVisible = false;
        LogManager.Shared.Log("Security", "unlocked");
    }

    private static void SetContentHidden(bool hidden)
    {
        if (_content is not null)
        {
            _content.Opacity = hidden ? 0 : 1;
            _content.IsEnabled = !hidden;
        }
        if (_readerLayer is not null)
        {
            _readerLayer.Opacity = hidden ? 0 : 1;
            _readerLayer.IsHitTestVisible = !hidden;
        }
    }

    // ---- network ----

    private static async void OnNetworkChanged()
    {
        if (!NetworkMonitor.ShowCellularPrompt || !_started) return;
        NetworkMonitor.ShowCellularPrompt = false;
        await Dialogs.WhenLockScreenDismissed();
        var d = new ContentDialog
        {
            Title = "Mobile Data",
            Content = Dialogs.Body("WiFi disconnected. Continue downloading on mobile data (metered connection)?"),
            PrimaryButtonText = "Continue",
            SecondaryButtonText = "Always Allow",
            CloseButtonText = "Stop",
            DefaultButton = ContentDialogButton.Primary,
        };
        var r = await Dialogs.Show(d);
        // quirk kept: Continue persists exactly like Always Allow
        if (r is ContentDialogResult.Primary or ContentDialogResult.Secondary) NetworkMonitor.AllowCellularDownload = true;
    }
}
