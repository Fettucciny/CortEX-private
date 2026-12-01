using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace CortEX.Services.AppShell;

/// `appTheme` (0 System, 1 Dark, 2 Light) applied to the window content and the caption buttons.
public static class ThemeManager
{
    private static Window? _window;

    /// Default (no choice saved yet): Dark.
    public const int DefaultTheme = 1;

    public static ElementTheme Requested => Settings.GetInt(Keys.AppTheme, DefaultTheme) switch
    {
        1 => ElementTheme.Dark,
        2 => ElementTheme.Light,
        _ => ElementTheme.Default,
    };

    /// The theme the window content is showing now.
    public static bool IsDark => _window?.Content is FrameworkElement fe
        ? fe.ActualTheme == ElementTheme.Dark
        : Application.Current.RequestedTheme == ApplicationTheme.Dark;

    public static void Attach(Window window)
    {
        _window = window;
        Apply();
        Settings.Changed += key => { if (key == Keys.AppTheme) Shell.OnUi(Apply); };
        if (window.Content is FrameworkElement fe) fe.ActualThemeChanged += (_, _) => UpdateTitleBar();
    }

    public static void Apply()
    {
        if (_window?.Content is not FrameworkElement fe) return;
        fe.RequestedTheme = Requested;
        ThemedMicaBackdrop.UpdateAll();
        UpdateTitleBar();
        LogManager.Shared.Log("App", $"theme {Requested} (dark={IsDark})");
    }

    private static void UpdateTitleBar()
    {
        if (_window is null) return;
        try
        {
            var dark = IsDark;
            var tb = _window.AppWindow.TitleBar;
            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
            tb.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
            tb.ButtonInactiveForegroundColor = dark ? Color.FromArgb(255, 0x8A, 0x8A, 0x8A) : Color.FromArgb(255, 0x7A, 0x7A, 0x7A);
            tb.ButtonHoverBackgroundColor = dark ? Color.FromArgb(0x18, 255, 255, 255) : Color.FromArgb(0x12, 0, 0, 0);
            tb.ButtonHoverForegroundColor = dark ? Colors.White : Colors.Black;
            tb.ButtonPressedBackgroundColor = dark ? Color.FromArgb(0x10, 255, 255, 255) : Color.FromArgb(0x0C, 0, 0, 0);
            tb.ButtonPressedForegroundColor = dark ? Colors.White : Colors.Black;
        }
        catch { }
    }
}

/// iOS semantic colours (spec section 15), light / dark by the current window theme.
public static class Palette
{
    private static Color Pick(uint light, uint dark) => FromHex(ThemeManager.IsDark ? dark : light);

    public static Color FromHex(uint argbOrRgb)
    {
        var a = argbOrRgb > 0xFFFFFF ? (byte)(argbOrRgb >> 24) : (byte)255;
        return Color.FromArgb(a, (byte)(argbOrRgb >> 16), (byte)(argbOrRgb >> 8), (byte)argbOrRgb);
    }

    public static Color RedColor => Pick(0xFF3B30, 0xFF453A);
    public static Color GreenColor => Pick(0x34C759, 0x30D158);
    public static Color OrangeColor => Pick(0xFF9500, 0xFF9F0A);
    public static Color BlueColor => Pick(0x007AFF, 0x0A84FF);
    public static Color PinkColor => Pick(0xFF2D55, 0xFF375F);
    public static Color CyanColor => Pick(0x32ADE6, 0x64D2FF);
    public static Color MintColor => Pick(0x00C7BE, 0x63E6E2);
    public static Color PurpleColor => Pick(0xAF52DE, 0xBF5AF2);
    public static Color YellowColor => Pick(0xFFCC00, 0xFFD60A);
    public static Color GrayColor => FromHex(0x8E8E93);
    public static Color CustomRedColor => FromHex(0xD91A26);

    public static SolidColorBrush Red => new(RedColor);
    public static SolidColorBrush Green => new(GreenColor);
    public static SolidColorBrush Orange => new(OrangeColor);
    public static SolidColorBrush Blue => new(BlueColor);
    public static SolidColorBrush Pink => new(PinkColor);
    public static SolidColorBrush Cyan => new(CyanColor);
    public static SolidColorBrush Gray => new(GrayColor);
    public static SolidColorBrush CustomRed => new(CustomRedColor);

    public static SolidColorBrush WithAlpha(Color c, double alpha) =>
        new(Color.FromArgb((byte)Math.Round(alpha * 255), c.R, c.G, c.B));
}
