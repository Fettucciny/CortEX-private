using System.Text.Json;
using System.Text.Json.Nodes;

namespace CortEX.Services;

/// UserDefaults equivalent: a flat key → JSON value store in settings.json. Keys keep the iOS names.
/// Writes are debounced; reads are from memory.
public static class Settings
{
    private static readonly object Gate = new();
    private static readonly JsonObject Store = Load();
    private static Timer? _saveTimer;

    public static event Action<string>? Changed;

    private static JsonObject Load()
    {
        try
        {
            if (File.Exists(AppPaths.Settings) &&
                JsonNode.Parse(File.ReadAllText(AppPaths.Settings)) is JsonObject o) return o;
        }
        catch { }
        return new JsonObject();
    }

    public static bool Has(string key) { lock (Gate) return Store.ContainsKey(key); }

    public static T Get<T>(string key, T fallback)
    {
        lock (Gate)
        {
            if (!Store.TryGetPropertyValue(key, out var node) || node is null) return fallback;
            try { return node.Deserialize<T>() ?? fallback; } catch { return fallback; }
        }
    }

    public static string GetString(string key, string fallback = "") => Get(key, fallback);
    public static bool GetBool(string key, bool fallback = false) => Get(key, fallback);
    public static int GetInt(string key, int fallback = 0) => Get(key, fallback);
    public static double GetDouble(string key, double fallback = 0) => Get(key, fallback);

    public static void Set<T>(string key, T value)
    {
        lock (Gate)
        {
            Store[key] = JsonSerializer.SerializeToNode(value);
            _saveTimer ??= new Timer(_ => Save(), null, Timeout.Infinite, Timeout.Infinite);
            _saveTimer.Change(400, Timeout.Infinite);
        }
        Changed?.Invoke(key);
    }

    public static void Remove(string key)
    {
        lock (Gate)
        {
            Store.Remove(key);
            _saveTimer ??= new Timer(_ => Save(), null, Timeout.Infinite, Timeout.Infinite);
            _saveTimer.Change(400, Timeout.Infinite);
        }
        Changed?.Invoke(key);
    }

    public static void Save()
    {
        string json;
        lock (Gate) json = Store.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        try
        {
            var tmp = AppPaths.Settings + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, AppPaths.Settings, overwrite: true);
        }
        catch { }
    }
}
