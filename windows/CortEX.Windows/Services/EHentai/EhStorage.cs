using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CortEX.Services.EHentai;

/// Files of this area under %LOCALAPPDATA%\CortEX\Data\EhViewer (iOS Documents/EhViewer).
public static class EhStorage
{
    public static string Root { get; } = AppPaths.Ensure(Path.Combine(AppPaths.Data, "EhViewer"));
    public static string ListCacheDir { get; } = AppPaths.Ensure(Path.Combine(Root, "listcache"));
    public static string UrlCacheDir { get; } = AppPaths.Ensure(Path.Combine(Root, "urlcache"));
    public static string FavoritesFile => Path.Combine(Root, "favorites_cache.json");
    public static string FavoritesTimestampFile => Path.Combine(Root, "favorites_timestamp.txt");

    public static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// djb2 over UTF-8 bytes (iOS cache file hash), unsigned decimal.
    public static string Djb2(string s)
    {
        ulong h = 5381;
        foreach (var b in Encoding.UTF8.GetBytes(s)) h = unchecked(h * 33 + b);
        return h.ToString();
    }

    /// List-cache file name: the iOS key with Windows-invalid characters replaced, plus a short hash of the
    /// exact key so different queries never collide (quirk 3 fixed).
    public static string ListCachePath(string key)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(key.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        if (safe.Length > 80) safe = safe[..80];
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..8].ToLowerInvariant();
        return Path.Combine(ListCacheDir, $"{safe}_{hash}.json");
    }

    public static List<EhGallery>? LoadList(string key)
    {
        try
        {
            var p = ListCachePath(key);
            return File.Exists(p) ? JsonSerializer.Deserialize<List<EhGallery>>(File.ReadAllText(p)) : null;
        }
        catch { return null; }
    }

    public static void SaveList(string key, List<EhGallery> list)
    {
        try { WriteAtomic(ListCachePath(key), JsonSerializer.Serialize(list, Json)); } catch { }
    }

    public static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }
}

/// Local E-H favourites list (iOS FavoritesCache): favorites_cache.json, server order (newest first).
public static class EhFavoritesCache
{
    private static readonly object Gate = new();
    private static List<EhGallery>? _items;

    /// Bumped on every change.
    public static int Version { get; private set; }

    /// Local add/remove events (action, gid, gallery) for the favourites list (iOS ehFavoritesCacheDidChange).
    public static event Action<bool, long, EhGallery?>? LocalChange;
    public static event Action? Changed;

    public static List<EhGallery> All
    {
        get { lock (Gate) return [.. (_items ??= LoadFile())]; }
    }

    public static int Count { get { lock (Gate) return (_items ??= LoadFile()).Count; } }

    public static bool Contains(long gid) { lock (Gate) return (_items ??= LoadFile()).Any(g => g.Gid == gid); }

    public static DateTime? LastUpdated
    {
        get
        {
            try
            {
                return File.Exists(EhStorage.FavoritesTimestampFile) &&
                       DateTime.TryParse(File.ReadAllText(EhStorage.FavoritesTimestampFile).Trim(), null,
                           System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d.ToUniversalTime() : null;
            }
            catch { return null; }
        }
    }

    /// Re-read the file (lost-update guard).
    public static List<EhGallery> LoadFile()
    {
        try
        {
            return File.Exists(EhStorage.FavoritesFile)
                ? JsonSerializer.Deserialize<List<EhGallery>>(File.ReadAllText(EhStorage.FavoritesFile)) ?? []
                : [];
        }
        catch { return []; }
    }

    public static void Save(List<EhGallery> list)
    {
        lock (Gate)
        {
            _items = [.. list];
            try
            {
                EhStorage.WriteAtomic(EhStorage.FavoritesFile, JsonSerializer.Serialize(_items, EhStorage.Json));
                File.WriteAllText(EhStorage.FavoritesTimestampFile, DateTime.UtcNow.ToString("o"));
            }
            catch (Exception e) { LogManager.Shared.Log("Favorites", $"cache save failed: {e.Message}"); }
            Version++;
        }
        Shell.OnUi(() => Changed?.Invoke());
    }

    public static void AddToCache(EhGallery g)
    {
        List<EhGallery> list;
        lock (Gate)
        {
            list = [.. (_items ??= LoadFile())];
            list.RemoveAll(x => x.Gid == g.Gid);
            list.Insert(0, g);
        }
        Save(list);
        Shell.OnUi(() => LocalChange?.Invoke(true, g.Gid, g));
    }

    public static void RemoveFromCache(long gid)
    {
        List<EhGallery> list;
        lock (Gate)
        {
            list = [.. (_items ??= LoadFile())];
            if (list.RemoveAll(x => x.Gid == gid) == 0) return;
        }
        Save(list);
        Shell.OnUi(() => LocalChange?.Invoke(false, gid, null));
    }

    /// Back-fill tags of cached favourites via api.php gdata (character census). all = every favourite,
    /// else only those without cached tags.
    public static async Task<int> BackfillTagsAsync(bool all = false, CancellationToken ct = default)
    {
        var list = All;
        var missing = list.Where(g => all || g.Tags.Count == 0).Select(g => (g.Gid, g.Token)).ToList();
        if (missing.Count == 0) { Settings.Set(Keys.CortexEhTagsFetched, true); return 0; }
        var tags = await EhClient.FetchGalleryTags(missing, ct).ConfigureAwait(false);
        // re-read: the list may have changed while the API calls ran
        var updated = All.Select(g => tags.TryGetValue(g.Gid, out var t) && t.Count > 0 ? g with { Tags = t } : g).ToList();
        Save(updated);
        Settings.Set(Keys.CortexEhTagsFetched, true);
        return tags.Count;
    }

    /// Favorites backup entries (§8.3), for the settings area's PHOENIX MODE export.
    public static List<Dictionary<string, object?>> BackupEntries() =>
        All.Select(g => new Dictionary<string, object?>
        {
            ["category"] = g.Category, ["coverURL"] = g.CoverURL,
            ["galleryURL"] = g.GalleryUrl(EhHost.ExHentai), ["gid"] = g.Gid, ["pageCount"] = g.PageCount,
            ["rating"] = g.Rating, ["source"] = "ehentai", ["title"] = g.Title, ["token"] = g.Token, ["uploader"] = g.Uploader,
        }).ToList();

    /// Import backup entries (JSON objects of the shape above); appends gids not cached. Returns the count added.
    public static int ImportBackupEntries(JsonElement entries)
    {
        if (entries.ValueKind != JsonValueKind.Array) return 0;
        var list = All;
        var known = list.Select(g => g.Gid).ToHashSet();
        var added = 0;
        foreach (var e in entries.EnumerateArray())
        {
            try
            {
                if (e.TryGetProperty("source", out var src) && src.GetString() is { } s && s != "ehentai") continue;
                var gid = e.GetProperty("gid").GetInt64();
                if (!known.Add(gid)) continue;
                string? Str(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                list.Add(new EhGallery
                {
                    Gid = gid, Token = Str("token") ?? "", Title = Str("title") ?? "", Category = Str("category"),
                    CoverURL = Str("coverURL"), Uploader = Str("uploader"),
                    Rating = e.TryGetProperty("rating", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble() : 0,
                    PageCount = e.TryGetProperty("pageCount", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0,
                });
                added++;
            }
            catch { }
        }
        if (added > 0) Save(list);
        return added;
    }
}
