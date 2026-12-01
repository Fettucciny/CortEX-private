using CortEX.Services.AppShell;
using CortEX.Services.EHentai;
using CortEX.Services.Library;
using CortEX.Services.Nhentai;

namespace CortEX.Services.Downloads;

public sealed partial class DownloadManager
{
    /// Shared state of one gallery's transfer phase (forward pass, backward worker, second pass).
    private sealed class TransferState
    {
        public readonly object Gate = new();
        public readonly HashSet<int> Downloaded = [];
        public readonly HashSet<int> Claimed = [];
        public readonly List<(int Index, string? PageUrl)> Failed = [];
        public required Dictionary<int, string> Urls { get; init; }
        public int Total { get; init; }
        public volatile bool BackwardCancelled;

        public bool IsDone(int i) { lock (Gate) return Downloaded.Contains(i); }
        public int Count { get { lock (Gate) return Downloaded.Count; } }
        public bool Add(int i) { lock (Gate) return Downloaded.Add(i); }
        public bool TryClaim(int i) { lock (Gate) return !Downloaded.Contains(i) && Claimed.Add(i); }
        public void Fail(int i) { lock (Gate) { if (!Failed.Any(f => f.Index == i)) Failed.Add((i, Urls.GetValueOrDefault(i))); } }
        public string? Url(int i) { lock (Gate) return Urls.GetValueOrDefault(i); }
    }

    private static Dictionary<string, string> EhImageHeaders(string url, EhHost host)
    {
        var h = new Dictionary<string, string>
        {
            ["Referer"] = host == EhHost.ExHentai ? "https://exhentai.org/" : "https://e-hentai.org/",
            ["User-Agent"] = EhClient.UserAgent,
        };
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) &&
            (u.Host.EndsWith("e-hentai.org", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith("exhentai.org", StringComparison.OrdinalIgnoreCase)))
            h["Cookie"] = EhCredentials.BuildCookieHeader(host, forImageFetch: true);
        return h;
    }

    private static Dictionary<string, string> NhImageHeaders(string url)
    {
        var h = new Dictionary<string, string>
        {
            ["Referer"] = "https://nhentai.net/",
            ["User-Agent"] = NhWebEnvironment.UserAgent,
        };
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.EndsWith("nhentai.net", StringComparison.OrdinalIgnoreCase)
            && NhentaiWebBridge.CookieHeader is { Length: > 0 } c)
            h["Cookie"] = c;
        return h;
    }

    private static async Task Sleep(TimeSpan t, CancellationToken ct)
    {
        try { await Task.Delay(t, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
    }

    // MARK: E-Hentai (spec 3.4)

    private async Task PerformDownload(long gid, string token, string title, string? coverUrl, int pageCount, string galleryUrl, EhHost host)
    {
        var ct = TokenFor(gid);
        T.ClearRateLimit(gid);
        InitializeBytesCounter(gid);
        var dir = EnsureDir(gid);
        var meta = Get(gid) ?? new DownloadedGallery
        {
            Gid = gid, Token = token, Title = title, CoverFileName = "cover.jpg", PageCount = pageCount,
            DownloadDate = DateTimeOffset.UtcNow, Source = host == EhHost.EHentai ? "ehentai" : null,
        };
        if (pageCount <= 0) pageCount = meta.PageCount;

        // cover
        var coverPath = Path.Combine(dir, "cover.jpg");
        if (coverUrl is not null && !File.Exists(coverPath))
        {
            try
            {
                var data = await EhClient.FetchThumbData(coverUrl, host, ct).ConfigureAwait(false);
                await File.WriteAllBytesAsync(coverPath, data, ct).ConfigureAwait(false);
            }
            catch (EhException e) when (e.Kind == EhErrorKind.Banned) { T.TripRateLimit(gid); }
            catch { }
        }
        if (string.IsNullOrEmpty(token)) { RemoveActive(gid); return; }

        Dictionary<int, string> urls;
        try { await _urlResolve.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { Log($"cancelled while waiting gid={gid}"); RemoveActive(gid); return; }
        try
        {
            if (Cancelled(gid)) { RemoveActive(gid); return; }
            urls = await ResolvePageUrls(gid, pageCount, galleryUrl, host, meta, ct).ConfigureAwait(false);
            if (Cancelled(gid)) { RemoveActive(gid); return; }
            var diskAll = pageCount > 0 && Enumerable.Range(0, pageCount).All(i => File.Exists(PagePath(gid, i)));
            if (urls.Count == 0 && !diskAll && host == EhHost.ExHentai && !T.IsRateLimited(gid))
            {
                Log($"exhentai gave no page URLs gid={gid} → e-hentai fallback");
                urls = await ResolveFallback(gid, pageCount, galleryUrl.Replace("exhentai.org", "e-hentai.org"), ct).ConfigureAwait(false);
            }
            if (urls.Count == 0 && !diskAll)
            {
                Log($"ABORT gid={gid}: no page URLs");
                RemoveActive(gid);
                return;
            }
        }
        finally { _urlResolve.Release(); }

        // prepare transfer
        var totalPages = pageCount > 0 ? pageCount : (urls.Count > 0 ? urls.Keys.Max() + 1 : 0);
        meta = Get(gid) ?? meta;
        meta.PageCount = totalPages;
        SaveMeta(meta);
        var st = new TransferState { Urls = urls, Total = totalPages };
        foreach (var p in meta.DownloadedPages) st.Downloaded.Add(p);
        UpdateProgress(gid, st.Count, totalPages);

        if (!SafetyMode.IsEnabledSnapshot && !EcoMode.IsEnabled)
            _ = Task.Run(() => PerformBackwardDownload(gid, st, host, ct));
        UpdatePhase(gid, DownloadPhase.Active);

        var pending = new List<int>();
        for (var i = 0; i < totalPages; i++)
        {
            if (st.IsDone(i)) continue;
            if (File.Exists(PagePath(gid, i))) st.Add(i);
            else pending.Add(i);
        }
        UpdateProgress(gid, st.Count, totalPages);

        await FirstPass(gid, st, pending, host, ct).ConfigureAwait(false);
        await SecondPass(gid, st, host, ct).ConfigureAwait(false);
        st.BackwardCancelled = true;
        await FinishEh(gid, st, meta, ct).ConfigureAwait(false);
    }

    /// Gallery HTML pages → /s/ page URLs, by page index. Blocks already on disk are skipped.
    private async Task<Dictionary<int, string>> ResolvePageUrls(long gid, int pageCount, string galleryUrl, EhHost host,
        DownloadedGallery meta, CancellationToken ct)
    {
        var urls = new Dictionary<int, string>();
        var disk = new bool[Math.Max(pageCount, 0)];
        var diskDone = 0;
        for (var i = 0; i < disk.Length; i++)
        {
            var p = PagePath(gid, i);
            if (File.Exists(p) && ImageSniff.IsValidImageFile(p)) { disk[i] = true; diskDone++; }
        }
        var perPage = 20;
        var perPageKnown = false;
        bool Covered(int i) => (i < disk.Length && disk[i]) || urls.ContainsKey(i);
        bool BlockCovered(int page)
        {
            var start = page * perPage;
            if (start >= pageCount) return false;
            for (var i = start; i < Math.Min(start + perPage, pageCount); i++) if (!Covered(i)) return false;
            return true;
        }
        int Current() => Math.Max(Math.Max(urls.Count, diskDone), meta.DownloadedPages.Count);
        if (Current() > 0) UpdateProgress(gid, Current(), pageCount);

        var page = 0;
        var consecutiveFail = 0;
        var fetched = 0;
        var maxPages = Math.Max(200, (int)Math.Ceiling(pageCount / 20.0) + 5);
        while (true)
        {
            if (Cancelled(gid) || ct.IsCancellationRequested) break;
            if (pageCount > 0)
            {
                if (page * perPage >= pageCount) break;
                if (BlockCovered(page))
                {
                    page++;
                    UpdateProgress(gid, Current(), pageCount);
                    continue;
                }
            }
            var url = page == 0 ? galleryUrl : galleryUrl + "?p=" + page;
            List<string> found;
            try
            {
                var html = await EhClient.FetchHtmlWithRetry(url, host, ct).ConfigureAwait(false);
                found = EhHtmlParser.ParseImagePageURLs(html);
                fetched++;
            }
            catch (OperationCanceledException) { break; }
            catch (EhException e) when (e.Kind == EhErrorKind.Banned)
            {
                Log($"banned while resolving gid={gid}: {e.Message}");
                T.TripRateLimit(gid);
                break;
            }
            catch (EhException e) when (e.Kind is EhErrorKind.NotLoggedIn or EhErrorKind.GalleryRemoved or EhErrorKind.InvalidUrl)
            {
                Log($"resolve gid={gid} page={page}: {e.Message}");
                break;
            }
            catch (Exception e)
            {
                consecutiveFail++;
                Log($"resolve gid={gid} page={page} failed ({consecutiveFail}): {e.Message}");
                if (consecutiveFail >= 10 || Cancelled(gid)) break;
                await Sleep(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                continue;
            }
            if (found.Count == 0) break;
            var before = urls.Count;
            var firstIdx = EhHtmlParser.PageIndexFromUrl(found[0]);
            for (var i = 0; i < found.Count; i++)
            {
                var idx = EhHtmlParser.PageIndexFromUrl(found[i]);
                if (idx < 0) idx = page * perPage + i;
                urls[idx] = found[i];
            }
            consecutiveFail = 0;
            // learn the thumbnails-per-page setting of this account (20 by default; 40/100/200 possible)
            var restart = false;
            if (!perPageKnown)
            {
                perPageKnown = true;
                var real = page == 0
                    ? (pageCount == 0 || found.Count < pageCount ? found.Count : perPage)
                    : (firstIdx > 0 && firstIdx % page == 0 ? firstIdx / page : perPage);
                if (real > 0 && real != perPage)
                {
                    Log($"gid={gid}: {real} thumbnails per gallery page");
                    perPage = real;
                    restart = page > 0;
                }
            }
            page = restart ? 0 : page + 1;
            UpdateProgress(gid, Current(), pageCount > 0 ? pageCount : urls.Count);
            if (urls.Count == before && !restart) break; // past the last page
            if (pageCount > 0 && Enumerable.Range(0, pageCount).All(Covered)) break;
            if (page > maxPages || fetched > maxPages) break;

            var expectedScreens = (int)Math.Ceiling(pageCount / (double)perPage);
            var remaining = Math.Max(expectedScreens - page, 0);
            if (SafetyMode.IsEnabledSnapshot && page > 0 && page % 50 == 0 && remaining >= 10)
            {
                Log($"anti-ban cooldown gid={gid} after {page} pages");
                UpdatePhase(gid, DownloadPhase.Cooling, DateTime.UtcNow.AddSeconds(60));
                for (var t = 0; t < 120 && !Cancelled(gid); t++) await Sleep(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                UpdatePhase(gid, DownloadPhase.Preparing);
            }
            else await SafetyMode.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        Log($"resolved gid={gid}: {urls.Count} page URLs, {diskDone} on disk, {fetched} gallery pages fetched");
        return urls;
    }

    /// ExHentai → E-Hentai fallback: simple loop, stop at the first error.
    private async Task<Dictionary<int, string>> ResolveFallback(long gid, int pageCount, string galleryUrl, CancellationToken ct)
    {
        var urls = new Dictionary<int, string>();
        for (var page = 0; page <= 200; page++)
        {
            if (Cancelled(gid)) break;
            try
            {
                var html = await EhClient.FetchHtml(page == 0 ? galleryUrl : galleryUrl + "?p=" + page, EhHost.EHentai, ct).ConfigureAwait(false);
                var found = EhHtmlParser.ParseImagePageURLs(html);
                if (found.Count == 0) break;
                var before = urls.Count;
                for (var i = 0; i < found.Count; i++)
                {
                    var idx = EhHtmlParser.PageIndexFromUrl(found[i]);
                    urls[idx >= 0 ? idx : urls.Count] = found[i];
                }
                if (urls.Count == before) break;
                if (pageCount > 0 && urls.Count >= pageCount) break;
            }
            catch (EhException e) when (e.Kind == EhErrorKind.Banned) { T.TripRateLimit(gid); break; }
            catch { break; }
            await SafetyMode.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        return urls;
    }

    private async Task FirstPass(long gid, TransferState st, List<int> pending, EhHost host, CancellationToken ct)
    {
        var reader = T.MakeStream(gid);
        var toEnqueue = pending.Where(i => st.Url(i) is not null).ToList();
        foreach (var i in pending.Where(i => st.Url(i) is null)) st.Fail(i);
        var remaining = toEnqueue.Count;
        if (remaining == 0) { T.FinishStream(gid); return; }

        using var producerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pct = producerCts.Token;
        _ = Task.Run(async () =>
        {
            using var slots = new SemaphoreSlim(5, 5);
            var running = new List<Task>();
            foreach (var idx in toEnqueue)
            {
                if (pct.IsCancellationRequested || Cancelled(gid) || T.IsRateLimited(gid)) break;
                if (!st.TryClaim(idx)) continue; // the backward worker has it
                try { await slots.WaitAsync(pct).ConfigureAwait(false); } catch { break; }
                running.Add(Task.Run(async () =>
                {
                    try
                    {
                        if (T.IsRateLimited(gid)) return;
                        var pageUrl = st.Url(idx)!;
                        string? imageUrl = null;
                        for (var attempt = 1; attempt <= 3 && imageUrl is null; attempt++)
                        {
                            try { imageUrl = await EhClient.FetchImageUrl(pageUrl, pct).ConfigureAwait(false); }
                            catch (EhException e) when (e.Kind == EhErrorKind.Banned) { T.TripRateLimit(gid); return; }
                            catch (OperationCanceledException) { return; }
                            catch
                            {
                                if (attempt < 3) await Sleep(TimeSpan.FromMilliseconds(500 * attempt), pct).ConfigureAwait(false);
                            }
                        }
                        if (T.IsRateLimited(gid) || pct.IsCancellationRequested) return;
                        // all attempts failed: enqueue the HTML page itself so it lands in the second pass
                        var u = imageUrl ?? pageUrl;
                        T.Enqueue(u, gid, idx, PagePath(gid, idx), EhImageHeaders(u, host));
                    }
                    finally { slots.Release(); }
                }));
            }
            try { await Task.WhenAll(running).ConfigureAwait(false); } catch { }
        });

        await ConsumeCompletions(gid, st, reader, remaining, TimeSpan.FromSeconds(5), (c) => st.Fail(c.PageIndex), ct).ConfigureAwait(false);
        producerCts.Cancel();
        T.CancelAllTasks(gid);
        foreach (var i in pending)
            if (!st.IsDone(i)) st.Fail(i);
    }

    /// Read completions until `pending` reach zero, the stream ends, or nothing moved for `stall`.
    private async Task ConsumeCompletions(long gid, TransferState st, System.Threading.Channels.ChannelReader<PageCompletion> reader,
        int pending, TimeSpan stall, Action<PageCompletion> onFailure, CancellationToken ct)
    {
        var lastMove = DateTime.UtcNow;
        var lastBytes = T.TotalBytesReceivedThisSession(gid);
        using var watchCts = new CancellationTokenSource();
        var watchdog = Task.Run(async () =>
        {
            while (!watchCts.IsCancellationRequested)
            {
                try { await Task.Delay(1000, watchCts.Token).ConfigureAwait(false); } catch { return; }
                var b = T.TotalBytesReceivedThisSession(gid);
                if (b > lastBytes) { lastBytes = b; lastMove = DateTime.UtcNow; }
                if (DateTime.UtcNow - lastMove > stall)
                {
                    Log($"stall watchdog: no progress for {stall.TotalSeconds:0}s gid={gid}, finishing pass");
                    T.FinishStream(gid);
                    return;
                }
            }
        });
        try
        {
            while (pending > 0)
            {
                PageCompletion c;
                try
                {
                    if (!await reader.WaitToReadAsync(ct).ConfigureAwait(false)) break;
                    if (!reader.TryRead(out c)) continue;
                }
                catch (OperationCanceledException) { break; }
                lastMove = DateTime.UtcNow;
                if (Cancelled(gid)) { T.CancelAllTasks(gid); break; }
                if (c.Success)
                {
                    st.Add(c.PageIndex);
                    AddDownloadedBytes(gid, PagePath(gid, c.PageIndex));
                    UpdateProgress(gid, st.Count, st.Total);
                    pending--;
                }
                else
                {
                    onFailure(c);
                    pending = AdjustPending(c, pending);
                }
            }
        }
        finally
        {
            watchCts.Cancel();
            try { await watchdog.ConfigureAwait(false); } catch { }
        }

        // nhentai's failure handler re-enqueues the next CDN candidate: that page is still pending
        int AdjustPending(PageCompletion c, int p)
        {
            lock (_requeued) return _requeued.Remove((gid, c.PageIndex)) ? p : p - 1;
        }
    }

    private readonly HashSet<(long, int)> _requeued = [];

    private async Task SecondPass(long gid, TransferState st, EhHost host, CancellationToken ct)
    {
        if (T.IsRateLimited(gid) || Cancelled(gid)) return;
        for (var i = 0; i < st.Total; i++) if (!st.IsDone(i)) st.Fail(i);
        List<(int Index, string? PageUrl)> all;
        lock (st.Gate) all = st.Failed.Where(f => !st.Downloaded.Contains(f.Index)).ToList();
        if (all.Count == 0) return;
        UpdatePhase(gid, DownloadPhase.Retrying);
        Log($"2thpass gid={gid}: {all.Count} pages");
        using var slots = new SemaphoreSlim(5, 5);
        var tasks = new List<Task>();
        foreach (var (index, pageUrl) in all)
        {
            if (Cancelled(gid) || T.IsRateLimited(gid)) break;
            try { await slots.WaitAsync(ct).ConfigureAwait(false); } catch { break; }
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    if (st.IsDone(index)) return;
                    var path = PagePath(gid, index);
                    if (File.Exists(path) && ImageSniff.IsValidImageFile(path))
                    {
                        st.Add(index);
                        AddDownloadedBytes(gid, path);
                        UpdateProgress(gid, st.Count, st.Total);
                        return;
                    }
                    var url = pageUrl ?? st.Url(index);
                    if (url is null) return;
                    var ok = await DownloadSinglePage(gid, index, url, path, host, 1, true, ct).ConfigureAwait(false);
                    await SafetyMode.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                    if (ok)
                    {
                        st.Add(index);
                        AddDownloadedBytes(gid, path);
                        UpdateProgress(gid, st.Count, st.Total);
                    }
                }
                finally { slots.Release(); }
            }));
        }
        try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
    }

    private async Task<bool> DownloadSinglePage(long gid, int index, string pageUrl, string filePath, EhHost host,
        int maxRetries, bool forceMirror, CancellationToken ct)
    {
        var usedMirror = forceMirror;
        for (var attempt = 1; attempt <= maxRetries; attempt++)
        {
            if (Cancelled(gid) || ct.IsCancellationRequested || T.IsRateLimited(gid)) return false;
            try
            {
                string imageUrl;
                if (usedMirror || attempt > 1)
                {
                    imageUrl = await EhClient.FetchImageUrlWithMirror(pageUrl, ct).ConfigureAwait(false);
                    usedMirror = true;
                }
                else imageUrl = await EhClient.FetchImageUrl(pageUrl, ct).ConfigureAwait(false);
                await SafetyMode.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                if (Cancelled(gid)) return false;
                var ok = await T.DownloadToFile(imageUrl, filePath, EhImageHeaders(imageUrl, host), gid, ct).ConfigureAwait(false);
                if (Cancelled(gid)) return false;
                if (!ok || !ImageSniff.IsValidImageFile(filePath) || Is509(imageUrl, filePath))
                {
                    try { File.Delete(filePath); } catch { }
                    if (attempt < maxRetries) await SafetyMode.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                    continue;
                }
                return true;
            }
            catch (TlsFailureException)
            {
                usedMirror = true;
                await SafetyMode.Delay(TimeSpan.FromSeconds(attempt * 3), ct).ConfigureAwait(false);
            }
            catch (EhException e) when (e.Kind == EhErrorKind.Banned)
            {
                T.TripRateLimit(gid);
                return false;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception e)
            {
                Log($"single page gid={gid} page={index} attempt {attempt}: {e.Message}");
                await SafetyMode.Delay(TimeSpan.FromSeconds(attempt * 3), ct).ConfigureAwait(false);
            }
        }
        return false;
    }

    private static bool Is509(string url, string path)
    {
        try
        {
            var p = url.Split('?')[0];
            if (p.EndsWith("/509.gif", StringComparison.OrdinalIgnoreCase) || p.EndsWith("/509s.gif", StringComparison.OrdinalIgnoreCase)) return true;
            if (new FileInfo(path).Length >= 5000) return false;
            var head = new byte[4];
            using var f = File.OpenRead(path);
            return f.Read(head, 0, 4) == 4 && head[0] == 'G' && head[1] == 'I' && head[2] == 'F' && head[3] == '8';
        }
        catch { return false; }
    }

    /// Pincer mode (Safety and ECO off): download from the last page backwards until both sides meet.
    private async Task PerformBackwardDownload(long gid, TransferState st, EhHost host, CancellationToken ct)
    {
        for (var index = st.Total - 1; index >= 0; index--)
        {
            if (st.BackwardCancelled || Cancelled(gid) || T.IsRateLimited(gid)) break;
            if (st.IsDone(index)) continue;
            var path = PagePath(gid, index);
            if (File.Exists(path)) { st.Add(index); continue; }
            if (st.Url(index) is not { } url) continue;
            if (!st.TryClaim(index)) continue;
            var ok = await DownloadSinglePage(gid, index, url, path, host, 3, false, ct).ConfigureAwait(false);
            if (ok)
            {
                st.Add(index);
                AddDownloadedBytes(gid, path);
                UpdateProgress(gid, st.Count, st.Total);
            }
            else st.Fail(index);
            if (st.Count >= st.Total) break;
        }
    }

    private async Task FinishEh(long gid, TransferState st, DownloadedGallery start, CancellationToken ct)
    {
        var reconciled = false;
        for (var i = 0; i < st.Total; i++)
        {
            if (st.IsDone(i)) continue;
            var p = PagePath(gid, i);
            if (File.Exists(p) && ImageSniff.IsValidImageFile(p))
            {
                st.Add(i);
                AddDownloadedBytes(gid, p);
                reconciled = true;
            }
        }
        if (reconciled) UpdateProgress(gid, st.Count, st.Total);

        bool wasCancelled;
        lock (_gate)
            wasCancelled = (_active.TryGetValue(gid, out var a) && a.IsCancelled)
                           || (_downloads.TryGetValue(gid, out var cur) && cur.IsCancelled == true)
                           || _recentlyDeleted.Contains(gid);
        var halted = T.IsRateLimited(gid);
        var count = st.Count;
        var allDone = st.Total > 0 && count >= st.Total;
        // E-H keeps galleries with permanently missing pages as complete (reader offers "Reload"), but a
        // gallery stopped by a ban / 509 stays incomplete so it can be resumed later.
        var partial = st.Total > 0 && count > 0 && !wasCancelled && !halted;
        // merge into the current record (keeps isCancelled / autoSaveOnly set meanwhile: quirk 1 fixed)
        var meta = Get(gid) ?? start;
        lock (st.Gate) meta.DownloadedPages = [.. st.Downloaded.Order()];
        meta.PageCount = st.Total;
        meta.IsComplete = allDone || partial;
        meta.DownloadDate = DateTimeOffset.UtcNow;
        if (meta.IsComplete)
            meta.HasAnimatedWebp = await Task.Run(() => ImageSniff.DirectoryContainsAnimated(GalleryDir(gid))).ConfigureAwait(false);
        bool exists;
        lock (_gate) exists = _downloads.ContainsKey(gid);
        if (exists) SaveMeta(meta);
        RemoveActive(gid);
        Log($"finish E-H gid={gid}: {count}/{st.Total} complete={meta.IsComplete} cancelled={wasCancelled} halted={halted}");
        if (meta.IsComplete && exists) NotifyComplete(meta.Title);
    }

    // MARK: nhentai (spec 3.5)

    private async Task PerformNhentaiDownload(NhGallery g)
    {
        var gid = -(long)g.Id;
        var ct = TokenFor(gid);
        InitializeBytesCounter(gid);
        var dir = EnsureDir(gid);
        if (g.Images is null || g.Images.Pages.Count == 0)
        {
            try { g = await NhentaiClient.FetchGalleryAsync(g.Id, ct).ConfigureAwait(false); }
            catch (Exception e) { Log($"nhentai gallery fetch failed id={g.Id}: {e.Message}"); }
        }
        var meta = Get(gid) ?? new DownloadedGallery
        {
            Gid = gid, Token = "nh_" + g.MediaId, Title = g.DisplayTitle, CoverFileName = "cover.jpg",
            PageCount = g.NumPages, DownloadDate = DateTimeOffset.UtcNow, Source = "nhentai",
        };

        var coverPath = Path.Combine(dir, "cover.jpg");
        if (!File.Exists(coverPath) && (g.Images?.Cover is not null || g.ThumbnailPath is not null))
        {
            try
            {
                var cover = g.Images?.Cover;
                var data = await NhentaiClient.FetchCoverImageAsync(g.Id, g.MediaId, cover?.Ext ?? "jpg", cover?.Path ?? g.ThumbnailPath, ct).ConfigureAwait(false);
                await File.WriteAllBytesAsync(coverPath, data, ct).ConfigureAwait(false);
            }
            catch (Exception e) { Log($"nhentai cover failed id={g.Id}: {e.Message}"); }
        }

        var pages = g.Images?.Pages ?? [];
        var total = Math.Max(g.NumPages, pages.Count);
        if (total == 0 || string.IsNullOrEmpty(g.MediaId))
        {
            Log($"nhentai ABORT id={g.Id}: no pages");
            RemoveActive(gid);
            return;
        }
        var st = new TransferState { Urls = [], Total = total };
        foreach (var p in meta.DownloadedPages) st.Downloaded.Add(p);
        UpdateProgress(gid, st.Count, total);

        var candidates = new Dictionary<int, List<string>>();
        for (var i = 0; i < total; i++)
        {
            if (st.IsDone(i)) continue;
            if (File.Exists(PagePath(gid, i))) { st.Add(i); continue; }
            var page = i < pages.Count ? pages[i] : null; // num_pages can exceed pages.Count
            candidates[i] = NhentaiClient.CandidateImageURLs(g.Id, g.MediaId, i + 1, page?.Ext ?? "jpg", page?.Path);
        }
        UpdateProgress(gid, st.Count, total);

        if (candidates.Count > 0 && !Cancelled(gid))
        {
            var reader = T.MakeStream(gid);
            var next = candidates.ToDictionary(kv => kv.Key, _ => 0);
            foreach (var (i, list) in candidates)
            {
                if (list.Count == 0) continue;
                T.Enqueue(list[0], gid, i, PagePath(gid, i), NhImageHeaders(list[0]));
            }
            UpdatePhase(gid, DownloadPhase.Active); // quirk 3 fixed
            void OnFailure(PageCompletion c)
            {
                if (!candidates.TryGetValue(c.PageIndex, out var list)) return;
                var n = ++next[c.PageIndex];
                if (n < list.Count && !Cancelled(gid) && !T.IsRateLimited(gid))
                {
                    lock (_requeued) _requeued.Add((gid, c.PageIndex));
                    T.Enqueue(list[n], gid, c.PageIndex, PagePath(gid, c.PageIndex), NhImageHeaders(list[n]));
                }
                else st.Fail(c.PageIndex);
            }
            await ConsumeCompletions(gid, st, reader, candidates.Count(kv => kv.Value.Count > 0), TimeSpan.FromSeconds(60), OnFailure, ct).ConfigureAwait(false);
            T.CancelAllTasks(gid);
        }

        // finish
        for (var i = 0; i < total; i++)
        {
            if (st.IsDone(i)) continue;
            var p = PagePath(gid, i);
            if (File.Exists(p) && ImageSniff.IsValidImageFile(p)) st.Add(i);
        }
        var m = Get(gid) ?? meta;
        lock (st.Gate) m.DownloadedPages = [.. st.Downloaded.Order()];
        m.PageCount = total;
        m.IsComplete = total > 0 && st.Count >= total;
        m.DownloadDate = DateTimeOffset.UtcNow;
        if (m.IsComplete)
            m.HasAnimatedWebp = await Task.Run(() => ImageSniff.DirectoryContainsAnimated(GalleryDir(gid))).ConfigureAwait(false);
        bool exists;
        lock (_gate) exists = _downloads.ContainsKey(gid);
        if (exists) SaveMeta(m);
        RemoveActive(gid);
        Log($"finish nhentai id={g.Id}: {st.Count}/{total} complete={m.IsComplete}");
        if (m.IsComplete && exists) NotifyComplete(m.Title);
    }

    // MARK: auto-save while reading (spec 3.12)

    public static bool AutoSaveEnabled => Settings.GetBool(Keys.AutoSaveOnRead);

    /// Save a page the E-H online reader loaded (page 0-based).
    public void AutoSavePage(long gid, string token, string title, int pageCount, int page, byte[] data)
    {
        if (!AutoSaveEnabled || data.Length == 0) return;
        lock (_gate) if (_recentlyDeleted.Contains(gid)) return;
        if (IsActive(gid)) return;
        var path = PagePath(gid, page);
        if (File.Exists(path)) return;
        _ = Task.Run(() =>
        {
            try
            {
                var dir = EnsureDir(gid);
                File.WriteAllBytes(path, data);
                var cover = Path.Combine(dir, "cover.jpg");
                if (page == 0 && !File.Exists(cover)) File.WriteAllBytes(cover, data);
            }
            catch (Exception e) { Log($"auto-save write failed gid={gid} page={page}: {e.Message}"); return; }
            bool deleted;
            lock (_gate) deleted = _recentlyDeleted.Contains(gid);
            if (deleted)
            {
                try { File.Delete(path); } catch { }
                return;
            }
            var meta = Get(gid);
            var created = meta is null;
            meta ??= new DownloadedGallery
            {
                Gid = gid, Token = token, Title = title, CoverFileName = "cover.jpg", PageCount = pageCount,
                DownloadDate = DateTimeOffset.UtcNow, AutoSaveOnly = true,
            };
            if (!meta.DownloadedPages.Contains(page)) meta.DownloadedPages.Add(page);
            if (pageCount > meta.PageCount) meta.PageCount = pageCount;
            meta.IsComplete = meta.PageCount > 0 && meta.DownloadedPages.Count >= meta.PageCount;
            SaveMeta(meta);
            if (created) EnforceAutoSaveLimit(gid);
        });
    }

    public void AutoSaveCover(long gid, byte[] data)
    {
        if (!AutoSaveEnabled || data.Length == 0) return;
        lock (_gate) if (_recentlyDeleted.Contains(gid)) return;
        try
        {
            var dir = EnsureDir(gid);
            var cover = Path.Combine(dir, "cover.jpg");
            if (!File.Exists(cover)) File.WriteAllBytes(cover, data);
        }
        catch { }
    }

    private void EnforceAutoSaveLimit(long reading)
    {
        var auto = Snapshot().Where(m => m.AutoSaveOnly == true).OrderBy(m => m.DownloadDate).ToList();
        var excess = auto.Count - 5;
        foreach (var m in auto)
        {
            if (excess <= 0) break;
            if (m.Gid == reading) continue;
            Log($"auto-save limit: deleting oldest gid={m.Gid}");
            DeleteDownload(m.Gid);
            excess--;
        }
    }
}
