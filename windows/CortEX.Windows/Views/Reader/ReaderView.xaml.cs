using System.Runtime.InteropServices.WindowsRuntime;
using CortEX.Services;
using CortEX.Services.Reader;
using CortEX.Services.Translation;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace CortEX.Views.Reader;

/// The reader, shown full-window over the tabs by MainWindow (spec-reader.md). Vertical continuous
/// scroll or horizontal paging with optional two-page spreads, in-place zoom, keyboard/mouse/touch
/// input, auto-hiding chrome with a page slider and scrub preview, reader settings flyout and the
/// page translation engine.
public sealed partial class ReaderView : UserControl, IPageHost
{
    /// Raised when the reader wants to close (its ReaderWindow closes).
    public event Action? CloseRequested;

    /// The window this reader lives in (full screen, caption-button insets, title-bar pass-through).
    public ReaderWindow? HostWindow { get; set; }

    private IReaderSource? _source;
    private ReaderSession? _session;
    private LaunchRoute _route;
    private bool _closed;

    private bool _horizontal;
    private bool _rtl = true;
    private bool _spread;
    private SpreadLayout _layout = new(0, false, true, _ => false);
    private int _shownGroup = -1;
    /// The page the user asked for in paged mode (kept when a spread re-pairs around it).
    private int _anchor = -1;
    private int PagedAnchor => _horizontal && _anchor >= 0 ? _anchor : Current;
    private int _pendingStart = -1;
    private bool _laidOut;

    private readonly Dictionary<int, PageView> _realized = [];
    private readonly DispatcherQueueTimer _resizeTimer;
    private readonly DispatcherQueueTimer _chromeTimer;
    private readonly DispatcherQueueTimer _scrubTimer;
    private CancellationTokenSource? _scrollCts;
    private double _lastLayoutWidth;

    // chrome
    private bool _chromeVisible = true;
    private bool _overChrome;
    private Point _lastPointer;
    private bool _sliding;
    private bool _syncingSlider;
    private int _scrubIndex = -1;
    private readonly Dictionary<int, ImageSource> _thumbCache = [];
    private readonly LinkedList<int> _thumbOrder = new();

    // input
    private double _wheelAccum;
    private DateTime _lastWheelTurn;
    private bool _panning;
    private Point _panStart;
    private double _panH, _panV;
    private DateTime _suppressTapUntil;
    private bool _dialogOpen;
    private bool _syncingSettings;

    // translation
    private PageTranslationEngine? _engine;
    private CancellationTokenSource? _engineCts;
    private bool _weSetFullScreen;

    public ReaderView()
    {
        InitializeComponent();
        _resizeTimer = DispatcherQueue.CreateTimer();
        _resizeTimer.Interval = TimeSpan.FromMilliseconds(300);
        _resizeTimer.IsRepeating = false;
        _resizeTimer.Tick += (_, _) => OnResizeSettled();
        _chromeTimer = DispatcherQueue.CreateTimer();
        _chromeTimer.Interval = TimeSpan.FromSeconds(3);
        _chromeTimer.IsRepeating = false;
        _chromeTimer.Tick += (_, _) => HideChrome(force: false);
        _scrubTimer = DispatcherQueue.CreateTimer();
        _scrubTimer.Interval = TimeSpan.FromMilliseconds(120);
        _scrubTimer.IsRepeating = false;
        _scrubTimer.Tick += (_, _) => LoadScrubThumb();

        TopBar.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(200) };
        BottomBar.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(200) };

        Root.SizeChanged += Root_SizeChanged;
        TopBar.SizeChanged += (_, _) => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, UpdateTitleBarRegions);
        Loaded += (_, _) => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, UpdateTitleBarRegions);
        PreviewKeyDown += OnPreviewKeyDown;
        Root.AddHandler(PointerMovedEvent, new PointerEventHandler(Root_PointerMoved), true);
        Root.AddHandler(PointerPressedEvent, new PointerEventHandler(Root_PointerPressed), true);
        Root.RightTapped += (_, e) => { if (!IsInChrome(e.OriginalSource)) { ToggleChrome(); e.Handled = true; } };
        Root.Holding += (_, e) => { if (e.HoldingState == HoldingState.Started && !IsInChrome(e.OriginalSource)) ToggleChrome(); };
        foreach (var bar in new FrameworkElement[] { TopBar, BottomBar })
        {
            bar.PointerEntered += (_, _) => _overChrome = true;
            bar.PointerExited += (_, _) => { _overChrome = false; RestartChromeTimer(); };
        }

        VRepeater.ElementPrepared += VRepeater_ElementPrepared;
        VRepeater.ElementClearing += VRepeater_ElementClearing;
        VScroll.ViewChanged += VScroll_ViewChanged;
        VScroll.Tapped += VScroll_Tapped;
        VScroll.DoubleTapped += (_, e) => { ToggleZoomAt(VScroll, e.GetPosition(VScroll)); e.Handled = true; };
        PScroll.ViewChanged += PScroll_ViewChanged;
        PScroll.Tapped += PScroll_Tapped;
        PScroll.DoubleTapped += (_, e) => { ToggleZoomAt(PScroll, e.GetPosition(PScroll)); e.Handled = true; };
        PScroll.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(PScroll_Wheel), true);
        foreach (var sv in new[] { VScroll, PScroll })
        {
            sv.AddHandler(PointerPressedEvent, new PointerEventHandler(Scroll_PointerPressed), true);
            sv.AddHandler(PointerMovedEvent, new PointerEventHandler(Scroll_PointerMoved), true);
            sv.AddHandler(PointerReleasedEvent, new PointerEventHandler(Scroll_PointerReleased), true);
            sv.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(Scroll_PointerReleased), true);
        }
        PFirst.Host = this;
        PSecond.Host = this;

        PageSlider.AddHandler(PointerPressedEvent, new PointerEventHandler(Slider_PointerPressed), true);
        PageSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(Slider_PointerReleased), true);
        PageSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(Slider_PointerReleased), true);
        PageSlider.AddHandler(PointerMovedEvent, new PointerEventHandler(Slider_PointerMoved), true);
        PageSlider.PointerExited += (_, _) => { if (!_sliding) HideScrub(); };

        InitLanguageCombos();
    }

    // MARK: open / close

    /// Start reading `source` at 0-based `startPage`.
    public void Open(IReaderSource source, int startPage, LaunchRoute route)
    {
        _source = source;
        _route = route;
        _session = new ReaderSession(source, DispatcherQueue);
        _session.PagesChanged += OnPagesChanged;
        _session.WideChanged += OnWideChanged;
        _session.EstimatedAspectChanged += () => { foreach (var v in _realized.Values) v.Remeasure(); PPanel.InvalidateMeasure(); };
        TitleText.Text = source.Title;
        LogManager.Shared.Log("Reader", $"open {source.Id} \"{source.Title}\" pages={source.PageCount} start={startPage} route={route}");
        if (source.Id.StartsWith("eh:") || source.Id.StartsWith("nh:")) ReadHistoryStore.MarkRead(source.Id);
        _pendingStart = Math.Max(0, startPage);
        CortEX.Services.Settings.Changed += OnSettingChanged;
        CortEX.Services.AppShell.ShellHooks.TranslationCacheResetRequested += OnTranslationCacheReset;
        UpdateEmptyState();
        if (Root.ActualWidth > 0) InitialLayout();
        if (ReaderPrefs.TranslationMode) StartTranslation();
        ShowChrome();
    }

    /// Called by MainWindow before removing the view (stop loads, translation, playback).
    public void Shutdown()
    {
        if (_closed) return;
        _closed = true;
        CortEX.Services.Settings.Changed -= OnSettingChanged;
        CortEX.Services.AppShell.ShellHooks.TranslationCacheResetRequested -= OnTranslationCacheReset;
        StopTranslation();
        _resizeTimer.Stop(); _chromeTimer.Stop(); _scrubTimer.Stop();
        _scrollCts?.Cancel();
        var last = _session?.ShownPage ?? 0;
        _session?.Close();
        VRepeater.ItemsSource = null;
        PFirst.Bind(null);
        PSecond.Bind(null);
        _realized.Clear();
        _thumbCache.Clear(); _thumbOrder.Clear();
        ScrubImage.Source = null;
        if (_source is not null)
        {
            LogManager.Shared.Log("Reader", $"close {_source.Id} at page {last}");
            try { _source.OnReaderClosed(last); }
            catch (Exception e) { LogManager.Shared.Log("Reader", $"OnReaderClosed failed: {e.Message}"); }
        }
        ImageCache.Shared.ClearMemory();
        ClearTitleBarRegions();
        if (_weSetFullScreen && HostWindow is { IsFullScreen: true } w) w.SetFullScreen(false);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => RequestClose();

    private void RequestClose()
    {
        if (_closed) return;
        CloseRequested?.Invoke();
    }

    private int PageCount => _session?.Pages.Count ?? 0;
    private ReaderPage? PageAt(int i) => _session is { } s && i >= 0 && i < s.Pages.Count ? s.Pages[i] : null;
    private int Current => _session?.Current ?? 0;

    // MARK: IPageHost

    public double EstimatedAspect => _session?.EstimatedAspect ?? 1.42;
    public void Reload(int index) => _session?.Retry(index);
    public void TogglePlay(int index) { if (PageAt(index) is { } p) _session!.TogglePlay(p); }

    // MARK: layout and modes

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_closed || e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
        var w = e.NewSize.Width; var h = e.NewSize.Height;
        VRepeater.Width = w;
        PPanel.Width = w; PPanel.Height = h;
        var scale = XamlRoot?.RasterizationScale ?? 1;
        if (_session is { } s) s.AnimMaxDim = (int)(Math.Max(w, h) * scale);
        if (!_laidOut) { if (_session is not null) InitialLayout(); return; }
        _resizeTimer.Stop();
        _resizeTimer.Start();
        UpdateZoomLimits();
    }

    private void InitialLayout()
    {
        if (_laidOut || _session is null) return;
        _laidOut = true;
        var scale = XamlRoot?.RasterizationScale ?? 1;
        _session.AnimMaxDim = (int)(Math.Max(Root.ActualWidth, Root.ActualHeight) * scale);
        VRepeater.Width = Root.ActualWidth;
        PPanel.Width = Root.ActualWidth; PPanel.Height = Root.ActualHeight;
        _lastLayoutWidth = Root.ActualWidth;
        _spread = ComputeSpread(initial: true);
        ApplyMode(PageCount > 0 ? Math.Min(_pendingStart, PageCount - 1) : 0);
        if (PageCount > 0) _pendingStart = -1;
    }

    /// Recheck the spread 300 ms after the last resize (iOS rotation delay), keep the current page.
    private void OnResizeSettled()
    {
        if (_closed || _session is null) return;
        var spread = ComputeSpread(initial: false);
        var widthChanged = Math.Abs(Root.ActualWidth - _lastLayoutWidth) > 1;
        _lastLayoutWidth = Root.ActualWidth;
        if (spread != _spread)
        {
            _spread = spread;
            LogManager.Shared.Log("Reader", $"spread {(spread ? "on" : "off")} ({Root.ActualWidth:F0}×{Root.ActualHeight:F0})");
            if (_horizontal) ApplyMode(PagedAnchor);
            else _session.Spread = false;
        }
        else if (!_horizontal && widthChanged) ScrollToPage(Current, animated: false);
        UpdateViewport();
        UpdateZoomLimits();
    }

    /// Tell the session what size pages are shown at (decode sizes follow it).
    private void UpdateViewport() =>
        _session?.SetViewport(Root.ActualWidth, Root.ActualHeight, XamlRoot?.RasterizationScale ?? 1, _horizontal);

    /// Auto: spread when the window is landscape (enter at w/h ≥ 1.05, leave at ≤ 0.95) and ≥ 900 DIP wide.
    private bool ComputeSpread(bool initial)
    {
        switch (ReaderPrefs.Spread)
        {
            case SpreadMode.Single: return false;
            case SpreadMode.Double: return true;
        }
        double w = Root.ActualWidth, h = Root.ActualHeight;
        if (w <= 0 || h <= 0) return _spread;
        var aspect = w / h;
        if (_spread && !initial) return aspect > 0.95 && w >= 900;
        return aspect >= 1.05 && w >= 900;
    }

    private void RebuildLayout()
    {
        var pages = _session?.Pages;
        _layout = new SpreadLayout(PageCount, _horizontal && _spread, _rtl,
            i => pages is not null && i >= 0 && i < pages.Count && pages[i].IsWide);
    }

    /// (Re)build the reading surface for the current settings, keeping `page`.
    private void ApplyMode(int page)
    {
        if (_session is null) return;
        _horizontal = ReaderPrefs.Horizontal;
        _rtl = ReaderPrefs.RightToLeft;
        _session.Spread = _horizontal && _spread;
        UpdateViewport();
        RebuildLayout();
        PageSlider.FlowDirection = _horizontal && _rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        ModeText.Text = _horizontal
            ? $"{(_spread ? "Two pages" : "Pages")} · {(_rtl ? "Right to left" : "Left to right")}"
            : "Vertical scroll";
        if (PageCount == 0) { UpdateSlider(); return; }
        page = Math.Clamp(page, 0, PageCount - 1);
        LogManager.Shared.Log("Reader", $"mode {(_horizontal ? "paged" : "vertical")} spread={_horizontal && _spread} " +
            $"rtl={_rtl} page={page} view={Root.ActualWidth:F0}×{Root.ActualHeight:F0}");
        if (_horizontal)
        {
            VScroll.Visibility = Visibility.Collapsed;
            VRepeater.ItemsSource = null;
            _realized.Clear();
            PScroll.Visibility = Visibility.Visible;
            _shownGroup = -1;
            ShowGroup(page);
        }
        else
        {
            PScroll.Visibility = Visibility.Collapsed;
            PFirst.Bind(null); PSecond.Bind(null);
            _shownGroup = -1;
            _anchor = -1;
            _session.GroupLast = -1;
            VScroll.Visibility = Visibility.Visible;
            if (VRepeater.ItemsSource is null) VRepeater.ItemsSource = _session.Pages;
            _session.SetCurrent(page);
            ScrollToPage(page, animated: false, initialDelay: 50);
        }
        UpdateSlider();
        UpdateLabel();
        UpdateZoomLimits();
    }

    private void OnPagesChanged()
    {
        if (_closed || _session is null) return;
        UpdateEmptyState();
        RebuildLayout();
        if (!_laidOut) return;
        if (_pendingStart >= 0 && PageCount > 0)
        {
            var start = Math.Min(_pendingStart, PageCount - 1);
            _pendingStart = -1;
            ApplyMode(start);
            return;
        }
        if (_horizontal && _shownGroup < 0 && PageCount > 0) ShowGroup(Current);
        UpdateSlider();
        UpdateLabel();
    }

    private void UpdateEmptyState()
    {
        var empty = PageCount == 0;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        OpeningRing.IsActive = empty && _source is { PageCount: 0 };
        EmptyText.Text = "Loading...";
    }

    /// A page's wideness changed: re-pair the spread if the group on screen is affected.
    private void OnWideChanged(int index)
    {
        if (_closed || !_horizontal || !_spread) return;
        RebuildLayout();
        if (_shownGroup < 0) return;
        var shown = (PFirst.Page?.Index, PSecond.Visibility == Visibility.Visible ? PSecond.Page?.Index : null);
        var (l, r) = _layout.Pages(_layout.Normalize(PagedAnchor));
        if (shown != (l, r)) ShowGroup(PagedAnchor, force: true);
        UpdateLabel();
    }

    // MARK: paged presenter

    private void ShowGroup(int index, bool force = false)
    {
        if (_session is null || PageCount == 0) return;
        index = Math.Clamp(index, 0, PageCount - 1);
        var norm = _layout.Normalize(index);
        var (left, right) = _layout.Pages(norm);
        if (!force && norm == _shownGroup && PFirst.Page?.Index == left) return;
        if (PScroll.ZoomFactor > 1.001) PScroll.ChangeView(0, 0, 1, true);
        _shownGroup = norm;
        _anchor = index;
        PFirst.Bind(PageAt(left));
        if (right is int ri)
        {
            PSecond.Visibility = Visibility.Visible;
            PSecond.Bind(PageAt(ri));
        }
        else
        {
            PSecond.Bind(null);
            PSecond.Visibility = Visibility.Collapsed;
        }
        PPanel.InvalidateMeasure();
        var (first, last) = _layout.Group(norm);
        _session.GroupLast = last;
        _session.SetCurrent(first);
        if (last != first) _session.Appear(last);
        UpdateSlider();
        UpdateLabel();
        UpdateZoomLimits();
        ReaderPrefs.Debug($"show left={left} right={right?.ToString() ?? "-"} label=\"{PageLabel.Content}\"");
    }

    private void GoNext() { if (_layout.Next(_shownGroup) is int n) ShowGroup(n); }
    private void GoPrev() { if (_layout.Prev(_shownGroup) is int p) ShowGroup(p); }
    /// Left edge / ← key: advances in right-to-left order.
    private void LeftAction() { if (_rtl) GoNext(); else GoPrev(); }
    private void RightAction() { if (_rtl) GoPrev(); else GoNext(); }

    /// Go to a page in either mode.
    private void GoTo(int page, bool animated = false)
    {
        if (_session is null || PageCount == 0) return;
        page = Math.Clamp(page, 0, PageCount - 1);
        if (_horizontal) ShowGroup(page);
        else ScrollToPage(page, animated);
    }

    private void PScroll_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (DateTime.UtcNow < _suppressTapUntil || IsInButton(e.OriginalSource)) return;
        var x = e.GetPosition(PScroll).X;
        var w = PScroll.ActualWidth;
        // edge zones are proportional (25 % / 50 % / 25 %) and disabled while zoomed in
        if (PScroll.ZoomFactor <= 1.05 && x < w / 4) LeftAction();
        else if (PScroll.ZoomFactor <= 1.05 && x > w - w / 4) RightAction();
        else ToggleChrome();
    }

    private void PScroll_Wheel(object sender, PointerRoutedEventArgs e)
    {
        if (_session is null || !_horizontal) return;
        var props = e.GetCurrentPoint(PScroll).Properties;
        if ((e.KeyModifiers & VirtualKeyModifiers.Control) != 0) return; // native zoom
        if (PScroll.ZoomFactor > 1.05) return; // native pan
        e.Handled = true;
        _wheelAccum += props.MouseWheelDelta;
        if (Math.Abs(_wheelAccum) < 100 || (DateTime.UtcNow - _lastWheelTurn).TotalMilliseconds < 120) return;
        var forward = props.IsHorizontalMouseWheel ? _wheelAccum > 0 : _wheelAccum < 0;
        _wheelAccum = 0;
        _lastWheelTurn = DateTime.UtcNow;
        if (props.IsHorizontalMouseWheel) { if (forward) RightAction(); else LeftAction(); }
        else if (forward) GoNext();
        else GoPrev();
    }

    private void PScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate || _session is null) return;
        // zoomed in: decode the shown pages sharper; back at fit: normal size again
        var zoomed = PScroll.ZoomFactor > 1.2;
        var scale = XamlRoot?.RasterizationScale ?? 1;
        foreach (var v in new[] { PFirst, PSecond })
            if (v.Visibility == Visibility.Visible && v.Page is { } p)
                _session.EnsureResolution(p.Index, zoomed ? (int)(v.ActualWidth * scale * PScroll.ZoomFactor) : 0);
    }

    // MARK: vertical presenter

    private void VRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not PageView pv || PageAt(args.Index) is not { } page) return;
        pv.Host = this;
        pv.Bind(page);
        _realized[args.Index] = pv;
        _session?.RequestLoad(args.Index);
    }

    private void VRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is not PageView pv) return;
        if (pv.Page is { } p)
        {
            if (_realized.TryGetValue(p.Index, out var v) && v == pv) _realized.Remove(p.Index);
            if (p.Player is not null) _session?.StopPlayer(p);
            _session?.Disappear(p.Index);
        }
        pv.Bind(null);
    }

    private void VScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        UpdateVerticalCurrent();
        if (!e.IsIntermediate && _session is not null)
        {
            var scale = XamlRoot?.RasterizationScale ?? 1;
            var need = VScroll.ZoomFactor > 1.2 ? (int)(VScroll.ActualWidth * scale * VScroll.ZoomFactor) : 0;
            foreach (var (i, v) in _realized) if (IsOnScreen(v)) _session.EnsureResolution(i, need);
        }
    }

    private bool IsOnScreen(PageView v)
    {
        var (top, bottom) = Bounds(v);
        return bottom > 0 && top < VScroll.ActualHeight;
    }

    private (double top, double bottom) Bounds(PageView v)
    {
        try
        {
            var t = v.TransformToVisual(VScroll);
            return (t.TransformPoint(new Point(0, 0)).Y, t.TransformPoint(new Point(0, v.ActualHeight)).Y);
        }
        catch { return (double.MaxValue, double.MaxValue); }
    }

    /// Current page = the page under a probe line at 1/3 of the viewport height (spec §2.4).
    private void UpdateVerticalCurrent()
    {
        if (_horizontal || _session is null || _realized.Count == 0) return;
        var probe = VScroll.ActualHeight / 3;
        var found = -1;
        foreach (var (i, v) in _realized)
        {
            var (top, bottom) = Bounds(v);
            if (top <= probe && probe < bottom) { found = i; break; }
        }
        if (found < 0 || found == _session.Current) return;
        ReaderPrefs.Debug($"vertical current {found} (offset {VScroll.VerticalOffset:F0}, zoom {VScroll.ZoomFactor:F2})");
        _session.SetCurrent(found);
        UpdateSlider();
        UpdateLabel();
        UpdateZoomLimits();
    }

    private void VScroll_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (DateTime.UtcNow < _suppressTapUntil || IsInButton(e.OriginalSource)) return;
        ToggleChrome();
    }

    /// Bring page `index` to the top, retrying while the virtualized layout settles (spec §2.4:
    /// up to 5 attempts, 300 ms apart, abort when the user scrolls away).
    private async void ScrollToPage(int index, bool animated, int initialDelay = 0)
    {
        if (_session is null || PageCount == 0) return;
        index = Math.Clamp(index, 0, PageCount - 1);
        _scrollCts?.Cancel();
        var cts = _scrollCts = new CancellationTokenSource();
        _scrollTarget = index;
        _session.SetCurrent(index);
        UpdateSlider();
        UpdateLabel();
        try
        {
            if (initialDelay > 0) await Task.Delay(initialDelay, cts.Token);
            var previous = int.MaxValue;
            for (var attempt = 0; attempt < 5 && !cts.IsCancellationRequested && !_closed; attempt++)
            {
                if (VRepeater.ItemsSource is null) return;
                var el = VRepeater.GetOrCreateElement(index);
                el.UpdateLayout();
                el.StartBringIntoView(new BringIntoViewOptions
                {
                    VerticalAlignmentRatio = 0, AnimationDesired = animated && attempt == 0,
                });
                await Task.Delay(300, cts.Token);
                if (el is PageView pv && pv.Page?.Index == index && Math.Abs(Bounds(pv).top) < 4) return;
                var distance = Math.Abs(_session.Current - index);
                if (distance > previous) return; // the user is scrolling
                previous = distance;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { LogManager.Shared.Log("Reader", $"scroll to {index}: {e.Message}"); }
        finally
        {
            if (_scrollCts == cts) _scrollTarget = -1;
        }
    }

    /// Page a programmatic scroll is heading to (-1 = none): ↑/↓ pressed again during the
    /// animation continue from there instead of from the page under the probe line.
    private int _scrollTarget = -1;
    private int NavBase => !_horizontal && _scrollTarget >= 0 ? _scrollTarget : Current;

    private void ScrollViewport(double fraction)
    {
        var target = VScroll.VerticalOffset + VScroll.ActualHeight * fraction;
        VScroll.ChangeView(null, Math.Max(0, target), null, false);
    }

    // MARK: zoom (ScrollViewer zoom: 1 = fit; max = max(4, 4/fitScale); double-click 2.5× / back to fit)

    private ScrollViewer ActiveScroll => _horizontal ? PScroll : VScroll;
    private bool IsZoomed => ActiveScroll.ZoomFactor > 1.05;

    private void UpdateZoomLimits()
    {
        var page = _horizontal ? PFirst.Page : PageAt(Current);
        var sv = ActiveScroll;
        var scale = XamlRoot?.RasterizationScale ?? 1;
        float max = 4;
        if (page is { PixelWidth: > 0, PixelHeight: > 0 } && sv.ActualWidth > 0)
        {
            var fit = _horizontal
                ? Math.Min(sv.ActualWidth / page.PixelWidth, sv.ActualHeight / page.PixelHeight) * scale
                : sv.ActualWidth / page.PixelWidth * scale;
            if (fit > 0) max = (float)Math.Clamp(Math.Max(4, 4 / fit), 4, 20);
        }
        if (Math.Abs(sv.MaxZoomFactor - max) > 0.01) sv.MaxZoomFactor = max;
    }

    private void ToggleZoomAt(ScrollViewer sv, Point p)
    {
        if (sv.ZoomFactor > 1.1) ZoomTo(sv, 1, p);
        else ZoomTo(sv, 2.5f, p);
    }

    private static void ZoomTo(ScrollViewer sv, float factor, Point p)
    {
        factor = Math.Clamp(factor, sv.MinZoomFactor, sv.MaxZoomFactor);
        var z = sv.ZoomFactor;
        var cx = (sv.HorizontalOffset + p.X) / z;
        var cy = (sv.VerticalOffset + p.Y) / z;
        sv.ChangeView(Math.Max(0, cx * factor - p.X), Math.Max(0, cy * factor - p.Y), factor, false);
    }

    private void ZoomBy(float f)
    {
        var sv = ActiveScroll;
        ZoomTo(sv, sv.ZoomFactor * f, new Point(sv.ActualWidth / 2, sv.ActualHeight / 2));
    }

    private void ResetZoom()
    {
        var sv = ActiveScroll;
        ZoomTo(sv, 1, new Point(sv.ActualWidth / 2, sv.ActualHeight / 3));
    }

    // mouse drag: pans when zoomed (and scrolls the vertical list)
    private void Scroll_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ScrollViewer sv || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        var pt = e.GetCurrentPoint(sv);
        if (pt.Properties.IsXButton1Pressed) { RequestClose(); e.Handled = true; return; }
        Focus(FocusState.Pointer);
        if (!pt.Properties.IsLeftButtonPressed || IsInButton(e.OriginalSource)) return;
        if (sv == PScroll && sv.ZoomFactor <= 1.05) return;
        _panning = true;
        _panStart = pt.Position;
        _panH = sv.HorizontalOffset; _panV = sv.VerticalOffset;
        sv.CapturePointer(e.Pointer);
    }

    private void Scroll_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_panning || sender is not ScrollViewer sv) return;
        var p = e.GetCurrentPoint(sv).Position;
        var dx = p.X - _panStart.X; var dy = p.Y - _panStart.Y;
        if (Math.Abs(dx) + Math.Abs(dy) > 6) _suppressTapUntil = DateTime.UtcNow.AddMilliseconds(300);
        sv.ChangeView(_panH - dx, _panV - dy, null, true);
    }

    private void Scroll_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_panning || sender is not ScrollViewer sv) return;
        _panning = false;
        sv.ReleasePointerCapture(e.Pointer);
    }

    // MARK: keyboard (spec §7; arrows follow the visual direction in RTL)

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_closed || _session is null || _dialogOpen) return;
        var ctrl = IsDown(VirtualKey.Control);
        var shift = IsDown(VirtualKey.Shift);
        var alt = IsDown(VirtualKey.Menu);
        var focusedButton = FocusManager.GetFocusedElement(XamlRoot) is ButtonBase;
        var handled = true;
        switch (e.Key)
        {
            case VirtualKey.Escape:
                if (IsZoomed) ResetZoom();
                else RequestClose();
                break;
            case VirtualKey.F11: ToggleFullScreen(); break;
            case VirtualKey.Back: RequestClose(); break;
            case VirtualKey.Left:
                if (alt) RequestClose();
                else if (_horizontal) LeftAction();
                else GoTo(NavBase - 1, animated: true);
                break;
            case VirtualKey.Right:
                if (_horizontal) RightAction();
                else GoTo(NavBase + 1, animated: true);
                break;
            case VirtualKey.Up:
                if (_horizontal) { if (IsZoomed) handled = false; else GoPrev(); }
                else GoTo(NavBase - 1, animated: true);
                break;
            case VirtualKey.Down:
                if (_horizontal) { if (IsZoomed) handled = false; else GoNext(); }
                else GoTo(NavBase + 1, animated: true);
                break;
            case VirtualKey.PageDown:
                if (_horizontal) GoNext(); else ScrollViewport(0.9);
                break;
            case VirtualKey.PageUp:
                if (_horizontal) GoPrev(); else ScrollViewport(-0.9);
                break;
            case VirtualKey.Space:
                if (_horizontal) { if (shift) GoPrev(); else GoNext(); }
                else ScrollViewport(shift ? -0.9 : 0.9);
                break;
            case VirtualKey.J:
                if (_horizontal) GoNext(); else GoTo(NavBase + 1, animated: true);
                break;
            case VirtualKey.K:
                if (_horizontal) GoPrev(); else GoTo(NavBase - 1, animated: true);
                break;
            case VirtualKey.Home: GoTo(0); break;
            case VirtualKey.End: GoTo(PageCount - 1); break;
            case VirtualKey.Enter:
                if (focusedButton) handled = false; else ToggleChrome();
                break;
            case VirtualKey.C: ToggleChrome(); break;
            case VirtualKey.Z: ToggleZoomAt(ActiveScroll, new Point(ActiveScroll.ActualWidth / 2, ActiveScroll.ActualHeight / 2)); break;
            case VirtualKey.Add:
            case (VirtualKey)187: // '=' / '+'
                ZoomBy(1.25f); break;
            case VirtualKey.Subtract:
            case (VirtualKey)189: // '-'
                ZoomBy(0.8f); break;
            case VirtualKey.Number0:
            case VirtualKey.NumberPad0:
                ResetZoom(); break;
            case VirtualKey.G:
                if (ctrl) ShowJumpDialog(); else handled = false;
                break;
            case VirtualKey.Q: ShowChrome(); SettingsFlyout.ShowAt(SettingsButton); break;
            case VirtualKey.V: ReaderPrefs.Horizontal = !_horizontal; break; // mode switch (Windows extra)
            case VirtualKey.T: SetTranslation(!ReaderPrefs.TranslationMode); break;
            case VirtualKey.P:
                {
                    var p = _horizontal ? (PFirst.Page?.CanPlay == true ? PFirst.Page : PSecond.Page) : PageAt(Current);
                    if (p is not null && (p.CanPlay || p.Player is not null)) _session.TogglePlay(p);
                    break;
                }
            default: handled = false; break;
        }
        if (handled) e.Handled = true;
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    // MARK: chrome (auto-hides after 3 s; mouse move / tap shows it)

    private void Root_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        var p = e.GetCurrentPoint(Root).Position;
        if (Math.Abs(p.X - _lastPointer.X) + Math.Abs(p.Y - _lastPointer.Y) < 4) return;
        _lastPointer = p;
        if (!_chromeVisible) ShowChrome();
        else RestartChromeTimer();
    }

    private void Root_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(Root).Properties.IsXButton1Pressed) { RequestClose(); e.Handled = true; }
    }

    private void ShowChrome()
    {
        _chromeVisible = true;
        TopBar.Opacity = 1; BottomBar.Opacity = 1;
        TopBar.IsHitTestVisible = true; BottomBar.IsHitTestVisible = true;
        RestartChromeTimer();
    }

    private void RestartChromeTimer()
    {
        _chromeTimer.Stop();
        if (_chromeVisible) _chromeTimer.Start();
    }

    private void HideChrome(bool force)
    {
        if (!force && (_overChrome || _sliding || SettingsFlyout.IsOpen || _dialogOpen))
        {
            RestartChromeTimer();
            return;
        }
        _chromeVisible = false;
        _chromeTimer.Stop();
        TopBar.Opacity = 0; BottomBar.Opacity = 0;
        TopBar.IsHitTestVisible = false; BottomBar.IsHitTestVisible = false;
        if (!_sliding) HideScrub();
    }

    private void ToggleChrome()
    {
        if (_chromeVisible) HideChrome(force: true);
        else ShowChrome();
    }

    private bool IsInChrome(object? source) => IsDescendantOf(source, TopBar) || IsDescendantOf(source, BottomBar);

    private static bool IsDescendantOf(object? source, DependencyObject ancestor)
    {
        for (var d = source as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
            if (d == ancestor) return true;
        return false;
    }

    private static bool IsInButton(object? source)
    {
        for (var d = source as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is ButtonBase) return true;
            if (d is PageView or ScrollViewer) return false;
        }
        return false;
    }

    private void ToggleFullScreen()
    {
        if (HostWindow is not { } w) return;
        if (MainWindow.IsHiddenTestRun) { LogManager.Shared.Log("Reader", "full screen skipped (hidden test run)"); return; }
        var on = !w.IsFullScreen;
        w.SetFullScreen(on);
        _weSetFullScreen = on;
        FullScreenIcon.Glyph = on ? "" : "";
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, UpdateTitleBarRegions);
    }

    /// The reader covers MainWindow's custom title bar: keep the top bar's buttons clear of the
    /// caption buttons and mark them as pass-through so the title-bar drag region doesn't eat
    /// their clicks (the title text stays draggable). Cleared on close.
    private void UpdateTitleBarRegions()
    {
        if (_closed || HostWindow is not { } w || XamlRoot is null) return;
        try
        {
            var scale = XamlRoot.RasterizationScale;
            var full = w.IsFullScreen;
            var inset = full ? 0 : w.AppWindow.TitleBar.RightInset / scale;
            var pad = TopBar.Padding;
            if (Math.Abs(pad.Right - (inset + 6)) > 0.5) TopBar.Padding = new Thickness(pad.Left, pad.Top, inset + 6, pad.Bottom);
            var rects = new List<Windows.Graphics.RectInt32>();
            if (!full)
                foreach (var el in new FrameworkElement[] { CloseButton, TopRightButtons })
                {
                    if (el.ActualWidth <= 0) continue;
                    var p = el.TransformToVisual(null).TransformPoint(new Point(0, 0));
                    rects.Add(new Windows.Graphics.RectInt32((int)(p.X * scale), (int)(p.Y * scale),
                        (int)Math.Ceiling(el.ActualWidth * scale), (int)Math.Ceiling(el.ActualHeight * scale)));
                }
            InputNonClientPointerSource.GetForWindowId(w.AppWindow.Id).SetRegionRects(NonClientRegionKind.Passthrough, [.. rects]);
        }
        catch (Exception e) { LogManager.Shared.Log("Reader", $"title bar regions: {e.Message}"); }
    }

    private void ClearTitleBarRegions()
    {
        try
        {
            if (HostWindow is { } w)
                InputNonClientPointerSource.GetForWindowId(w.AppWindow.Id).SetRegionRects(NonClientRegionKind.Passthrough, []);
        }
        catch { }
    }

    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();

    // MARK: slider, page label, scrub preview

    private void UpdateSlider()
    {
        if (_session is null) return;
        var total = PageCount;
        PageSlider.Visibility = total > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (_sliding) return;
        _syncingSlider = true;
        PageSlider.Maximum = Math.Max(total - 1, 1);
        PageSlider.Value = Math.Clamp(_horizontal && _shownGroup >= 0 ? _shownGroup : Current, 0, Math.Max(total - 1, 0));
        _syncingSlider = false;
    }

    private void UpdateLabel()
    {
        if (_session is null) return;
        var page = _sliding ? (int)PageSlider.Value : (_horizontal && _shownGroup >= 0 ? _shownGroup : Current);
        PageLabel.Content = PageCount == 0 ? "" : _layout.Label(Math.Clamp(page, 0, PageCount - 1), _horizontal);
    }

    private void PageSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingSlider || _session is null) return;
        if (_sliding) { ShowScrub((int)e.NewValue); UpdateLabel(); }
        else GoTo((int)e.NewValue);
    }

    private void Slider_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _sliding = true;
        ShowScrub((int)PageSlider.Value);
    }

    private void Slider_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_sliding) return;
        _sliding = false;
        GoTo((int)PageSlider.Value);
        HideScrubSoon();
        RestartChromeTimer();
    }

    private void Slider_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_sliding || PageCount <= 1 || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        // hover preview: the page under the pointer (the slider's coordinates are mirrored in RTL)
        const double pad = 10;
        var x = e.GetCurrentPoint(PageSlider).Position.X;
        var frac = Math.Clamp((x - pad) / Math.Max(1, PageSlider.ActualWidth - 2 * pad), 0, 1);
        ShowScrub((int)Math.Round(frac * (PageCount - 1)));
    }

    private void ShowScrub(int index)
    {
        if (_session is null || PageCount == 0) return;
        index = Math.Clamp(index, 0, PageCount - 1);
        ScrubText.Text = (index + 1).ToString();
        // position over the slider at that value
        var frac = PageCount > 1 ? (double)index / (PageCount - 1) : 0;
        if (PageSlider.FlowDirection == FlowDirection.RightToLeft) frac = 1 - frac;
        var origin = PageSlider.TransformToVisual(Root).TransformPoint(new Point(0, 0));
        var x = origin.X + 10 + frac * Math.Max(1, PageSlider.ActualWidth - 20) - 74;
        ScrubBubble.Margin = new Thickness(Math.Clamp(x, 8, Math.Max(8, Root.ActualWidth - 156)), 0, 0, BottomBar.ActualHeight + 8);
        ScrubBubble.Visibility = Visibility.Visible;
        if (index == _scrubIndex) return;
        _scrubIndex = index;
        if (PageAt(index) is { Image: { } img }) ScrubImage.Source = img;
        else if (_thumbCache.TryGetValue(index, out var t)) ScrubImage.Source = t;
        else { ScrubImage.Source = null; _scrubTimer.Stop(); _scrubTimer.Start(); }
    }

    private void HideScrub()
    {
        ScrubBubble.Visibility = Visibility.Collapsed;
        _scrubIndex = -1;
    }

    private async void HideScrubSoon()
    {
        await Task.Delay(300);
        if (!_sliding) HideScrub();
    }

    /// Thumbnail for the scrub bubble (after a 120 ms dwell; small LRU).
    private async void LoadScrubThumb()
    {
        var index = _scrubIndex;
        if (_source is null || index < 0 || _closed) return;
        try
        {
            var bytes = await _source.LoadThumbAsync(index, CancellationToken.None);
            if (bytes is null || _closed) return;
            var bi = new BitmapImage { DecodePixelWidth = (int)(132 * (XamlRoot?.RasterizationScale ?? 1)) };
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            await bi.SetSourceAsync(stream);
            if (_closed) return;
            _thumbCache[index] = bi;
            _thumbOrder.AddLast(index);
            while (_thumbOrder.Count > 48) { _thumbCache.Remove(_thumbOrder.First!.Value); _thumbOrder.RemoveFirst(); }
            if (_scrubIndex == index) ScrubImage.Source = bi;
        }
        catch (Exception e) { LogManager.Shared.Log("Reader", $"scrub thumb {index}: {e.Message}"); }
    }

    private void PageLabel_Click(object sender, RoutedEventArgs e) => ShowJumpDialog();

    private async void ShowJumpDialog()
    {
        if (_dialogOpen || PageCount == 0 || XamlRoot is null) return;
        var box = new NumberBox
        {
            Header = $"Enter page number (1-{PageCount})", PlaceholderText = "Page number",
            Minimum = 1, Maximum = PageCount, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = Current + 1,
        };
        var dialog = new ContentDialog
        {
            Title = "Jump to Page", Content = box, PrimaryButtonText = "Jump", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = XamlRoot, RequestedTheme = ElementTheme.Dark,
        };
        _dialogOpen = true;
        try
        {
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && !double.IsNaN(box.Value))
                GoTo((int)box.Value - 1);
        }
        catch (Exception e) { LogManager.Shared.Log("Reader", $"jump dialog: {e.Message}"); }
        finally
        {
            _dialogOpen = false;
            Focus(FocusState.Programmatic);
        }
    }

    // MARK: settings flyout

    private static readonly (string code, string name)[] TargetLanguages =
    [
        ("zh-Hans", "Chinese (Simplified)"), ("zh-Hant", "Chinese (Traditional)"), ("en", "English"),
        ("ja", "Japanese"), ("ko", "한국어"),
    ];

    private static readonly (string code, string name)[] SourceLanguages =
    [
        ("auto", "Auto"), ("ja", "Japanese"), ("en", "English"), ("zh-Hans", "Chinese (Simplified)"),
        ("zh-Hant", "Chinese (Traditional)"), ("ko", "한국어"),
    ];

    private void InitLanguageCombos()
    {
        foreach (var (_, name) in TargetLanguages) TargetLangCombo.Items.Add(name);
        foreach (var (_, name) in SourceLanguages) SourceLangCombo.Items.Add(name);
    }

    private void SettingsFlyout_Opening(object? sender, object e)
    {
        _syncingSettings = true;
        ModeRadios.SelectedIndex = ReaderPrefs.Horizontal ? 1 : 0;
        OrderRadios.SelectedIndex = ReaderPrefs.RightToLeft ? 0 : 1;
        SpreadCombo.SelectedIndex = (int)ReaderPrefs.Spread;
        var mode = ReaderPrefs.QualityMode;
        QualityCombo.SelectedIndex = Math.Min(mode, 3);
        LowQualityBadge.Visibility = mode <= 1 ? Visibility.Visible : Visibility.Collapsed;
        var eco = ReaderPrefs.Eco;
        EcoPanel.Visibility = eco ? Visibility.Visible : Visibility.Collapsed;
        FilterToggles.Visibility = eco ? Visibility.Collapsed : Visibility.Visible;
        NoFilterToggle.IsOn = CortEX.Services.Settings.GetBool(Keys.NoFilterMode, false);
        EnhanceToggle.IsOn = CortEX.Services.Settings.GetBool(Keys.ImageEnhanceFilter, false);
        DenoiseToggle.IsOn = CortEX.Services.Settings.GetBool(Keys.DenoiseEnabled, false);
        HdrToggle.IsOn = CortEX.Services.Settings.GetBool(Keys.HdrEnhancement, false);
        BoomerangToggle.IsOn = CortEX.Services.Settings.GetBool(Keys.BoomerangMode, true);
        FilterDetail.Visibility = NoFilterToggle.IsOn ? Visibility.Collapsed : Visibility.Visible;
        HdrIntegrated.Visibility = EnhanceToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        TranslationToggle.IsOn = ReaderPrefs.TranslationMode;
        var tgt = ReaderPrefs.TranslationTarget;
        if (tgt == "zh") tgt = "zh-Hans"; // iOS stores Simplified as "zh"
        TargetLangCombo.SelectedIndex = Math.Max(0, Array.FindIndex(TargetLanguages, l => l.code == tgt));
        SourceLangCombo.SelectedIndex = Math.Max(0, Array.FindIndex(SourceLanguages, l => l.code == ReaderPrefs.TranslationSource));
        _syncingSettings = false;
        _chromeTimer.Stop();
    }

    private void SettingsFlyout_Closed(object? sender, object e)
    {
        RestartChromeTimer();
        Focus(FocusState.Programmatic);
    }

    private void ModeRadios_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSettings || ModeRadios.SelectedIndex < 0) return;
        ReaderPrefs.Horizontal = ModeRadios.SelectedIndex == 1;
    }

    private void OrderRadios_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSettings || OrderRadios.SelectedIndex < 0) return;
        ReaderPrefs.RightToLeft = OrderRadios.SelectedIndex == 0;
    }

    private void SpreadCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSettings || SpreadCombo.SelectedIndex < 0) return;
        ReaderPrefs.Spread = (SpreadMode)SpreadCombo.SelectedIndex;
    }

    private void QualityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSettings || QualityCombo.SelectedIndex < 0) return;
        ReaderPrefs.QualityMode = QualityCombo.SelectedIndex;
        LowQualityBadge.Visibility = QualityCombo.SelectedIndex <= 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FilterToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        if (sender is not ToggleSwitch t) return;
        var key = t == NoFilterToggle ? Keys.NoFilterMode
            : t == EnhanceToggle ? Keys.ImageEnhanceFilter
            : t == DenoiseToggle ? Keys.DenoiseEnabled
            : t == HdrToggle ? Keys.HdrEnhancement
            : t == BoomerangToggle ? Keys.BoomerangMode : null;
        if (key is null) return;
        CortEX.Services.Settings.Set(key, t.IsOn);
        FilterDetail.Visibility = NoFilterToggle.IsOn ? Visibility.Collapsed : Visibility.Visible;
        HdrIntegrated.Visibility = EnhanceToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TranslationToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        SetTranslation(TranslationToggle.IsOn);
    }

    private void LangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSettings) return;
        if (ReferenceEquals(sender, TargetLangCombo) && TargetLangCombo.SelectedIndex >= 0)
            ReaderPrefs.TranslationTarget = TargetLanguages[TargetLangCombo.SelectedIndex].code;
        else if (ReferenceEquals(sender, SourceLangCombo) && SourceLangCombo.SelectedIndex >= 0)
            ReaderPrefs.TranslationSource = SourceLanguages[SourceLangCombo.SelectedIndex].code;
    }

    /// Settings can change here or elsewhere (Settings page); react on the UI thread.
    private void OnSettingChanged(string key) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed || _session is null) return;
        if (key is Keys.ReaderDirection or Keys.ReadingOrder or Keys.ReaderSpreadMode)
        {
            var page = PagedAnchor;
            if (key == Keys.ReaderSpreadMode) _spread = ComputeSpread(initial: true);
            ApplyMode(page);
        }
        else if (key == Keys.OnlineQualityMode) _session.QualityChanged();
        else if (ReaderPrefs.FilterKeys.Contains(key)) _session.FiltersChanged();
        else if (key == Keys.TranslationMode)
        {
            if (ReaderPrefs.TranslationMode) StartTranslation(); else StopTranslation();
        }
        else if (key is Keys.TranslationLang or Keys.TranslationSourceLang && _engine is not null) StartTranslation();
    });

    // MARK: translation

    private void Translate_Click(object sender, RoutedEventArgs e) => SetTranslation(TranslateButton.IsChecked == true);

    private void SetTranslation(bool on)
    {
        if (ReaderPrefs.TranslationMode != on) ReaderPrefs.TranslationMode = on; // → OnSettingChanged starts/stops
        else if (on && _engine is null) StartTranslation();
        else if (!on && _engine is not null) StopTranslation();
        TranslateButton.IsChecked = on;
    }

    /// Settings > Reset Translation Cache: translate the pages again from scratch.
    private void OnTranslationCacheReset() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_engine is null || _closed) return;
        StopTranslation();
        StartTranslation();
    });

    private void StartTranslation()
    {
        if (_session is null || _source is null || _closed) return;
        StopEngine();
        TranslateButton.IsChecked = true;
        _session.SetTranslationActive(true);
        var source = ReaderPrefs.TranslationSource;
        if (source == "auto") source = _source.SourceLanguage ?? "ja";
        var target = ReaderPrefs.TranslationTarget;
        var engine = _engine = new PageTranslationEngine();
        engine.StatusChanged += s => DispatcherQueue.TryEnqueue(() => { if (_engine == engine) ShowStatus(s); });
        var cts = _engineCts = new CancellationTokenSource();
        LogManager.Shared.Log("Reader", $"translation on: {source} → {target}");
        RunEngine(engine, source, target, cts.Token);
    }

    private async void RunEngine(PageTranslationEngine engine, string source, string target, CancellationToken ct)
    {
        try { await engine.Run(_session!, source, target, ct); }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            LogManager.Shared.Log("Reader", $"translation engine: {e.GetType().Name}: {e.Message}");
            if (_engine == engine) ShowStatus(e.Message);
        }
    }

    private void StopEngine()
    {
        _engineCts?.Cancel();
        _engineCts = null;
        _engine = null;
    }

    private void StopTranslation()
    {
        var wasOn = _engine is not null;
        StopEngine();
        TranslateButton.IsChecked = false;
        _session?.SetTranslationActive(false);
        ShowStatus(null);
        if (wasOn) LogManager.Shared.Log("Reader", "translation off");
    }

    private void ShowStatus(string? status)
    {
        if (!string.IsNullOrEmpty(status)) ReaderPrefs.Debug($"status: {status}");
        StatusBar.Message = status ?? "";
        StatusBar.IsOpen = !string.IsNullOrEmpty(status);
    }
}
