namespace CortEX.Services.Nhentai;

/// Integration points owned by the library area (browsing history, downloads). No-ops for now; the
/// library area wires them (assign the delegates at startup, or replace the bodies).
public static class NhHooks
{
    // HISTORY: record the gallery in history_nh.json (upsert: viewedDate = now, lastReadPage = max(old, page),
    // replace the stored gallery, move to the top; max 500). Called when the reader is opened from the
    // detail page (page 0 or the tapped page), from any preview, from favorites / tag search.
    public static Action<NhGallery, int>? RecordHistory { get; set; }

    // HISTORY: advance lastReadPage of history entry `id` (only increases). Called on reader page changes.
    public static Action<int, int>? UpdateLastPage { get; set; }

    // DOWNLOAD: startNhentaiDownload(gallery): local gid = -id, metadata token "nh_{media_id}", source
    // "nhentai"; then the app switches to the Library (Downloads) tab.
    public static Action<NhGallery>? StartDownload { get; set; }

    // DOWNLOAD: state of the local download of nhentai gallery `id` (gid = -id) for the detail button.
    public static Func<int, NhDownloadState>? DownloadState { get; set; }

    // DOWNLOAD: cancel an active download of nhentai gallery `id`.
    public static Action<int>? CancelDownload { get; set; }

    // DOWNLOAD: path of a downloaded page file for nhentai gallery `id` at the 0-based `index`
    // (page_{index:0000}.jpg in the gallery folder), or null. The reader source reads it before the network.
    public static Func<int, int, string?>? LocalPagePath { get; set; }

    /// Raised by the library area when download progress changes (detail page refreshes its button).
    public static event Action<int>? DownloadChanged;
    public static void RaiseDownloadChanged(int id) => DownloadChanged?.Invoke(id);

    internal static void Record(NhGallery g, int page)
    {
        try { RecordHistory?.Invoke(g, page); } catch (Exception e) { LogManager.Shared.Log("nhentai", $"history hook failed: {e.Message}"); }
    }

    internal static void LastPage(int id, int page)
    {
        try { UpdateLastPage?.Invoke(id, page); } catch { }
    }
}

public sealed record NhDownloadState(bool Downloaded, bool Downloading, int Current, int Total)
{
    public static readonly NhDownloadState None = new(false, false, 0, 0);
}
