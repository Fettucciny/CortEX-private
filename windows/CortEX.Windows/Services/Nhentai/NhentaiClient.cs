using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CortEX.Services.Common;

namespace CortEX.Services.Nhentai;

/// nhentai API client. JSON API calls go through the WebView2 bridge (Cloudflare); CDN images are
/// fetched directly with the bridge's User-Agent, the saved Cookie string and Referer nhentai.net.
public static partial class NhentaiClient
{
    public const string BaseUrl = "https://nhentai.net";
    public static readonly string[] ImageHosts = ["i", "i1", "i2", "i3"];
    public static readonly string[] ThumbHosts = ["t", "t1", "t2", "t3"];

    private static void Log(string cat, string m) => LogManager.Shared.Log(cat, m);

    // MARK: HTTP

    private static HttpClient MakeClient(TimeSpan timeout) => new(new SocketsHttpHandler
    {
        UseCookies = false,
        MaxConnectionsPerServer = 6,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    })
    { Timeout = timeout };

    private static readonly HttpClient Cdn = MakeClient(TimeSpan.FromSeconds(15));
    private static readonly HttpClient Light = MakeClient(TimeSpan.FromSeconds(60));

    private static HttpRequestMessage Request(string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", NhWebEnvironment.UserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://nhentai.net/");
        if (NhentaiWebBridge.CookieHeader is { Length: > 0 } c) req.Headers.TryAddWithoutValidation("Cookie", c);
        return req;
    }

    /// One image GET. Returns (bytes, status); null on network error.
    private static async Task<(byte[] Data, int Status)?> FetchRawAsync(HttpClient client, string url, IProgress<double>? progress, CancellationToken ct)
    {
        try
        {
            using var req = Request(url);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            var status = (int)resp.StatusCode;
            var total = resp.Content.Headers.ContentLength;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = total is > 0 and < int.MaxValue ? new MemoryStream((int)total) : new MemoryStream();
            var buffer = new byte[81920];
            double lastReported = 0;
            int n;
            while ((n = await stream.ReadAsync(buffer, ct)) > 0)
            {
                ms.Write(buffer, 0, n);
                if (progress is not null && total is > 0 && status == 200)
                {
                    var frac = Math.Min(1.0, (double)ms.Length / total.Value);
                    if (frac - lastReported >= 0.02 || frac >= 1) { lastReported = frac; progress.Report(frac); }
                }
            }
            return (ms.ToArray(), status);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            Log("nhentai", $"image fetch error: {e.Message} url={Path.GetFileName(url)}");
            return null;
        }
    }

    private static bool Ok((byte[] Data, int Status)? r) => r is { Status: 200, Data.Length: > 0 } x && !IsHTMLResponse(x.Data);

    /// True when the bytes are not a PNG/JPEG/GIF/WebP image but look like HTML.
    public static bool IsHTMLResponse(byte[] data)
    {
        if (IsImage(data)) return false;
        return data.Length > 0 && data[0] == (byte)'<';
    }

    public static bool IsImage(byte[] d) =>
        d.Length >= 4 && (
            (d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47) ||
            (d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) ||
            (d[0] == 0x47 && d[1] == 0x49 && d[2] == 0x46) ||
            (d.Length >= 12 && d[0] == 0x52 && d[1] == 0x49 && d[2] == 0x46 && d[3] == 0x46 &&
             d[8] == 0x57 && d[9] == 0x45 && d[10] == 0x42 && d[11] == 0x50));

    // MARK: URL builders

    /// `https://{host}.nhentai.net/{path}`, the path percent-encoded (keeping '/') if needed.
    public static string SafeCDNURL(string host, string path)
    {
        path = path.TrimStart('/');
        var raw = $"https://{host}.nhentai.net/{path}";
        if (Uri.TryCreate(raw, UriKind.Absolute, out _) && !path.Any(c => c == ' ' || c > 127)) return raw;
        return $"https://{host}.nhentai.net/" + string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
    }

    public static string ImageURL(string mediaId, int page, string ext, string? path = null) =>
        path is not null ? SafeCDNURL("i", path) : $"https://i.nhentai.net/galleries/{mediaId}/{page}.{ext}";

    public static string ThumbURL(string mediaId, int page, string ext, string? path = null) =>
        path is not null ? SafeCDNURL("t", path) : $"https://t.nhentai.net/galleries/{mediaId}/{page}t.{ext}";

    public static string CoverURL(string mediaId, string ext, string? path = null) =>
        path is not null ? SafeCDNURL("t", path) : $"https://t.nhentai.net/galleries/{mediaId}/cover.{ext}";

    /// List/favorites cover URL; also the ImageCache key of the card cover.
    public static string? CardCoverURL(NhGallery g)
    {
        if (!string.IsNullOrEmpty(g.ThumbnailPath)) return SafeCDNURL("t", g.ThumbnailPath);
        if (g.Images?.Cover is { } c) return CoverURL(g.MediaId, c.Ext, c.Path);
        if (!string.IsNullOrEmpty(g.MediaId)) return $"https://t.nhentai.net/galleries/{g.MediaId}/thumb.webp";
        return null;
    }

    /// Cover path used by cards (thumbnailPath, cover path, or the standard thumb).
    public static string CardCoverPath(NhGallery g) =>
        g.ThumbnailPath ?? g.Images?.Cover?.Path ?? $"galleries/{g.MediaId}/thumb.webp";

    /// Detail-page cover cache key.
    public static string DetailCoverKey(NhGallery g) =>
        !string.IsNullOrEmpty(g.ThumbnailPath) ? SafeCDNURL("t", g.ThumbnailPath)
            : CoverURL(g.MediaId, g.Images?.Cover?.Ext ?? "jpg", g.Images?.Cover?.Path);

    /// Cache key of a page thumbnail (1-based page).
    public static string ThumbCacheKey(string mediaId, int page) =>
        string.IsNullOrEmpty(mediaId) ? $"nhthumb://invalid/{page}" : $"nhthumb://{Uri.EscapeDataString(mediaId)}/{page}";

    public static string GalleryPageURL(int id) => $"https://nhentai.net/g/{id}/";

    // MARK: search / gallery

    public static string SearchURL(string query, int page, string? sort, out string? clientFilter)
    {
        clientFilter = null;
        var trimmed = query.Trim();
        string url;
        if (trimmed.Length == 0 && string.IsNullOrEmpty(sort))
            url = $"{BaseUrl}/api/v2/galleries?page={page}";
        else if (trimmed.Length > 0)
        {
            var q = trimmed;
            if (!q.Contains(':') && !q.StartsWith('"'))
            {
                q = "\"" + q + "\"";
                clientFilter = trimmed.ToLowerInvariant();
            }
            url = $"{BaseUrl}/api/v2/search?query={Uri.EscapeDataString(q)}&page={page}";
        }
        else
            // /api/v2/galleries ignores sort=popular and a bare `query=` too; `query=""` honours it
            url = $"{BaseUrl}/api/v2/search?query=%22%22&page={page}";
        if (!string.IsNullOrEmpty(sort)) url += $"&sort={sort}";
        return url;
    }

    public static async Task<NhSearchResult> SearchAsync(string query, int page = 1, string? sort = null, CancellationToken ct = default)
    {
        var url = SearchURL(query, page, sort, out var clientFilter);
        var body = await NhentaiWebBridge.Shared.FetchAsync(url, ct: ct);
        NhSearchResult result;
        try { result = await Task.Run(() => NhSearchResult.Parse(body), ct); }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            Log("nhentai", $"search decode error: {e.Message}");
            throw new NhentaiException("nhentai: couldn't read the search results");
        }
        if (clientFilter is null) return result;
        var filtered = result.Result.Where(g =>
            (g.Title.English?.ToLowerInvariant().Contains(clientFilter) ?? false) ||
            (g.Title.Japanese?.ToLowerInvariant().Contains(clientFilter) ?? false) ||
            (g.Title.Pretty?.ToLowerInvariant().Contains(clientFilter) ?? false)).ToList();
        return new NhSearchResult(filtered, result.NumPages, result.PerPage, null);
    }

    public static async Task<NhGallery> FetchGalleryAsync(int id, CancellationToken ct = default)
    {
        var body = await NhentaiWebBridge.Shared.FetchAsync($"{BaseUrl}/api/v2/galleries/{id}", ct: ct);
        var g = await Task.Run(() => NhGallery.FromJson(JsonNode.Parse(body)), ct);
        if (g is null || g.Id <= 0) throw new NhentaiException($"nhentai: gallery {id} not found");
        AIContentFilter.Learn(g);
        ExcludedTags.Learn(g);
        return g;
    }

    // MARK: account

    /// One page of GET /api/v2/favorites (list items).
    public static async Task<NhSearchResult> FetchFavoritesPageAsync(int page, CancellationToken ct = default)
    {
        var body = await NhentaiWebBridge.Shared.FetchAuthenticatedAsync($"{BaseUrl}/api/v2/favorites?page={page}", ct);
        return NhSearchResult.Parse(body);
    }

    /// Add / remove through the API. True when the server confirms the new state.
    public static async Task<bool> SetFavoriteAsync(int id, bool favorited)
    {
        var url = $"{BaseUrl}/api/v2/galleries/{id}/favorite";
        try
        {
            var body = await NhentaiWebBridge.Shared.SendAuthenticatedAsync(url, favorited ? "POST" : "DELETE");
            bool? state = null;
            try
            {
                if (JsonNode.Parse(body) is JsonObject o && o["favorited"] is JsonValue v && v.TryGetValue<bool>(out var b)) state = b;
            }
            catch { }
            Log("nhFav", $"API {(favorited ? "favorite" : "unfavorite")} id={id}: favorited={(state?.ToString() ?? "?")}");
            return state is null || state == favorited;
        }
        catch (Exception e)
        {
            Log("nhFav", $"API {(favorited ? "favorite" : "unfavorite")} id={id} failed: {e.Message}");
            return false;
        }
    }

    /// Add a favorite: API first, then the page-click fallback (a toggle; only used for "add").
    public static async Task<bool> AddFavoriteAsync(int id)
    {
        if (await SetFavoriteAsync(id, true)) return true;
        bool result;
        try { result = await ToggleFavoriteViaPageAsync(id); }
        catch (Exception e) { Log("nhentai", $"page favorite failed: {e.Message}"); result = false; }
        Log("nhentai", $"toggleFavorite id={id} result={result} (page fallback)");
        return result;
    }

    private const string FavButtonCheckJs =
        "return String(!!document.querySelector('#favorite') || !!document.querySelector('button:has(i.fa-heart)'));";

    private const string FavClickJs = """
        const btn = document.querySelector('#favorite') || document.querySelector('button:has(i.fa-heart)');
        if (!btn) return JSON.stringify({success: false, method: 'none'});

        const isDisabled = btn.classList.contains('btn-disabled') || btn.disabled;
        const text = btn.textContent?.trim()?.substring(0, 60) || '';

        btn.click();
        await new Promise(r => setTimeout(r, 2000));

        return JSON.stringify({
            success: !isDisabled,
            method: isDisabled ? 'disabled' : 'click',
            buttonText: text
        });
        """;

    /// Load the gallery page in a hidden WebView2 and click its favorite button.
    public static Task<bool> ToggleFavoriteViaPageAsync(int id) => NhWebEnvironment.OnUiAsync(async () =>
    {
        using var page = await NhHeadlessPage.CreateAsync(375, 812);
        var loaded = false;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var title = await page.LoadAsync(GalleryPageURL(id), TimeSpan.FromSeconds(15));
            if (title is not null && title.Contains("429"))
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt * 5));
                continue;
            }
            loaded = true;
            break;
        }
        if (!loaded) return false;
        for (var i = 0; i < 24; i++)
        {
            if (await page.EvaluateAsync(FavButtonCheckJs, [], []) == "true") break;
            await Task.Delay(500);
        }
        var json = await page.EvaluateAsync(FavClickJs, [], []);
        if (json is null) return false;
        using var doc = JsonDocument.Parse(json);
        var ok = doc.RootElement.TryGetProperty("success", out var s) && s.GetBoolean();
        var method = doc.RootElement.TryGetProperty("method", out var m) ? m.GetString() : "";
        Log("nhFav", $"page click id={id}: method={method} success={ok}");
        return ok;
    });

    /// GET /api/v2/tags/ids?ids=... (max 100 ids).
    public static async Task<List<NhTag>> FetchTagsAsync(IEnumerable<int> ids, CancellationToken ct = default)
    {
        var list = ids.Take(100).ToList();
        if (list.Count == 0) return [];
        var body = await NhentaiWebBridge.Shared.FetchAsync($"{BaseUrl}/api/v2/tags/ids?ids={string.Join(",", list)}", ct: ct);
        return (JsonNode.Parse(body) as JsonArray)?.OfType<JsonObject>().Select(NhTag.FromJson).OfType<NhTag>().ToList() ?? [];
    }

    // MARK: images

    private static readonly ConcurrentDictionary<int, string> CdnHostCache = new();

    /// Full page image (1-based page) with CDN fallbacks and progress.
    public static async Task<byte[]> FetchPageImageAsync(int galleryId, string mediaId, int page, string ext, string? path,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (path is not null)
        {
            foreach (var host in ImageHosts)
            {
                var r = await FetchRawAsync(Cdn, SafeCDNURL(host, path), progress, ct);
                if (Ok(r)) return r!.Value.Data;
            }
        }
        var std = $"galleries/{mediaId}/{page}.{ext}";
        if (CdnHostCache.TryGetValue(galleryId, out var cached))
        {
            var r = await FetchRawAsync(Cdn, SafeCDNURL(cached, std), progress, ct);
            if (Ok(r)) return r!.Value.Data;
        }
        for (var i = 0; i < ImageHosts.Length; i++)
        {
            if (i > 0) await Task.Delay(300, ct);
            var host = ImageHosts[i];
            var r = await FetchRawAsync(Cdn, SafeCDNURL(host, std), progress, ct);
            if (Ok(r))
            {
                CdnHostCache[galleryId] = host;
                return r!.Value.Data;
            }
            if (i == 0 && r is { } fail)
                Log("nhentai", $"page {page} on {host}: status={fail.Status} body={NhentaiWebBridge.Utf8Preview(fail.Data)}");
        }
        throw new NhentaiException($"nhentai: page {page} could not be loaded from any CDN");
    }

    /// Ordered candidate URLs for a page (downloads).
    public static List<string> CandidateImageURLs(int galleryId, string mediaId, int page, string ext, string? path = null)
    {
        var list = new List<string>();
        if (path is not null) list.AddRange(ImageHosts.Select(h => SafeCDNURL(h, path)));
        var std = $"galleries/{mediaId}/{page}.{ext}";
        if (CdnHostCache.TryGetValue(galleryId, out var cached)) list.Add(SafeCDNURL(cached, std));
        list.AddRange(ImageHosts.Select(h => SafeCDNURL(h, std)));
        return list.Distinct().ToList();
    }

    /// Reader thumbnail (1-based page): thumbPath on t, t1..t5, then the standard thumb path.
    public static async Task<byte[]> FetchReaderThumbAsync(int galleryId, string mediaId, int page, string ext, string? thumbPath, CancellationToken ct = default)
    {
        string[] hosts = ["t", "t1", "t2", "t3", "t4", "t5"];
        if (thumbPath is not null)
        {
            var p = StripDoubleExt(thumbPath);
            foreach (var h in hosts)
            {
                var r = await FetchRawAsync(Cdn, SafeCDNURL(h, p), null, ct);
                if (Ok(r)) return r!.Value.Data;
            }
        }
        var std = $"galleries/{mediaId}/{page}t.{ext}";
        foreach (var h in hosts)
        {
            var r = await FetchRawAsync(Cdn, SafeCDNURL(h, std), null, ct);
            if (Ok(r)) return r!.Value.Data;
        }
        throw new NhentaiException($"nhentai: thumbnail {page} not found");
    }

    /// Detail-grid thumbnail (1-based page).
    public static Task<byte[]> FetchThumbImageAsync(string mediaId, int page, string ext, string? path, CancellationToken ct = default) =>
        FetchLightWithFallback(path, mediaId, e => $"galleries/{mediaId}/{page}t.{e}", ext, ct);

    /// Cover (cards and detail page).
    public static Task<byte[]> FetchCoverImageAsync(int galleryId, string mediaId, string ext, string? path, CancellationToken ct = default) =>
        FetchLightWithFallback(path, mediaId, e => $"galleries/{mediaId}/cover.{e}", ext, ct);

    private static async Task<byte[]> FetchLightWithFallback(string? path, string mediaId, Func<string, string> stdPath, string ext, CancellationToken ct)
    {
        if (path is not null)
        {
            var p = StripDoubleExt(path);
            foreach (var h in ThumbHosts)
            {
                var r = await FetchRawAsync(Light, SafeCDNURL(h, p), null, ct);
                if (Ok(r)) return r!.Value.Data;
            }
        }
        if (string.IsNullOrEmpty(mediaId)) throw new NhentaiException("nhentai: no media id");
        var exts = new List<string> { ext };
        exts.AddRange(new[] { "jpg", "webp", "png" }.Where(e => e != ext));
        foreach (var e in exts)
        {
            var r = await FetchRawAsync(Light, SafeCDNURL("t", stdPath(e)), null, ct);
            if (Ok(r)) return r!.Value.Data;
        }
        throw new NhentaiException("nhentai: image not found");
    }

    private static string StripDoubleExt(string p)
    {
        foreach (var e in new[] { "webp", "jpg", "png", "gif" })
            if (p.EndsWith($".{e}.{e}", StringComparison.OrdinalIgnoreCase)) return p[..^(e.Length + 1)];
        return p;
    }

    /// Card cover through ImageCache (key = CardCoverURL).
    public static Task<byte[]?> LoadCardCoverAsync(NhGallery g, CancellationToken ct = default)
    {
        if (CardCoverURL(g) is not { } key) return Task.FromResult<byte[]?>(null);
        return ImageCache.Shared.Get(key, async c =>
            await FetchCoverImageAsync(g.Id, g.MediaId, g.Images?.Cover?.Ext ?? "jpg", CardCoverPath(g), c), ct);
    }

    /// Detail-grid thumbnail through ImageCache (key nhthumb://mediaId/page). 0-based index.
    public static Task<byte[]?> LoadGridThumbAsync(NhGallery g, int index, CancellationToken ct = default)
    {
        var page = g.Images?.Pages is { } pages && index < pages.Count ? pages[index] : null;
        return ImageCache.Shared.Get(ThumbCacheKey(g.MediaId, index + 1), async c =>
            await FetchThumbImageAsync(g.MediaId, index + 1, page?.Ext ?? "jpg", page?.ThumbPath, c), ct);
    }

    // MARK: misc

    /// Query for the deleted-gallery recovery search: no [..]/(..) groups, cut at '|', trimmed.
    public static string BuildSearchQuery(string title)
    {
        var s = BracketRx().Replace(title, "");
        s = ParenRx().Replace(s, "");
        var bar = s.IndexOf('|');
        if (bar >= 0) s = s[..bar];
        return s.Trim();
    }

    [GeneratedRegex(@"\[[^\]]*\]")] private static partial Regex BracketRx();
    [GeneratedRegex(@"\([^)]*\)")] private static partial Regex ParenRx();
}
