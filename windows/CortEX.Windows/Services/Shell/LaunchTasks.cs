using CortEX.Services.Security;

namespace CortEX.Services.AppShell;

/// Launch sequence (spec section 1) that doesn't need the window.
public static class LaunchTasks
{
    private static readonly string[] TmpPrefixes = ["gallery_webp_", "CFNetworkDownload_", "CoordinatedZipFile", "bg-html-"];

    public static void Run()
    {
        // 2. English defaults migration
        if (!Settings.GetBool(Keys.EnglishDefaultsV1))
        {
            Settings.Set(Keys.TranslationLang, "en");
            Settings.Set(Keys.EnglishDefaultsV1, true);
        }
        // 5. download quality migration
        if (!Settings.GetBool(Keys.DlQualityMigrated2))
        {
            if (!Settings.Has(Keys.DownloadQualityMode) || Settings.GetInt(Keys.DownloadQualityMode) == 0)
                Settings.Set(Keys.DownloadQualityMode, 2);
            Settings.Set(Keys.DlQualityMigrated2, true);
        }
        // 13. tips: reset once on first launch
        if (!Settings.GetBool(Keys.TipsShownOnce))
        {
            AppTips.ResetAll();
            Settings.Set(Keys.TipsShownOnce, true);
        }
        _ = SafetyMode.IsEnabled; // writes the default (ON) when missing

        SyncDiagnostics.Start();
        EcoMode.Start();
        NetworkMonitor.Start();
        _ = BiometricAuth.RefreshAvailability();

        // 7. caches and temp files
        _ = Task.Run(() =>
        {
            ImageCache.Shared.Trim();
            CleanTmp();
        });
        _ = Task.Run(AppActivation.RegisterShellIntegration);
    }

    private static void CleanTmp()
    {
        var count = 0;
        long bytes = 0;
        foreach (var dir in new[] { Path.Combine(Path.GetTempPath(), "CortEX"), Path.Combine(AppPaths.Root, "tmp") })
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if (!TmpPrefixes.Any(p => entry.Name.StartsWith(p, StringComparison.Ordinal))) continue;
                    try
                    {
                        if (entry is DirectoryInfo d)
                        {
                            bytes += d.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
                            d.Delete(true);
                        }
                        else
                        {
                            bytes += ((FileInfo)entry).Length;
                            entry.Delete();
                        }
                        count++;
                    }
                    catch { }
                }
            }
            catch { }
        }
        if (count > 0) LogManager.Shared.Log("App", $"cleanup tmp: {count} items, {bytes / 1048576.0:F1} MB");
    }
}
