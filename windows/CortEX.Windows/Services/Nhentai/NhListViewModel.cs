using System.Collections.ObjectModel;
using CortEX.Services.Common;

namespace CortEX.Services.Nhentai;

/// An entry of a gallery list: a gallery, or a loading skeleton (null gallery).
public sealed class NhListEntry
{
    public NhGallery? Gallery { get; }
    public bool IsSkeleton => Gallery is null;
    public NhListEntry(NhGallery? g) => Gallery = g;
    /// Accessible name of the list item.
    public override string ToString() => Gallery?.DisplayTitle ?? "Loading";
}

/// A paged, filtered, de-duplicated gallery list with skeleton cells and background enrichment of v2
/// list items (they lack num_pages). Use from the UI thread.
public class NhPagedList
{
    public const int SkeletonCount = 30;

    public ObservableCollection<NhListEntry> Items { get; } = [];
    public bool IsLoading { get; private set; }
    public bool HasMore { get; private set; } = true;
    public string? ErrorMessage { get; protected set; }
    public int CurrentPage { get; private set; } = 1;
    /// Total from the server when known (search results).
    public int? Total { get; private set; }

    /// Raised when loading / hasMore / error change.
    public event Action? StateChanged;
    /// Raised when the whole list was replaced (scroll to top).
    public event Action? ScrollReset;

    /// Fetch one page (1-based).
    public Func<int, CancellationToken, Task<NhSearchResult>> Fetcher { get; set; } = (_, _) => Task.FromResult(new NhSearchResult([], 0, 0, null));
    /// Enrich v2 list items without num_pages (detail fetch, 1.5 s apart).
    public bool Enrich { get; set; } = true;

    private CancellationTokenSource _enrichCts = new();
    private int _generation;
    private bool _pendingReload;

    public IEnumerable<NhGallery> Galleries => Items.Where(e => e.Gallery is not null).Select(e => e.Gallery!);
    public int GalleryCount => Items.Count(e => !e.IsSkeleton);

    protected void RaiseState() => StateChanged?.Invoke();

    private void SyncSkeletons()
    {
        var want = HasMore || IsLoading ? SkeletonCount : 0;
        var have = Items.Count(e => e.IsSkeleton);
        while (have < want) { Items.Add(new NhListEntry(null)); have++; }
        while (have > want)
        {
            for (var i = Items.Count - 1; i >= 0; i--)
                if (Items[i].IsSkeleton) { Items.RemoveAt(i); break; }
            have--;
        }
    }

    private int FirstSkeletonIndex()
    {
        for (var i = 0; i < Items.Count; i++) if (Items[i].IsSkeleton) return i;
        return Items.Count;
    }

    /// Replace everything (results, cache hit).
    public void ReplaceAll(IReadOnlyList<NhGallery> galleries, bool hasMore, int page = 1)
    {
        _enrichCts.Cancel();
        _enrichCts = new CancellationTokenSource();
        _generation++;
        Items.Clear();
        foreach (var g in galleries) Items.Add(new NhListEntry(g));
        HasMore = hasMore;
        CurrentPage = page;
        SyncSkeletons();
        ScrollReset?.Invoke();
        RaiseState();
    }

    public void Clear()
    {
        ReplaceAll([], true);
    }

    /// Load page 1. Old items stay until the new ones arrive.
    public async Task LoadAsync()
    {
        if (IsLoading) { _pendingReload = true; return; }
        IsLoading = true;
        ErrorMessage = null;
        SyncSkeletons();
        RaiseState();
        var gen = ++_generation;
        try
        {
            var result = await Fetcher(1, CancellationToken.None);
            if (gen != _generation || _pendingReload) return;
            var list = AIContentFilter.Filtered(result.Result);
            IsLoading = false;
            Total = result.Total;
            ReplaceAll(list, result.NumPages > 1);
            OnFirstPageLoaded(list, result.NumPages > 1);
            StartEnrich(0);
        }
        catch (Exception e)
        {
            LogManager.Shared.Log("nhentai", $"load failed: {e.Message}");
            ErrorMessage = e.Message;
        }
        finally
        {
            if (IsLoading) { IsLoading = false; SyncSkeletons(); }
            RaiseState();
            if (_pendingReload) { _pendingReload = false; _ = LoadAsync(); }
        }
    }

    protected virtual void OnFirstPageLoaded(List<NhGallery> list, bool hasMore) { }

    public async Task LoadNextPageAsync()
    {
        if (IsLoading || !HasMore) return;
        IsLoading = true;
        RaiseState();
        var gen = _generation;
        var page = CurrentPage + 1;
        try
        {
            var result = await Fetcher(page, CancellationToken.None);
            if (gen != _generation) return;
            CurrentPage = page;
            var have = Galleries.Select(g => g.Id).ToHashSet();
            var start = GalleryCount;
            var insertAt = FirstSkeletonIndex();
            foreach (var g in AIContentFilter.Filtered(result.Result))
                if (have.Add(g.Id)) Items.Insert(insertAt++, new NhListEntry(g));
            HasMore = page < result.NumPages;
            IsLoading = false;
            SyncSkeletons();
            StartEnrich(start);
        }
        catch (Exception e)
        {
            LogManager.Shared.Log("nhentai", $"nextPage failed: {e.Message}");
            ErrorMessage = e.Message;
        }
        finally
        {
            if (IsLoading) { IsLoading = false; SyncSkeletons(); }
            RaiseState();
        }
    }

    private void StartEnrich(int startIndex)
    {
        if (!Enrich) return;
        var ct = _enrichCts.Token;
        _ = EnrichAsync(startIndex, ct);
    }

    private async Task EnrichAsync(int startIndex, CancellationToken ct)
    {
        var targets = Galleries.Skip(startIndex).Where(g => g.NumPages == 0).Select(g => g.Id).ToList();
        foreach (var id in targets)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                var full = await NhentaiClient.FetchGalleryAsync(id, ct);
                if (ct.IsCancellationRequested) return;
                for (var i = 0; i < Items.Count; i++)
                {
                    if (Items[i].Gallery?.Id != id) continue;
                    if ((AIContentFilter.IsEnabled && AIContentFilter.IsAIGenerated(full)) || ExcludedTags.IsExcluded(full)) Items.RemoveAt(i);
                    else Items[i] = new NhListEntry(full);
                    break;
                }
            }
            catch (OperationCanceledException) { return; }
            catch
            {
                try { await Task.Delay(3000, ct); } catch { return; }
            }
            try { await Task.Delay(1500, ct); } catch { return; }
        }
    }

    public void CancelEnrichment() => _enrichCts.Cancel();
}

/// Browse list (Gallery tab): sort modes, search, per-sort first-page cache, slow-sort prefetch and
/// the server-side AI exclusion token with its fallback.
public sealed class NhentaiListViewModel : NhPagedList
{
    public string SearchText { get; set; } = "";
    public bool IsSearchActive { get; set; }
    public NhSortMode SortMode
    {
        get => NhSortModeExt.FromRaw(Settings.GetString(Keys.NhSortMode, "recent"));
        set => Settings.Set(Keys.NhSortMode, value.RawValue());
    }
    public NhSearchForm Form { get; set; } = new();

    private sealed record CachedFirstPage(List<NhGallery> Galleries, bool HasMore, DateTime Date);
    private readonly Dictionary<string, CachedFirstPage> _firstPageCache = [];
    private bool _prefetching;
    private bool _useServerAIExclusion = true;

    public NhentaiListViewModel()
    {
        Fetcher = (page, ct) => FetchPage(page, null, ct);
    }

    private string CacheKey(NhSortMode sort) =>
        $"{sort.RawValue()}|{(IsSearchActive ? SearchText : "")}|{AIContentFilter.IsEnabled}|{NhBlacklist.IsEnabled}|{ExcludedTags.Raw}";

    protected override void OnFirstPageLoaded(List<NhGallery> list, bool hasMore)
    {
        _firstPageCache[CacheKey(SortMode)] = new CachedFirstPage(list, hasMore, DateTime.UtcNow);
        _ = PrefetchSlowSortsAsync();
    }

    public Task SearchAsync()
    {
        IsSearchActive = true;
        return LoadAsync();
    }

    public Task RefreshAsync()
    {
        _ = NhBlacklist.RefreshIfNeededAsync();
        return LoadAsync();
    }

    public Task ClearSearchAsync()
    {
        SearchText = "";
        IsSearchActive = false;
        Form = new NhSearchForm();
        return RefreshAsync();
    }

    /// Sort changed: show the cached page 1 at once (refetch quietly if older than a minute).
    public async Task SwitchSortAsync()
    {
        if (_firstPageCache.TryGetValue(CacheKey(SortMode), out var c) && (DateTime.UtcNow - c.Date).TotalSeconds < 300)
        {
            ErrorMessage = null;
            ReplaceAll(c.Galleries, c.HasMore);
            if ((DateTime.UtcNow - c.Date).TotalSeconds > 60) await RefreshAsync();
            return;
        }
        await RefreshAsync();
    }

    private async Task PrefetchSlowSortsAsync()
    {
        if (IsSearchActive || _prefetching) return;
        _prefetching = true;
        try
        {
            foreach (var sort in new[] { NhSortMode.PopularToday, NhSortMode.PopularWeek, NhSortMode.Popular, NhSortMode.Recent })
            {
                if (sort == SortMode) continue;
                if (_firstPageCache.TryGetValue(CacheKey(sort), out var c) && (DateTime.UtcNow - c.Date).TotalSeconds < 240) continue;
                try
                {
                    var key = CacheKey(sort);
                    var r = await FetchPage(1, sort, CancellationToken.None);
                    _firstPageCache[key] = new CachedFirstPage(AIContentFilter.Filtered(r.Result), r.NumPages > 1, DateTime.UtcNow);
                }
                catch { }
            }
        }
        finally { _prefetching = false; }
    }

    private string BuildQuery(bool includeAI)
    {
        var parts = new List<string>();
        if (IsSearchActive && SearchText.Length > 0) parts.Add(SearchText);
        if (includeAI)
        {
            if (AIContentFilter.IsEnabled) parts.Add(AIContentFilter.NhentaiQueryToken);
            parts.AddRange(ExcludedTags.NhentaiQueryTokens());
        }
        return string.Join(" ", parts);
    }

    private async Task<NhSearchResult> FetchPage(int page, NhSortMode? sortOverride, CancellationToken ct)
    {
        var sort = (sortOverride ?? SortMode).ApiSort();
        if (ExcludedTags.IsActive) await ExcludedTags.ResolveNhentaiIDsAsync(ct);
        if (!((AIContentFilter.IsEnabled || ExcludedTags.IsActive) && _useServerAIExclusion))
            return await NhentaiClient.SearchAsync(BuildQuery(false), page, sort, ct);
        try
        {
            var r = await NhentaiClient.SearchAsync(BuildQuery(true), page, sort, ct);
            if (page > 1 || r.Result.Count > 0) return r;
            LogManager.Shared.Log("AIFilter", "nhentai query with AI exclusion returned 0 results, retrying without it");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            LogManager.Shared.Log("AIFilter", $"nhentai query with AI exclusion failed ({e.Message}), retrying without it");
        }
        var plain = await NhentaiClient.SearchAsync(BuildQuery(false), page, sort, ct);
        if (plain.Result.Count > 0) _useServerAIExclusion = false;
        return plain;
    }
}
