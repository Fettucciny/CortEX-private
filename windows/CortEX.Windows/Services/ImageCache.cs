using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace CortEX.Services;

/// Encoded image bytes by URL: a memory LRU plus a disk cache under %LOCALAPPDATA%\CortEX\Caches\images.
/// Downloads are de-duplicated (one request per URL at a time).
public sealed class ImageCache
{
    public static ImageCache Shared { get; } = new();

    private readonly object _gate = new();
    private readonly LinkedList<(string key, byte[] data)> _lru = new();
    private readonly Dictionary<string, LinkedListNode<(string key, byte[] data)>> _map = [];
    private long _memBytes;
    public long MemoryLimit { get; set; } = 256L * 1024 * 1024;
    public long DiskLimit { get; set; } = 2L * 1024 * 1024 * 1024;

    private readonly ConcurrentDictionary<string, Task<byte[]?>> _inflight = new();

    public static string Key(string url) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();

    private static string DiskPath(string key) => Path.Combine(AppPaths.ImageCache, key[..2], key);

    public byte[]? Memory(string url)
    {
        var key = Key(url);
        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var node)) return null;
            _lru.Remove(node); _lru.AddFirst(node);
            return node.Value.data;
        }
    }

    public void Store(string url, byte[] data, bool disk = true)
    {
        var key = Key(url);
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var old)) { _lru.Remove(old); _memBytes -= old.Value.data.Length; }
            var node = _lru.AddFirst((key, data));
            _map[key] = node;
            _memBytes += data.Length;
            while (_memBytes > MemoryLimit && _lru.Last is { } last)
            {
                _lru.RemoveLast(); _map.Remove(last.Value.key); _memBytes -= last.Value.data.Length;
            }
        }
        if (!disk) return;
        try
        {
            var p = DiskPath(key);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(p, data);
        }
        catch { }
    }

    public byte[]? Disk(string url)
    {
        try
        {
            var p = DiskPath(Key(url));
            if (!File.Exists(p)) return null;
            File.SetLastAccessTimeUtc(p, DateTime.UtcNow);
            return File.ReadAllBytes(p);
        }
        catch { return null; }
    }

    /// Memory → disk → network (fetch gives the bytes). Null when the fetch fails.
    public Task<byte[]?> Get(string url, Func<CancellationToken, Task<byte[]?>> fetch, CancellationToken ct = default)
    {
        if (Memory(url) is { } m) return Task.FromResult<byte[]?>(m);
        return _inflight.GetOrAdd(url, u => Load(u, fetch, ct));
    }

    private async Task<byte[]?> Load(string url, Func<CancellationToken, Task<byte[]?>> fetch, CancellationToken ct)
    {
        try
        {
            var d = await Task.Run(() => Disk(url), ct);
            if (d is not null) { Store(url, d, disk: false); return d; }
            var data = await fetch(ct);
            if (data is { Length: > 0 }) Store(url, data);
            return data;
        }
        catch { return null; }
        finally { _inflight.TryRemove(url, out _); }
    }

    public long DiskUsage()
    {
        try { return new DirectoryInfo(AppPaths.ImageCache).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
        catch { return 0; }
    }

    public void ClearMemory()
    {
        lock (_gate) { _lru.Clear(); _map.Clear(); _memBytes = 0; }
    }

    public void ClearDisk()
    {
        ClearMemory();
        try { Directory.Delete(AppPaths.ImageCache, true); } catch { }
        AppPaths.Ensure(AppPaths.ImageCache);
    }

    /// Oldest files first until the disk cache is under its limit.
    public void Trim()
    {
        try
        {
            var files = new DirectoryInfo(AppPaths.ImageCache).EnumerateFiles("*", SearchOption.AllDirectories)
                .OrderBy(f => f.LastAccessTimeUtc).ToList();
            var total = files.Sum(f => f.Length);
            foreach (var f in files)
            {
                if (total <= DiskLimit) break;
                total -= f.Length;
                try { f.Delete(); } catch { }
            }
        }
        catch { }
    }
}
