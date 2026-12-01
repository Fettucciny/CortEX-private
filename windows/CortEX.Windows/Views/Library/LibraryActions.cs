using CortEX.Services;
using CortEX.Services.Downloads;
using CortEX.Services.EHentai;
using CortEX.Services.Library;
using CortEX.Services.Nhentai;
using CortEX.Services.Reader;
using CortEX.Views.EHentai;
using CortEX.Views.Nhentai;
using CortEX.Views.Settings;
using Microsoft.UI.Xaml.Controls;

namespace CortEX.Views.Library;

using Settings = CortEX.Services.Settings;

/// Library actions shared by the pages: open the local reader (resume prompt), page details, export, import.
public static class LibraryActions
{
    private static void Log(string msg) => LogManager.Shared.Log("Library", msg);

    /// Open a saved / external gallery. page 0 without explicitPage offers to resume from the bookmark.
    public static async Task OpenLocal(DownloadedGallery meta, int page, bool explicitPage, LaunchRoute route, bool live = false)
    {
        var external = meta.IsExternal || meta.ExternalPath is not null;
        var count = Math.Max(meta.PageCount, 1);
        if (page == 0 && !explicitPage && !live)
        {
            var saved = Settings.GetInt(LibraryKeys.LocalReaderBookmark(meta.Gid));
            if (saved > 0 && saved < meta.PageCount && Shell.Host?.XamlRoot is { } root)
            {
                var d = new ContentDialog
                {
                    Title = "Continue where you left off?",
                    PrimaryButtonText = $"Resume from page {saved + 1}",
                    CloseButtonText = "Start from the beginning",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = root,
                };
                try { if (await d.ShowAsync() == ContentDialogResult.Primary) page = saved; }
                catch { }
            }
        }
        if (!external) await DownloadManager.Shared.EnsureAnimatedWebpScanned(meta.Gid);
        else if (meta.IsExternalZip) _ = ExternalFolderManager.Shared.MaterializedImagePath(meta.Gid, Math.Min(page, count - 1));
        Shell.OpenReader(new LocalReaderSource(DownloadManager.Shared.Get(meta.Gid) is { } fresh && !external ? fresh : meta, live, external),
            Math.Clamp(page, 0, count - 1), route);
    }

    /// cortex://reader/local: false when the gallery isn't saved.
    public static bool OpenLocalByGid(long gid, int page)
    {
        var meta = DownloadManager.Shared.Get(gid) ?? ExternalFolderManager.Shared.Find(gid);
        if (meta is null) return false;
        _ = OpenLocal(meta, Math.Max(0, page), explicitPage: true, LaunchRoute.UrlSchemeLocal);
        return true;
    }

    public static bool CanShowDetails(DownloadedGallery m) =>
        m.Source is not ("external" or "external_zip") || m.OriginalGid is not null;

    /// "View page details for this gallery": nhentai / E-H detail page with a stub (it refetches).
    public static void ShowDetails(DownloadedGallery m)
    {
        if (m.IsNhentai)
        {
            var id = (int)Math.Abs(m.OriginalGid ?? m.Gid);
            Shell.Navigate(typeof(NhentaiDetailPage), NhGallery.Stub(id, "", m.Title, m.PageCount));
        }
        else
        {
            Shell.Navigate(typeof(EhGalleryDetailPage), new EhGallery
            {
                Gid = m.OriginalGid ?? m.Gid, Token = m.Token, Title = m.Title, PageCount = m.PageCount, Tags = m.Tags ?? [],
            });
        }
    }

    /// Export to a file the user picks (.cortex, or .zip with the same content).
    public static async Task Export(DownloadedGallery m, Action<int, int>? progress, CancellationToken ct)
    {
        var name = LibraryPaths.SafeName(m.Title);
        var target = await FilePickers.PickSave(name, "Cort:EX archive", ".cortex", ".zip");
        if (target is null) return;
        var p = new Progress<(int Done, int Total)>(t => progress?.Invoke(t.Done, t.Total));
        await GalleryExporter.ExportAsZipStreaming(m.Gid, target, p, ct);
        Shell.ShowToast("Exported");
        Log($"export gid={m.Gid} → {target}");
    }

    /// Import button: pick a .cortex / .zip and import it.
    public static async Task<(bool Picked, long? Gid)> ImportPicked(Action? started = null)
    {
        var path = await FilePickers.PickOpen(".cortex", ".zip", ".cbz");
        if (path is null) return (false, null);
        started?.Invoke();
        return (true, await GalleryExporter.ImportFromZip(path));
    }

    /// Pages of an E-H history entry as a gallery (detail navigation).
    public static void OpenEhDetail(EhGallery g) => EhNav.OpenDetail(g);
}
