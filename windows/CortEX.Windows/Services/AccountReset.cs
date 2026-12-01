using System.Runtime.CompilerServices;
using CortEX.Services.AppShell;
using CortEX.Services.EHentai;
using CortEX.Services.Nhentai;

namespace CortEX.Services;

/// "Log out of everything" for Settings > Reset All Data: E-H cookies, nhentai cookies / tokens /
/// saved login, and the WebView2 profiles' cookies (deleted on the next start when they're in use).
internal static class AccountReset
{
    [ModuleInitializer]
    internal static void Init() => ShellHooks.LogoutAll = LogoutAll;

    private static Task LogoutAll()
    {
        EhCredentials.Clear();
        NhentaiCookieManager.DeleteAllCredentials();
        NhentaiCookieManager.ClearLogin();
        Shell.OnUi(() => NhentaiWebBridge.Shared.Reset());
        // WebView2 keeps its cookie database open while running: mark the profiles for deletion at the
        // next launch (DeletePendingProfiles runs before any WebView2 starts).
        try { File.WriteAllText(Path.Combine(AppPaths.Data, "delete-webview-profiles"), "1"); } catch { }
        LogManager.Shared.Log("Auth", "logged out of all sites (WebView profiles cleared at next launch)");
        return Task.CompletedTask;
    }

    /// Called at startup before any WebView2 is created.
    [ModuleInitializer]
    internal static void DeletePendingProfiles()
    {
        var flag = Path.Combine(AppPaths.Data, "delete-webview-profiles");
        if (!File.Exists(flag)) return;
        try { Directory.Delete(AppPaths.WebView, true); } catch { }
        AppPaths.Ensure(AppPaths.WebView);
        try { File.Delete(flag); } catch { }
    }
}
