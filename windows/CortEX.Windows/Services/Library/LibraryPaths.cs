namespace CortEX.Services.Library;

/// Files of the library area. iOS Documents/EhViewer/... maps to %LOCALAPPDATA%\CortEX\Data\EhViewer (same
/// folder the E-Hentai area uses). Downloads go to the folder chosen in Settings (Keys.DownloadFolder,
/// default Documents\CortEX Downloads), read once per launch (a change applies after a restart).
public static class LibraryPaths
{
    public static string Root { get; } = AppPaths.Ensure(Path.Combine(AppPaths.Data, "EhViewer"));

    /// Download base directory for new downloads (Settings > Download folder; restart to apply).
    public static string DownloadsRoot { get; } = ResolveDownloadsRoot();

    /// Every folder scanned for saved galleries at startup (configured + default, so a folder change
    /// doesn't hide earlier downloads).
    public static IReadOnlyList<string> ScanRoots { get; } =
        new[] { DownloadsRoot, AppPaths.DefaultDownloads }.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static string ExternalCache => Path.Combine(Root, "external_cache");
    public static string ExternalMetaCache => Path.Combine(Root, "external_meta_cache");
    public static string HistoryFile => Path.Combine(Root, "history.json");
    public static string NhHistoryFile => Path.Combine(Root, "history_nh.json");
    public static string WishlistFile => Path.Combine(Root, "wishlist.json");

    /// <Documents>\CortEX (favorites backup).
    public static string DocumentsCortex =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "CortEX");

    /// Export output / import scratch (cleaned at app start and before each export).
    public static string Temp => AppPaths.Ensure(Path.Combine(Path.GetTempPath(), "CortEX"));

    private static string ResolveDownloadsRoot()
    {
        var custom = Settings.GetString(Keys.DownloadFolder);
        if (!string.IsNullOrWhiteSpace(custom))
        {
            try
            {
                Directory.CreateDirectory(custom);
                return Path.GetFullPath(custom);
            }
            catch (Exception e)
            {
                LogManager.Shared.Log("Download", $"download folder not reachable ({e.Message}), using the default");
            }
        }
        return AppPaths.DefaultDownloads;
    }

    public static string PageFileName(int index) => $"page_{index:0000}.jpg";

    /// Same rules as the Swift exporter, plus the characters Windows doesn't allow.
    public static string SafeName(string title)
    {
        var s = title.Replace("/", "_");
        foreach (var c in "\\:*?\"<>|") s = s.Replace(c, '_');
        s = new string(s.Where(ch => !char.IsControl(ch)).ToArray()).Trim().TrimEnd('.');
        if (s.Length > 50) s = s[..50];
        return s.Length == 0 ? "gallery" : s;
    }
}

/// Magic-byte checks (pages are always named .jpg whatever their format).
public static class ImageSniff
{
    public static bool IsValidImage(ReadOnlySpan<byte> d)
    {
        if (d.Length < 4) return false;
        if (d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) return true;
        if (d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47) return true;
        if (d[0] == 0x47 && d[1] == 0x49 && d[2] == 0x46 && d[3] == 0x38) return true;
        return d.Length >= 12 && d[0] == 0x52 && d[1] == 0x49 && d[2] == 0x46 && d[3] == 0x46
               && d[8] == 0x57 && d[9] == 0x45 && d[10] == 0x42 && d[11] == 0x50;
    }

    public static bool IsValidImageFile(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> buf = stackalloc byte[16];
            var n = f.ReadAtLeast(buf, 16, throwOnEndOfStream: false);
            return IsValidImage(buf[..n]);
        }
        catch { return false; }
    }

    /// VP8X with the animation flag (byte 20 & 0x02).
    public static bool IsAnimatedWebP(ReadOnlySpan<byte> d) =>
        d.Length >= 21 && d[0] == 0x52 && d[1] == 0x49 && d[2] == 0x46 && d[3] == 0x46
        && d[8] == 0x57 && d[9] == 0x45 && d[10] == 0x42 && d[11] == 0x50
        && d[12] == (byte)'V' && d[13] == (byte)'P' && d[14] == (byte)'8' && d[15] == (byte)'X'
        && (d[20] & 0x02) != 0;

    public static bool IsAnimatedWebPFile(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> buf = stackalloc byte[32];
            var n = f.ReadAtLeast(buf, 32, throwOnEndOfStream: false);
            return IsAnimatedWebP(buf[..n]);
        }
        catch { return false; }
    }

    /// directoryContainsAnimated: any file (recursive, hidden skipped) is an animated WebP.
    public static bool DirectoryContainsAnimated(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        try
        {
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                if (f.Name.StartsWith('.') || (f.Attributes & FileAttributes.Hidden) != 0) continue;
                if (IsAnimatedWebPFile(f.FullName)) return true;
            }
        }
        catch { }
        return false;
    }
}
