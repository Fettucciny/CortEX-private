using System.Text.Json;
using System.Text.RegularExpressions;

namespace CortEX.Services.Nhentai;

/// Favorites fallback when the API fails: the /favorites/ HTML (cookies only), then the rendered SPA
/// in a hidden WebView2.
public static partial class NhentaiFavoritesFetcher
{
    private static void Log(string m) => LogManager.Shared.Log("nhFav", m);

    public static async Task<List<int>> FetchAllFavoriteIdsAsync(CancellationToken ct = default)
    {
        var all = new List<int>();
        var seen = new HashSet<int>();
        for (var page = 1; page < 500; page++)
        {
            ct.ThrowIfCancellationRequested();
            var (ids, hasNext) = await FetchFavoritePageAsync(page, ct);
            foreach (var id in ids) if (seen.Add(id)) all.Add(id);
            Log($"favorites page {page}: {ids.Count} ids, hasNext={hasNext}");
            if (!hasNext || ids.Count == 0) break;
            await Task.Delay(1000, ct);
        }
        return all;
    }

    public static async Task<(List<int> Ids, bool HasNext)> FetchFavoritePageAsync(int page, CancellationToken ct = default)
    {
        var url = $"https://nhentai.net/favorites/?page={page}";
        string html;
        try { html = await NhentaiWebBridge.Shared.FetchAsync(url, cookieOnly: true, ct: ct); }
        catch (Exception e)
        {
            Log($"favorites HTML page {page} failed ({e.Message}), rendering");
            return await FetchRenderedFavoritePageAsync(page, TimeSpan.FromSeconds(20));
        }
        if (html.Contains("Abandon all hope") || html.Contains("name=\"username\""))
        {
            Log("favorites HTML: login page");
            return ([], false);
        }
        var ids = new List<int>();
        foreach (Match m in GalleryLinkRx().Matches(html))
            if (int.TryParse(m.Groups[1].Value, out var id) && !ids.Contains(id)) ids.Add(id);
        var hasNext = html.Contains("rel=\"next\"") || html.Contains("class=\"next\"") || html.Contains($"page={page + 1}");
        if (ids.Count == 0) return await FetchRenderedFavoritePageAsync(page, TimeSpan.FromSeconds(20));
        return (ids, hasNext);
    }

    private const string RenderJs = """
        const links = Array.from(document.querySelectorAll('a[href*="/g/"]'));
        const ids = [];
        for (const a of links) {
            const m = (a.getAttribute('href') || '').match(/\/g\/(\d+)/);
            if (m) { const id = parseInt(m[1]); if (!ids.includes(id)) ids.push(id); }
        }
        const next = !!document.querySelector('a.next, .next a, a[rel="next"], a[href*="page=' + (pg + 1) + '"]');
        const text = document.body ? document.body.innerText : '';
        return JSON.stringify({
            ids: ids, hasNext: next, url: location.href, title: document.title,
            login: location.pathname.startsWith('/login') || !!document.querySelector('input[name="password"], input[type="password"]'),
            empty: /no favorites|you have no|haven't favorited|nothing here/i.test(text),
            ready: document.readyState
        });
        """;

    public static Task<(List<int> Ids, bool HasNext)> FetchRenderedFavoritePageAsync(int page, TimeSpan timeout) =>
        NhWebEnvironment.OnUiAsync(async () =>
        {
            using var view = await NhHeadlessPage.CreateAsync();
            view.Web.Navigate($"https://nhentai.net/favorites/?page={page}");
            var deadline = DateTime.UtcNow + timeout;
            var emptyStreak = 0;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(700);
                string? json;
                try { json = await view.EvaluateAsync(RenderJs, ["pg"], [page]); }
                catch { continue; }
                if (json is null) continue;
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                var title = r.GetProperty("title").GetString() ?? "";
                if (title.Contains("just a moment", StringComparison.OrdinalIgnoreCase)) continue;
                if (r.GetProperty("login").GetBoolean())
                {
                    Log("rendered favorites: login page");
                    throw new NhAuthFetchException(401, "favorites page asked for login");
                }
                var ids = r.GetProperty("ids").EnumerateArray().Select(e => e.GetInt32()).ToList();
                if (ids.Count > 0)
                {
                    Log($"rendered favorites page {page}: {ids.Count} ids");
                    return (ids, r.GetProperty("hasNext").GetBoolean());
                }
                if (r.GetProperty("empty").GetBoolean() && r.GetProperty("ready").GetString() == "complete")
                {
                    if (++emptyStreak >= 3) return (new List<int>(), false);
                }
                else emptyStreak = 0;
            }
            Log($"rendered favorites page {page}: timed out");
            return (new List<int>(), false);
        });

    [GeneratedRegex(@"/g/(\d+)/")] private static partial Regex GalleryLinkRx();
}

/// Favorites sync (manual only): API page loop with the HTML / rendered fallback.
public sealed class NhFavoritesSync
{
    public static NhFavoritesSync Shared { get; } = new();

    public bool IsSyncing { get; private set; }
    public string? Error { get; private set; }
    /// Ids confirmed by the last successful sync (green check marks).
    public HashSet<int> SyncedIds { get; private set; } = [];
    public event Action? StateChanged;

    private static void Log(string m) => LogManager.Shared.Log("nhFav", m);
    private void Notify() => Shell.OnUi(() => StateChanged?.Invoke());

    public async Task SyncAsync()
    {
        if (IsSyncing) return;
        IsSyncing = true; Error = null; Notify();
        var snapshot = NhentaiFavoritesCache.Load();
        try
        {
            List<int> ids = [];
            var listItems = new Dictionary<int, NhGallery>();
            Exception? apiError = null;
            try
            {
                for (var page = 1; page < 1000; page++)
                {
                    var r = await NhentaiClient.FetchFavoritesPageAsync(page);
                    var items = r.Result.Where(g => g.Id > 0).ToList();
                    foreach (var g in items)
                        if (listItems.TryAdd(g.Id, g)) ids.Add(g.Id);
                    Log($"API favorites page {page}/{r.NumPages}: {items.Count} items");
                    if (page >= r.NumPages || items.Count == 0) break;
                }
            }
            catch (Exception e)
            {
                apiError = e;
                Log($"API favorites failed: {e.Message}; trying the favorites page");
                try { ids = await NhentaiFavoritesFetcher.FetchAllFavoriteIdsAsync(); }
                catch (Exception e2)
                {
                    Log($"favorites page fallback failed: {e2.Message}");
                    throw apiError;
                }
            }

            if (ids.Count == 0 && apiError is not null)
            {
                Error = $"Couldn't load favorites: {apiError.Message}";
                SyncedIds = [];
                return;
            }
            if (ids.Count == 0 && snapshot.Count > 0)
            {
                Error = "Sync failed (keeping cached favorites)";
                SyncedIds = [];
                return;
            }

            SyncedIds = [.. ids];
            var cached = snapshot.ToDictionary(g => g.Id);
            var built = new List<NhGallery>();
            for (var i = 0; i < ids.Count; i++)
            {
                var id = ids[i];
                if (cached.TryGetValue(id, out var c)) built.Add(c);
                else if (listItems.TryGetValue(id, out var li)) built.Add(li);
                else
                {
                    try { built.Add(await NhentaiClient.FetchGalleryAsync(id)); }
                    catch (Exception e) { Log($"favorite {id} skipped: {e.Message}"); }
                }
                if ((i + 1) % 10 == 0) { NhentaiFavoritesCache.Save(built); Notify(); }
            }
            NhentaiFavoritesCache.Save(built);
            Log($"sync done: {built.Count} favorites");
        }
        catch (Exception e)
        {
            Error = $"Sync failed: {e.Message} (keeping cached favorites)";
            Log(Error);
            NhentaiFavoritesCache.Save(snapshot);
            SyncedIds = [];
        }
        finally
        {
            IsSyncing = false;
            Notify();
        }
    }
}
