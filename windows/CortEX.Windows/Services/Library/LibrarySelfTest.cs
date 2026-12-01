using System.IO.Compression;
using System.Text;
using CortEX.Services.Downloads;
using CortEX.Services.EHentai;
using CortEX.Services.Nhentai;

namespace CortEX.Services.Library;

/// End-to-end check of the download engine, library, local reader source, history and .cortex round trip.
/// Runs only in hidden test runs with CORTEX_LIBRARY_SELFTEST set, e.g. "eh,nh,out=C:\path\result.txt"
/// ("eh=<gid>/<token>" / "nh=<id>" pick a gallery; plain "eh" / "nh" pick a small one by search).
/// Everything it downloads or records is removed again; the app exits when done.
internal static class LibrarySelfTest
{
    private static readonly StringBuilder Out = new();

    private static void W(string s)
    {
        lock (Out) Out.AppendLine($"{DateTime.Now:HH:mm:ss} {s}");
        LogManager.Shared.Log("SelfTest", s);
    }

    public static async Task Run(string spec)
    {
        var parts = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var outPath = parts.FirstOrDefault(p => p.StartsWith("out="))?[4..] ?? Path.Combine(Path.GetTempPath(), "cortex_library_selftest.txt");
        try
        {
            for (var i = 0; i < 100 && !DownloadManager.Shared.IsStarted; i++) await Task.Delay(100);
            await Task.Delay(1500);
            W($"downloads root: {LibraryPaths.DownloadsRoot}; saved before test: {DownloadManager.Shared.Count}");
            await FormatChecks();
            foreach (var p in parts)
            {
                try
                {
                    if (p == "eh" || p.StartsWith("eh=")) await TestEh(p.Length > 3 ? p[3..] : null);
                    else if (p == "nh" || p.StartsWith("nh=")) await TestNh(p.Length > 3 ? int.Parse(p[3..]) : null);
                    else if (p == "ui") await UiPass();
                }
                catch (Exception e) { W($"FAIL {p}: {e}"); }
            }
        }
        catch (Exception e) { W($"FAIL: {e}"); }
        finally
        {
            W("done");
            try { File.WriteAllText(outPath, Out.ToString()); } catch { }
            await Task.Delay(500);
            Shell.OnUi(() => Microsoft.UI.Xaml.Application.Current.Exit());
        }
    }

    private static void Check(bool ok, string what) => W((ok ? "PASS " : "FAIL ") + what);

    private static async Task FormatChecks()
    {
        var m = new DownloadedGallery
        {
            Gid = 123, Token = "abc", Title = "T/1", CoverFileName = "cover.jpg", PageCount = 2,
            DownloadDate = DateTimeOffset.FromUnixTimeSeconds(978307200 + 786000000), IsComplete = true, DownloadedPages = [0, 1],
            Tags = ["female:glasses"],
        };
        var json = m.ToJsonString();
        Check(json.Contains("\"downloadDate\":786000000") && !json.Contains("isCancelled"), $"metadata json shape: {json}");
        var back = DownloadedGallery.FromJson("{\"gid\":3012345,\"token\":\"a1b2c3d4e5\",\"title\":\"[Artist] Title\",\"coverFileName\":\"cover.jpg\",\"pageCount\":24,\"downloadDate\":786000000.123,\"isComplete\":true,\"downloadedPages\":[0,1,2],\"hasAnimatedWebp\":false,\"tags\":[\"other:full color\"],\"unknown\":1}");
        Check(back is { Gid: 3012345, PageCount: 24, HasAnimatedWebp: false } && Math.Abs((back.DownloadDate - DateTimeOffset.FromUnixTimeSeconds(978307200 + 786000000)).TotalMilliseconds - 123) < 2,
            "metadata decode (iOS example, unknown key ignored)");
        Check(DownloadedGallery.FromJson("{\"gid\":1,\"title\":\"x\"}") is null, "metadata with missing keys is rejected");
        Check(ExternalFolderManager.GidFromPath(@"C:\x\a.cortex") == ExternalFolderManager.GidFromPath(@"C:\x\a.cortex")
              && ExternalFolderManager.GidFromPath(@"C:\x\a.cortex") > long.MaxValue / 2, "gidFromPath stable and large");
        Check(DownloadFormat.ByteSize(1536) == "2 KB" && DownloadFormat.ByteSize(5 * 1048576) == "5.0 MB" && DownloadFormat.Eta(3725) == "About 1h 2m"
              && DownloadFormat.Speed(1500) == "2 KB/s", "formatters");
        await Task.CompletedTask;
    }

    private static async Task<bool> WaitDone(long gid, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        await Task.Delay(1000);
        while (DateTime.UtcNow < until)
        {
            if (!DownloadManager.Shared.IsActive(gid)) return true;
            if (DownloadManager.Shared.Progress(gid) is { } p) W($"  progress {p.Current}/{p.Total} {p.Phase}");
            await Task.Delay(3000);
        }
        return false;
    }

    private static async Task TestEh(string? gidToken)
    {
        EhGallery g;
        if (gidToken is { } gt)
        {
            var s = gt.Split('/');
            g = new EhGallery { Gid = long.Parse(s[0]), Token = s[1], Title = "test" };
        }
        else
        {
            // a small Non-H gallery from the anonymous front page
            var (list, _) = await EhClient.FetchByUrl("https://e-hentai.org/?f_cats=767", EhHost.EHentai);
            W($"eh search: {list.Count} results");
            g = list.Where(x => x.PageCount is > 1 and <= 8).OrderBy(x => x.PageCount).FirstOrDefault() ?? list.First();
        }
        var (detail, _, _) = await EhClient.FetchGalleryDetail(g, EhHost.EHentai);
        g = detail.Gallery;
        W($"eh gallery gid={g.Gid} pages={g.PageCount}");
        if (g.PageCount > 12) { W("FAIL eh: gallery too big for a test"); return; }
        var had = DownloadManager.Shared.Get(g.Gid) is not null;
        Check(!had, "eh gallery not saved before");

        HistoryManager.Shared.Record(g, 0);
        HistoryManager.Shared.UpdateLastPage(g.Gid, 1);
        var h = HistoryManager.Shared.Merged().FirstOrDefault(i => i.Id == $"eh_{g.Gid}");
        Check(h is { LastReadPage: 1 }, "eh history entry recorded with last page 1");

        DownloadManager.Shared.StartDownload(g, EhHost.EHentai);
        Check(DownloadManager.Shared.IsActive(g.Gid), "eh download started");
        Check(await WaitDone(g.Gid, TimeSpan.FromMinutes(4)), "eh download finished in time");
        await VerifySaved(g.Gid, g.PageCount, "eh");
        await UiPass();

        await ExportImportRoundTrip(g.Gid);

        DownloadManager.Shared.DeleteDownload(g.Gid);
        await Task.Delay(500);
        Check(DownloadManager.Shared.Get(g.Gid) is null && !Directory.Exists(Path.Combine(LibraryPaths.DownloadsRoot, g.Gid.ToString())), "eh delete removes folder and record");
        if (h is not null) HistoryManager.Shared.Remove(h);
    }

    private static async Task TestNh(int? id)
    {
        NhGallery g;
        if (id is { } i) g = await NhentaiClient.FetchGalleryAsync(i);
        else
        {
            var res = await NhentaiClient.SearchAsync("pages:<4", 1);
            W($"nh search: {res.Result.Count} results");
            g = await NhentaiClient.FetchGalleryAsync(res.Result.First(x => x.NumPages is > 0 and < 6 || x.NumPages == 0).Id);
        }
        W($"nh gallery id={g.Id} pages={g.NumPages}");
        if (g.NumPages > 12) { W("FAIL nh: gallery too big for a test"); return; }
        var gid = -(long)g.Id;
        Check(DownloadManager.Shared.Get(gid) is null, "nh gallery not saved before");

        NhHooks.RecordHistory?.Invoke(g, 0);
        NhHooks.UpdateLastPage?.Invoke(g.Id, 2);
        var h = HistoryManager.Shared.Merged().FirstOrDefault(x => x.Id == $"nh_{g.Id}");
        Check(h is { LastReadPage: 2 }, "nh history entry recorded with last page 2");

        Shell.OnUi(() => Shell.SelectTab(AppTab.Library)); // the Downloading row renders while it runs
        NhHooks.StartDownload?.Invoke(g);
        Check(DownloadManager.Shared.IsActive(gid), "nh download started");
        Check(await WaitDone(gid, TimeSpan.FromMinutes(3)), "nh download finished in time");
        await VerifySaved(gid, g.NumPages, "nh");
        var state = NhHooks.DownloadState?.Invoke(g.Id);
        Check(state is { Downloaded: true }, "nh detail hook reports Downloaded");
        Check(NhHooks.LocalPagePath?.Invoke(g.Id, 0) is { } lp && File.Exists(lp), "nh local page path hook");
        DownloadManager.Shared.DeleteDownload(gid);
        await Task.Delay(500);
        Check(DownloadManager.Shared.Get(gid) is null && !Directory.Exists(Path.Combine(LibraryPaths.DownloadsRoot, gid.ToString())), "nh delete removes folder and record");
        if (h is not null) HistoryManager.Shared.Remove(h);
    }

    private static async Task VerifySaved(long gid, int pages, string tag)
    {
        await DownloadManager.Shared.FlushWrites();
        var m = DownloadManager.Shared.Get(gid);
        Check(m is { IsComplete: true } && m.DownloadedPages.Count == pages, $"{tag} meta complete {m?.DownloadedPages.Count}/{pages}");
        var dir = DownloadManager.Shared.GalleryDir(gid);
        var files = Directory.Exists(dir) ? Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(x => x).ToList() : [];
        W($"  files: {string.Join(", ", files)}");
        Check(Enumerable.Range(0, pages).All(i => ImageSniff.IsValidImageFile(Path.Combine(dir, LibraryPaths.PageFileName(i)))), $"{tag} page_0000..page_{pages - 1:0000} valid images");
        var disk = DownloadedGallery.FromJson(File.ReadAllText(Path.Combine(dir, "metadata.json")));
        Check(disk is { IsComplete: true } && disk.Gid == gid, $"{tag} metadata.json on disk decodes");
        Check(File.Exists(Path.Combine(dir, "cover.jpg")), $"{tag} cover.jpg saved");
        Check(DownloadManager.Shared.Snapshot().Any(x => x.Gid == gid && x.IsComplete && x.AutoSaveOnly != true), $"{tag} listed in Saved");
        var src = new LocalReaderSource(m!);
        Check(src.Id == $"local:{gid}" && src.PageCount == pages, $"{tag} local reader id/page count");
        var first = await src.LoadPageAsync(0, null, CancellationToken.None);
        var last = await src.LoadPageAsync(pages - 1, null, CancellationToken.None);
        Check(first is not null && ImageSniff.IsValidImage(first) && last is not null && ImageSniff.IsValidImage(last), $"{tag} local reader loads first/last page");
        try
        {
            await src.LoadPageAsync(pages + 3, null, CancellationToken.None);
            Check(false, $"{tag} missing page throws");
        }
        catch (FileNotFoundException e) { Check(e.Message == $"Page {pages + 4} not found", $"{tag} missing page → \"{e.Message}\""); }
        src.OnPageShown(1);
        Check(Settings.GetInt(LibraryKeys.LocalReaderBookmark(gid)) == 1, $"{tag} local bookmark written");
    }

    /// Show the library-area tabs (list and grid layout) with a saved gallery present; any crash ends the run.
    private static async Task UiPass()
    {
        var step = 0;
        async Task OnUi(Action a)
        {
            W($"  ui step {++step}");
            var tcs = new TaskCompletionSource();
            Shell.OnUi(() => { try { a(); tcs.TrySetResult(); } catch (Exception e) { tcs.TrySetException(e); } });
            await tcs.Task;
            await Task.Delay(1500);
        }
        var layout = Settings.GetString(Keys.LibraryListLayout, "list");
        try
        {
            await OnUi(() => Shell.SelectTab(AppTab.Library));
            await OnUi(() => Settings.Set(Keys.LibraryListLayout, layout == "grid" ? "list" : "grid"));
            await OnUi(() => { Shell.SelectTab(AppTab.History); Shell.SelectTab(AppTab.Library); });
            await OnUi(() => Shell.SelectTab(AppTab.History));
            await OnUi(() => Shell.SelectTab(AppTab.Wishlist));
            await OnUi(() => Shell.SelectTab(AppTab.ForYou));
            await OnUi(() => Shell.Navigate(typeof(Views.Library.GachaPage)));
            await OnUi(() => Shell.SelectTab(AppTab.Library));
            if (DownloadManager.Shared.Snapshot().FirstOrDefault() is { } m)
            {
                await OnUi(() => _ = Views.Library.LibraryActions.OpenLocal(m, 2, true, Reader.LaunchRoute.LibraryCardTile));
                await Task.Delay(1500);
                await OnUi(() => Shell.Host?.CloseReader());
            }
            Check(true, "ui: Library (list+grid), History, Wishlist, For You, Gacha, local reader opened without crash");
        }
        catch (Exception e) { Check(false, $"ui pass: {e}"); }
        finally { Settings.Set(Keys.LibraryListLayout, layout); }
    }

    private static async Task ExportImportRoundTrip(long gid)
    {
        var dest = Path.Combine(LibraryPaths.Temp, $"selftest_{gid}.cortex");
        var path = await GalleryExporter.ExportAsZipStreaming(gid, dest);
        var before = DownloadManager.Shared.Get(gid)!;
        using (var za = ZipFile.OpenRead(path))
        {
            var names = za.Entries.Select(e => e.FullName).ToList();
            W($"  .cortex entries: {string.Join(", ", names)}");
            Check(names.Contains("metadata.json") && names.Contains("page_0000.jpg"), ".cortex has metadata.json and page_0000.jpg");
            Check(za.Entries.All(e => e.CompressedLength == e.Length), ".cortex entries are stored");
            using var ms = new MemoryStream();
            using (var s = za.GetEntry("page_0000.jpg")!.Open()) s.CopyTo(ms);
            Check(ms.ToArray().SequenceEqual(File.ReadAllBytes(DownloadManager.Shared.PagePath(gid, 0))), ".cortex page bytes and CRC read back by ZipArchive");
        }
        DownloadManager.Shared.DeleteDownload(gid);
        await Task.Delay(300);
        Check(DownloadManager.Shared.Get(gid) is null, "deleted before import");
        var imported = await GalleryExporter.ImportFromZip(path);
        var after = DownloadManager.Shared.Get(gid);
        Check(imported == gid && after is not null && after.DownloadedPages.Count == before.DownloadedPages.Count
              && after.Title == before.Title && DownloadManager.Shared.LastImportedGid == gid, ".cortex import restores the gallery");
        Check(ImageSniff.IsValidImageFile(DownloadManager.Shared.PagePath(gid, 0)), "imported page file valid");

        // external folder reading of the same archive
        var extDir = Path.Combine(LibraryPaths.Temp, $"selftest_ext_{gid}");
        Directory.CreateDirectory(extDir);
        File.Copy(path, Path.Combine(extDir, "a.cortex"), true);
        var ext = ExternalFolderManager.Shared;
        await ext.Add(extDir);
        var eg = ext.Galleries.FirstOrDefault(x => x.ExternalPath?.StartsWith(extDir) == true);
        Check(eg is { Source: "external_zip" } && eg.OriginalGid == gid, "external folder lists the .cortex (originalGid kept)");
        if (eg is not null)
        {
            var src = new LocalReaderSource(eg, external: true);
            var b = await src.LoadPageAsync(0, null, CancellationToken.None);
            Check(b is not null && ImageSniff.IsValidImage(b), "external .cortex page extracts and loads");
            try { Directory.Delete(Path.Combine(LibraryPaths.ExternalCache, eg.Gid.ToString()), true); } catch { }
        }
        foreach (var f in ext.List().Where(f => f.Path.StartsWith(extDir, StringComparison.OrdinalIgnoreCase))) ext.Remove(f.Id);
        await Task.Delay(300);
        try { Directory.Delete(extDir, true); } catch { }
        try { File.Delete(path); } catch { }
        DownloadManager.Shared.LastImportedGid = null;
    }
}
