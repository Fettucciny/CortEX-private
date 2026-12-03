using System.Collections.ObjectModel;
using CortEX.Services.Common;

namespace CortEX.Services.EHentai;

/// Gallery list state (iOS GalleryListViewModel). Use from the UI thread.
public sealed class EhGalleryListModel
{
    public ObservableCollection<EhGallery> Galleries { get; } = [];
    public bool IsLoading { get; private set; }
    public string? ErrorMessage { get; private set; }
    public bool HasMore { get; private set; }
    public bool IsShowingPlaceholder { get; private set; }

    public EhHost Host { get; set; } = EhHost.ExHentai;
    public string SearchText { get; set; } = "";
    public int? CategoryFilter { get; set; }
    public string? BaseQuery { get; set; }
    public int? MinRating { get; set; }
    /// Show the favourites cache while the first page loads when no list cache exists (iOS behaviour).
    public bool UseFavoritesPlaceholder { get; set; } = true;
    /// Whether the very first reset load has finished (later reset loads scroll to top).
    public int ResetCount { get; private set; }

    /// Raised after every state change (loading, results, error).
    public event Action? StateChanged;
    /// Raised after a successful reset load other than the first one (scroll to top).
    public event Action? ScrollReset;

    private string? _nextPageUrl;
    private CancellationTokenSource? _cts;

    /// Untranslated query (cache key).
    public string? BuildQuery() => Compose(SearchText);

    /// Query sent to E-H (tag translation applied).
    public string? BuildQueryWithTagTranslation() =>
        Compose(SearchText.Length > 0 && EhTagTranslator.IsEnabled ? EhTagTranslator.Translate(SearchText) : SearchText);

    private string? Compose(string text)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(BaseQuery)) parts.Add(BaseQuery);
        if (!string.IsNullOrWhiteSpace(text)) parts.Add(text);
        if (AIContentFilter.IsEnabled) parts.Add(AIContentFilter.EhentaiQueryToken);
        parts.AddRange(ExcludedTags.EhentaiQueryTokens());
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    private static List<EhGallery> AiFiltered(IEnumerable<EhGallery> list) =>
        AIContentFilter.Filtered(list, g => g.Tags, g => g.Title);

    private string CacheKey => $"list_{(CategoryFilter?.ToString() ?? "all")}_{BuildQuery() ?? ""}".Replace(' ', '_');

    public void Clear()
    {
        _cts?.Cancel();
        Galleries.Clear();
        _nextPageUrl = null;
        HasMore = false;
        ErrorMessage = null;
        IsLoading = false;
        IsShowingPlaceholder = false;
        StateChanged?.Invoke();
    }

    /// New search / refresh: cancels any running load.
    public Task RefreshAsync() => LoadAsync(reset: true);

    public Task LoadNextPageAsync()
    {
        if (!HasMore || IsLoading) return Task.CompletedTask;
        return LoadAsync(reset: false);
    }

    private async Task LoadAsync(bool reset)
    {
        if (reset) { _cts?.Cancel(); _nextPageUrl = null; }
        var cts = new CancellationTokenSource();
        if (reset || _cts is null || _cts.IsCancellationRequested) _cts = cts; else cts = _cts;
        var ct = cts.Token;
        // the cache key always follows the current query (quirk 2 fixed)
        var cacheKey = CacheKey;

        if (reset && Galleries.Count == 0)
        {
            var cached = EhStorage.LoadList(cacheKey);
            var placeholder = cached is { Count: > 0 } ? cached : UseFavoritesPlaceholder ? EhFavoritesCache.All : [];
            foreach (var g in AiFiltered(placeholder)) Galleries.Add(g);
            IsShowingPlaceholder = Galleries.Count > 0;
        }
        IsLoading = true;
        ErrorMessage = null;
        StateChanged?.Invoke();

        try
        {
            var next = reset ? null : _nextPageUrl;
            var (list, page) = next is not null
                ? await EhClient.FetchByUrl(next, Host, ct)
                : await EhClient.FetchGalleryList(Host, BuildQueryWithTagTranslation(), CategoryFilter, MinRating, ct);
            if (ct.IsCancellationRequested) return;
            var filtered = AiFiltered(list);
            if (reset)
            {
                Galleries.Clear();
                foreach (var g in filtered) Galleries.Add(g);
                IsShowingPlaceholder = false;
                var saveList = list;
                _ = Task.Run(() => EhStorage.SaveList(cacheKey, saveList));
                if (ResetCount++ > 0) ScrollReset?.Invoke();
            }
            else
            {
                var known = Galleries.Select(g => g.Gid).ToHashSet();
                foreach (var g in filtered)
                    if (known.Add(g.Gid)) Galleries.Add(g);
            }
            _nextPageUrl = page.NextURL;
            HasMore = page.HasNext && page.NextURL is not null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception e)
        {
            ErrorMessage = e is EhException ? e.Message : e is HttpRequestException or TaskCanceledException ? $"Network error: {e.Message}" : e.Message;
            LogManager.Shared.Log("GalleryList", $"load failed: {e.Message}");
        }
        finally
        {
            if (!ct.IsCancellationRequested || _cts == cts)
            {
                IsLoading = false;
                StateChanged?.Invoke();
            }
        }
    }
}
