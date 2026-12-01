using System.Runtime.InteropServices;

namespace CortEX.Services.Translation;

/// Simplified ↔ Traditional Chinese with Windows' own character mapping (LCMapStringEx).
public static partial class ChineseConvert
{
    private const uint LCMAP_SIMPLIFIED_CHINESE = 0x02000000;
    private const uint LCMAP_TRADITIONAL_CHINESE = 0x04000000;

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int LCMapStringEx(string lpLocaleName, uint dwMapFlags, string lpSrcStr, int cchSrc,
        [Out] char[]? lpDestStr, int cchDest, IntPtr lpVersionInformation, IntPtr lpReserved, IntPtr sortHandle);

    private static string Map(string s, uint flag)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var n = LCMapStringEx("zh-CN", flag, s, s.Length, null, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (n <= 0) return s;
        var buf = new char[n];
        n = LCMapStringEx("zh-CN", flag, s, s.Length, buf, n, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        return n > 0 ? new string(buf, 0, n) : s;
    }

    public static string ToTraditional(string s) => Map(s, LCMAP_TRADITIONAL_CHINESE);
    public static string ToSimplified(string s) => Map(s, LCMAP_SIMPLIFIED_CHINESE);
}
