using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.Win32;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;

namespace CortEX.Services.AppShell;

/// Single instance, cortex:// links and .cortex / .zip files (spec 3.4 / 3.5).
/// The app is unpackaged: the protocol and the file type are registered per user under
/// HKCU\Software\Classes, pointing at the running exe (re-registered when the exe moves). A second
/// launch hands its activation to the running instance and exits.
public static partial class AppActivation
{
    public const string InstanceKey = "main";

    /// Import toast text (null = hide). Raised on the UI thread.
    public static event Action<string?>? ImportToastChanged;

    /// True when another instance is running: the activation was handed over and this process should exit.
    public static async Task<bool> RedirectIfSecondary()
    {
        try
        {
            var main = AppInstance.FindOrRegisterForKey(InstanceKey);
            if (main.IsCurrent)
            {
                main.Activated += OnRedirected;
                return false;
            }
            var args = AppInstance.GetCurrent().GetActivatedEventArgs();
            try { WindowMessages.AllowSetForegroundWindow(main.ProcessId); } catch { }
            await main.RedirectActivationToAsync(args);
            return true;
        }
        catch (Exception e)
        {
            LogManager.Shared.Log("App", $"single instance check failed: {e.Message}");
            return false;
        }
    }

    private static void OnRedirected(object? sender, AppActivationArguments args)
    {
        Shell.OnUi(() =>
        {
            BringToFront();
            Handle(args, initial: false);
        });
    }

    /// The activation that started this process (call once the window exists).
    public static void HandleInitial()
    {
        try { Handle(AppInstance.GetCurrent().GetActivatedEventArgs(), initial: true); }
        catch (Exception e) { LogManager.Shared.Log("App", $"activation failed: {e.Message}"); }
    }

    private static void Handle(AppActivationArguments args, bool initial)
    {
        switch (args.Kind)
        {
            case ExtendedActivationKind.Protocol when args.Data is IProtocolActivatedEventArgs p:
                Open(p.Uri.OriginalString);
                break;
            case ExtendedActivationKind.File when args.Data is IFileActivatedEventArgs f:
                foreach (var item in f.Files) Open(item.Path);
                break;
            case ExtendedActivationKind.Launch:
                var tokens = initial
                    ? Environment.GetCommandLineArgs().Skip(1).ToList()
                    : SplitCommandLine((args.Data as ILaunchActivatedEventArgs)?.Arguments ?? "");
                foreach (var t in tokens) Open(t);
                break;
        }
    }

    private static void Open(string token)
    {
        if (token.StartsWith("cortex:", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(token, UriKind.Absolute, out var uri)) CortexUrlRouter.Handle(uri);
            return;
        }
        var ext = Path.GetExtension(token).ToLowerInvariant();
        if (ext is ".cortex" or ".zip" && File.Exists(token)) _ = ImportArchive(token);
    }

    /// Opening a .cortex / .zip file: toast, import through the library area's hook, toast the result.
    public static async Task ImportArchive(string path)
    {
        ImportToastChanged?.Invoke("Importing...");
        LogManager.Shared.Log("Export", $"onOpenURL: start import url={Path.GetFileName(path)}");
        var ok = false;
        if (ShellHooks.ImportGalleryArchive is { } import)
        {
            try { ok = await Task.Run(() => import(path)); }
            catch (Exception e) { LogManager.Shared.Log("Export", $"import failed: {e.Message}"); }
        }
        else LogManager.Shared.Log("Export", "import: GalleryExporter not wired yet, nothing imported");
        ImportToastChanged?.Invoke(ok ? "Import complete" : "Import failed");
        if (ok) Shell.SelectTab(AppTab.Library);
        await Task.Delay(2000);
        ImportToastChanged?.Invoke(null);
    }

    public static void BringToFront()
    {
        if (App.Window is not { } w || MainWindow.IsHiddenTestRun) return;
        try
        {
            if (w.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } op) op.Restore();
            w.Activate();
            WindowMessages.SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(w));
        }
        catch { }
    }

    private static List<string> SplitCommandLine(string line)
    {
        var result = new List<string>();
        var cur = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in line)
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (cur.Length > 0) { result.Add(cur.ToString()); cur.Clear(); }
                continue;
            }
            cur.Append(c);
        }
        if (cur.Length > 0) result.Add(cur.ToString());
        return result;
    }

    // ---- per-user registration (unpackaged) ----

    private const string ProgId = "CortEX.GalleryArchive";

    public static void RegisterShellIntegration()
    {
        if (MainWindow.IsHiddenTestRun) return; // don't point the user's cortex:// at a test build
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            var command = $"\"{exe}\" \"%1\"";
            var icon = $"\"{exe}\",0";
            using var classes = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
            if (classes is null) return;

            var changed = false;
            using (var proto = classes.CreateSubKey("cortex"))
            {
                changed |= Ensure(proto, null, "URL:Cort:EX");
                changed |= Ensure(proto, "URL Protocol", "");
                using (var di = proto.CreateSubKey("DefaultIcon")) changed |= Ensure(di, null, icon);
                using (var cmd = proto.CreateSubKey(@"shell\open\command")) changed |= Ensure(cmd, null, command);
            }
            using (var ext = classes.CreateSubKey(".cortex"))
            {
                changed |= Ensure(ext, null, ProgId);
                changed |= Ensure(ext, "Content Type", "application/x-cortex-gallery");
                using var owp = ext.CreateSubKey("OpenWithProgids");
                if (!owp.GetValueNames().Contains(ProgId)) { owp.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None); changed = true; }
            }
            using (var prog = classes.CreateSubKey(ProgId))
            {
                changed |= Ensure(prog, null, "Cort:EX Gallery Archive");
                using (var di = prog.CreateSubKey("DefaultIcon")) changed |= Ensure(di, null, icon);
                using (var cmd = prog.CreateSubKey(@"shell\open\command")) changed |= Ensure(cmd, null, command);
            }
            // .zip: offered under "Open with" only (Viewer / Alternate rank on iOS)
            using (var zip = classes.CreateSubKey(@".zip\OpenWithProgids"))
            {
                if (!zip.GetValueNames().Contains(ProgId)) { zip.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None); changed = true; }
            }
            if (changed)
            {
                SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED
                LogManager.Shared.Log("App", $"registered cortex:// and .cortex for {Path.GetFileName(exe)}");
            }
        }
        catch (Exception e) { LogManager.Shared.Log("App", $"shell registration failed: {e.Message}"); }
    }

    private static bool Ensure(RegistryKey key, string? name, string value)
    {
        if (key.GetValue(name) as string == value) return false;
        key.SetValue(name ?? "", value);
        return true;
    }

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}
