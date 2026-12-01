using System.Runtime.InteropServices;

namespace CortEX.Services.AppShell;

/// Window messages WinUI doesn't surface: session lock (Win+L) and system suspend. Subclasses the
/// top-level window procedure.
public static partial class WindowMessages
{
    private const int GWLP_WNDPROC = -4;
    private const uint WM_WTSSESSION_CHANGE = 0x02B1;
    private const uint WM_POWERBROADCAST = 0x0218;
    private const int WTS_SESSION_LOCK = 0x7;
    private const int WTS_SESSION_UNLOCK = 0x8;
    private const int PBT_APMSUSPEND = 0x4;

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static WndProc? _proc; // kept alive
    private static IntPtr _old;

    /// Session locked or the system is going to sleep. Raised on the UI thread.
    public static event Action<string>? Backgrounded;
    public static event Action? SessionUnlocked;

    public static void Attach(IntPtr hwnd)
    {
        if (_proc is not null || hwnd == IntPtr.Zero) return;
        try
        {
            _proc = Proc;
            _old = SetWindowLongPtr(hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_proc));
            WTSRegisterSessionNotification(hwnd, 0);
        }
        catch (Exception e) { LogManager.Shared.Log("App", $"window hook failed: {e.Message}"); }
    }

    private static IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_WTSSESSION_CHANGE)
        {
            if ((int)wParam == WTS_SESSION_LOCK) Backgrounded?.Invoke("session lock");
            else if ((int)wParam == WTS_SESSION_UNLOCK) SessionUnlocked?.Invoke();
        }
        else if (msg == WM_POWERBROADCAST && (int)wParam == PBT_APMSUSPEND)
        {
            Backgrounded?.Invoke("suspend");
        }
        return CallWindowProc(_old, hwnd, msg, wParam, lParam);
    }

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [LibraryImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static partial IntPtr CallWindowProc(IntPtr prev, IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSRegisterSessionNotification(IntPtr hwnd, int flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AllowSetForegroundWindow(uint processId);
}
