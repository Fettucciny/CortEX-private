namespace CortEX.Services.Nhentai;

/// Sync log (iOS SyncDiagnostics): an always-on 400-line ring of the account/sync categories, fed from
/// LogManager. Never contains cookie / token values (the loggers only write names and lengths).
public static class NhSyncLog
{
    private static readonly string[] Categories = ["nhFav", "nhBridge", "nhAuth", "BioAuth", "ForYou", "nhLoad", "Translation"];
    private const int Capacity = 400;
    private static readonly object Gate = new();
    private static readonly LinkedList<string> Lines = new();
    private static bool _started;

    public static void Start()
    {
        lock (Gate)
        {
            if (_started) return;
            _started = true;
            foreach (var l in LogManager.Shared.Snapshot()) AddLocked(l);
        }
        LogManager.Shared.LineAdded += l => { lock (Gate) AddLocked(l); };
    }

    private static void AddLocked(string line)
    {
        // "HH:mm:ss [Category] message"
        var open = line.IndexOf('[');
        var close = open >= 0 ? line.IndexOf(']', open) : -1;
        if (close < 0) return;
        var cat = line[(open + 1)..close];
        if (!Categories.Contains(cat)) return;
        Lines.AddLast(line);
        while (Lines.Count > Capacity) Lines.RemoveFirst();
    }

    public static string Snapshot()
    {
        Start();
        lock (Gate) return $"Build: {BuildInfo.Description}\n" + string.Join("\n", Lines);
    }

    public static void Clear()
    {
        lock (Gate) Lines.Clear();
    }
}
