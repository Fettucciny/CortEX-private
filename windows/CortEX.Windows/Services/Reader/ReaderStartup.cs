using System.Runtime.CompilerServices;

namespace CortEX.Services.Reader;

/// Temporary debug entry: `CortEX.exe --reader <folder> [--page <n>]` opens the reader on a folder of
/// images (FolderReaderSource). App.OnLaunched should call `ReaderStartup.HandleCommandLine();` after
/// `Window.Activate()`; until it does, a module initializer arms the same call once the main window
/// exists (only when `--reader` is on the command line, so normal launches are untouched).
public static class ReaderStartup
{
    private static int _handled;

    /// Opens the reader if the command line asks for it. Call on the UI thread after the main window
    /// is created. Returns true when a reader was opened. Runs at most once.
    public static bool HandleCommandLine()
    {
        if (ParseArgs() is not var (folder, page)) return false;
        if (Interlocked.Exchange(ref _handled, 1) == 1) return false;
        if (!Directory.Exists(folder))
        {
            LogManager.Shared.Log("Reader", $"--reader: folder not found: {folder}");
            return false;
        }
        var source = new FolderReaderSource(folder);
        LogManager.Shared.Log("Reader", $"--reader: {source.PageCount} pages in {folder}");
        Shell.OpenReader(source, Math.Clamp(page, 0, Math.Max(0, source.PageCount - 1)), LaunchRoute.UrlSchemeLocal);
        return true;
    }

    private static (string folder, int page)? ParseArgs()
    {
        var args = Environment.GetCommandLineArgs();
        string? folder = null;
        var page = 0;
        for (var i = 1; i < args.Length - 1; i++)
        {
            if (args[i] == "--reader") folder = args[i + 1];
            else if (args[i] == "--page" && int.TryParse(args[i + 1], out var p)) page = p - 1;
        }
        return folder is null ? null : (folder, page);
    }

#pragma warning disable CA2255 // module initializer in an app: used only to arm the debug hook
    [ModuleInitializer]
    internal static void Arm()
    {
        if (ParseArgs() is null) return;
        Timer? timer = null;
        timer = new Timer(_ =>
        {
            if (App.Window is not { } w || Shell.Host is null) return;
            timer?.Dispose();
            w.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => HandleCommandLine());
        }, null, 300, 200);
    }
#pragma warning restore CA2255
}
