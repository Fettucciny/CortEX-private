using System.Runtime.CompilerServices;
using CortEX.Services.AppShell;
using CortEX.Services.Downloads;
using CortEX.Services.Nhentai;
using CortEX.Views.Library;

namespace CortEX.Services.Library;

/// Connects the library area to the hooks of the other areas (shell, nhentai; E-Hentai calls in through
/// EhLibraryBridge) and starts the download manager once the main window exists. Only assigns delegates
/// at module load.
internal static class LibraryWiring
{
    [ModuleInitializer]
    internal static void Init()
    {
        ShellHooks.ImportGalleryArchive = async path => await GalleryExporter.ImportFromZip(path) is not null;
        ShellHooks.DownloadsCount = () => DownloadManager.Shared.Count;
        ShellHooks.DeleteAllDownloads = () => DownloadManager.Shared.DeleteAll();
        ShellHooks.ActiveDownloadCount = () => DownloadManager.Shared.RunningCount;
        ShellHooks.ResetAllReaderModeOverrides = () => DownloadManager.Shared.ResetAllReaderModeOverrides();
        ShellHooks.ClearReaderModeOverride = gid => DownloadManager.Shared.SetReaderModeOverride(gid, null);
        // Windows writes downloads straight into the chosen folder (no NAS staging, spec 3.15)
        ShellHooks.FinalizeStaging = gid =>
        {
            LogManager.Shared.Log("Download", $"finalize-staging gid={gid}: no staging on Windows (downloads go straight to the folder)");
            return Task.CompletedTask;
        };
        ShellHooks.StagingFolder = () => null;
        ShellHooks.ExternalFolders = new ExternalFoldersProxy();
        ShellHooks.OpenLocalReader = (gid, page) => LibraryActions.OpenLocalByGid(gid, page);
        ShellHooks.CreateFavoritesBackup = FavoritesBackup.CreateAsync;
        ShellHooks.RestoreFavoritesBackup = FavoritesBackup.RestoreAsync;
        ShellHooks.FavoritesIndexCounts = FavoritesBackup.Counts;

        NhHooks.RecordHistory = (g, page) => HistoryManager.Shared.RecordNh(g, page);
        NhHooks.UpdateLastPage = (id, page) => HistoryManager.Shared.UpdateLastPageNh(id, page);
        NhHooks.StartDownload = g => DownloadManager.Shared.StartNhentaiDownload(g);
        NhHooks.DownloadState = id =>
        {
            var dm = DownloadManager.Shared;
            var gid = -(long)id;
            if (dm.Progress(gid) is { } p) return new NhDownloadState(false, true, p.Current, p.Total);
            if (dm.IsDownloaded(gid) && dm.Get(gid) is { } m) return new NhDownloadState(true, false, m.DownloadedPages.Count, m.PageCount);
            return NhDownloadState.None;
        };
        NhHooks.CancelDownload = id => DownloadManager.Shared.CancelDownload(-(long)id);
        NhHooks.LocalPagePath = (id, index) =>
        {
            var gid = -(long)id;
            if (DownloadManager.Shared.Get(gid) is null) return null;
            var p = DownloadManager.Shared.PagePath(gid, index);
            return File.Exists(p) ? p : null;
        };

        _ = Task.Run(StartWhenReady);
    }

    private static async Task StartWhenReady()
    {
        for (var i = 0; i < 600 && (App.Window is null || Shell.Host is null); i++) await Task.Delay(100).ConfigureAwait(false);
        if (App.Window is not { } w) return;
        w.DispatcherQueue.TryEnqueue(() =>
        {
            try { DownloadManager.Shared.Start(); }
            catch (Exception e) { LogManager.Shared.Log("Download", $"start failed: {e}"); }
        });
        try { await ExternalFolderManager.Shared.RescanAll().ConfigureAwait(false); }
        catch (Exception e) { LogManager.Shared.Log("External", $"startup scan failed: {e.Message}"); }
        if (CortEX.MainWindow.IsHiddenTestRun && Environment.GetEnvironmentVariable("CORTEX_LIBRARY_SELFTEST") is { Length: > 0 } spec)
            _ = Task.Run(() => LibrarySelfTest.Run(spec));
    }

    /// Created lazily so module load doesn't touch the settings file.
    private sealed class ExternalFoldersProxy : IExternalFolders
    {
        public IReadOnlyList<ExternalFolderInfo> List() => ExternalFolderManager.Shared.List();
        public Task Add(string path) => ExternalFolderManager.Shared.Add(path);
        public void Remove(Guid id) => ExternalFolderManager.Shared.Remove(id);
        public Task RescanAll() => ExternalFolderManager.Shared.RescanAll();
    }
}
