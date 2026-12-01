using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CortEX.Services.EHentai;

/// E-Hentai / ExHentai HTTP client (iOS EhClient). Cookies are never stored by the handler; every request
/// carries one manual `Cookie:` header. All methods are thread-safe and parse off the UI thread.
public static class EhClient
{
    public const string UserAgent =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1";
    public const string WebUserAgent =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1";

    private static readonly HttpClient Main = new(new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.All,
    }) { Timeout = TimeSpan.FromSeconds(30) };

    /// Full images: no total timeout (large files on slow H@H nodes); idle stalls are caught by the reader.
    private static readonly HttpClient Images = new(new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.All,
        MaxConnectionsPerServer = 20,
    }) { Timeout = TimeSpan.FromSeconds(120) };

    private static readonly HttpClient Thumbs = new(new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.All,
        MaxConnectionsPerServer = EhSafety.IsEnabled ? 6 : 20,
    }) { Timeout = TimeSpan.FromSeconds(10) };

    /// api.e-hentai.org gdata: no UA, no cookies.
    private static readonly HttpClient Api = new() { Timeout = TimeSpan.FromSeconds(30) };

    static EhClient()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static void Log(string msg) => LogManager.Shared.Log("EhClient", msg);

    /// Cookies only go to E-H's own hosts (iOS also sent them to H@H image nodes; not needed there).
    private static bool IsEhDomain(Uri u) =>
        u.Host.EndsWith("e-hentai.org", StringComparison.OrdinalIgnoreCase)
        || u.Host.EndsWith("exhentai.org", StringComparison.OrdinalIgnoreCase);

    private static HttpRequestMessage Request(HttpMethod method, Uri url, EhHost host, bool forImageFetch = false)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        if (IsEhDomain(url)) req.Headers.TryAddWithoutValidation("Cookie", EhCredentials.BuildCookieHeader(host, forImageFetch));
        return req;
    }

    private static Uri ParseUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http")
            ? u : throw new EhException(EhErrorKind.InvalidUrl);

    // MARK: f_search encoding

    /// Swift `addingPercentEncoding(.urlQueryAllowed)` minus `&`, `+` and `#` (quirk 4 fixed: those broke the query).
    public static string EncodeQuery(string s)
    {
        const string allowed = "!$'()*,-./:;=?@_~";
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            var c = (char)b;
            if (b < 128 && (char.IsAsciiLetterOrDigit(c) || allowed.Contains(c))) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    // MARK: core HTML

    public static async Task<string> FetchHtml(string url, EhHost host, CancellationToken ct = default)
    {
        try
        {
            return await FetchHtmlOnce(url, host, ct).ConfigureAwait(false);
        }
        catch (EhException e) when (e.Kind == EhErrorKind.NotLoggedIn && host == EhHost.ExHentai)
        {
            if (!await IgneousRefresher.Refresh(ct).ConfigureAwait(false)) throw;
            return await FetchHtmlOnce(url, host, ct).ConfigureAwait(false);
        }
    }

    private static async Task<string> FetchHtmlOnce(string url, EhHost host, CancellationToken ct)
    {
        var uri = ParseUrl(url);
        using var req = Request(HttpMethod.Get, uri, host);
        using var res = await Main.SendAsync(req, ct).ConfigureAwait(false);
        var status = (int)res.StatusCode;
        var ctype = res.Content.Headers.ContentType?.MediaType ?? "";
        if (host == EhHost.ExHentai)
        {
            if (ctype.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new EhException(EhErrorKind.NotLoggedIn);
            if (status is 302 or 403) throw new EhException(EhErrorKind.NotLoggedIn);
        }
        var bytes = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (status is 503 or 429)
        {
            var remaining = EhHtmlParser.ExtractBanRemaining(Decode(bytes) ?? "")
                            ?? await FetchBanRemaining(host, ct).ConfigureAwait(false);
            Log($"banned status={status}");
            throw new EhException(EhErrorKind.Banned, remaining);
        }
        var body = Decode(bytes) ?? throw new EhException(EhErrorKind.ParseFailed);
        if (host == EhHost.ExHentai && body.Trim().Length == 0) throw new EhException(EhErrorKind.NotLoggedIn);
        if (body.Contains("The ban expires in") || body.Contains("temporarily banned"))
            throw new EhException(EhErrorKind.Banned, EhHtmlParser.ExtractBanRemaining(body));
        if (body.Contains("This gallery has been removed") || body.Contains("Gallery not found"))
            throw new EhException(EhErrorKind.GalleryRemoved);
        if (status is < 200 or > 299) throw new EhException(EhErrorKind.ParseFailed);
        return body;
    }

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    private static string? Decode(byte[] bytes)
    {
        try { return StrictUtf8.GetString(bytes); } catch { }
        try { return Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes); } catch { }
        try { return Encoding.ASCII.GetString(bytes); } catch { return null; }
    }

    private static async Task<string?> FetchBanRemaining(EhHost host, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var req = Request(HttpMethod.Get, new Uri(host.BaseUrl() + "/"), host);
            using var res = await Main.SendAsync(req, cts.Token).ConfigureAwait(false);
            return EhHtmlParser.ExtractBanRemaining(await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
        }
        catch { return null; }
    }

    // MARK: lists

    public static string ListUrl(EhHost host, string? query, int? categoryFilter, int? minRating)
    {
        var items = new List<string>();
        if (!string.IsNullOrEmpty(query)) items.Add("f_search=" + EncodeQuery(query));
        if (categoryFilter is { } cf) items.Add($"f_cats={cf}");
        if (minRating is >= 2 and <= 5) { items.Add("f_sr=on"); items.Add($"f_srdd={minRating}"); }
        return host.BaseUrl() + "/" + (items.Count > 0 ? "?" + string.Join("&", items) : "");
    }

    public static Task<(List<EhGallery> Galleries, EhPageNumber Page)> FetchGalleryList(
        EhHost host, string? query, int? categoryFilter, int? minRating, CancellationToken ct = default) =>
        FetchListWithFallback(ListUrl(host, query, categoryFilter, minRating), host, ct);

    public static Task<(List<EhGallery> Galleries, EhPageNumber Page)> FetchByUrl(string url, EhHost host, CancellationToken ct = default) =>
        FetchListWithFallback(url, host, ct);

    private static async Task<(List<EhGallery>, EhPageNumber)> FetchListWithFallback(string url, EhHost host, CancellationToken ct)
    {
        if (host == EhHost.ExHentai)
        {
            try
            {
                var html = await FetchHtml(url, host, ct).ConfigureAwait(false);
                var list = EhHtmlParser.ParseGalleryList(html);
                if (list.Count > 0) return (list, EhHtmlParser.ParsePageNumber(html));
                Log("exhentai returned 0 galleries → e-hentai fallback");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { Log($"exhentai list failed ({e.Message}) → e-hentai fallback"); }
            url = url.Replace("exhentai.org", "e-hentai.org");
            host = EhHost.EHentai;
        }
        var h = await FetchHtml(url, host, ct).ConfigureAwait(false);
        return (EhHtmlParser.ParseGalleryList(h), EhHtmlParser.ParsePageNumber(h));
    }

    /// favcat < 0 = all.
    public static async Task<(List<EhGallery> Galleries, EhPageNumber Page)> FetchFavorites(
        EhHost host, int favcat = -1, int page = 0, CancellationToken ct = default)
    {
        var url = $"{host.BaseUrl()}/favorites.php?favcat={(favcat < 0 ? "all" : favcat.ToString())}" + (page > 0 ? $"&page={page}" : "");
        var html = await FetchHtml(url, host, ct).ConfigureAwait(false);
        return (EhHtmlParser.ParseGalleryList(html), EhHtmlParser.ParsePageNumber(html));
    }

    public static async Task<(List<EhGallery> Galleries, EhPageNumber Page)> FetchFavoritesByUrl(string url, EhHost host, CancellationToken ct = default)
    {
        var html = await FetchHtml(url, host, ct).ConfigureAwait(false);
        return (EhHtmlParser.ParseGalleryList(html), EhHtmlParser.ParsePageNumber(html));
    }

    // MARK: detail

    /// Detail page with all comments. Also returns page 0's /s/ URLs and thumbnails (same gdt block).
    public static async Task<(EhGalleryDetail Detail, List<string> PageUrls, List<EhThumbnailInfo> Thumbs)> FetchGalleryDetail(
        EhGallery gallery, EhHost host, CancellationToken ct = default)
    {
        var html = await FetchHtml($"{host.BaseUrl()}/g/{gallery.Gid}/{gallery.Token}/?hc=1", host, ct).ConfigureAwait(false);
        var detail = EhHtmlParser.ParseGalleryDetail(html, gallery);
        return (detail, EhHtmlParser.ParseImagePageURLs(html), EhHtmlParser.ParseThumbnailInfos(html));
    }

    /// One gallery page (0-based): its /s/ page URLs and thumbnail sprites (one request for both).
    public static async Task<(List<string> PageUrls, List<EhThumbnailInfo> Thumbs)> FetchGalleryPage(
        EhGallery gallery, EhHost host, int page, CancellationToken ct = default)
    {
        var url = $"{host.BaseUrl()}/g/{gallery.Gid}/{gallery.Token}/" + (page > 0 ? $"?p={page}" : "");
        var html = await FetchHtml(url, host, ct).ConfigureAwait(false);
        return (EhHtmlParser.ParseImagePageURLs(html), EhHtmlParser.ParseThumbnailInfos(html));
    }

    // MARK: image pages

    /// Full image URL from an /s/ page (iOS fetchImageURL: no ban/sad-panda logic).
    public static async Task<string> FetchImageUrl(string pageUrl, CancellationToken ct = default)
    {
        var html = await FetchImagePageHtml(pageUrl, ct).ConfigureAwait(false);
        return EhHtmlParser.ParseFullImageURL(html) ?? throw new EhException(EhErrorKind.ParseFailed);
    }

    private static async Task<string> FetchImagePageHtml(string pageUrl, CancellationToken ct)
    {
        var uri = ParseUrl(pageUrl);
        using var req = Request(HttpMethod.Get, uri, EhHostExtensions.FromUrl(pageUrl), forImageFetch: true);
        using var res = await Main.SendAsync(req, ct).ConfigureAwait(false);
        if (res.StatusCode != HttpStatusCode.OK) throw new EhException(EhErrorKind.ParseFailed);
        var bytes = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var html = Decode(bytes);
        if (string.IsNullOrEmpty(html)) throw new EhException(EhErrorKind.ParseFailed);
        if (html.Length < 2000 && (html.Contains("temporarily banned") || html.Contains("The ban expires in")))
            throw new EhException(EhErrorKind.Banned, EhHtmlParser.ExtractBanRemaining(html)); // quirk 10: small fix
        return html;
    }

    /// Image URL from another mirror: load the page (with retries), follow its `nl` token.
    public static async Task<string> FetchImageUrlWithMirror(string pageUrl, CancellationToken ct = default)
    {
        var host = EhHostExtensions.FromUrl(pageUrl);
        var html = await FetchHtmlWithRetry(pageUrl, host, ct).ConfigureAwait(false);
        if (EhHtmlParser.ParseNLToken(html) is { } nl)
        {
            try
            {
                var mirrorUrl = pageUrl + (pageUrl.Contains('?') ? "&" : "?") + "nl=" + nl;
                var mirror = await FetchHtmlWithRetry(mirrorUrl, host, ct).ConfigureAwait(false);
                if (EhHtmlParser.ParseFullImageURL(mirror) is { } u) return u;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { Log($"mirror page failed: {e.Message}"); }
        }
        return EhHtmlParser.ParseFullImageURL(html) ?? throw new EhException(EhErrorKind.ParseFailed);
    }

    /// iOS fetchHTMLViaBGOrFallback (foreground part): 3 retries, 500/1000/2000 ms backoff; ban / removed /
    /// invalid URL are rethrown immediately.
    public static async Task<string> FetchHtmlWithRetry(string url, EhHost host, CancellationToken ct = default)
    {
        Exception? last = null;
        for (var attempt = 0; attempt <= 3; attempt++)
        {
            if (attempt > 0) await Task.Delay(500 * (1 << (attempt - 1)), ct).ConfigureAwait(false);
            try { return await FetchHtml(url, host, ct).ConfigureAwait(false); }
            catch (EhException e) when (e.Kind is EhErrorKind.Banned or EhErrorKind.GalleryRemoved or EhErrorKind.InvalidUrl) { throw; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { last = e; }
        }
        throw last ?? new EhException(EhErrorKind.ParseFailed);
    }

    /// Image bytes (original quality: no uh/iir). progress: 0..1, reported every ≥2 %.
    public static async Task<byte[]> FetchImageData(string imageUrl, EhHost host, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var uri = ParseUrl(imageUrl);
        using var req = Request(HttpMethod.Get, uri, host, forImageFetch: true);
        using var res = await Images.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (res.StatusCode != HttpStatusCode.OK)
        {
            if ((int)res.StatusCode == 509) Log("image 509 (bandwidth exceeded)");
            throw new EhException(EhErrorKind.ParseFailed);
        }
        var total = res.Content.Headers.ContentLength ?? 0;
        await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = total > 0 ? new MemoryStream((int)Math.Min(total, int.MaxValue)) : new MemoryStream();
        var buf = new byte[81920];
        double lastReported = 0;
        int n;
        while ((n = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            ms.Write(buf, 0, n);
            if (progress is not null && total > 0)
            {
                var f = Math.Min(1.0, (double)ms.Length / total);
                if (f >= 1.0 || f - lastReported >= 0.02) { lastReported = f; progress.Report(f); }
            }
        }
        if (ms.Length == 0) throw new EhException(EhErrorKind.ParseFailed);
        var ctype = res.Content.Headers.ContentType?.MediaType ?? "";
        if (ctype.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            var head = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)Math.Min(ms.Length, 2000));
            if (head.Contains("temporarily banned") || head.Contains("ban expires"))
                throw new EhException(EhErrorKind.Banned, EhHtmlParser.ExtractBanRemaining(head));
            throw new EhException(EhErrorKind.ParseFailed);
        }
        return ms.ToArray();
    }

    /// True for the 509 "bandwidth exceeded" placeholder image.
    public static bool Is509Image(string url, byte[] data) =>
        url.EndsWith("/509.gif", StringComparison.OrdinalIgnoreCase) || url.EndsWith("/509s.gif", StringComparison.OrdinalIgnoreCase)
        || (data.Length < 5000 && data.Length >= 4 && data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8');

    // MARK: thumbnails

    /// Covers / sprites (fast client, ban detection).
    public static async Task<byte[]> FetchThumbData(string url, EhHost host, CancellationToken ct = default)
    {
        var uri = ParseUrl(url);
        using var req = Request(HttpMethod.Get, uri, host);
        using var res = await Thumbs.SendAsync(req, ct).ConfigureAwait(false);
        var data = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var status = (int)res.StatusCode;
        var ctype = (res.Content.Headers.ContentType?.MediaType ?? "").ToLowerInvariant();
        if (status is < 200 or > 299 || ctype.StartsWith("text/html"))
        {
            var text = Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 2000));
            if (text.Contains("The ban expires in") || text.Contains("temporarily banned"))
                throw new EhException(EhErrorKind.Banned, EhHtmlParser.ExtractBanRemaining(text));
            throw new EhException(EhErrorKind.ParseFailed);
        }
        if (data.Length == 0) throw new EhException(EhErrorKind.ParseFailed);
        return data;
    }

    // MARK: favorites

    public static Task AddFavorite(EhGallery g, EhHost host, int category = 0, CancellationToken ct = default) =>
        PostFavorite(g, host, $"favcat={category}&favnote=&apply=Add+to+Favorites&update=1", ct);

    public static Task RemoveFavorite(EhGallery g, EhHost host, CancellationToken ct = default) =>
        PostFavorite(g, host, "favcat=favdel&favnote=&apply=Apply+Changes&update=1", ct);

    private static async Task PostFavorite(EhGallery g, EhHost host, string body, CancellationToken ct)
    {
        var url = new Uri($"{host.BaseUrl()}/gallerypopups.php?gid={g.Gid}&t={g.Token}&act=addfav");
        using var req = Request(HttpMethod.Post, url, host);
        req.Content = new StringContent(body, Encoding.UTF8);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        using var res = await Main.SendAsync(req, ct).ConfigureAwait(false);
        Log($"favorite POST gid={g.Gid} status={(int)res.StatusCode}");
        // quirk 8 (partly fixed): a non-2xx answer is a failure
        if (!res.IsSuccessStatusCode) throw new EhException(EhErrorKind.ParseFailed);
    }

    // MARK: api.php gdata

    /// gid → tags ("namespace:tag"), 25 per request, 500 ms apart. Failed chunks are skipped.
    public static async Task<Dictionary<long, List<string>>> FetchGalleryTags(IEnumerable<(long Gid, string Token)> galleries, CancellationToken ct = default)
    {
        var result = new Dictionary<long, List<string>>();
        var list = galleries.GroupBy(g => g.Gid).Select(g => g.First()).ToList();
        for (var i = 0; i < list.Count; i += 25)
        {
            ct.ThrowIfCancellationRequested();
            var chunk = list.Skip(i).Take(25).ToList();
            try
            {
                var body = new JsonObject
                {
                    ["method"] = "gdata",
                    ["gidlist"] = new JsonArray(chunk.Select(c => (JsonNode)new JsonArray(c.Gid, c.Token)).ToArray()),
                    ["namespace"] = 1,
                };
                using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using var res = await Api.PostAsync("https://api.e-hentai.org/api.php", content, ct).ConfigureAwait(false);
                var json = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                if (json?["gmetadata"] is JsonArray arr)
                    foreach (var e in arr)
                    {
                        if (e is not JsonObject o || o.ContainsKey("error")) continue;
                        long gid;
                        try { gid = o["gid"]!.GetValueKind() == JsonValueKind.String ? long.Parse(o["gid"]!.GetValue<string>()) : o["gid"]!.GetValue<long>(); }
                        catch { continue; }
                        result[gid] = (o["tags"] as JsonArray)?.Select(t => t?.GetValue<string>() ?? "").Where(t => t.Length > 0).ToList() ?? [];
                    }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { Log($"gdata chunk failed: {e.Message}"); }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        return result;
    }

    /// home.php text (download quota logging), or null.
    public static async Task<string?> GetHomePage(EhHost host, CancellationToken ct = default)
    {
        try
        {
            using var req = Request(HttpMethod.Get, new Uri(host.BaseUrl() + "/home.php"), host);
            using var res = await Main.SendAsync(req, ct).ConfigureAwait(false);
            return await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch { return null; }
    }
}

/// igneous auto-refresh (single flight; a success is reused for 30 s).
public static class IgneousRefresher
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DateTime _lastSuccess = DateTime.MinValue;

    public static async Task<bool> Refresh(CancellationToken ct = default)
    {
        if (DateTime.UtcNow - _lastSuccess < TimeSpan.FromSeconds(30)) return true;
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (DateTime.UtcNow - _lastSuccess < TimeSpan.FromSeconds(30)) return true;
            var ok = await Perform(ct).ConfigureAwait(false);
            if (ok) _lastSuccess = DateTime.UtcNow;
            return ok;
        }
        finally { Gate.Release(); }
    }

    private static async Task<bool> Perform(CancellationToken ct)
    {
        var member = EhCredentials.MemberId;
        var hash = EhCredentials.PassHash;
        if (string.IsNullOrEmpty(member) || string.IsNullOrEmpty(hash)) return false;
        var jar = new CookieContainer();
        foreach (var domain in new[] { ".e-hentai.org", ".exhentai.org" })
        {
            jar.Add(new Cookie("ipb_member_id", member, "/", domain) { Secure = true });
            jar.Add(new Cookie("ipb_pass_hash", hash, "/", domain) { Secure = true });
        }
        using var client = new HttpClient(new SocketsHttpHandler { UseCookies = true, CookieContainer = jar }) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", EhClient.UserAgent);
        foreach (var u in new[] { "https://e-hentai.org/", "https://exhentai.org/" })
        {
            try { using var _ = await client.GetAsync(u, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        var ig = jar.GetCookies(new Uri("https://exhentai.org/"))["igneous"]?.Value;
        if (string.IsNullOrEmpty(ig) || ig == "mystery")
        {
            LogManager.Shared.Log("EhClient", "igneous refresh: not issued");
            return false;
        }
        EhCredentials.SaveIgneous(ig);
        return true;
    }
}
