namespace CortEX.Services;

/// Read marks (iOS ReadHistoryStore): a set of keys "nh:<id>" / "eh:<gid>" in settings
/// `readHistory.v1`. Lists dim read galleries when `grayOutReadGalleries` (default true) is on.
public static class ReadHistoryStore
{
    private static readonly object Gate = new();
    private static HashSet<string>? _keys;

    public static event Action? Changed;

    private static HashSet<string> Keys_
    {
        get
        {
            lock (Gate) return _keys ??= [.. Settings.Get<List<string>>(Keys.ReadHistoryKeys, [])];
        }
    }

    public static string NhKey(long id) => $"nh:{id}";
    public static string EhKey(long gid) => $"eh:{gid}";

    public static bool IsRead(string key) { lock (Gate) return Keys_.Contains(key); }

    public static void MarkRead(string key)
    {
        lock (Gate)
        {
            if (!Keys_.Add(key)) return;
            Settings.Set(Keys.ReadHistoryKeys, Keys_.ToList());
        }
        Changed?.Invoke();
    }

    public static void Clear()
    {
        lock (Gate) { Keys_.Clear(); Settings.Set(Keys.ReadHistoryKeys, new List<string>()); }
        Changed?.Invoke();
    }

    public static bool GrayOutRead => Settings.GetBool(Keys.GrayOutReadGalleries, true);
}
