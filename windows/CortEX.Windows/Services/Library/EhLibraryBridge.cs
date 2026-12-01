using CortEX.Services.Downloads;
using CortEX.Services.EHentai;
using CortEX.Services.Reader;
using Microsoft.UI.Xaml.Controls;

namespace CortEX.Services.Library;

/// What EhHooks' download / history members do (library area).
public static class EhLibraryBridge
{
    public static EhHooks.DownloadState? GetDownloadState(long gid)
    {
        var dm = DownloadManager.Shared;
        if (dm.Progress(gid) is { } p) return new EhHooks.DownloadState(false, p.Current, p.Total);
        if (dm.IsDownloaded(gid) && dm.Get(gid) is { } m) return new EhHooks.DownloadState(true, m.DownloadedPages.Count, m.PageCount);
        return null;
    }

    public static void StartDownload(EhGallery gallery, EhHost host)
    {
        DownloadManager.Shared.StartDownload(gallery, host);
        if (DownloadManager.Shared.IsActive(gallery.Gid)) Shell.SelectTab(AppTab.Library);
    }

    public static void CancelDownload(long gid) => DownloadManager.Shared.CancelDownload(gid);

    public static string? LocalPagePath(long gid, int index)
    {
        if (DownloadManager.Shared.Get(gid) is null) return null;
        var p = DownloadManager.Shared.PagePath(gid, index);
        return File.Exists(p) ? p : null;
    }

    public static void RecordGalleryOpened(EhGallery gallery) => HistoryManager.Shared.Record(gallery, 0);

    /// History position + auto-save of the shown page (bytes from the image cache the reader filled).
    public static void RecordReadPosition(EhGallery gallery, EhHost host, int index)
    {
        HistoryManager.Shared.UpdateLastPage(gallery.Gid, index);
        if (!DownloadManager.AutoSaveEnabled) return;
        _ = Task.Run(() =>
        {
            try
            {
                var ctx = EhGalleryContext.For(gallery, host);
                if (ctx.ResolvedImageUrl(index) is not { } url) return;
                var data = ImageCache.Shared.Memory(url) ?? ImageCache.Shared.Disk(url);
                if (data is null || !ImageSniff.IsValidImage(data) || EhClient.Is509Image(url, data)) return;
                var count = Math.Max(ctx.PageCount, gallery.PageCount);
                DownloadManager.Shared.AutoSavePage(gallery.Gid, gallery.Token, gallery.Title, count, index, data);
                if (index == 0 && gallery.CoverURL is { } cover && ImageCache.Shared.Memory(cover) is { } c)
                    DownloadManager.Shared.AutoSaveCover(gallery.Gid, c);
            }
            catch (Exception e) { LogManager.Shared.Log("Download", $"auto-save failed: {e.Message}"); }
        });
    }

    /// "Register as saved" prompt after the online reader closes (spec 3.12).
    public static async void ReaderClosed(EhGallery gallery, EhHost host, int lastIndex)
    {
        try
        {
            if (!DownloadManager.AutoSaveEnabled) return;
            await Task.Delay(400); // let the last auto-save writes land
            var dm = DownloadManager.Shared;
            if (dm.IsActive(gallery.Gid)) return;
            var meta = dm.Get(gallery.Gid);
            if (meta is null || meta.AutoSaveOnly != true) return;
            var ctx = EhGalleryContext.For(gallery, host);
            var total = Math.Max(ctx.PageCount, gallery.PageCount);
            var saved = meta.DownloadedPages.Count;
            if (saved == 0 || (total > 0 && saved >= total)) return;
            if (Shell.Host?.XamlRoot is not { } root) return;
            var d = new ContentDialog
            {
                Title = "Register as saved",
                Content = $"{saved}/{total} pages saved. Download the rest?",
                PrimaryButtonText = "Download remaining",
                SecondaryButtonText = "Close as is",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = root,
            };
            var r = await d.ShowAsync();
            if (r == ContentDialogResult.Primary)
            {
                await Task.Delay(500);
                dm.StartDownload(ctx.Gallery.PageCount > 0 ? ctx.Gallery : gallery, host);
            }
            else if (r == ContentDialogResult.Secondary) dm.DeleteDownload(gallery.Gid);
            else Shell.OpenReader(new EhReaderSource(ctx), Math.Max(0, lastIndex), LaunchRoute.OnlineDetail); // stay in the reader
        }
        catch (Exception e) { LogManager.Shared.Log("Download", $"close prompt failed: {e.Message}"); }
    }
}
