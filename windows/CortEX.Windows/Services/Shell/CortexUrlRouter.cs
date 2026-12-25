using System.Globalization;
using CommunityToolkit.Mvvm.Messaging;

namespace CortEX.Services.AppShell;

/// cortex:// deep links for debugging and automation (iOS CortexURLRouter). Routing key = host when
/// the path is empty, else host + "/" + path. Every call is logged.
public static class CortexUrlRouter
{
    public static bool Handle(Uri url)
    {
        var host = url.Host;
        var path = url.AbsolutePath.Trim('/');
        var key = path.Length == 0 ? host : $"{host}/{path}";
        var p = ParseQuery(url.Query);
#if !DEBUG
        // Any web page can open a cortex:// link: released builds take only the harmless ones, as on iPhone
        // (set-default could change any setting, even the app lock).
        if (key is not ("reader/online" or "reader/local" or "reader/close" or "search"))
        {
            Log("CortexURL", $"refused in a release build: {key}");
            return false;
        }
#endif
        Log("CortexURL", $"received key={key} params=[{string.Join(", ", p.Select(kv => $"\"{kv.Key}\": \"{kv.Value}\""))}]");

        switch (key)
        {
            case "debug/marker":
                Log("Marker", p.GetValueOrDefault("text", ""));
                return true;

            case "debug/dump-state":
                Log("State", "--- STATE DUMP ---");
                Log("State", $"docs={AppPaths.Root}");
                Log("State", $"cache={DirSize(AppPaths.ImageCache)}B exists={Directory.Exists(AppPaths.ImageCache)}");
                Log("State", $"animCache={ShellHooks.AnimatedCacheBytes?.Invoke() ?? 0}B");
                var dl = DownloadFolder();
                Log("State", $"downloads={DirSize(dl)}B exists={Directory.Exists(dl)}");
                return true;

            case "debug/set-default":
                if (!p.TryGetValue("key", out var k) || !p.TryGetValue("value", out var v) || k.Length == 0)
                {
                    Log("CortexURL", "set-default: missing key/value");
                    return false;
                }
                if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) Settings.Set(k, i);
                else if (v is "true" or "false") Settings.Set(k, v == "true");
                else Settings.Set(k, v);
                Log("CortexURL", $"set-default {k}={v}");
                return true;

            case "debug/tap-diag":
                Settings.Set(Keys.TapDiagEnabled, true);
                Log("TapDiag", "not available on Windows");
                return true;

            case "debug/disk-space":
            {
                var root = Path.GetPathRoot(DownloadFolder()) ?? "C:\\";
                double free = 0;
                try { free = new DriveInfo(root).AvailableFreeSpace / 1e9; } catch { }
                var staging = ShellHooks.StagingFolder?.Invoke();
                var stagingBytes = staging is null ? 0 : DirSize(staging);
                Log("DiskSpace", $"SSD free={free:F2}GB staging={stagingBytes / 1e9:F2}GB safetyLimit=70%");
                if (staging is not null && Directory.Exists(staging))
                    foreach (var d in Directory.EnumerateDirectories(staging))
                        Log("DiskSpace", $"  staging/{Path.GetFileName(d)} = {DirSize(d) / 1048576.0:F1}MB");
                return true;
            }

            case "action/cache-clear":
                ImageCache.Shared.ClearDisk();
                ShellHooks.ClearAnimatedCache?.Invoke();
                Log("CortexURL", "cache cleared (EhViewer/cache + animated_cache)");
                return true;

            case "action/log-rotate":
            {
                var log = Path.Combine(AppPaths.Logs, $"{DateTime.Now:yyyy-MM-dd}.log");
                try
                {
                    var old = log + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    if (File.Exists(log)) File.Move(log, old);
                }
                catch { }
                Log("CortexURL", "log rotated (.log → .log.old)");
                return true;
            }

            case "action/finalize-staging":
                if (!long.TryParse(p.GetValueOrDefault("gid", ""), out var fg))
                {
                    Log("CortexURL", "finalize-staging: missing/invalid gid");
                    return false;
                }
                Log("CortexURL", $"finalize-staging: triggered gid={fg}");
                if (ShellHooks.FinalizeStaging is { } fin)
                    _ = fin(fg).ContinueWith(_ => Log("CortexURL", $"finalize-staging: done gid={fg}"));
                else Log("CortexURL", "finalize-staging: not available");
                return true;

            case "reader/online":
            {
                if (!long.TryParse(p.GetValueOrDefault("gid", ""), out var gid) ||
                    p.GetValueOrDefault("token", "") is not { Length: > 0 } token)
                {
                    Log("CortexURL", "online reader: missing gid/token");
                    return false;
                }
                var page = int.TryParse(p.GetValueOrDefault("page", "0"), out var pg) ? pg : 0;
                var ex = p.GetValueOrDefault("host", "exhentai") == "exhentai";
                if (ShellHooks.OpenOnlineReader is { } open) open(gid, token, page, ex);
                else Log("CortexURL", "online reader: not available");
                return true;
            }

            case "reader/local":
            {
                if (!long.TryParse(p.GetValueOrDefault("gid", ""), out var gid))
                {
                    Log("CortexURL", "local reader: missing gid");
                    return false;
                }
                var page = int.TryParse(p.GetValueOrDefault("page", "0"), out var pg) ? pg : 0;
                if (ShellHooks.OpenLocalReader?.Invoke(gid, page) != true)
                {
                    Log("CortexURL", $"local reader meta missing gid={gid}");
                    Shell.ShowToast($"Local gallery not found for gid={gid}");
                }
                return true;
            }

            case "reader/play":
                if (!p.TryGetValue("readerID", out var rid) || !int.TryParse(p.GetValueOrDefault("page", ""), out var idx))
                    return false;
                ShellHooks.TogglePlayback?.Invoke(rid, idx);
                return true;

            case "reader/clear-override":
                if (!long.TryParse(p.GetValueOrDefault("gid", ""), out var cg)) return false;
                ShellHooks.ClearReaderModeOverride?.Invoke(cg);
                return true;

            case "reader/close":
                Shell.Host?.CloseReader();
                return true;

            case "search":
                Shell.SelectTab(AppTab.Gallery);
                WeakReferenceMessenger.Default.Send(new CortexSearchMessage(p.GetValueOrDefault("q", "")));
                return true;

            case "external/list":
            {
                var list = ShellHooks.ExternalFolders?.List() ?? [];
                Log("CortexURL", $"external/list: count={list.Count}");
                foreach (var f in list) Log("CortexURL", $"  id={f.Id} name={f.Name}{(f.IsStale ? " STALE" : "")}");
                return true;
            }

            case "external/remove":
                if (!Guid.TryParse(p.GetValueOrDefault("id", ""), out var id)) return false;
                ShellHooks.ExternalFolders?.Remove(id);
                return true;

            case "external/rescan":
                _ = ShellHooks.ExternalFolders?.RescanAll();
                return true;

            default:
                Log("CortexURL", $"unknown action: {key}");
                return false;
        }
    }

    private static void Log(string category, string message) => LogManager.Shared.Log(category, message);

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var d = new Dictionary<string, string>();
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var name = Uri.UnescapeDataString(eq < 0 ? part : part[..eq]);
            d[name] = eq < 0 ? "" : Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return d;
    }

    private static string DownloadFolder()
    {
        var f = Settings.GetString(Keys.DownloadFolder);
        return f.Length > 0 && Directory.Exists(f) ? f : AppPaths.DefaultDownloads;
    }

    private static long DirSize(string dir)
    {
        try { return Directory.Exists(dir) ? new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0; }
        catch { return 0; }
    }
}
