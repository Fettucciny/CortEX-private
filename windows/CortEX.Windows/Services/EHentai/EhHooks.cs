namespace CortEX.Services.EHentai;

/// Calls from the E-H screens into areas that aren't written yet (downloads, history, nhentai).
/// Each method is a no-op (or a simple fallback) until the owning area wires it.
public static class EhHooks
{
    /// Download state shown on the detail page.
    public sealed record DownloadState(bool Completed, int Current, int Total);

    // DOWNLOAD: return the download state of gid (null = not downloaded / not downloading).
    // iOS: DownloadManager.activeDownloads[gid] / isDownloaded(gid).
    public static DownloadState? GetDownloadState(long gid) => Library.EhLibraryBridge.GetDownloadState(gid);

    // DOWNLOAD: start downloading `gallery` from `host` (iOS DownloadManager.startDownload), then
    // switch to the Library tab (iOS navigates to the Downloads tab). The large-download confirmation is
    // already shown by the detail page.
    public static void StartDownload(EhGallery gallery, EhHost host) => Library.EhLibraryBridge.StartDownload(gallery, host);

    // DOWNLOAD: cancel the active download of gid.
    public static void CancelDownload(long gid) => Library.EhLibraryBridge.CancelDownload(gid);

    // DOWNLOAD: event raised when a download's state changes (detail page refreshes its download area).
    public static event Action<long>? DownloadStateChanged;
    internal static void RaiseDownloadStateChanged(long gid) => DownloadStateChanged?.Invoke(gid);

    // DOWNLOAD: path of a downloaded page image (0-based) for offline thumbnails, or null.
    public static string? LocalPagePath(long gid, int index) => Library.EhLibraryBridge.LocalPagePath(gid, index);

    // HISTORY: record that `gallery` (E-H, host) was opened (iOS HistoryManager.add on detail open /
    // preview open; history_eh, 500 entries).
    public static void RecordGalleryOpened(EhGallery gallery, EhHost host) => Library.EhLibraryBridge.RecordGalleryOpened(gallery);

    // HISTORY: record the reader position (page `index`, 0-based) of `gallery` for resume / history.
    public static void RecordReadPosition(EhGallery gallery, EhHost host, int index) => Library.EhLibraryBridge.RecordReadPosition(gallery, host, index);

    // HISTORY: the reader closed on `lastIndex` (e.g. offer "download the remaining pages").
    public static void ReaderClosed(EhGallery gallery, EhHost host, int lastIndex) => Library.EhLibraryBridge.ReaderClosed(gallery, host, lastIndex);

    // NHENTAI: search nhentai for a removed E-H gallery and show up to 5 results (iOS: in-app nhentai
    // search API, tap → open the nhentai reader). Fallback: open the nhentai.net search in the browser.
    public static async void SearchOnNhentai(string query)
    {
        try { await Windows.System.Launcher.LaunchUriAsync(new Uri("https://nhentai.net/search/?q=" + Uri.EscapeDataString(query))); }
        catch { }
    }
}
