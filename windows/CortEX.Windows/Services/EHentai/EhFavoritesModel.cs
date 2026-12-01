namespace CortEX.Services.EHentai;

/// E-H favourites list (iOS FavoritesViewModel). One shared instance (the Favorites tab and Settings'
/// "Reload all favorites" use the same state). Use from the UI thread.
public sealed class EhFavoritesModel
{
    public static EhFavoritesModel Shared { get; } = new();

    /// Favourites are always fetched from ExHentai (iOS hard-codes it).
    public EhHost Host => EhHost.ExHentai;

    public List<EhGallery> AllGalleries { get; private set; } = [];
    public bool IsLoading { get; private set; }
    public bool IsFromCache { get; private set; }
    public string? ErrorMessage { get; private set; }
    public int TotalLoaded { get; private set; }
    public string SearchText { get; set; } = "";
    public EhFavoritesSort Sort { get; set; } = EhFavoritesSort.DateDesc;

    public event Action? StateChanged;

    private readonly Dictionary<long, DateTime> _localAdds = [];

    private EhFavoritesModel()
    {
        EhFavoritesCache.LocalChange += OnLocalChange;
        EhCredentials.Changed += () => Shell.OnUi(() =>
        {
            if (EhCredentials.IsLoggedIn) return;
            AllGalleries = [];
            TotalLoaded = 0;
            ErrorMessage = null;
            StateChanged?.Invoke();
        });
    }

    public string LastUpdatedText =>
        EhFavoritesCache.LastUpdated is { } d ? EhSearchHistory.Relative(d) : "Not fetched";

    public List<EhGallery> DisplayGalleries
    {
        get
        {
            IEnumerable<EhGallery> list = AllGalleries;
            var q = SearchText.Trim();
            if (q.Length > 0) list = list.Where(g => g.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase));
            return Sort switch
            {
                EhFavoritesSort.DateAsc => list.Reverse().ToList(),
                EhFavoritesSort.Title => list.OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToList(),
                _ => list.ToList(),
            };
        }
    }

    private void OnLocalChange(bool added, long gid, EhGallery? g)
    {
        if (added && g is not null)
        {
            AllGalleries.RemoveAll(x => x.Gid == gid);
            AllGalleries.Insert(0, g);
            _localAdds[gid] = DateTime.UtcNow;
        }
        else AllGalleries.RemoveAll(x => x.Gid == gid);
        TotalLoaded = AllGalleries.Count;
        StateChanged?.Invoke();
    }

    public void LoadFromCacheOnly()
    {
        var cache = EhFavoritesCache.All;
        if (cache.Count > 0)
        {
            AllGalleries = cache;
            TotalLoaded = cache.Count;
            IsFromCache = true;
        }
        StateChanged?.Invoke();
    }

    /// Incremental refresh: merge the first server page into the cached list.
    public async Task RefreshFromServerAsync()
    {
        if (IsLoading) return;
        if (AllGalleries.Count == 0) { await FullRefreshFromServerAsync(); return; }
        if (!EhCredentials.IsLoggedIn) { ErrorMessage = "Please log in"; StateChanged?.Invoke(); return; }
        IsLoading = true; ErrorMessage = null; StateChanged?.Invoke();
        try
        {
            var (serverFirst, _) = await EhClient.FetchFavorites(Host);
            var cachedIds = AllGalleries.Select(g => g.Gid).ToHashSet();
            var newItems = serverFirst.Where(g => !cachedIds.Contains(g.Gid)).ToList();
            var merged = newItems.Concat(AllGalleries).ToList();
            var serverIds = serverFirst.Select(g => g.Gid).ToHashSet();
            var firstPageSize = serverFirst.Count;
            if (firstPageSize > 0 && merged.Count > firstPageSize)
            {
                var kept = new List<EhGallery>(merged.Count);
                for (var i = 0; i < merged.Count; i++)
                {
                    var g = merged[i];
                    if (i < firstPageSize + newItems.Count)
                    {
                        var recent = _localAdds.TryGetValue(g.Gid, out var t) && DateTime.UtcNow - t < TimeSpan.FromMinutes(5);
                        if (serverIds.Contains(g.Gid) || i >= firstPageSize || recent) kept.Add(g);
                    }
                    else kept.Add(g);
                }
                merged = kept;
            }
            // refresh metadata of items present on the server page
            var fresh = serverFirst.ToDictionary(g => g.Gid);
            merged = merged.Select(g => fresh.TryGetValue(g.Gid, out var f) ? f : g).ToList();
            // lost-update guard: gids only present in the file
            var mergedIds = merged.Select(g => g.Gid).ToHashSet();
            var onlyInFile = EhFavoritesCache.LoadFile().Where(g => !mergedIds.Contains(g.Gid)).ToList();
            if (onlyInFile.Count > 0) merged = onlyInFile.Concat(merged).ToList();
            AllGalleries = merged;
            TotalLoaded = merged.Count;
            EhFavoritesCache.Save(merged);
            IsFromCache = false;
            LogManager.Shared.Log("Favorites", $"incremental refresh: {newItems.Count} new, total {merged.Count}");
        }
        catch (Exception e)
        {
            ErrorMessage = e.Message;
            LogManager.Shared.Log("Favorites", $"refresh failed: {e.Message}");
        }
        finally
        {
            IsLoading = false;
            StateChanged?.Invoke();
        }
    }

    /// All pages (2 s apart with Safety Mode). `progress` gets the running count.
    public async Task FullRefreshFromServerAsync(IProgress<int>? progress = null, CancellationToken ct = default)
    {
        if (IsLoading) return;
        if (!EhCredentials.IsLoggedIn) { ErrorMessage = "Please log in"; StateChanged?.Invoke(); return; }
        IsLoading = true; ErrorMessage = null; StateChanged?.Invoke();
        var all = new List<EhGallery>();
        var seen = new HashSet<long>();
        try
        {
            var (first, page) = await EhClient.FetchFavorites(Host, ct: ct);
            foreach (var g in first) if (seen.Add(g.Gid)) all.Add(g);
            Publish(all, progress);
            var next = page.NextURL;
            while (next is not null && !ct.IsCancellationRequested)
            {
                await EhSafety.Delay(2000, ct);
                ct.ThrowIfCancellationRequested();
                var (list, p) = await EhClient.FetchFavoritesByUrl(next, Host, ct);
                if (list.Count == 0) break;
                foreach (var g in list) if (seen.Add(g.Gid)) all.Add(g);
                Publish(all, progress);
                next = p.NextURL;
            }
            AllGalleries = all;
            TotalLoaded = all.Count;
            EhFavoritesCache.Save(all);
            IsFromCache = false;
            LogManager.Shared.Log("Favorites", $"full refresh: {all.Count} items");
        }
        catch (Exception e)
        {
            ErrorMessage = e.Message;
            LogManager.Shared.Log("Favorites", $"full refresh failed after {all.Count}: {e.Message}");
        }
        finally
        {
            IsLoading = false;
            StateChanged?.Invoke();
        }
    }

    private void Publish(List<EhGallery> all, IProgress<int>? progress)
    {
        AllGalleries = [.. all];
        TotalLoaded = all.Count;
        progress?.Report(all.Count);
        StateChanged?.Invoke();
    }

    /// Detail / reader favourite toggle (§7.7). Returns the new state, or null on failure.
    public static async Task<bool?> ToggleFavoriteAsync(EhGallery gallery, EhHost host, bool currentlyFavorited)
    {
        try
        {
            if (currentlyFavorited)
            {
                await EhClient.RemoveFavorite(gallery, host);
                EhFavoritesCache.RemoveFromCache(gallery.Gid);
                return false;
            }
            await EhClient.AddFavorite(gallery, host);
            EhFavoritesCache.AddToCache(gallery);
            return true;
        }
        catch (Exception e)
        {
            LogManager.Shared.Log("Favorites", $"toggle failed gid={gallery.Gid}: {e.Message}");
            return null;
        }
    }
}
