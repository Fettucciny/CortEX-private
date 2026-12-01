using System.Collections.ObjectModel;

namespace CortEX.Services;

/// In-memory ring of log lines ("[Category] message"), shown on the Sync Log page and appended to a
/// daily file. Never log tokens, cookies or keys — only lengths and statuses.
public sealed class LogManager
{
    public static LogManager Shared { get; } = new();

    public const int Capacity = 2000;
    private readonly object _gate = new();
    private readonly LinkedList<string> _lines = new();

    public event Action<string>? LineAdded;

    public void Log(string category, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss} [{category}] {message}";
        lock (_gate)
        {
            _lines.AddLast(line);
            while (_lines.Count > Capacity) _lines.RemoveFirst();
            try { File.AppendAllText(Path.Combine(AppPaths.Logs, $"{DateTime.Now:yyyy-MM-dd}.log"), line + Environment.NewLine); }
            catch { }
        }
        System.Diagnostics.Debug.WriteLine(line);
        LineAdded?.Invoke(line);
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (_gate) return _lines.ToList();
    }

    public void Clear()
    {
        lock (_gate) _lines.Clear();
    }

    public string Export() => $"Build: {BuildInfo.Description}\n" + string.Join("\n", Snapshot());
}

public static class BuildInfo
{
    public static string Version =>
        typeof(BuildInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    public static string Description => $"CortEX for Windows {Version}";
}
