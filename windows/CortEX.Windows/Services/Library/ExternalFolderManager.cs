using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CortEX.Services.AppShell;
using CortEX.Services.Downloads;

namespace CortEX.Services.Library;

/// External library folders (iOS ExternalFolderManager): folders added by reference (NAS, other disks).
/// Subfolders become galleries (their metadata.json, or synthesized from the images), .cortex / .zip / .cbz
/// files are read in place with pages extracted into an LRU cache.
public sealed partial class ExternalFolderManager : IExternalFolders
{
    public static ExternalFolderManager Shared { get; } = new();

    private static void Log(string msg) => LogManager.Shared.Log("External", msg);

    private sealed record Folder(Guid Id, string DisplayName, string Path, DateTimeOffset AddedAt);

    private readonly object _gate = new();
    private List<Folder> _folders;
    private List<DownloadedGallery> _galleries = [];
    private readonly HashSet<Guid> _disconnected = [];
    private HashSet<long> _hidden;
    private readonly Dictionary<long, ZipInfo> _zips = [];
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    public DateTimeOffset? LastScanAt { get; private set; }
    public bool IsWarmingCovers { get; private set; }
    public int WarmCoverCurrent { get; private set; }
    public int WarmCoverTotal { get; private set; }

    /// Raised on the UI thread after a scan, hide/unhide or cover warm-up step.
    public event Action? Changed;
    /// A page of an external zip finished extracting in the background (gid, page).
    public event Action<long, int>? ImageReady;

    private ExternalFolderManager()
    {
        _folders = LoadFolders();
        _hidden = [.. Settings.Get<List<long>>(LibraryKeys.HiddenExternalGids, [])];
    }

    // MARK: folders (IExternalFolders)

    private static List<Folder> LoadFolders()
    {
        var list = new List<Folder>();
        try
        {
            var arr = Settings.Get<JsonArray?>(LibraryKeys.ExternalFolders, null);
            foreach (var n in arr ?? [])
            {
                if (n is not JsonObject o) continue;
                var path = o["path"]?.GetValue<string>();
                if (string.IsNullOrEmpty(path)) continue;
                var id = Guid.TryParse(o["id"]?.GetValue<string>(), out var g) ? g : Guid.NewGuid();
                var added = o["addedAt"] is JsonValue v && v.TryGetValue<double>(out var d)
                    ? DownloadedGallery.FromRefSeconds(d) : DateTimeOffset.UtcNow;
                list.Add(new Folder(id, o["displayName"]?.GetValue<string>() ?? System.IO.Path.GetFileName(path), path, added));
            }
        }
        catch (Exception e) { Log($"folder list decode failed: {e.Message}"); }
        return list;
    }

    private void SaveFolders()
    {
        List<Folder> list;
        lock (_gate) list = [.. _folders];
        var arr = new JsonArray(list.Select(f => (JsonNode)new JsonObject
        {
            ["id"] = f.Id.ToString().ToUpperInvariant(),
            ["displayName"] = f.DisplayName,
            ["path"] = f.Path,
            ["addedAt"] = DownloadedGallery.ToRefSeconds(f.AddedAt),
        }).ToArray());
        Settings.Set(LibraryKeys.ExternalFolders, arr);
    }

    public IReadOnlyList<ExternalFolderInfo> List()
    {
        lock (_gate)
            return _folders.Select(f => new ExternalFolderInfo(f.Id, f.DisplayName, f.Path, f.AddedAt, _disconnected.Contains(f.Id))).ToList();
    }

    public async Task Add(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException(full);
        lock (_gate)
        {
            if (_folders.Any(f => string.Equals(f.Path, full, StringComparison.OrdinalIgnoreCase))) return;
            var name = System.IO.Path.GetFileName(full.TrimEnd('\\', '/'));
            _folders.Add(new Folder(Guid.NewGuid(), string.IsNullOrEmpty(name) ? full : name, full, DateTimeOffset.UtcNow));
        }
        SaveFolders();
        Log($"added folder {full}");
        await RescanAll().ConfigureAwait(false);
    }

    public void Remove(Guid id)
    {
        lock (_gate) _folders.RemoveAll(f => f.Id == id);
        SaveFolders();
        _ = RescanAll();
    }

    public bool HasFolders { get { lock (_gate) return _folders.Count > 0 || PathOverride().Count > 0; } }
    public int DisconnectedCount { get { lock (_gate) return _disconnected.Count; } }

    public List<DownloadedGallery> Galleries
    {
        get { lock (_gate) return _galleries.Select(g => g.Clone()).ToList(); }
    }

    public DownloadedGallery? Find(long gid)
    {
        lock (_gate) return _galleries.FirstOrDefault(g => g.Gid == gid)?.Clone();
    }

    // MARK: hidden / sort

    public bool IsHidden(long gid) { lock (_gate) return _hidden.Contains(gid); }

    public void Hide(long gid)
    {
        lock (_gate) _hidden.Add(gid);
        Settings.Set(LibraryKeys.HiddenExternalGids, HiddenList());
        RaiseChanged();
    }

    public void Unhide(long gid)
    {
        lock (_gate) _hidden.Remove(gid);
        Settings.Set(LibraryKeys.HiddenExternalGids, HiddenList());
        RaiseChanged();
    }

    private List<long> HiddenList() { lock (_gate) return [.. _hidden]; }

    public LibrarySortOrder SortOrder
    {
        get => LibrarySortOrderExt.Parse(Settings.GetString(LibraryKeys.ExternalSortOrder, "dateAdded"));
        set { Settings.Set(LibraryKeys.ExternalSortOrder, value.Raw()); RaiseChanged(); }
    }

    private void RaiseChanged()
    {
        var q = App.Window?.DispatcherQueue;
        if (q is null) Changed?.Invoke();
        else q.TryEnqueue(() => Changed?.Invoke());
    }

    private static List<string> PathOverride() => Settings.Get<List<string>>(LibraryKeys.ExternalFolderPathsOverride, []);

    // MARK: scan

    public async Task RescanAll()
    {
        await _scanGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(ScanNow).ConfigureAwait(false);
        }
        finally { _scanGate.Release(); }
        RaiseChanged();
        _ = Task.Run(WarmCovers);
    }

    private void ScanNow()
    {
        List<Folder> folders;
        lock (_gate)
        {
            foreach (var z in _zips.Values) z.Dispose();
            _zips.Clear();
            folders = [.. _folders];
        }
        var overrides = PathOverride();
        var roots = overrides.Count > 0
            ? overrides.Select(p => new Folder(Guid.Empty, System.IO.Path.GetFileName(p), p, DateTimeOffset.UtcNow)).ToList()
            : folders;
        var result = new List<DownloadedGallery>();
        var disconnected = new HashSet<Guid>();
        foreach (var f in roots)
        {
            if (!Directory.Exists(f.Path))
            {
                disconnected.Add(f.Id);
                Log($"folder not reachable: {f.DisplayName}");
                continue;
            }
            try { result.AddRange(Scan(f.Path, f.Id)); }
            catch (Exception e)
            {
                disconnected.Add(f.Id);
                Log($"scan failed {f.DisplayName}: {e.Message}");
            }
        }
        lock (_gate)
        {
            _galleries = result;
            _disconnected.Clear();
            foreach (var id in disconnected) _disconnected.Add(id);
        }
        LastScanAt = DateTimeOffset.UtcNow;
        Log($"rescan: {result.Count} galleries in {roots.Count} folders ({disconnected.Count} unavailable)");
    }

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".heic", ".bmp", ".avif", ".jfif",
    };

    private static readonly HashSet<string> ArchiveExts = new(StringComparer.OrdinalIgnoreCase) { ".cortex", ".zip", ".cbz" };

    private static bool IsHidden(FileSystemInfo i) => i.Name.StartsWith('.') || (i.Attributes & FileAttributes.Hidden) != 0;

    private List<DownloadedGallery> Scan(string root, Guid folderId)
    {
        var list = new List<DownloadedGallery>();
        var managed = File.Exists(System.IO.Path.Combine(root, ".cortex_managed"));
        var dir = new DirectoryInfo(root);
        foreach (var child in dir.EnumerateFileSystemInfos())
        {
            if (IsHidden(child)) continue;
            try
            {
                if (child is DirectoryInfo d)
                {
                    if (ScanGalleryFolder(d, folderId, managed) is { } g) list.Add(g);
                }
                else if (ArchiveExts.Contains(child.Extension))
                {
                    if (ScanZip(child.FullName) is { } z) list.Add(z);
                }
            }
            catch (Exception e) { Log($"skip {child.Name}: {e.Message}"); }
        }
        // a folder that is itself one gallery (images directly inside, no gallery subfolders)
        if (list.Count == 0 && ScanGalleryFolder(dir, folderId, managed) is { } self) list.Add(self);
        return list;
    }

    private static DownloadedGallery? ScanGalleryFolder(DirectoryInfo d, Guid folderId, bool managed)
    {
        var metaPath = System.IO.Path.Combine(d.FullName, "metadata.json");
        if (File.Exists(metaPath) && DownloadedGallery.FromBytes(File.ReadAllBytes(metaPath)) is { } stored)
        {
            stored.ExternalPath = d.FullName;
            return stored;
        }
        var cachePath = System.IO.Path.Combine(LibraryPaths.ExternalMetaCache, folderId.ToString().ToUpperInvariant(), d.Name + ".json");
        if (File.Exists(cachePath) && File.GetLastWriteTimeUtc(cachePath) >= d.LastWriteTimeUtc
            && DownloadedGallery.FromBytes(File.ReadAllBytes(cachePath)) is { } cached)
        {
            cached.ExternalPath = d.FullName;
            return cached;
        }
        var images = ImageFiles(d.FullName);
        if (images.Count == 0) return null;
        var g = new DownloadedGallery
        {
            Gid = GidFromPath(d.FullName), Token = "external", Title = d.Name, CoverFileName = System.IO.Path.GetFileName(images[0]),
            PageCount = images.Count, DownloadDate = d.CreationTimeUtc, IsComplete = true,
            DownloadedPages = Enumerable.Range(0, images.Count).ToList(), Source = "external", ExternalPath = d.FullName,
        };
        try
        {
            var target = managed ? metaPath : cachePath;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
            var tmp = target + ".tmp";
            File.WriteAllText(tmp, g.ToJsonString());
            File.Move(tmp, target, overwrite: true);
        }
        catch { }
        return g;
    }

    /// Image files of a folder in natural name order (2.png before 10.png).
    public static List<string> ImageFiles(string folder)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateFiles()
                .Where(f => !IsHidden(f) && ImageExts.Contains(f.Extension))
                .Select(f => f.FullName)
                .OrderBy(f => NaturalKey(System.IO.Path.GetFileName(f)), StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch { return []; }
    }

    private static string NaturalKey(string name) => Digits().Replace(name, m => m.Value.PadLeft(12, '0'));

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    /// Stable gid for an external path: long.MaxValue - (first 8 bytes of SHA-256, big-endian, sign bit cleared).
    public static long GidFromPath(string path)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes(path));
        ulong v = 0;
        for (var i = 0; i < 8; i++) v = (v << 8) | h[i];
        var positive = (long)(v & 0x7FFF_FFFF_FFFF_FFFF);
        return long.MaxValue - positive;
    }

    // MARK: zips

    private sealed class ZipInfo(string path, List<(string Name, long Compressed)> images, string? coverName) : IDisposable
    {
        public string Path { get; } = path;
        public List<(string Name, long Compressed)> Images { get; } = images;
        public string? CoverName { get; } = coverName;
        public readonly object Gate = new();
        private ZipArchive? _archive;

        public ZipArchive Archive => _archive ??= ZipFile.OpenRead(Path);

        public void Dispose()
        {
            lock (Gate) { _archive?.Dispose(); _archive = null; }
        }
    }

    private DownloadedGallery? ScanZip(string zipPath)
    {
        using var za = ZipFile.OpenRead(zipPath);
        var entries = za.Entries.Where(e => !e.FullName.EndsWith('/')).ToList();
        string Last(ZipArchiveEntry e) => e.FullName.Split('/').Last().ToLowerInvariant();
        var images = entries.Where(e => Last(e).StartsWith("page_")).OrderBy(e => e.FullName, StringComparer.Ordinal)
            .Select(e => (e.FullName, e.CompressedLength)).ToList();
        if (images.Count == 0)
        {
            // plain comic archives (.zip / .cbz without page_ names): every image, natural order
            images = entries.Where(e => ImageExts.Contains(System.IO.Path.GetExtension(e.FullName)))
                .OrderBy(e => NaturalKey(e.FullName), StringComparer.OrdinalIgnoreCase)
                .Select(e => (e.FullName, e.CompressedLength)).ToList();
        }
        var cover = entries.FirstOrDefault(e => Last(e).StartsWith("cover."))?.FullName;
        var gid = GidFromPath(zipPath);
        DownloadedGallery? g = null;
        if (za.GetEntry("metadata.json") is { } me)
        {
            using var s = me.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            if (DownloadedGallery.FromBytes(ms.ToArray()) is { } stored)
            {
                g = new DownloadedGallery
                {
                    Gid = gid, Token = stored.Token, Title = stored.Title, CoverFileName = stored.CoverFileName,
                    PageCount = stored.PageCount, DownloadDate = stored.DownloadDate, IsComplete = true,
                    DownloadedPages = stored.DownloadedPages, Source = "external_zip", HasAnimatedWebp = stored.HasAnimatedWebp,
                    Tags = stored.Tags, OriginalGid = stored.Gid,
                };
            }
        }
        if (g is null)
        {
            if (images.Count == 0) return null;
            var fi = new FileInfo(zipPath);
            g = new DownloadedGallery
            {
                Gid = gid, Token = "external_zip", Title = System.IO.Path.GetFileNameWithoutExtension(zipPath), CoverFileName = null,
                PageCount = images.Count, DownloadDate = fi.CreationTimeUtc, IsComplete = true,
                DownloadedPages = Enumerable.Range(0, images.Count).ToList(), Source = "external_zip",
            };
        }
        g.ExternalPath = zipPath;
        lock (_gate) _zips[gid] = new ZipInfo(zipPath, images, cover);
        return g;
    }

    private static string CacheDir(long gid) => System.IO.Path.Combine(LibraryPaths.ExternalCache, gid.ToString());

    private static string CacheName(string prefix, string entryName)
    {
        var ext = System.IO.Path.GetExtension(entryName).TrimStart('.');
        return $"{prefix}.{(ext.Length == 0 ? "bin" : ext)}";
    }

    public int ZipPageCount(long gid) { lock (_gate) return _zips.TryGetValue(gid, out var z) ? z.Images.Count : 0; }

    /// Path of an already extracted page, or null.
    public string? CachedImagePath(long gid, int page)
    {
        ZipInfo? z;
        lock (_gate) _zips.TryGetValue(gid, out z);
        if (z is null || page < 0 || page >= z.Images.Count) return null;
        var p = System.IO.Path.Combine(CacheDir(gid), CacheName($"page_{page:0000}", z.Images[page].Name));
        return File.Exists(p) ? p : null;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<string?>> _inflight = new();

    /// Extract (or reuse) a zip page into the cache and return its path.
    public Task<string?> MaterializedImagePath(long gid, int page) =>
        _inflight.GetOrAdd($"{gid}:{page}", key => Task.Run(() =>
        {
            try { return Materialize(gid, page); }
            finally { _inflight.TryRemove(key, out _); }
        }));

    private string? Materialize(long gid, int page)
    {
        ZipInfo? z;
        lock (_gate) _zips.TryGetValue(gid, out z);
        if (z is null || page < 0 || page >= z.Images.Count) return null;
        var entryName = z.Images[page].Name;
        var target = System.IO.Path.Combine(CacheDir(gid), CacheName($"page_{page:0000}", entryName));
        if (File.Exists(target))
        {
            try { File.SetLastWriteTimeUtc(target, DateTime.UtcNow); } catch { }
            return target;
        }
        try
        {
            Directory.CreateDirectory(CacheDir(gid));
            var tmp = target + ".tmp";
            lock (z.Gate)
            {
                var e = z.Archive.GetEntry(entryName);
                if (e is null) return null;
                using var s = e.Open();
                using var fs = File.Create(tmp);
                s.CopyTo(fs);
            }
            File.Move(tmp, target, overwrite: true);
            ScheduleEviction();
            Shell.OnUi(() => ImageReady?.Invoke(gid, page));
            return target;
        }
        catch (Exception e)
        {
            Log($"extract gid={gid} page={page} failed: {e.Message}");
            return null;
        }
    }

    /// Cover of an external gallery: the first page (zips: extracted).
    public async Task<string?> CoverPath(DownloadedGallery g)
    {
        if (g.Source == "external_zip") return CachedImagePath(g.Gid, 0) ?? await MaterializedImagePath(g.Gid, 0).ConfigureAwait(false);
        return PagePath(g, 0);
    }

    /// Page file of an external gallery folder (page_%04d.jpg if present, else the i-th image).
    public static string? PagePath(DownloadedGallery g, int page)
    {
        if (g.ExternalPath is not { } dir || !Directory.Exists(dir)) return null;
        var named = System.IO.Path.Combine(dir, LibraryPaths.PageFileName(page));
        if (File.Exists(named)) return named;
        var images = ImageFiles(dir);
        return page >= 0 && page < images.Count ? images[page] : null;
    }

    /// Leading pages whose cumulative compressed size fits the budget (at least 1).
    public int MaxPagesWithinBudget(long gid, long budget)
    {
        lock (_gate)
        {
            if (!_zips.TryGetValue(gid, out var z)) return 0;
            long sum = 0;
            var n = 0;
            foreach (var (_, c) in z.Images)
            {
                if (sum + c > budget && n > 0) break;
                sum += c;
                n++;
            }
            return n;
        }
    }

    private async Task WarmCovers()
    {
        var zips = Galleries.Where(g => g.Source == "external_zip").ToList();
        if (zips.Count == 0) return;
        IsWarmingCovers = true;
        WarmCoverTotal = zips.Count;
        WarmCoverCurrent = 0;
        RaiseChanged();
        foreach (var g in zips)
        {
            await MaterializedImagePath(g.Gid, 0).ConfigureAwait(false);
            WarmCoverCurrent++;
            if (WarmCoverCurrent % 5 == 0) RaiseChanged();
        }
        IsWarmingCovers = false;
        RaiseChanged();
    }

    // MARK: cache eviction

    private DateTime _lastEviction = DateTime.MinValue;

    private void ScheduleEviction()
    {
        lock (_gate)
        {
            if ((DateTime.UtcNow - _lastEviction).TotalSeconds < 5) return;
            _lastEviction = DateTime.UtcNow;
        }
        _ = Task.Run(Evict);
    }

    public static long CacheBudget()
    {
        const long gib = 1L << 30;
        var free = DownloadManager.FreeBytes(LibraryPaths.Root);
        if (free < 0) return 8 * gib;
        return Math.Min(32 * gib, Math.Max(8 * gib, free - 4 * gib));
    }

    private static void Evict()
    {
        try
        {
            if (!Directory.Exists(LibraryPaths.ExternalCache)) return;
            var files = new DirectoryInfo(LibraryPaths.ExternalCache).EnumerateFiles("*", SearchOption.AllDirectories)
                .OrderBy(f => f.LastWriteTimeUtc).ToList();
            var total = files.Sum(f => f.Length);
            var budget = CacheBudget();
            foreach (var f in files)
            {
                if (total <= budget) break;
                total -= f.Length;
                try { f.Delete(); } catch { }
            }
        }
        catch { }
    }
}
