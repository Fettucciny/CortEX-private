namespace CortEX.Services.Reader;

/// Where a reader was opened from (the iOS LaunchRoute; logged as "ROUTE <route> ...").
public enum LaunchRoute
{
    LibraryCardTile, LibraryCardRead, LibraryCardJacket, LibraryDetailSheet, LibraryLiveDL, LibraryPreviewOverlay,
    OnlineList, OnlineDetail, OnlineHistory, OnlineFavorites, OnlineTagSearch,
    NhList, NhDetail, NhDetailPreview, NhHistory, NhFavorites,
    UrlSchemeOnline, UrlSchemeLocal,
}

/// One gallery as the reader sees it. Implemented per source (E-Hentai online, nhentai online,
/// downloaded / local). Methods may be called from any thread; they must be safe to call
/// concurrently for different pages.
public interface IReaderSource
{
    /// Stable id: "eh:<gid>", "nh:<id>", "local:<gid>" — used for progress, history and caches.
    string Id { get; }
    string Title { get; }
    /// Number of pages (may be 0 until known; raise PageCountChanged when it changes).
    int PageCount { get; }
    event Action? PageCountChanged;

    /// Language of the text on the pages for translation ("ja", "en", "zh-Hans"…), or null = unknown.
    string? SourceLanguage { get; }

    /// Encoded full-size page image (JPEG/PNG/GIF/WebP bytes), 0-based index. Null when it cannot
    /// be loaded. progress: 0..1 when known.
    Task<byte[]?> LoadPageAsync(int index, IProgress<double>? progress, CancellationToken ct);

    /// Encoded small preview of a page for the scrubber / page grid (null = none available).
    Task<byte[]?> LoadThumbAsync(int index, CancellationToken ct);

    /// Drop any cached URL for this page and load it again from another mirror ("Reload").
    Task<byte[]?> ReloadPageAsync(int index, CancellationToken ct) => LoadPageAsync(index, null, ct);

    /// Called by the reader when the user is on a page (history, resume position, auto-save).
    void OnPageShown(int index) { }

    /// Called when the reader closes (e.g. to offer "download the remaining pages").
    void OnReaderClosed(int lastIndex) { }
}
