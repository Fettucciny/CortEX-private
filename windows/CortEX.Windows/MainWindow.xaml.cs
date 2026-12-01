using CortEX.Services;
using CortEX.Services.Reader;
using CortEX.Views;
using CortEX.Views.Library;
using CortEX.Views.Reader;
using CortEX.Views.Settings;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;

namespace CortEX;

public sealed partial class MainWindow : Window, Shell.IHost
{
    private readonly Dictionary<AppTab, Frame> _frames = [];
    private AppTab _current = AppTab.Gallery;
    private ReaderView? _reader;
    private CancellationTokenSource? _toastCts;

    private static readonly Dictionary<AppTab, Type> RootPages = new()
    {
        [AppTab.Gallery] = typeof(GalleryPage),
        [AppTab.Favorites] = typeof(FavoritesPage),
        [AppTab.ForYou] = typeof(ForYouPage),
        [AppTab.Library] = typeof(LibraryPage),
        [AppTab.History] = typeof(HistoryPage),
        [AppTab.Characters] = typeof(CharactersPage),
        [AppTab.Settings] = typeof(SettingsPage),
        [AppTab.Wishlist] = typeof(WishlistPage),
    };

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        AppWindow.Title = "Cort:EX";
        RestorePlacement();
        Closed += (_, _) => { SavePlacement(); Settings.Save(); };
        Shell.Host = this;
        // settings/shell area: theme, lock screen, privacy screen, overlays, lifecycle
        ShellChrome.Attach(this, Nav, ReaderLayer, LockLayer, Overlays, PrivacyLayer);
        ShowTab(AppTab.Gallery);
        Root.KeyboardAccelerators.Add(MakeAccelerator(Windows.System.VirtualKey.Escape, () =>
        {
            if (_reader is not null) CloseReader();
        }));
        if (IsHiddenTestRun) HideForTesting();
    }

    /// Automated test runs (environment variable CORTEX_HIDDEN=1): the window is never seen —
    /// moved off-screen, minimized, kept out of the taskbar and Alt+Tab. Window placement isn't saved.
    public static bool IsHiddenTestRun { get; } = Environment.GetEnvironmentVariable("CORTEX_HIDDEN") == "1";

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

    private static KeyboardAccelerator MakeAccelerator(Windows.System.VirtualKey key, Action action)
    {
        var k = new KeyboardAccelerator { Key = key };
        k.Invoked += (_, e) => { action(); e.Handled = true; };
        return k;
    }

    // MARK: window placement

    private sealed record Placement(int X, int Y, int W, int H, bool Maximized);

    private void RestorePlacement()
    {
        var p = Settings.Get<Placement?>(Keys.WindowPlacement, null);
        if (p is { W: > 400, H: > 300 })
        {
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(p.X, p.Y, p.W, p.H));
            if (p.Maximized && AppWindow.Presenter is OverlappedPresenter op) op.Maximize();
        }
        else AppWindow.Resize(new Windows.Graphics.SizeInt32(1280, 860));
    }

    private void SavePlacement()
    {
        if (IsHiddenTestRun) return;
        var maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;
        var pos = AppWindow.Position; var size = AppWindow.Size;
        if (!maximized) Settings.Set<Placement?>(Keys.WindowPlacement, new Placement(pos.X, pos.Y, size.Width, size.Height, false));
        else if (Settings.Get<Placement?>(Keys.WindowPlacement, null) is { } old) Settings.Set<Placement?>(Keys.WindowPlacement, old with { Maximized = true });
    }

    // MARK: tabs

    private Frame FrameFor(AppTab tab)
    {
        if (_frames.TryGetValue(tab, out var f)) return f;
        f = new Frame { Visibility = Visibility.Collapsed };
        f.Navigated += (_, _) => UpdateBack();
        TabHost.Children.Add(f);
        f.Navigate(RootPages[tab], null, new SuppressNavigationTransitionInfo());
        _frames[tab] = f;
        return f;
    }

    private void ShowTab(AppTab tab)
    {
        _current = tab;
        var target = FrameFor(tab);
        foreach (var f in _frames.Values) f.Visibility = f == target ? Visibility.Visible : Visibility.Collapsed;
        UpdateBack();
    }

    private void UpdateBack() => Nav.IsBackEnabled = _frames.TryGetValue(_current, out var f) && f.CanGoBack;

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer?.Tag is string s && int.TryParse(s, out var i)) ShowTab((AppTab)i);
    }

    private void Nav_BackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args)
    {
        if (_frames.TryGetValue(_current, out var f) && f.CanGoBack) f.GoBack();
    }

    public void SelectTab(AppTab tab)
    {
        foreach (var item in Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>())
            if (item.Tag is string s && s == ((int)tab).ToString()) { Nav.SelectedItem = item; break; }
        ShowTab(tab);
    }

    public void Navigate(Type page, object? parameter, AppTab? tab = null)
    {
        if (tab is AppTab t && t != _current) SelectTab(t);
        FrameFor(_current).Navigate(page, parameter, new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight });
    }

    // MARK: reader

    public void OpenReader(IReaderSource source, int startPage, LaunchRoute route)
    {
        CloseReader();
        _reader = new ReaderView();
        _reader.CloseRequested += CloseReader;
        ReaderLayer.Children.Add(_reader);
        ReaderLayer.Visibility = Visibility.Visible;
        _reader.Open(source, startPage, route);
        _reader.Focus(FocusState.Programmatic);
    }

    public void CloseReader()
    {
        if (_reader is null) return;
        _reader.Shutdown();
        ReaderLayer.Children.Clear();
        ReaderLayer.Visibility = Visibility.Collapsed;
        _reader = null;
    }

    /// Full screen on / off (the reader's F11 / double-click).
    public void SetFullScreen(bool on) =>
        AppWindow.SetPresenter(on ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);

    public bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    // MARK: misc

    public XamlRoot? XamlRoot => Content?.XamlRoot;
    public Window Window => this;

    public async void ShowToast(string text, TimeSpan? duration = null)
    {
        _toastCts?.Cancel();
        var cts = _toastCts = new CancellationTokenSource();
        ToastText.Text = text;
        Toast.Visibility = Visibility.Visible;
        try { await Task.Delay(duration ?? TimeSpan.FromSeconds(2), cts.Token); }
        catch (TaskCanceledException) { return; }
        Toast.Visibility = Visibility.Collapsed;
    }

    public void SetLibraryBadge(int count)
    {
        LibraryBadge.Value = count;
        LibraryBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
