using System.Runtime.InteropServices;
using System.Threading.Channels;
using CortEX.Services.AppShell;
using CortEX.Services.EHentai;
using CortEX.Services.Library;
using CortEX.Services.Nhentai;

namespace CortEX.Services.Downloads;

/// Download orchestration (iOS DownloadManager): saved galleries (metadata.json per folder), running
/// downloads with progress, E-Hentai and nhentai download algorithms, cancel / resume / delete, reconcile,
/// auto-save while reading. Thread-safe; UI notifications are raised on the UI thread, coalesced.
public sealed partial class DownloadManager
{
    public static DownloadManager Shared { get; } = new();

    private static void Log(string msg) => LogManager.Shared.Log("Download", msg);
    private static TransferClient T => TransferClient.Shared;

    private readonly object _gate = new();
    private readonly Dictionary<long, DownloadedGallery> _downloads = [];
    private readonly Dictionary<long, string> _dirs = [];
    private readonly Dictionary<long, DownloadProgress> _active = [];
    private readonly Dictionary<long, CancellationTokenSource> _cts = [];
    private readonly HashSet<long> _recentlyDeleted = [];
    private readonly Dictionary<long, long> _downloadedBytes = [];
    private readonly Dictionary<long, long> _initialOnDisk = [];
    private readonly SemaphoreSlim _urlResolve = new(1, 1);
    private readonly Channel<(string? Path, string? Json, TaskCompletionSource? Done)> _writes =
        Channel.CreateUnbounded<(string?, string?, TaskCompletionSource?)>(new UnboundedChannelOptions { SingleReader = true });
    private bool _started;

    /// Raised on the UI thread (coalesced) after any change of saved or running downloads.
    public event Action? Changed;
    /// Raised on the UI thread for each changed gallery.
    public event Action<long>? GalleryChanged;

    /// Triggers the "NEW" highlight after an import.
    public long? LastImportedGid { get; set; }

    private DownloadManager()
    {
        _ = Task.Run(WriterLoop);
        T.ProgressHint += OnProgressHint;
    }

    // MARK: startup

    /// Load metadata, repair, clean up, then resume incomplete downloads (spec 3.2). Idempotent.
    public void Start()
    {
        lock (_gate)
        {
            if (_started) return;
            _started = true;
        }
        LoadAll();
        RepairBrokenDownloads();
        CleanupTrashDownloads();
        GalleryExporter.CleanupOldExportFiles();
        NotifyAll();
        _ = Task.Run(async () =>
        {
            await Task.Delay(1000).ConfigureAwait(false);
            try { await ResumeIncompleteDownloads().ConfigureAwait(false); }
            catch (Exception e) { Log($"resume failed: {e.Message}"); }
        });
    }

    public bool IsStarted { get { lock (_gate) return _started; } }

    private void LoadAll()
    {
        var count = 0;
        // the configured folder wins over the default one for the same gid
        foreach (var root in LibraryPaths.ScanRoots.Reverse())
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var d in Directory.EnumerateDirectories(root))
                {
                    if (!long.TryParse(Path.GetFileName(d), out var gid)) continue;
                    var metaPath = Path.Combine(d, "metadata.json");
                    if (!File.Exists(metaPath)) continue;
                    DownloadedGallery? m;
                    try { m = DownloadedGallery.FromBytes(File.ReadAllBytes(metaPath)); } catch { m = null; }
                    if (m is null) { Log($"metadata decode failed: {Path.GetFileName(d)}"); continue; }
                    lock (_gate)
                    {
                        _downloads[m.Gid] = m;
                        _dirs[m.Gid] = d;
                    }
                    count++;
                }
            }
            catch (Exception e) { Log($"scan {root} failed: {e.Message}"); }
        }
        Log($"loaded {count} saved galleries");
    }

    private void RepairBrokenDownloads()
    {
        foreach (var m in Snapshot().Where(m => m.IsComplete && m.DownloadedPages.Count == 0))
        {
            m.IsComplete = false;
            SaveMeta(m);
            Log($"repair: gid={m.Gid} marked incomplete (no pages)");
        }
    }

    private void CleanupTrashDownloads()
    {
        foreach (var m in Snapshot().Where(m => !m.IsComplete && (m.PageCount == 0 || string.IsNullOrEmpty(m.Token))))
        {
            Log($"cleanup trash gid={m.Gid}");
            DeleteDownload(m.Gid);
        }
    }

    private async Task ResumeIncompleteDownloads()
    {
        if (Settings.GetBool(LibraryKeys.AbortAllOnLaunch))
        {
            foreach (var m in Snapshot().Where(m => !m.IsComplete)) DeleteDownload(m.Gid);
            Settings.Remove(LibraryKeys.AbortAllOnLaunch);
            Log("abortAllOnLaunch: deleted every incomplete download");
            return;
        }
        if (!Settings.GetBool(LibraryKeys.AutoSaveOnlyMigrated))
        {
            foreach (var m in Snapshot().Where(m => !m.IsComplete && m.AutoSaveOnly is null && m.IsCancelled != true))
            {
                m.AutoSaveOnly = true;
                SaveMeta(m);
            }
            Settings.Set(LibraryKeys.AutoSaveOnlyMigrated, true);
        }
        static bool Candidate(DownloadedGallery m) =>
            !m.IsComplete && m.Token.Length > 0 && m.IsCancelled != true && m.AutoSaveOnly != true;
        foreach (var m in Snapshot().Where(Candidate)) Reconcile(m.Gid);
        foreach (var m in Snapshot().Where(Candidate))
        {
            if (IsActive(m.Gid)) continue;
            Log($"auto-resume gid={m.Gid} {m.DownloadedPages.Count}/{m.PageCount}");
            await StartResumed(m, waitForSafety: true).ConfigureAwait(false);
        }
    }

    /// Run a saved gallery's download again (resume / reload): nhentai by id, E-H by gid/token.
    private async Task StartResumed(DownloadedGallery m, bool waitForSafety)
    {
        lock (_gate)
        {
            if (_active.ContainsKey(m.Gid)) return;
            _active[m.Gid] = new DownloadProgress(m.DownloadedPages.Count, Math.Max(m.PageCount, 1));
            _cts[m.Gid] = new CancellationTokenSource();
        }
        Notify(m.Gid);
        if (waitForSafety) await SafetyMode.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        if (m.IsNhentai)
        {
            if (m.NhentaiId is not { } id)
            {
                RemoveActive(m.Gid);
                return;
            }
            NhGallery g;
            try { g = await NhentaiClient.FetchGalleryAsync(id, TokenFor(m.Gid)).ConfigureAwait(false); }
            catch (Exception e)
            {
                Log($"nhentai resume fetch failed id={id}: {e.Message}");
                RemoveActive(m.Gid);
                return;
            }
            await RunGuarded(() => PerformNhentaiDownload(g)).ConfigureAwait(false);
        }
        else
        {
            var host = HostFor(m);
            await RunGuarded(() => PerformDownload(m.Gid, m.Token, m.Title, null, m.PageCount,
                $"{host.BaseUrl()}/g/{m.Gid}/{m.Token}/", host)).ConfigureAwait(false);
        }
    }

    /// Resume host: the meta's own site; legacy (no source) metas use ExHentai when logged in.
    private static EhHost HostFor(DownloadedGallery m) =>
        m.Source == "ehentai" || !EhCredentials.IsLoggedIn ? EhHost.EHentai : EhHost.ExHentai;

    private async Task RunGuarded(Func<Task> work)
    {
        try { await work().ConfigureAwait(false); }
        catch (Exception e) { Log($"download task failed: {e}"); }
    }

    // MARK: queries

    public List<DownloadedGallery> Snapshot()
    {
        lock (_gate) return _downloads.Values.Select(m => m.Clone()).ToList();
    }

    public DownloadedGallery? Get(long gid)
    {
        lock (_gate) return _downloads.TryGetValue(gid, out var m) ? m.Clone() : null;
    }

    public Dictionary<long, DownloadProgress> ActiveSnapshot()
    {
        lock (_gate) return new Dictionary<long, DownloadProgress>(_active);
    }

    public DownloadProgress? Progress(long gid) { lock (_gate) return _active.GetValueOrDefault(gid); }
    public bool IsActive(long gid) { lock (_gate) return _active.ContainsKey(gid); }
    public int Count { get { lock (_gate) return _downloads.Count; } }
    public int RunningCount { get { lock (_gate) return _active.Count; } }

    /// iOS activeDownloadCount: saved galleries that aren't complete (badge).
    public int ActiveDownloadCount { get { lock (_gate) return _downloads.Values.Count(m => !m.IsComplete); } }

    public bool IsDownloaded(long gid)
    {
        lock (_gate) return _downloads.TryGetValue(gid, out var m) && m.IsComplete && m.DownloadedPages.Count > 0;
    }

    public string GalleryDir(long gid)
    {
        lock (_gate) return _dirs.TryGetValue(gid, out var d) ? d : Path.Combine(LibraryPaths.DownloadsRoot, gid.ToString());
    }

    public string PagePath(long gid, int index) => Path.Combine(GalleryDir(gid), LibraryPaths.PageFileName(index));
    public string CoverPath(long gid) => Path.Combine(GalleryDir(gid), "cover.jpg");

    private string EnsureDir(long gid)
    {
        var d = GalleryDir(gid);
        Directory.CreateDirectory(d);
        lock (_gate) _dirs.TryAdd(gid, d);
        return d;
    }

    private CancellationToken TokenFor(long gid)
    {
        lock (_gate)
        {
            if (!_cts.TryGetValue(gid, out var c)) _cts[gid] = c = new CancellationTokenSource();
            return c.Token;
        }
    }

    private bool Cancelled(long gid)
    {
        lock (_gate) return !_active.TryGetValue(gid, out var p) || p.IsCancelled;
    }

    // MARK: metadata persistence

    /// Update the in-memory record now and write metadata.json on the serial writer (last write wins).
    public void SaveMeta(DownloadedGallery m)
    {
        string path;
        lock (_gate)
        {
            _downloads[m.Gid] = m.Clone();
            if (!_dirs.TryGetValue(m.Gid, out var d)) _dirs[m.Gid] = d = Path.Combine(LibraryPaths.DownloadsRoot, m.Gid.ToString());
            path = Path.Combine(d, "metadata.json");
        }
        _writes.Writer.TryWrite((path, m.ToJsonString(), null));
        Notify(m.Gid);
    }

    private async Task WriterLoop()
    {
        await foreach (var (path, json, done) in _writes.Reader.ReadAllAsync())
        {
            if (done is not null) { done.TrySetResult(); continue; }
            if (path is null || json is null) continue;
            try
            {
                var dir = Path.GetDirectoryName(path)!;
                lock (_gate) if (!_dirs.Values.Any(d => Path.Combine(d, "metadata.json") == path)) continue; // deleted meanwhile: don't bring the folder back
                Directory.CreateDirectory(dir);
                var tmp = path + ".tmp";
                await File.WriteAllTextAsync(tmp, json).ConfigureAwait(false);
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception e) { Log($"metadata write failed: {e.Message}"); }
        }
    }

    /// Wait until queued metadata writes are on disk (tests, export).
    public async Task FlushWrites()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _writes.Writer.TryWrite((null, null, done));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
    }

    // MARK: notifications

    private readonly object _notifyGate = new();
    private readonly HashSet<long> _pendingNotify = [];
    private bool _notifyScheduled;
    private int _lastBadge = -1;
    private bool _keepAwake;

    private void Notify(long gid)
    {
        lock (_notifyGate)
        {
            _pendingNotify.Add(gid);
            if (_notifyScheduled) return;
            _notifyScheduled = true;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(120).ConfigureAwait(false);
            Post(Flush);
        });
    }

    private void NotifyAll() => Notify(0);

    private static void Post(Action a)
    {
        var q = App.Window?.DispatcherQueue;
        if (q is null) { try { a(); } catch { } }
        else q.TryEnqueue(() => { try { a(); } catch (Exception e) { Log($"notify handler failed: {e.Message}"); } });
    }

    private void Flush()
    {
        long[] gids;
        lock (_notifyGate)
        {
            gids = [.. _pendingNotify];
            _pendingNotify.Clear();
            _notifyScheduled = false;
        }
        Changed?.Invoke();
        foreach (var gid in gids)
        {
            if (gid == 0) continue;
            GalleryChanged?.Invoke(gid);
            if (gid < 0) NhHooks.RaiseDownloadChanged((int)-gid);
            else EhHooks.RaiseDownloadStateChanged(gid);
        }
        var badge = ActiveDownloadCount;
        if (badge != _lastBadge)
        {
            _lastBadge = badge;
            Shell.Host?.SetLibraryBadge(badge);
        }
        UpdateKeepAwake();
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);

    /// Keep the system awake while downloads run (UI thread: the flag belongs to the calling thread).
    private void UpdateKeepAwake()
    {
        var want = RunningCount > 0;
        if (want == _keepAwake) return;
        _keepAwake = want;
        const uint esContinuous = 0x80000000, esSystemRequired = 0x00000001;
        try { SetThreadExecutionState(want ? esContinuous | esSystemRequired : esContinuous); } catch { }
    }

    // MARK: progress

    private void UpdateProgress(long gid, int current, int total)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(gid, out var p)) return;
            _active[gid] = p with { Current = current, Total = total };
        }
        Notify(gid);
    }

    private void UpdatePhase(long gid, DownloadPhase phase, DateTime? coolingUntil = null)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(gid, out var p)) return;
            _active[gid] = p with { Phase = phase, CoolingUntil = coolingUntil };
        }
        Notify(gid);
    }

    private void RemoveActive(long gid)
    {
        lock (_gate)
        {
            _active.Remove(gid);
            if (_cts.Remove(gid, out var c)) c.Dispose();
        }
        Notify(gid);
    }

    /// Hint from the transfer layer (iOS recounts page files when completions were lost while suspended).
    /// Completions aren't lost on Windows, so nothing to do.
    private void OnProgressHint(long gid) { }

    private void InitializeBytesCounter(long gid)
    {
        long total = 0;
        try
        {
            var dir = GalleryDir(gid);
            if (Directory.Exists(dir))
                total = new DirectoryInfo(dir).EnumerateFiles()
                    .Where(f => f.Name is not ("metadata.json" or "cover.jpg")).Sum(f => f.Length);
        }
        catch { }
        lock (_gate)
        {
            _downloadedBytes[gid] = total;
            _initialOnDisk[gid] = total;
        }
        T.ResetCumulativeBytes(gid);
    }

    private void AddDownloadedBytes(long gid, string file)
    {
        long n = 0;
        try { n = new FileInfo(file).Length; } catch { }
        lock (_gate) _downloadedBytes[gid] = _downloadedBytes.GetValueOrDefault(gid) + n;
    }

    /// Bytes on disk at start + bytes received since (live counter for the row).
    public long LiveDownloadedBytes(long gid)
    {
        lock (_gate) return _initialOnDisk.GetValueOrDefault(gid) + T.TotalBytesReceivedThisSession(gid);
    }

    public long? EstimatedTotalBytes(long gid)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(gid, out var p) || p.Current == 0) return null;
            var b = _downloadedBytes.GetValueOrDefault(gid);
            return b == 0 ? null : b / p.Current * p.Total;
        }
    }

    public long? EstimatedRemainingBytes(long gid)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(gid, out var p) || p.Current <= 0 || p.Current >= p.Total) return null;
            var b = _downloadedBytes.GetValueOrDefault(gid);
            return b == 0 ? null : b / p.Current * (p.Total - p.Current);
        }
    }

    public double SampleBytesPerSecond(long gid) => T.SampleBytesPerSecond(gid);

    // MARK: storage guard

    /// Last storage alert text (spec 3.13).
    public string? StorageAlertMessage { get; private set; }

    private bool StorageGuard(int pageCount)
    {
        var estimated = Math.Max(pageCount, 1) * 5_000_000L;
        long free;
        try
        {
            var root = Path.GetPathRoot(LibraryPaths.DownloadsRoot);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return true;
            free = new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return true; }
        if (estimated < free * 0.7) return true;
        var msg = $"Not enough storage ({free / 1048576} MB free / about {estimated / 1048576} MB needed). Free up space and try again.";
        StorageAlertMessage = msg;
        Log($"storage guard: {msg}");
        Post(() => _ = Shell.Alert("Not enough storage", msg));
        return false;
    }

    public static long FreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? -1 : new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return -1; }
    }

    // MARK: entry points

    /// iOS startDownload (E-H detail, "Download remaining").
    public void StartDownload(EhGallery gallery, EhHost host)
    {
        var gid = gallery.Gid;
        if (IsActive(gid)) return;
        if (!StorageGuard(gallery.PageCount)) return;
        lock (_gate) _recentlyDeleted.Remove(gid);
        var meta = Get(gid);
        if (meta is not null)
        {
            if (meta.IsCancelled == true || meta.AutoSaveOnly == true)
            {
                meta.IsCancelled = false;
                meta.AutoSaveOnly = null;
                SaveMeta(meta);
            }
        }
        else
        {
            meta = new DownloadedGallery
            {
                Gid = gid, Token = gallery.Token, Title = gallery.Title, CoverFileName = "cover.jpg",
                PageCount = gallery.PageCount, DownloadDate = DateTimeOffset.UtcNow, IsComplete = false,
                DownloadedPages = [], Tags = gallery.Tags.Count > 0 ? [.. gallery.Tags] : null,
                Source = host == EhHost.EHentai ? "ehentai" : null,
            };
            SaveMeta(meta);
        }
        lock (_gate)
        {
            _active[gid] = new DownloadProgress(0, Math.Max(gallery.PageCount, 1));
            _cts[gid] = new CancellationTokenSource();
        }
        Notify(gid);
        Log($"start E-H gid={gid} pages={gallery.PageCount} host={host}");
        _ = Task.Run(() => RunGuarded(() => PerformDownload(gid, gallery.Token, gallery.Title, gallery.CoverURL,
            gallery.PageCount, gallery.GalleryUrl(host), host)));
    }

    /// iOS startNhentaiDownload.
    public void StartNhentaiDownload(NhGallery g)
    {
        var gid = -(long)g.Id;
        if (IsActive(gid)) return;
        var meta = Get(gid);
        if (meta is { IsComplete: true }) return;
        var pages = Math.Max(g.NumPages, g.Images?.Pages.Count ?? 0);
        if (!StorageGuard(pages)) return;
        lock (_gate) _recentlyDeleted.Remove(gid);
        if (meta is not null)
        {
            if (meta.IsCancelled == true || meta.AutoSaveOnly == true)
            {
                meta.IsCancelled = false;
                meta.AutoSaveOnly = null;
                SaveMeta(meta);
            }
        }
        else
        {
            SaveMeta(new DownloadedGallery
            {
                Gid = gid, Token = "nh_" + g.MediaId, Title = g.DisplayTitle, CoverFileName = "cover.jpg",
                PageCount = pages, DownloadDate = DateTimeOffset.UtcNow, IsComplete = false, DownloadedPages = [],
                Source = "nhentai",
            });
        }
        lock (_gate)
        {
            _active[gid] = new DownloadProgress(0, Math.Max(pages, 1));
            _cts[gid] = new CancellationTokenSource();
        }
        Notify(gid);
        Log($"start nhentai id={g.Id} pages={pages}");
        _ = Task.Run(() => RunGuarded(() => PerformNhentaiDownload(g)));
    }

    /// Incomplete row resume (routes nhentai metas to the nhentai path, quirk 2 fixed).
    public void Resume(long gid)
    {
        var m = Get(gid);
        if (m is null || IsActive(gid) || m.Token.Length == 0) return;
        if (!StorageGuard(m.PageCount)) return;
        lock (_gate) _recentlyDeleted.Remove(gid);
        if (m.IsCancelled == true || m.AutoSaveOnly == true)
        {
            m.IsCancelled = false;
            m.AutoSaveOnly = null;
            SaveMeta(m);
        }
        _ = Task.Run(() => StartResumed(m, waitForSafety: false));
    }

    /// "Resume All": clean up, reconcile, restart every incomplete gallery (also promotes auto-saved ones).
    public void ResumeAllIncomplete()
    {
        CleanupTrashDownloads();
        foreach (var m in Snapshot().Where(m => !m.IsComplete)) Reconcile(m.Gid);
        foreach (var m in Snapshot().Where(m => !m.IsComplete && m.Token.Length > 0))
        {
            if (IsActive(m.Gid)) continue;
            if (m.IsNhentai && m.NhentaiId is null) continue;
            Resume(m.Gid);
        }
    }

    /// Reader "Reload" on a missing page.
    public void RetryMissingPages(long gid)
    {
        var m = Get(gid);
        if (m is null || IsActive(gid)) return;
        var missing = Enumerable.Range(0, m.PageCount).Count(i => !m.DownloadedPages.Contains(i));
        if (missing == 0) return;
        m.IsComplete = false;
        m.IsCancelled = false;
        SaveMeta(m);
        lock (_gate) _recentlyDeleted.Remove(gid);
        Log($"retry missing pages gid={gid} missing={missing}");
        _ = Task.Run(() => StartResumed(m, waitForSafety: false));
    }

    /// "Stop Download": keep the files, file the gallery under Incomplete, never auto-resume it.
    public void CancelDownload(long gid)
    {
        lock (_gate)
        {
            if (_active.TryGetValue(gid, out var p)) _active[gid] = p with { IsCancelled = true };
            if (_cts.TryGetValue(gid, out var c)) { try { c.Cancel(); } catch { } }
            _recentlyDeleted.Add(gid);
        }
        if (Get(gid) is { } m)
        {
            m.IsCancelled = true;
            SaveMeta(m);
        }
        T.CancelAllTasks(gid);
        T.FinishStream(gid);
        Log($"cancel gid={gid}");
        Notify(gid);
    }

    /// Delete the gallery folder and its metadata.
    public void DeleteDownload(long gid)
    {
        string dir;
        lock (_gate)
        {
            if (_active.TryGetValue(gid, out var p)) _active[gid] = p with { IsCancelled = true };
            if (_cts.TryGetValue(gid, out var c)) { try { c.Cancel(); } catch { } }
            _recentlyDeleted.Add(gid);
            dir = _dirs.TryGetValue(gid, out var d) ? d : Path.Combine(LibraryPaths.DownloadsRoot, gid.ToString());
            _downloads.Remove(gid);
            _dirs.Remove(gid);
        }
        T.CancelAllTasks(gid);
        T.FinishStream(gid);
        DeleteDirectory(dir);
        var baseDir = Path.Combine(LibraryPaths.DownloadsRoot, gid.ToString());
        if (!string.Equals(baseDir, dir, StringComparison.OrdinalIgnoreCase)) DeleteDirectory(baseDir);
        try { Settings.Remove(LibraryKeys.LocalReaderBookmark(gid)); } catch { }
        Log($"delete gid={gid}");
        Notify(gid);
    }

    private static void DeleteDirectory(string dir)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                return;
            }
            catch (IOException) { Thread.Sleep(200); }
            catch (UnauthorizedAccessException) { Thread.Sleep(200); }
            catch { return; }
        }
        // files still being written: try again shortly
        _ = Task.Run(async () =>
        {
            await Task.Delay(3000).ConfigureAwait(false);
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception e) { Log($"delete folder failed: {e.Message}"); }
        });
    }

    public void ClearRecentlyDeleted(long gid) { lock (_gate) _recentlyDeleted.Remove(gid); }

    public async Task DeleteAll()
    {
        foreach (var m in Snapshot()) DeleteDownload(m.Gid);
        await Task.CompletedTask;
    }

    /// "Force Complete (ignore missing pages)".
    public void MarkAsCompleteIgnoringMissing(long gid)
    {
        if (Get(gid) is not { } m) return;
        m.IsComplete = true;
        m.DownloadDate = DateTimeOffset.UtcNow;
        SaveMeta(m);
        if (IsActive(gid))
        {
            lock (_gate)
            {
                if (_cts.TryGetValue(gid, out var c)) { try { c.Cancel(); } catch { } }
            }
            T.CancelAllTasks(gid);
            T.FinishStream(gid);
            RemoveActive(gid);
        }
    }

    /// "Register as download".
    public void PromoteAutoSavedToDownload(long gid)
    {
        if (Get(gid) is not { } m) return;
        m.AutoSaveOnly = null;
        SaveMeta(m);
    }

    public void SetReaderModeOverride(long gid, string? mode)
    {
        if (Get(gid) is not { } m) return;
        m.ReaderModeOverride = mode is "horizontal" or "vertical" ? mode : null;
        SaveMeta(m);
    }

    public void ResetAllReaderModeOverrides()
    {
        foreach (var m in Snapshot().Where(m => m.ReaderModeOverride is not null))
        {
            m.ReaderModeOverride = null;
            SaveMeta(m);
        }
    }

    /// Scan a gallery once for animated WebP pages and remember the result.
    public async Task EnsureAnimatedWebpScanned(long gid)
    {
        if (Get(gid) is not { HasAnimatedWebp: null }) return;
        var dir = GalleryDir(gid);
        var animated = await Task.Run(() => ImageSniff.DirectoryContainsAnimated(dir)).ConfigureAwait(false);
        if (Get(gid) is not { } m) return;
        m.HasAnimatedWebp = animated;
        SaveMeta(m);
    }

    /// Imported .cortex: the folder is already in place; add the record as stored.
    internal void RegisterImported(DownloadedGallery meta, string dir)
    {
        lock (_gate)
        {
            _downloads[meta.Gid] = meta.Clone();
            _dirs[meta.Gid] = dir;
            _recentlyDeleted.Remove(meta.Gid);
        }
        LastImportedGid = meta.Gid;
        Notify(meta.Gid);
    }

    /// Folder an import should overwrite / create.
    internal string ImportDirectory(long gid) => GalleryDir(gid);

    // MARK: reconcile

    /// Add page files that exist and are valid but aren't listed (spec 3.9).
    public void Reconcile(long gid)
    {
        if (Get(gid) is not { } m) return;
        var set = m.DownloadedPages.ToHashSet();
        var added = false;
        for (var i = 0; i < m.PageCount; i++)
        {
            if (set.Contains(i)) continue;
            var p = PagePath(gid, i);
            if (File.Exists(p) && ImageSniff.IsValidImageFile(p)) { set.Add(i); added = true; }
        }
        if (!added) return;
        m.DownloadedPages = [.. set.Order()];
        m.IsComplete = m.PageCount > 0 && m.DownloadedPages.Count >= m.PageCount;
        SaveMeta(m);
        Log($"reconcile gid={gid}: {m.DownloadedPages.Count}/{m.PageCount}");
    }

    // MARK: completion surface

    private static void NotifyComplete(string title)
    {
        if (CortEX.MainWindow.IsHiddenTestRun) return;
        try
        {
            var n = new Microsoft.Windows.AppNotifications.Builder.AppNotificationBuilder()
                .AddText("Download complete")
                .AddText($"{title} has been saved")
                .BuildNotification();
            Microsoft.Windows.AppNotifications.AppNotificationManager.Default.Show(n);
        }
        catch (Exception e) { Log($"notification failed: {e.Message}"); }
    }
}

/// Settings keys of this area (iOS names).
public static class LibraryKeys
{
    public const string AbortAllOnLaunch = "com.kanayayuutou.cortex.abortAllOnLaunch";
    public const string AutoSaveOnlyMigrated = "com.kanayayuutou.cortex.autoSaveOnlyMigrated";
    public const string ExternalFolders = "com.kanayayuutou.cortex.externalFolders";
    public const string HiddenExternalGids = "com.kanayayuutou.cortex.hiddenExternalGids";
    public const string ExternalSortOrder = "com.kanayayuutou.cortex.externalSortOrder";
    public const string ExternalFolderPathsOverride = "com.kanayayuutou.cortex.externalFolderPathsOverride";
    public const string PhoenixBackupDone = "phoenixBackupDone";
    public const string NhTagInfoCache = "nhTagInfoCache.v1";

    public static string LocalReaderBookmark(long gid) => $"localReaderBookmark_{gid}";
}
