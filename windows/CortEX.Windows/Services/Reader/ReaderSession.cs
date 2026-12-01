using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using CortEX.Services.Imaging;
using CortEX.Services.Translation;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace CortEX.Services.Reader;

/// Per-page state (iOS PageImageHolder). Mutated on the UI thread only; views listen to Changed.
public sealed class ReaderPage(int index)
{
    public int Index { get; } = index;
    public event Action<ReaderPage>? Changed;
    public void Notify() => Changed?.Invoke(this);

    /// What is displayed (original, filtered or translated; a thumbnail while IsPlaceholder).
    public ImageSource? Image { get; internal set; }
    public bool IsPlaceholder { get; internal set; }
    /// 0…1 while downloading, -1 = none
    public double Progress { get; internal set; } = -1;
    public bool IsLoading { get; internal set; }
    public bool IsFailed { get; internal set; }
    public string? FailReason { get; internal set; }
    public bool IsTranslating { get; internal set; }

    /// Pixel size of the full image (or of the thumbnail until the full image arrives).
    public int PixelWidth { get; internal set; }
    public int PixelHeight { get; internal set; }
    public ImageInfo Info { get; internal set; }
    /// Encoded bytes of the full page (a thumbnail in the low-quality modes); null when released.
    public byte[]? Encoded { get; internal set; }
    public bool IsLowQuality { get; internal set; }
    public byte[]? Translated { get; internal set; }
    public bool ShowingTranslated { get; internal set; }
    /// Pixel width the current Image was decoded at.
    public int DecodedWidth { get; internal set; }
    internal int DisplayVersion;

    /// Playing animated WebP (its Surface replaces Image while set).
    public AnimatedImagePlayer? Player { get; internal set; }
    public bool PlayerStarted { get; internal set; }

    public double? Aspect => PixelWidth > 0 && PixelHeight > 0 ? (double)PixelHeight / PixelWidth : null;
    public bool IsWide => PixelHeight > 0 && PixelWidth > PixelHeight;
    public bool CanPlay => Info.IsAnimatedWebP && Encoded is not null;
    public bool HasFullImage => Image is not null && !IsPlaceholder;
}

/// The reader's page pipeline (port of ReaderViewModel semantics for any IReaderSource, spec §10):
/// concurrency limit (Eco 3 / Safety 5 / 20), distance cap (5 / 10), prefetch window (±2/±5,
/// spread ±5/±15, none in Eco), 2 s delay for off-screen loads with Safety on, one "fresh URL" retry
/// via ReloadPageAsync, thumbnails as placeholders, sized decode, memory release for far pages, and
/// the translation page source. UI thread only.
public sealed class ReaderSession : ITranslationPageSource
{
    private readonly DispatcherQueue _queue;
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<int> _loading = [];
    private readonly HashSet<int> _completed = [];
    private int _lastSweep = int.MinValue / 2;
    private DispatcherQueueTimer? _progressTimer;
    private int _lastReported = -1;

    public IReaderSource Source { get; }
    public ObservableCollection<ReaderPage> Pages { get; } = [];
    public int Current { get; private set; }
    /// Effective spread flag (prefetch window).
    public bool Spread { get; set; }
    // largest viewport seen (DIP; never shrinks, spec §8 #1) and the presentation it is used with
    private double _viewW = 1200, _viewH = 1700, _scale = 1;
    private bool _horizontalView, _hasView;
    /// Long side for animation frames (viewport × scale).
    public int AnimMaxDim { get; set; } = 1600;
    public double EstimatedAspect { get; private set; } = 1.42;
    public bool TranslationActive { get; private set; }
    public bool IsClosed { get; private set; }

    public event Action? EstimatedAspectChanged;
    /// A page's wideness changed (spread pairing must be re-normalized).
    public event Action<int>? WideChanged;
    public event Action? PagesChanged;

    public ReaderSession(IReaderSource source, DispatcherQueue queue)
    {
        Source = source;
        _queue = queue;
        SyncPageCount(initial: true);
        source.PageCountChanged += OnSourcePageCount;
    }

    private void OnSourcePageCount() => _queue.TryEnqueue(() => { if (!IsClosed) SyncPageCount(initial: false); });

    /// The view sets the start page before anything loads; later count changes continue loading.
    private void SyncPageCount(bool initial)
    {
        var n = Math.Max(0, Source.PageCount);
        if (n == Pages.Count) return;
        while (Pages.Count < n) Pages.Add(new ReaderPage(Pages.Count));
        while (Pages.Count > n) Pages.RemoveAt(Pages.Count - 1);
        PagesChanged?.Invoke();
        if (!initial && Pages.Count > 0) RequestAround(Current);
    }

    private bool InRange(int i) => i >= 0 && i < Pages.Count;
    private int Distance(int i) => Math.Abs(i - Current);
    private bool IsVisible(int i) => Distance(i) <= 2;

    // MARK: current page and loading

    /// The user is on `index` (vertical: page under the probe line; paged: first page of the group).
    public void SetCurrent(int index)
    {
        if (IsClosed || !InRange(index)) return;
        Current = index;
        if (Math.Abs(index - _lastSweep) >= 10)
        {
            _lastSweep = index;
            for (var i = 0; i < Pages.Count; i++)
                if (Distance(i) > 20 && (Pages[i].Image is not null || Pages[i].Encoded is not null)) Evict(Pages[i]);
        }
        RequestAround(index);
        ScheduleProgress();
    }

    /// A page became visible or was realized (loads it and its neighbours within the limits).
    public void Appear(int index) => RequestAround(index);

    private void RequestAround(int index)
    {
        if (!InRange(index)) return;
        RequestLoad(index);
        var range = ReaderPrefs.PrefetchRange(Spread);
        for (var o = 1; o <= range; o++)
        {
            RequestLoad(index + o);
            RequestLoad(index - o);
        }
    }

    /// Vertical cell went off screen: release it when far away.
    public void Disappear(int index)
    {
        if (InRange(index) && Distance(index) > 20) Evict(Pages[index]);
    }

    public void RequestLoad(int index)
    {
        if (IsClosed || !InRange(index)) return;
        if (Distance(index) > ReaderPrefs.DistanceCap) return;
        var p = Pages[index];
        if (p.Encoded is not null || _completed.Contains(index) || _loading.Contains(index)) return;
        if (_loading.Count >= ReaderPrefs.MaxConcurrent) return;
        _ = Load(p, fresh: false);
    }

    /// "Reload" on a failed page: fetch it again through the source's fresh-URL path.
    public void Retry(int index)
    {
        if (IsClosed || !InRange(index) || _loading.Contains(index)) return;
        var p = Pages[index];
        _completed.Remove(index);
        p.IsFailed = false; p.FailReason = null;
        p.Notify();
        _ = Load(p, fresh: true);
    }

    private async Task Load(ReaderPage p, bool fresh)
    {
        _loading.Add(p.Index);
        var done = false;
        try { done = await LoadSingle(p, fresh, _cts.Token); }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            LogManager.Shared.Log("Reader", $"page {p.Index}: {e.GetType().Name}: {e.Message}");
            if (!IsClosed) { p.IsFailed = true; p.FailReason = e.Message; p.IsLoading = false; p.Progress = -1; p.Notify(); done = true; }
        }
        finally
        {
            _loading.Remove(p.Index);
        }
        if (IsClosed) return;
        if (done) _completed.Add(p.Index);
        // slots freed: continue the prefetch window (iOS re-requests on the next appear event)
        RequestAround(Current);
    }

    /// true = done (success or terminal failure), false = not now (moved away).
    private async Task<bool> LoadSingle(ReaderPage p, bool fresh, CancellationToken ct)
    {
        var index = p.Index;
        var lowQuality = ReaderPrefs.QualityMode <= 1;
        if (lowQuality)
        {
            var thumb = await Source.LoadThumbAsync(index, ct);
            if (IsClosed) return false;
            if (thumb is { Length: > 0 })
            {
                await Accept(p, thumb, thumbOnly: true, ct);
                return true;
            }
        }
        else if (p.Image is null) _ = LoadPlaceholder(p, ct);

        if (!fresh && ReaderPrefs.Safety && !IsVisible(index))
        {
            await Task.Delay(2000, ct);
            if (IsClosed || Distance(index) > ReaderPrefs.DistanceCap) return false;
        }

        p.IsLoading = true; p.Progress = 0; p.IsFailed = false;
        p.Notify();
        var progress = new Progress<double>(f =>
        {
            if (IsClosed || !p.IsLoading) return;
            p.Progress = f < 1 ? Math.Max(0, f) : -1;
            p.Notify();
        });
        byte[]? data = null;
        string? error = null;
        try
        {
            data = fresh ? await Source.ReloadPageAsync(index, ct) : await Source.LoadPageAsync(index, progress, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { error = e.Message; }

        // fresh-URL retry (§10.5 step 15): the cached image URL may have expired
        if (data is not { Length: > 0 } && !fresh && ReaderPrefs.Safety && !IsClosed)
        {
            LogManager.Shared.Log("Reader", $"page {index}: load failed ({error ?? "no data"}), retrying with a fresh URL");
            try
            {
                if (!IsVisible(index)) await Task.Delay(2000, ct);
                data = await Source.ReloadPageAsync(index, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { error = e.Message; }
        }
        if (IsClosed) return false;
        p.IsLoading = false; p.Progress = -1;
        if (data is not { Length: > 0 })
        {
            p.IsFailed = true;
            p.FailReason = error ?? "The page couldn't be loaded";
            LogManager.Shared.Log("Reader", $"page {index}: failed: {p.FailReason}");
            p.Notify();
            return true;
        }
        await Accept(p, data, thumbOnly: false, ct);
        return true;
    }

    /// Thumbnail as a stand-in while the full page downloads.
    private async Task LoadPlaceholder(ReaderPage p, CancellationToken ct)
    {
        try
        {
            var thumb = await Source.LoadThumbAsync(p.Index, ct);
            if (thumb is not { Length: > 0 } || IsClosed || p.Image is not null || p.Encoded is not null) return;
            var info = await Task.Run(() => ImageProbe.Probe(thumb), ct);
            if (IsClosed || p.Image is not null || p.Encoded is not null) return;
            if (info.Width > 0 && p.PixelWidth == 0) SetSize(p, info.Width, info.Height);
            var (src, w) = await DecodeBitmap(thumb, info.Width, Math.Min(TargetFor(p), 640));
            if (src is null || IsClosed || p.Image is not null || p.Encoded is not null) return;
            p.Image = src; p.IsPlaceholder = true; p.DecodedWidth = w;
            p.Notify();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { LogManager.Shared.Log("Reader", $"page {p.Index}: thumbnail failed: {e.Message}"); }
    }

    private async Task Accept(ReaderPage p, byte[] data, bool thumbOnly, CancellationToken ct)
    {
        var info = await Task.Run(() => ImageProbe.Probe(data), ct);
        if (IsClosed) return;
        if (Distance(p.Index) > 20) return; // moved far away meanwhile: don't keep it
        p.Info = info;
        p.Encoded = data;
        p.IsLowQuality = thumbOnly;
        p.IsFailed = false; p.FailReason = null;
        if (info.Width > 0) SetSize(p, info.Width, info.Height);
        await Display(p);
    }

    private void SetSize(ReaderPage p, int w, int h)
    {
        var wasWide = p.IsWide;
        p.PixelWidth = w; p.PixelHeight = h;
        var aspect = (double)h / w;
        if (aspect > 0.3 && aspect < 3.0 && Math.Abs(aspect - EstimatedAspect) > 0.01)
        {
            EstimatedAspect = aspect;
            EstimatedAspectChanged?.Invoke();
        }
        if (wasWide != p.IsWide) WideChanged?.Invoke(p.Index);
    }

    // MARK: display

    /// Decode the page's bytes (translated when active) for display, through the filter chain.
    public async Task Display(ReaderPage p, int? decodeWidth = null)
    {
        var useTranslated = TranslationActive && p.Translated is not null;
        var bytes = useTranslated ? p.Translated : p.Encoded;
        if (bytes is null || IsClosed) return;
        var version = ++p.DisplayVersion;
        var target = decodeWidth ?? TargetFor(p);
        // animations play through BitmapImage (GIF) / the ▶ player (WebP): never filtered
        var cfg = useTranslated || p.Info.IsAnimated ? FilterConfig.None : ReaderPrefs.Filters(p.IsLowQuality);
        ImageSource? src = null;
        var width = 0;
        try
        {
            if (cfg.IsIdentity) (src, width) = await DecodeBitmap(bytes, p.PixelWidth, target);
            else if (await ImageFilters.ProcessAsync(bytes, target, cfg, _cts.Token) is { } px)
            {
                src = await ToSource(px);
                width = px.Width;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e)
        {
            LogManager.Shared.Log("Reader", $"page {p.Index}: processing failed ({e.Message}), showing it unfiltered");
            (src, width) = await DecodeBitmap(bytes, p.PixelWidth, target);
        }
        if (IsClosed || version != p.DisplayVersion) return;
        if (src is null)
        {
            p.IsFailed = true; p.FailReason = "Image decode failed";
            p.Notify();
            return;
        }
        ReaderPrefs.Debug($"page {p.Index}: shown {width}px (target {target}, native {p.PixelWidth}×{p.PixelHeight}" +
            $"{(cfg.IsIdentity ? "" : ", filtered")}{(useTranslated ? ", translated" : "")}{(p.Info.IsAnimated ? ", animated " + p.Info.Kind : "")})");
        var old = p.Image;
        p.Image = src; p.IsPlaceholder = false; p.DecodedWidth = width; p.ShowingTranslated = useTranslated;
        p.Notify();
        if (old is SoftwareBitmapSource sbs && !ReferenceEquals(old, src)) sbs.Dispose();
    }

    /// BitmapImage with DecodePixelWidth when the image is wider than 1.2× the target (spec §10.6);
    /// SkiaSharp fallback for formats WIC can't decode.
    private static async Task<(ImageSource? src, int width)> DecodeBitmap(byte[] bytes, int pixelWidth, int target)
    {
        try
        {
            var bi = new BitmapImage();
            var w = pixelWidth;
            if (target > 0 && pixelWidth > target * 1.2) { bi.DecodePixelWidth = target; w = target; }
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            await bi.SetSourceAsync(stream);
            return (bi, w);
        }
        catch
        {
            var px = await Task.Run(() => ImageFilters.SkiaDecode(bytes, target));
            return px is null ? (null, 0) : (await ToSource(px), px.Width);
        }
    }

    private static async Task<ImageSource> ToSource(PixelImage px)
    {
        var sb = SoftwareBitmap.CreateCopyFromBuffer(px.Pixels.AsBuffer(), BitmapPixelFormat.Bgra8,
            px.Width, px.Height, BitmapAlphaMode.Premultiplied);
        var src = new SoftwareBitmapSource();
        await src.SetBitmapAsync(sb);
        return src;
    }

    /// Viewport / presentation changed. Pages are decoded at the size they are shown at (vertical:
    /// viewport width; paging: fit-page, half the width per page in a spread) using the largest
    /// viewport seen, so shrinking the window never re-decodes. Pages near the current one are
    /// re-decoded when their target grew by > 20 %, or when they are > 1.5× too big (GPU
    /// downscaling without mipmaps loses thin lines).
    public void SetViewport(double width, double height, double scale, bool horizontal)
    {
        if (width <= 0 || height <= 0) return;
        _viewW = _hasView ? Math.Max(_viewW, width) : width;
        _viewH = _hasView ? Math.Max(_viewH, height) : height;
        _hasView = true;
        _scale = scale > 0 ? scale : 1;
        _horizontalView = horizontal;
        RefreshResolution();
    }

    public void RefreshResolution()
    {
        for (var i = Current - 2; i <= Current + 3; i++)
        {
            if (!InRange(i) || Pages[i] is not { Encoded: not null, IsPlaceholder: false, DecodedWidth: > 0 } p) continue;
            if (p.Info.IsAnimated) continue;
            var target = Math.Min(TargetFor(p), p.PixelWidth > 0 ? p.PixelWidth : int.MaxValue);
            if (p.DecodedWidth < target / 1.2 || p.DecodedWidth > target * 1.5) _ = Display(p);
        }
    }

    /// Decode width (physical px) for a page in the current presentation.
    public int TargetFor(ReaderPage p)
    {
        var w = _viewW;
        if (_horizontalView)
        {
            var perPage = Spread && !p.IsWide ? _viewW / 2 : _viewW;
            w = Math.Min(perPage, _viewH / (p.Aspect ?? EstimatedAspect));
        }
        return Math.Max(64, (int)Math.Ceiling(w * _scale));
    }

    /// Zoomed in: decode `page` at a higher resolution (capped at its native width); zoomed back out
    /// (neededWidth ≤ 0): return to the normal size.
    public void EnsureResolution(int index, int neededWidth)
    {
        if (!InRange(index) || Pages[index] is not { Encoded: not null, IsPlaceholder: false } p || p.Info.IsAnimated) return;
        if (neededWidth <= 0)
        {
            if (p.DecodedWidth > TargetFor(p) * 1.5) _ = Display(p);
            return;
        }
        var want = Math.Min(p.PixelWidth, Math.Min(neededWidth, 8192));
        if (want <= p.DecodedWidth * 1.1) return;
        _ = Display(p, want);
    }

    /// Filter settings changed: re-process every page that still has its bytes.
    public void FiltersChanged()
    {
        foreach (var p in Pages)
            if (p.Encoded is not null) _ = Display(p);
    }

    /// Quality mode changed: start over (thumbnails ↔ full pages).
    public void QualityChanged()
    {
        foreach (var p in Pages) Evict(p);
        _completed.Clear();
        RequestAround(Current);
    }

    /// Release a page's bitmaps and bytes (spec §10.7; size kept so the layout doesn't jump).
    private void Evict(ReaderPage p)
    {
        StopPlayer(p);
        p.DisplayVersion++;
        if (p.Image is SoftwareBitmapSource sbs) { p.Image = null; p.Notify(); sbs.Dispose(); }
        p.Image = null; p.IsPlaceholder = false; p.DecodedWidth = 0;
        p.Encoded = null; p.Translated = null; p.ShowingTranslated = false;
        if (!_loading.Contains(p.Index)) { p.IsLoading = false; p.Progress = -1; }
        p.IsFailed = false; p.FailReason = null;
        _completed.Remove(p.Index);
        p.Notify();
    }

    // MARK: progress (saved in both modes, debounced; fixes the iOS horizontal quirk)

    private void ScheduleProgress()
    {
        _progressTimer ??= CreateProgressTimer();
        _progressTimer.Stop();
        _progressTimer.Start();
    }

    private DispatcherQueueTimer CreateProgressTimer()
    {
        var t = _queue.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(800);
        t.IsRepeating = false;
        t.Tick += (_, _) => ReportProgress();
        return t;
    }

    private void ReportProgress()
    {
        var page = ShownPage;
        if (IsClosed || page == _lastReported) return;
        _lastReported = page;
        try { Source.OnPageShown(page); }
        catch (Exception e) { LogManager.Shared.Log("Reader", $"OnPageShown failed: {e.Message}"); }
    }

    /// Last page of the shown group (a spread counts as read up to its higher page); -1 = Current.
    public int GroupLast { get; set; } = -1;
    /// The page reported for progress and on close.
    public int ShownPage => GroupLast >= Current ? GroupLast : Current;

    // MARK: animated WebP playback (one at a time, like animMaxConcurrentPlay = 1)

    private ReaderPage? _playing;

    public void TogglePlay(ReaderPage p)
    {
        if (p.Player is not null) { StopPlayer(p); return; }
        if (!p.CanPlay || p.Encoded is null) return;
        if (_playing is { } other) StopPlayer(other);
        var player = new AnimatedImagePlayer(p.Encoded, _queue);
        p.Player = player; p.PlayerStarted = false;
        _playing = p;
        player.Started += () => { if (p.Player == player) { p.PlayerStarted = true; p.Notify(); } };
        player.Failed += msg => { if (p.Player == player) StopPlayer(p); };
        player.Start(AnimMaxDim);
        p.Notify();
    }

    public void StopPlayer(ReaderPage p)
    {
        if (p.Player is not { } player) return;
        p.Player = null; p.PlayerStarted = false;
        if (_playing == p) _playing = null;
        player.Dispose();
        p.Notify();
    }

    // MARK: translation (ITranslationPageSource)

    public int PageCount => Pages.Count;
    public int CurrentPage => Current;

    public (byte[] bytes, int width, int height)? OriginalImage(int page)
    {
        if (!InRange(page) || Pages[page] is not { Encoded: { } bytes, PixelWidth: > 0 } p || p.Info.IsAnimated) return null;
        return (bytes, p.PixelWidth, p.PixelHeight);
    }

    public bool HasTranslatedImage(int page) => InRange(page) && Pages[page].Translated is not null;

    public void SetTranslating(int page, bool on)
    {
        if (!InRange(page) || IsClosed) return;
        Pages[page].IsTranslating = on;
        Pages[page].Notify();
    }

    public void Deliver(byte[] encodedImage, int page)
    {
        if (!InRange(page) || IsClosed || Pages[page].Encoded is null) return;
        var p = Pages[page];
        p.Translated = encodedImage;
        if (TranslationActive) _ = Display(p);
        // keep translated bytes only near the reader (iOS evicts beyond 10–12 pages)
        foreach (var q in Pages)
            if (q.Translated is not null && Distance(q.Index) > 12) q.Translated = null;
    }

    public void SetTranslationActive(bool on)
    {
        if (TranslationActive == on) return;
        TranslationActive = on;
        foreach (var p in Pages)
        {
            if (!on) { p.Translated = null; p.IsTranslating = false; }
            if (p.Encoded is not null && (on ? p.Translated is not null : p.ShowingTranslated)) _ = Display(p);
            else if (!on) p.Notify();
        }
    }

    // MARK: close (spec §1.6: everything cancelled, nothing written back afterwards)

    public void Close()
    {
        if (IsClosed) return;
        IsClosed = true;
        _cts.Cancel();
        _progressTimer?.Stop();
        Source.PageCountChanged -= OnSourcePageCount;
        foreach (var p in Pages)
        {
            StopPlayer(p);
            if (p.Image is SoftwareBitmapSource sbs) sbs.Dispose();
            p.Image = null; p.Encoded = null; p.Translated = null;
        }
    }
}
