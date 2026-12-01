using CortEX.Services.Imaging;

namespace CortEX.Services.Reader;

public enum SpreadMode { Auto = 0, Single = 1, Double = 2 }

/// Reader settings with the iOS defaults (spec §21). Read on demand; Settings.Changed tells the
/// reader when to re-read.
public static class ReaderPrefs
{
    /// 0 = vertical scroll, 1 = horizontal paging
    public static bool Horizontal
    {
        get => Settings.GetInt(Keys.ReaderDirection, 0) == 1;
        set => Settings.Set(Keys.ReaderDirection, value ? 1 : 0);
    }

    /// readingOrder 1 = right-to-left (manga, default), 0 = left-to-right
    public static bool RightToLeft
    {
        get => Settings.GetInt(Keys.ReadingOrder, 1) == 1;
        set => Settings.Set(Keys.ReadingOrder, value ? 1 : 0);
    }

    public static SpreadMode Spread
    {
        get => (SpreadMode)Math.Clamp(Settings.GetInt(Keys.ReaderSpreadMode, 0), 0, 2);
        set => Settings.Set(Keys.ReaderSpreadMode, (int)value);
    }

    public static bool Safety => Settings.GetBool(Keys.ReaderSafetyMode, true);
    public static bool Eco => Settings.GetBool(Keys.EcoMode, false);

    /// onlineQualityMode: 0 Low, 1 Low + Super Resolution, 2 Standard, 3 Standard + Filter (4 = ultimate, not in UI)
    public static int QualityMode
    {
        get => Math.Clamp(Settings.GetInt(Keys.OnlineQualityMode, 2), 0, 4);
        set => Settings.Set(Keys.OnlineQualityMode, value);
    }

    public static bool TranslationMode
    {
        get => Settings.GetBool(Keys.TranslationMode, false);
        set => Settings.Set(Keys.TranslationMode, value);
    }

    /// Target language; Windows defaults to Simplified Chinese (the only pair the home server handles).
    public static string TranslationTarget
    {
        get { var s = Settings.GetString(Keys.TranslationLang, ""); return s.Length == 0 ? "zh-Hans" : s; }
        set => Settings.Set(Keys.TranslationLang, value);
    }

    /// "auto" = the gallery's language
    public static string TranslationSource
    {
        get { var s = Settings.GetString(Keys.TranslationSourceLang, "auto"); return s.Length == 0 ? "auto" : s; }
        set => Settings.Set(Keys.TranslationSourceLang, value);
    }

    /// Concurrent page loads: Eco 3, Safety 5, else 20.
    public static int MaxConcurrent => Eco ? 3 : Safety ? 5 : 20;
    /// Max distance from the current page a load may start at.
    public static int DistanceCap => Safety ? 5 : 10;

    /// Verbose reader log lines, only with the debug log setting on.
    public static void Debug(string message)
    {
        if (Settings.GetBool(Keys.DebugLogEnabled, false)) LogManager.Shared.Log("Reader", message);
    }

    public static int PrefetchRange(bool spread) => Eco ? 0 : Safety ? (spread ? 5 : 2) : (spread ? 15 : 5);

    /// Settings keys whose change requires reprocessing pages.
    public static readonly HashSet<string> FilterKeys =
    [
        Keys.NoFilterMode, Keys.ImageEnhanceFilter, Keys.HdrEnhancement, Keys.DenoiseEnabled,
        Keys.AiImageProcessing, Keys.EcoMode,
    ];

    /// The still-image chain for a page (spec §14.2), `thumbOnly` = the page is a thumbnail (modes 0/1).
    public static FilterConfig Filters(bool thumbOnly)
    {
        if (Eco) return FilterConfig.None;
        var mode = QualityMode;
        var noFilter = Settings.GetBool(Keys.NoFilterMode, false);
        var enhance = !noFilter && Settings.GetBool(Keys.ImageEnhanceFilter, false);
        var hdr = !noFilter && !enhance && Settings.GetBool(Keys.HdrEnhancement, false);
        var denoise = !noFilter && Settings.GetBool(Keys.DenoiseEnabled, false);
        var any = enhance || hdr || denoise;
        return new FilterConfig
        {
            Upscale = thumbOnly && (mode == 1 || (mode == 0 && any)) ? 4 : 1,
            LowQualityEnhance = thumbOnly && mode == 1,
            SharpenOnly = !thumbOnly && mode == 3,
            Ultimate = !thumbOnly && mode == 4,
            Denoise = denoise,
            Enhance = enhance,
            Hdr = hdr,
        };
    }
}
