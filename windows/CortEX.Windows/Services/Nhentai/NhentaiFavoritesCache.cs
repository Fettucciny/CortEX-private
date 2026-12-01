using System.Text.Json.Nodes;

namespace CortEX.Services.Nhentai;

/// Favorites cache: %LOCALAPPDATA%\CortEX\EhViewer\nh_favorites_cache.json (array of NhGallery) and
/// nh_favorites_timestamp.txt (ISO-8601 of the last save). Server order (newest favorite first).
public static class NhentaiFavoritesCache
{
    private static readonly string Dir = AppPaths.Ensure(Path.Combine(AppPaths.Root, "EhViewer"));
    public static string CacheFile => Path.Combine(Dir, "nh_favorites_cache.json");
    public static string TimestampFile => Path.Combine(Dir, "nh_favorites_timestamp.txt");

    private static readonly object Gate = new();
    private static List<NhGallery>? _list;
    private static HashSet<int> _ids = [];

    /// Incremented (UI thread) after every save.
    public static int Version { get; private set; }
    public static event Action? Changed;

    public static void WarmUp() => Task.Run(() => _ = Load());

    public static List<NhGallery> Load()
    {
        lock (Gate) if (_list is not null) return [.. _list];
        List<NhGallery> list = [];
        try
        {
            if (File.Exists(CacheFile)) list = NhGallery.ListFromJson(JsonNode.Parse(File.ReadAllText(CacheFile)));
        }
        catch (Exception e) { LogManager.Shared.Log("nhFav", $"cache read failed: {e.Message}"); }
        lock (Gate)
        {
            if (_list is null) { _list = list; _ids = [.. list.Select(g => g.Id)]; }
            return [.. _list];
        }
    }

    public static bool CacheExists => File.Exists(CacheFile);

    public static bool Contains(int id)
    {
        if (_list is null) Load();
        lock (Gate) return _ids.Contains(id);
    }

    public static void Save(IReadOnlyList<NhGallery> list)
    {
        lock (Gate) { _list = [.. list]; _ids = [.. list.Select(g => g.Id)]; }
        try
        {
            var json = NhGallery.ListToJson(list).ToJsonString();
            var tmp = CacheFile + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, CacheFile, true);
            File.WriteAllText(TimestampFile, DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"));
        }
        catch (Exception e) { LogManager.Shared.Log("nhFav", $"cache write failed: {e.Message}"); }
        Shell.OnUi(() => { Version++; Changed?.Invoke(); });
    }

    public static void Add(NhGallery g)
    {
        var list = Load();
        if (list.Any(x => x.Id == g.Id)) return;
        list.Insert(0, g);
        Save(list);
    }

    public static void Remove(int id)
    {
        var list = Load();
        if (list.RemoveAll(x => x.Id == id) == 0) return;
        Save(list);
    }

    /// Backup import: append missing ids.
    public static int Import(IEnumerable<NhGallery> galleries)
    {
        var list = Load();
        var ids = list.Select(g => g.Id).ToHashSet();
        var added = 0;
        foreach (var g in galleries) if (g.Id > 0 && ids.Add(g.Id)) { list.Add(g); added++; }
        if (added > 0) Save(list);
        return added;
    }

    public static DateTimeOffset? LastUpdated
    {
        get
        {
            try
            {
                if (File.Exists(TimestampFile) && DateTimeOffset.TryParse(File.ReadAllText(TimestampFile).Trim(), out var d)) return d;
            }
            catch { }
            return null;
        }
    }

    public static string LastUpdatedText
    {
        get
        {
            if (LastUpdated is not { } d) return "Not fetched";
            var s = (DateTimeOffset.UtcNow - d).TotalSeconds;
            if (s < 60) return "Just now";
            if (s < 3600) return $"{(int)(s / 60)} min ago";
            if (s < 86400) return $"{(int)(s / 3600)} h ago";
            return $"{(int)(s / 86400)} d ago";
        }
    }
}
