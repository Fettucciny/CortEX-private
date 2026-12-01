using CortEX.Services;
using AppSettings = CortEX.Services.Settings;
using CortEX.Services.Reader;
using CortEX.Services.Security;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace CortEX.Views.Reader;

/// A reader in its own top-level window: several galleries can be open side by side and each closes
/// on its own (close button, Esc or the window's ×). Closing the main window closes them all.
public sealed class ReaderWindow : Window
{
    private static readonly List<ReaderWindow> OpenWindows = [];
    public static IReadOnlyList<ReaderWindow> All => OpenWindows;

    /// A reader window is on screen (not minimized): minimizing the main window then isn't "leaving the app".
    public static bool AnyVisible => OpenWindows.Any(w =>
        w.AppWindow.IsVisible && w.AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized });

    private readonly ReaderView _view;
    private bool _closing;

    public ReaderWindow(IReaderSource source, int startPage, LaunchRoute route)
    {
        ExtendsContentIntoTitleBar = true;
        Title = source.Title;
        AppWindow.Title = string.IsNullOrWhiteSpace(source.Title) ? "Cort:EX Reader" : source.Title;
        try { AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico")); } catch { }
        var tb = AppWindow.TitleBar;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonForegroundColor = Colors.White;
        tb.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(255, 0x8A, 0x8A, 0x8A);
        tb.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(0x30, 255, 255, 255);
        tb.ButtonHoverForegroundColor = Colors.White;

        _view = new ReaderView { HostWindow = this };
        Content = _view;
        _view.CloseRequested += () => { if (!_closing) Close(); };
        Closed += (_, _) =>
        {
            _closing = true;
            SavePlacement();
            _view.Shutdown();
            OpenWindows.Remove(this);
            BiometricAuth.Changed -= OnAuthChanged;
        };
        BiometricAuth.Changed += OnAuthChanged;

        PlaceWindow();
        OpenWindows.Add(this);
        if (MainWindow.IsHiddenTestRun) HideForTesting();
        Activate();
        _view.Open(source, startPage, route);
        _view.Focus(FocusState.Programmatic);
    }

    // MARK: full screen (F11 / the reader's button)

    public bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    public void SetFullScreen(bool on) =>
        AppWindow.SetPresenter(on ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);

    // MARK: lock

    /// The app lock hides the readers too (they show the same content as the main window).
    private void OnAuthChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closing || MainWindow.IsHiddenTestRun) return;
        var locked = BiometricAuth.IsLockActive && !BiometricAuth.IsUnlocked;
        if (locked && AppWindow.IsVisible) AppWindow.Hide();
        else if (!locked && !AppWindow.IsVisible) AppWindow.Show(false);
    });

    // MARK: placement (last reader size, cascaded for several readers)

    private sealed record Placement(int X, int Y, int W, int H, bool Maximized);

    private void PlaceWindow()
    {
        var p = AppSettings.Get<Placement?>(Keys.ReaderWindowPlacement, null);
        var offset = 32 * OpenWindows.Count;
        if (p is { W: > 400, H: > 300 })
        {
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(p.X + offset, p.Y + offset, p.W, p.H));
            if (p.Maximized && OpenWindows.Count == 0 && AppWindow.Presenter is OverlappedPresenter op) op.Maximize();
        }
        else if (App.Window is { } main)
        {
            var m = main.AppWindow;
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(m.Position.X + 40 + offset, m.Position.Y + 40 + offset,
                Math.Max(800, m.Size.Width - 80), Math.Max(600, m.Size.Height - 80)));
        }
    }

    private void SavePlacement()
    {
        if (MainWindow.IsHiddenTestRun) return;
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;
        if (IsFullScreen) return;
        var maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        var old = AppSettings.Get<Placement?>(Keys.ReaderWindowPlacement, null);
        if (maximized)
        {
            if (old is not null) AppSettings.Set<Placement?>(Keys.ReaderWindowPlacement, old with { Maximized = true });
            return;
        }
        var pos = AppWindow.Position; var size = AppWindow.Size;
        AppSettings.Set<Placement?>(Keys.ReaderWindowPlacement, new Placement(pos.X, pos.Y, size.Width, size.Height, false));
    }

    private void HideForTesting()
    {
        AppWindow.IsShownInSwitchers = false;
        AppWindow.Move(new Windows.Graphics.PointInt32(-32000, -32000));
        if (AppWindow.Presenter is OverlappedPresenter op) op.Minimize(false);
        Activated += (_, _) =>
        {
            if (AppWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Minimized } p) p.Minimize(false);
        };
    }

    /// Close every reader window (cortex://reader/close, main window closing).
    public static void CloseAll()
    {
        foreach (var w in OpenWindows.ToList()) w.Close();
    }
}
