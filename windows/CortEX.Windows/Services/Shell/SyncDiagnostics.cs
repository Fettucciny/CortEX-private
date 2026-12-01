namespace CortEX.Services.AppShell;

/// Always-on ring buffer of the sync-related log categories (iOS SyncDiagnostics), shown by the
/// "Sync log" page. Fed from LogManager.LineAdded, independent of the debug-log setting.
public static class SyncDiagnostics
{
    public static readonly HashSet<string> Categories = ["nhFav", "nhBridge", "nhAuth", "BioAuth", "ForYou", "nhLoad", "Translation"];
    public const int Capacity = 400;

    private static readonly object Gate = new();
    private static readonly LinkedList<string> Lines = new();
    private static bool _started;

    public static void Start()
    {
        if (_started) return;
        _started = true;
        LogManager.Shared.LineAdded += Record;
    }

    private static void Record(string line)
    {
        if (!LogLine.TryParse(line, out var e) || !Categories.Contains(e.Category)) return;
        lock (Gate)
        {
            Lines.AddLast($"{e.Time} [{e.Category}] {e.Message}");
            while (Lines.Count > Capacity) Lines.RemoveFirst();
        }
    }

    public static string Snapshot()
    {
        lock (Gate) return $"Build: {BuildInfo.Description}\n" + string.Join("\n", Lines);
    }

    public static void Clear()
    {
        lock (Gate) Lines.Clear();
    }
}

/// "<manufacturer> <model> Windows <version>" for log headers.
public static class DeviceInfo
{
    private static string? _signature;

    public static string Signature => _signature ??= Read();

    private static string Read()
    {
        try
        {
            var d = new Windows.Security.ExchangeActiveSyncProvisioning.EasClientDeviceInformation();
            return $"{d.SystemManufacturer} {d.SystemProductName} Windows {Environment.OSVersion.Version}".Trim();
        }
        catch { return $"Windows {Environment.OSVersion.Version}"; }
    }
}

/// One parsed LogManager line ("HH:mm:ss [Category] message").
public readonly record struct LogLine(string Time, string Category, string Message)
{
    public static bool TryParse(string line, out LogLine entry)
    {
        entry = default;
        var open = line.IndexOf(" [", StringComparison.Ordinal);
        if (open < 0) return false;
        var close = line.IndexOf("] ", open + 2, StringComparison.Ordinal);
        if (close < 0)
        {
            if (!line.EndsWith(']')) return false;
            close = line.Length - 1;
        }
        entry = new LogLine(line[..open], line[(open + 2)..close],
            close + 2 <= line.Length ? line[Math.Min(line.Length, close + 2)..] : "");
        return true;
    }
}
