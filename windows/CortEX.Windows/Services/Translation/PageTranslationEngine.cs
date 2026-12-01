using Microsoft.Graphics.Canvas;
using Windows.Storage.Streams;

namespace CortEX.Services.Translation;

/// What the translation loop needs from a reader. Called on the UI thread.
public interface ITranslationPageSource
{
    int PageCount { get; }
    int CurrentPage { get; }
    /// The page's original image bytes (encoded) and its pixel size, or null while not loaded.
    (byte[] bytes, int width, int height)? OriginalImage(int page);
    bool HasTranslatedImage(int page);
    void SetTranslating(int page, bool on);
    void Deliver(byte[] encodedImage, int page);
}

/// Translates the reader's pages one by one, current page first: OCR (home server), translation
/// (home server, Sakura), then the translation drawn onto the page. Port of the iOS engine; Windows
/// has no on-device translator, so the home server is required (Windows OCR is not used).
public sealed class PageTranslationEngine
{
    /// page → original pixel width it was translated at
    private readonly Dictionary<int, int> _done = [];
    /// page → (width, translated groups): lets a released translated bitmap be redrawn without OCR
    private readonly Dictionary<int, (int width, List<TextGroup> groups)> _groupCache = [];
    private readonly Dictionary<int, int> _failed = [];
    private DateTime _serverRetryAfter = DateTime.MinValue;
    private bool _serverChecked;
    private DateTime _ocrRetryAfter = DateTime.MinValue;
    private bool _ocrChecked;
    /// nhentai thumbnails are 400 px wide: only full pages
    private const int MinPageWidth = 500;

    public event Action<string?>? StatusChanged;
    private string? _status;
    public string? Status
    {
        get => _status;
        private set { _status = value; StatusChanged?.Invoke(value); }
    }

    public void Reset()
    {
        _done.Clear(); _groupCache.Clear(); _failed.Clear(); Status = null;
    }

    public static bool JoinsWithoutSpaces(string lang) =>
        lang.StartsWith("zh") || lang.StartsWith("ja");

    /// Runs until cancelled. Must be started on the UI thread (the page source is UI state).
    public async Task Run(ITranslationPageSource source, string sourceLang, string targetLang, CancellationToken ct)
    {
        LogManager.Shared.Log("Translation", $"engine start {sourceLang} → {targetLang}");
        if (sourceLang[..Math.Min(2, sourceLang.Length)] == targetLang[..Math.Min(2, targetLang.Length)])
        {
            Status = "Source and target language are the same";
            return;
        }
        if (!ServerTranslator.Handles(sourceLang, targetLang))
        {
            Status = "Page translation on Windows uses the home server: set the engine to Home server and translate Japanese → Chinese.";
            LogManager.Shared.Log("Translation", "no translator for this pair on Windows");
            return;
        }
        LogManager.Shared.Log("Translation", "using the home server");
        var errors = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (NextPage(source) is not int page)
                {
                    await Task.Delay(1200, ct);
                    continue;
                }
                var ok = await Translate(page, source, sourceLang, targetLang, ct);
                errors = ok ? 0 : errors + 1;
                if (errors >= 3) { await Task.Delay(8000, ct); errors = 0; }
            }
        }
        catch (OperationCanceledException) { }
        LogManager.Shared.Log("Translation", "engine stopped");
    }

    /// Current page first, then outward.
    private int? NextPage(ITranslationPageSource source)
    {
        var total = source.PageCount;
        if (total <= 0) return null;
        var center = Math.Clamp(source.CurrentPage, 0, total - 1);
        for (var offset = 0; offset < total; offset++)
        {
            int[] candidates = offset == 0 ? [center] : [center + offset, center - offset];
            foreach (var p in candidates)
            {
                if (p < 0 || p >= total || source.OriginalImage(p) is not var (_, w, h)) continue;
                if (w < MinPageWidth || h < MinPageWidth) continue;
                if (_failed.TryGetValue(p, out var fw) && fw == w) continue;
                if (_done.TryGetValue(p, out var dw) && dw == w)
                {
                    if (source.HasTranslatedImage(p)) continue;
                    if (_groupCache.TryGetValue(p, out var c) && c.groups.Count == 0) continue;
                }
                return p;
            }
            if (offset > 12) break; // don't run far ahead of the reader
        }
        return null;
    }

    /// The previous page's translation, as context for the server (last ~300 characters)
    private string? History(int page)
    {
        if (page <= 0 || !_groupCache.TryGetValue(page - 1, out var prev) || prev.groups.Count == 0) return null;
        var text = string.Join("\n", prev.groups.Select(g => g.Translated).Where(t => t.Length > 0));
        return text.Length == 0 ? null : text[Math.Max(0, text.Length - 300)..];
    }

    private static async Task<CanvasBitmap> Decode(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var w = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            w.WriteBytes(bytes);
            await w.StoreAsync();
        }
        return await CanvasBitmap.LoadAsync(CanvasDevice.GetSharedDevice(), stream, 96);
    }

    private async Task<bool> Translate(int page, ITranslationPageSource source, string sourceLang, string targetLang, CancellationToken ct)
    {
        if (source.OriginalImage(page) is not var (bytes, width, _)) return true;
        source.SetTranslating(page, true);
        try
        {
            using var bitmap = await Decode(bytes);
            List<TextGroup> groups;
            if (_groupCache.TryGetValue(page, out var cached) && cached.width == width)
            {
                groups = cached.groups;
            }
            else
            {
                List<TextGroup>? serverGroups = null;
                if (ServerOcr.Handles(sourceLang) && DateTime.Now >= _ocrRetryAfter && ServerOcr.BaseUrl() is Uri ocrBase)
                {
                    if (!_ocrChecked)
                    {
                        if (await ServerOcr.IsReachable(ocrBase)) _ocrChecked = true;
                        else
                        {
                            ct.ThrowIfCancellationRequested();
                            _ocrRetryAfter = DateTime.Now.AddSeconds(30);
                            LogManager.Shared.Log("Translation", "OCR server not reachable, retrying in 30 s");
                            Status = "OCR server not reachable (connect to your home network or VPN).";
                        }
                    }
                    if (_ocrChecked)
                    {
                        var t0 = DateTime.Now;
                        try
                        {
                            var jpeg = await ServerOcr.Encode(bitmap, CanvasBitmapFileFormat.Jpeg, 0.9f);
                            var reply = await ServerOcr.Read(jpeg, ocrBase, ct);
                            var found = ServerOcr.Groups(reply, (int)bitmap.SizeInPixels.Width);
                            // a small block inside a big one's box: read the big one again without it
                            var (separated, reread) = await ServerOcr.SeparateNested(found, bitmap, ocrBase, ct);
                            serverGroups = separated;
                            LogManager.Shared.Log("Translation",
                                $"page {page}: server OCR {(DateTime.Now - t0).TotalSeconds:F2} s ({jpeg.Length / 1024} KB), {reply.Blocks.Count} blocks, {separated.Count} kept, {reread} re-read");
                        }
                        catch (Exception e) when (!ct.IsCancellationRequested)
                        {
                            LogManager.Shared.Log("Translation", $"page {page}: server OCR failed: {e.Message}");
                            _ocrChecked = false;
                            _ocrRetryAfter = DateTime.Now.AddSeconds(30);
                        }
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (serverGroups is null)
                {
                    // OCR server down or URL invalid: wait for the retry time instead of marking pages failed
                    if (ServerOcr.BaseUrl() is null) Status = "OCR server URL is invalid.";
                    var wait = _ocrRetryAfter - DateTime.Now;
                    await Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(30), ct);
                    return true;
                }
                groups = serverGroups;
                if (groups.Count == 0)
                {
                    LogManager.Shared.Log("Translation", $"page {page}: no text");
                    _groupCache[page] = (width, []);
                    _done[page] = width;
                    return true;
                }
                var read = string.Join(" | ", groups.Select(g => g.Text));
                LogManager.Shared.Log("Translation", $"page {page} read: " + read[..Math.Min(1500, read.Length)]);

                if (DateTime.Now < _serverRetryAfter) await Task.Delay(_serverRetryAfter - DateTime.Now, ct);
                if (ServerTranslator.Current() is not { } settings)
                {
                    Status = "Translation server URL is invalid.";
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    return true;
                }
                var t1 = DateTime.Now;
                if (!_serverChecked)
                {
                    if (await ServerTranslator.IsReachable(settings)) _serverChecked = true;
                    else
                    {
                        ct.ThrowIfCancellationRequested();
                        _serverRetryAfter = DateTime.Now.AddSeconds(30);
                        LogManager.Shared.Log("Translation", "home server not reachable, retrying in 30 s");
                        Status = "Home server not reachable (connect to your home network or VPN).";
                        return false;
                    }
                }
                try
                {
                    var output = await ServerTranslator.Translate(groups.Select(g => g.Text).ToList(), History(page), settings, ct);
                    if (targetLang == "zh-Hant") output = output.Select(ServerTranslator.ToTraditional).ToList();
                    for (var i = 0; i < groups.Count && i < output.Count; i++)
                        groups[i].Translated = output[i] == groups[i].Text ? "" : output[i];
                    Status = null;
                    LogManager.Shared.Log("Translation", $"page {page}: server {(DateTime.Now - t1).TotalSeconds:F1} s, {groups.Count} bubbles");
                    var outText = string.Join(" | ", output);
                    LogManager.Shared.Log("Translation", $"page {page} → " + outText[..Math.Min(1500, outText.Length)]);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    LogManager.Shared.Log("Translation", $"page {page}: server failed: {e.Message}");
                    Status = e.Message;
                    if (e is TranslationFailure { IsNetwork: true })
                    {
                        _serverRetryAfter = DateTime.Now.AddSeconds(30);
                        _serverChecked = false;
                    }
                    else _failed[page] = width;
                    return false;
                }
                groups = groups.Where(g => g.Translated.Length > 0).ToList();
                _groupCache[page] = (width, groups);
                LogManager.Shared.Log("Translation", $"page {page}: {groups.Count} bubbles translated");
            }

            if (groups.Count == 0) { _done[page] = width; return true; }
            var toDraw = groups;
            var vertical = JoinsWithoutSpaces(targetLang);
            var rendered = await Task.Run(async () =>
            {
                using var target = PageRenderer.Render(bitmap, toDraw, vertical, targetLang);
                return await ServerOcr.Encode(target, CanvasBitmapFileFormat.Jpeg, 0.92f);
            }, ct);
            ct.ThrowIfCancellationRequested();
            source.Deliver(rendered, page);
            Status = null;
            _done[page] = width;
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            LogManager.Shared.Log("Translation", $"page {page}: {e.GetType().Name}: {e.Message}");
            _failed[page] = width;
            return false;
        }
        finally
        {
            source.SetTranslating(page, false);
        }
    }
}
