namespace CortEX.Services;

/// Where the app keeps its files: %LOCALAPPDATA%\CortEX (settings, caches, logs, downloads by default).
public static class AppPaths
{
    public static string Root { get; } = Ensure(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CortEX"));

    public static string Settings => Path.Combine(Root, "settings.json");
    public static string Caches { get; } = Ensure(Path.Combine(Root, "Caches"));
    public static string ImageCache { get; } = Ensure(Path.Combine(Caches, "images"));
    public static string Data { get; } = Ensure(Path.Combine(Root, "Data"));
    public static string Logs { get; } = Ensure(Path.Combine(Root, "Logs"));
    public static string WebView { get; } = Ensure(Path.Combine(Root, "WebView2"));

    public static string DefaultDownloads { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "CortEX Downloads");

    public static string Ensure(string dir)
    {
        Directory.CreateDirectory(dir);
        return dir;
    }
}
