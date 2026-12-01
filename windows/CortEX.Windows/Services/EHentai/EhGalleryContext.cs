using System.Collections.Concurrent;
using System.Text.Json;

namespace CortEX.Services.EHentai;

/// Per-gallery shared state: /s/ page URLs, sprite thumbnails and resolved image URLs, filled page by page
/// from the gallery's detail pages (one request gives both URLs and sprites). Used by the detail page,
/// the preview flyout and the reader source, so each detail page is fetched once.
public sealed class EhGalleryContext
{
    private static readonly object RecentGate = new();
    private static readonly LinkedList<EhGalleryContext> Recent = new();
    private const int RecentLimit = 12;

    /// Shared context for a gallery (recently used ones are reused).
    public static EhGalleryContext For(EhGallery gallery, EhHost host)
    {
        lock (RecentGate)
        {
            var node = Recent.First;
            while (node is not null && !(node.Value.Gallery.Gid == gallery.Gid && node.Value.Host == host)) node = node.Next;
            if (node is not null)
            {
                Recent.Remove(node);
                Recent.AddFirst(node);
                if (gallery.PageCount > node.Value.Gallery.PageCount) node.Value.UpdateGallery(gallery);
                return node.Value;
            }
            var ctx = new EhGalleryContext(gallery, host);
            Recent.AddFirst(ctx);
            while (Recent.Count > RecentLimit) Recent.RemoveLast();
            return ctx;
        }
    }

    public EhGallery Gallery { get; private set; }
    public EhHost Host { get; }
    public EhGalleryDetail? Detail { get; private set; }

    /// Raised (any thread) when thumbnails, page URLs or the page count change.
    public event Action? Changed;

    private readonly ConcurrentDictionary<int, EhThumbnailInfo> _thumbs = new();
    private readonly ConcurrentDictionary<int, string> _pageUrls = new();
    private readonly ConcurrentDictionary<int, string> _resolved = new();
    private readonly ConcurrentDictionary<int, Task<bool>> _pageFetches = new();
    private readonly HashSet<int> _fetchedPages = [];
    private readonly SemaphoreSlim _spriteGate = new(6, 6);
    private volatile int _perPage = 20;
    private volatile bool _perPageKnown;
    private readonly object _saveGate = new();

    private EhGalleryContext(EhGallery gallery, EhHost host)
    {
        Gallery = gallery;
        Host = host;
        LoadUrlCache();
    }

    private static void Log(string msg) => LogManager.Shared.Log("EhGallery", msg);

    public void UpdateGallery(EhGallery g)
    {
        Gallery = g;
        Changed?.Invoke();
    }

    /// Store a freshly fetched detail (also seeds page 0).
    public void SetDetail(EhGalleryDetail detail, List<string> pageUrls, List<EhThumbnailInfo> thumbs)
    {
        Detail = detail;
        Gallery = detail.Gallery;
        Ingest(0, pageUrls, thumbs);
        _pageFetches.TryAdd(0, Task.FromResult(pageUrls.Count > 0 || thumbs.Count > 0));
    }

    public int PerPage => _perPage;
    public int PageCount => Gallery.PageCount;
    public int KnownThumbCount => _thumbs.IsEmpty ? 0 : _thumbs.Keys.Max() + 1;
    public int KnownUrlCount => _pageUrls.IsEmpty ? 0 : _pageUrls.Keys.Max() + 1;
    public bool HasFetchedPage(int page) { lock (_fetchedPages) return _fetchedPages.Contains(page); }

    public EhThumbnailInfo? Thumb(int index) => _thumbs.TryGetValue(index, out var t) ? t : null;

    /// Language code for translation (gallery language tag → ja / en / zh-Hans, default ja).
    public string SourceLanguage
    {
        get
        {
            var lang = Detail?.Language?.ToLowerInvariant();
            if (lang is null)
            {
                var tags = Detail?.NormalizedTags.FirstOrDefault(kv => kv.Key == "language").Value
                           ?? Gallery.Tags.Where(t => t.StartsWith("language:")).Select(t => t[9..]).ToList();
                lang = tags.FirstOrDefault(t => t is not ("translated" or "rewrite" or "speechless" or "text cleaned"));
            }
            return lang switch { "english" => "en", "chinese" => "zh-Hans", _ => "ja" };
        }
    }

    private void Ingest(int page, List<string> urls, List<EhThumbnailInfo> thumbs)
    {
        if (page == 0 && !_perPageKnown)
        {
            var n = Math.Max(urls.Count, thumbs.Count);
            if (n > 0 && Gallery.PageCount > n) _perPage = n;
            _perPageKnown = n > 0;
        }
        for (var i = 0; i < urls.Count; i++)
        {
            var idx = EhHtmlParser.PageIndexFromUrl(urls[i]);
            if (idx < 0) idx = page * _perPage + i;
            _pageUrls[idx] = urls[i];
        }
        foreach (var t in thumbs)
        {
            var idx = t.PageIndex >= 0 ? t.PageIndex : page * _perPage + t.Index;
            _thumbs[idx] = t with { Index = idx };
        }
        lock (_fetchedPages) _fetchedPages.Add(page);
        if (urls.Count > 0) SaveUrlCache();
        Changed?.Invoke();
    }

    /// Fetch gallery page `page` (0-based) once. True when it had entries. Failures can be retried later.
    public Task<bool> EnsurePageAsync(int page, CancellationToken ct = default)
    {
        if (page < 0) return Task.FromResult(false);
        var task = _pageFetches.GetOrAdd(page, p => FetchPage(p));
        if (task.IsCompleted && (task.IsFaulted || task.IsCanceled)) _pageFetches.TryRemove(new(page, task));
        return task.WaitAsync(ct);
    }

    private async Task<bool> FetchPage(int page)
    {
        try
        {
            var (urls, thumbs) = await EhClient.FetchGalleryPage(Gallery, Host, page).ConfigureAwait(false);
            Ingest(page, urls, thumbs);
            return urls.Count > 0 || thumbs.Count > 0;
        }
        catch (Exception e)
        {
            Log($"gallery page {page} gid={Gallery.Gid} failed: {e.Message}");
            _pageFetches.TryRemove(page, out _);
            throw;
        }
    }

    /// Gallery page that holds `index` (page 0 is fetched first so the per-page size is known).
    private async Task<int> PageForAsync(int index, CancellationToken ct)
    {
        if (!_perPageKnown && index >= 20) await EnsurePageAsync(0, ct).ConfigureAwait(false);
        return index / _perPage;
    }

    // MARK: page URLs

    public async Task<string?> GetPageUrlAsync(int index, CancellationToken ct)
    {
        if (_pageUrls.TryGetValue(index, out var u)) return u;
        var page = await PageForAsync(index, ct).ConfigureAwait(false);
        await EnsurePageAsync(page, ct).ConfigureAwait(false);
        return _pageUrls.TryGetValue(index, out u) ? u : null;
    }

    public string? ResolvedImageUrl(int index) => _resolved.TryGetValue(index, out var u) ? u : null;

    public void SetResolved(int index, string? url)
    {
        if (url is null) _resolved.TryRemove(index, out _); else _resolved[index] = url;
        SaveResolved();
    }

    // MARK: thumbnails

    /// Cropped page thumbnail (JPEG bytes), loading the gallery page / sprite sheet as needed.
    public async Task<byte[]?> GetThumbAsync(int index, CancellationToken ct)
    {
        if (!_thumbs.ContainsKey(index))
        {
            try
            {
                var page = await PageForAsync(index, ct).ConfigureAwait(false);
                await EnsurePageAsync(page, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }
        if (!_thumbs.TryGetValue(index, out var info)) return null;
        var key = info.IsSprite ? $"ehcrop:{info.SpriteURL}_{info.OffsetX}_{info.Width}x{info.Height}" : $"ehcrop:{info.SpriteURL}_full";
        return await ImageCache.Shared.Get(key, async c =>
        {
            var sprite = await GetSpriteAsync(info.SpriteURL, c).ConfigureAwait(false);
            return sprite is null ? null : await EhSpriteCropper.CropAsync(sprite, info, c).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// Sprite sheet bytes (≤ 6 downloads at once per gallery).
    public Task<byte[]?> GetSpriteAsync(string url, CancellationToken ct) =>
        ImageCache.Shared.Get(url, async c =>
        {
            await _spriteGate.WaitAsync(c).ConfigureAwait(false);
            try { return await EhClient.FetchThumbData(url, Host, c).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException) { Log($"sprite failed: {e.Message}"); return null; }
            finally { _spriteGate.Release(); }
        }, ct);

    // MARK: url cache (urlcache/{gid}.json, {gid}_resolved.json)

    private string UrlFile => Path.Combine(EhStorage.UrlCacheDir, $"{Gallery.Gid}.json");
    private string ResolvedFile => Path.Combine(EhStorage.UrlCacheDir, $"{Gallery.Gid}_resolved.json");

    private void LoadUrlCache()
    {
        try
        {
            if (File.Exists(UrlFile) && JsonSerializer.Deserialize<List<string>>(File.ReadAllText(UrlFile)) is { } urls)
                for (var i = 0; i < urls.Count; i++)
                    if (urls[i] != "about:blank") _pageUrls[i] = urls[i];
            if (File.Exists(ResolvedFile) && JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ResolvedFile)) is { } res)
                foreach (var (k, v) in res)
                    if (int.TryParse(k, out var i)) _resolved[i] = v;
        }
        catch { }
    }

    private void SaveUrlCache()
    {
        try
        {
            lock (_saveGate)
            {
                var n = KnownUrlCount;
                var arr = new List<string>(n);
                for (var i = 0; i < n; i++) arr.Add(_pageUrls.TryGetValue(i, out var u) ? u : "about:blank");
                EhStorage.WriteAtomic(UrlFile, JsonSerializer.Serialize(arr));
            }
        }
        catch { }
    }

    private void SaveResolved()
    {
        try
        {
            lock (_saveGate)
                EhStorage.WriteAtomic(ResolvedFile, JsonSerializer.Serialize(_resolved.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value)));
        }
        catch { }
    }

    // MARK: detail

    /// Fetch (or re-fetch) the detail page.
    public async Task<EhGalleryDetail> LoadDetailAsync(CancellationToken ct)
    {
        var (detail, urls, thumbs) = await EhClient.FetchGalleryDetail(Gallery, Host, ct).ConfigureAwait(false);
        SetDetail(detail, urls, thumbs);
        return detail;
    }
}
