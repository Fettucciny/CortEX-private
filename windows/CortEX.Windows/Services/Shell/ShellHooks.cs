namespace CortEX.Services.AppShell;

/// Things the settings screen, the cortex:// router, the lock screen and the character census need
/// from other areas. Each area sets its delegates once at startup (e.g. in its service's static
/// initializer or when its first page loads). Unset hooks are treated as "not available yet": the UI
/// shows a neutral value and the call is logged.
public static class ShellHooks
{
    // ---- library / downloads (library area) ----

    /// Import a .cortex / .zip gallery archive (iOS GalleryExporter.importFromZip). True = imported.
    public static Func<string, Task<bool>>? ImportGalleryArchive { get; set; }
    /// Number of saved galleries (Settings > Cache Management "Saved galleries").
    public static Func<int>? DownloadsCount { get; set; }
    /// Delete every download and its metadata.
    public static Func<Task>? DeleteAllDownloads { get; set; }
    /// Active downloads (debug HUD "<n>DL").
    public static Func<int>? ActiveDownloadCount { get; set; }
    /// DownloadManager.resetAllReaderModeOverrides() (Display > Reset Animated Gallery Mode Choices).
    public static Action? ResetAllReaderModeOverrides { get; set; }
    /// DownloadManager.setReaderModeOverride(gid, nil) (cortex://reader/clear-override).
    public static Action<long>? ClearReaderModeOverride { get; set; }
    /// DownloadManager.moveStagingToFinalDest(gid) (cortex://action/finalize-staging).
    public static Func<long, Task>? FinalizeStaging { get; set; }
    /// Folder holding per-gallery staging folders (cortex://debug/disk-space), or null.
    public static Func<string?>? StagingFolder { get; set; }
    /// External library folders (Settings > External folders, cortex://external/*).
    public static IExternalFolders? ExternalFolders { get; set; }

    // ---- animation (reader area) ----

    /// Size of the converted-video cache in bytes (Settings > Video Cache).
    public static Func<long>? AnimatedCacheBytes { get; set; }
    public static Action? ClearAnimatedCache { get; set; }
    /// AnimatedPlaybackCoordinator.toggle(readerID, index) (cortex://reader/play).
    public static Action<string, int>? TogglePlayback { get; set; }
    /// True/false when the upscaler model's availability is known (Settings > Quality caption).
    public static Func<bool>? UpscalerModelAvailable { get; set; }

    /// "Reset Translation Cache": readers drop their translated pages (PageTranslationEngine.Reset()).
    public static event Action? TranslationCacheResetRequested;
    public static void RequestTranslationCacheReset() => TranslationCacheResetRequested?.Invoke();

    // ---- readers opened by cortex:// (E-Hentai / library areas) ----

    /// cortex://reader/online: (gid, token, page, isExhentai). Open the online reader with
    /// LaunchRoute.UrlSchemeOnline and a stub gallery titled "(cortex debug)".
    public static Action<long, string, int, bool>? OpenOnlineReader { get; set; }
    /// cortex://reader/local: (gid, page) → false when the gallery isn't downloaded.
    public static Func<long, int, bool>? OpenLocalReader { get; set; }

    // ---- favorites (E-Hentai / nhentai areas) ----

    /// E-H favourites cache count (Settings > Favorites "Cache count").
    public static Func<int>? EhFavoritesCacheCount { get; set; }
    /// FavoritesViewModel.fullRefreshFromServer(); report the running total loaded.
    public static Func<IProgress<int>, CancellationToken, Task>? ReloadAllFavorites { get; set; }
    /// PHOENIX MODE: write favorites_backup_<date>.json and return its path (null = failed).
    public static Func<Task<string?>>? CreateFavoritesBackup { get; set; }
    /// PHOENIX MODE: restore from a backup file, returns the number of entries restored.
    public static Func<string, Task<int>>? RestoreFavoritesBackup { get; set; }
    /// Favourite index entries per site (PHOENIX caption).
    public static Func<(int eh, int nh)>? FavoritesIndexCounts { get; set; }
    /// Cover URLs of cached favourites for the lock-screen wall (only cached images are used).
    public static Func<IEnumerable<string>>? NhFavoriteCoverUrls { get; set; }
    public static Func<IEnumerable<string>>? EhFavoriteCoverUrls { get; set; }

    // ---- accounts (E-Hentai / nhentai areas) ----

    /// Full reset: log out of every site and delete login cookies (E-H cookies, nhentai cookies and
    /// credentials, WebView2 cookies, HttpClient cookie containers). Secrets in SecretStore are wiped
    /// by the settings area afterwards (except the app PIN).
    public static Func<Task>? LogoutAll { get; set; }

    // ---- Favorite Character Management (E-Hentai / nhentai areas) ----

    /// E-H favourites for the character census. fetchAllTags = true: fetch tags for every favourite
    /// through the API (first run); false: only for favourites whose cached tags are empty. Write the
    /// fetched tags back into the favourites cache.
    public static Func<bool, CancellationToken, Task<IReadOnlyList<CensusGallery>>>? CensusEhFavorites { get; set; }
    /// nhentai favourites for the character census (tags of type "character").
    public static Func<CancellationToken, Task<IReadOnlyList<CensusGallery>>>? CensusNhFavorites { get; set; }
}

/// A favourite as the character census sees it. Characters: names without the "character:" prefix.
/// Open: show the gallery's detail page (E-H in the Favorites tab / nhentai detail).
public sealed class CensusGallery(string site, long id, string title, string? coverUrl,
                                  IReadOnlyList<string> characters, Action? open = null)
{
    public string Site { get; } = site;
    public long Id { get; } = id;
    public string Title { get; } = title;
    public string? CoverUrl { get; } = coverUrl;
    public IReadOnlyList<string> Characters { get; } = characters;
    public Action? Open { get; } = open;
}

public sealed record ExternalFolderInfo(Guid Id, string Name, string Path, DateTimeOffset Added, bool IsStale);

public interface IExternalFolders
{
    IReadOnlyList<ExternalFolderInfo> List();
    Task Add(string path);
    void Remove(Guid id);
    Task RescanAll();
}
