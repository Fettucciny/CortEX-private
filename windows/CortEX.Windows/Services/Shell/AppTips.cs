using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CortEX.Services.AppShell;

public enum AppTip
{
    ReaderControls, ReaderSwipeDismiss, RtlSlider, GachaSwipe, AutoSave,
    HorizontalReader, SpreadMode, NhentaiSearch, FavoritesSync, RemovedGallery,
}

/// One-time tips (iOS TipKit). Each tip shows until its close button is pressed; the dismissal is kept
/// in `tips.<TipName>.dismissed`. Reset on first launch and by Settings > "Show Tips Again".
///
/// Usage: put `AppTips.CreateInfoBar(AppTip.FavoritesSync)` in your page (it is closed already when
/// dismissed), or check `AppTips.ShouldShow(tip)` and use your own TeachingTip, calling `Dismiss`.
/// Rules from iOS: RtlSlider only in RTL mode, AutoSave only when auto-save is on.
public static class AppTips
{
    public sealed record Def(string Name, string Title, string Message, string Glyph);

    private static readonly Dictionary<AppTip, Def> Defs = new()
    {
        [AppTip.ReaderControls] = new("ReaderControlsTip", "Show Controls", "Right-click or long-press to toggle controls", "\uE7C9"),
        [AppTip.ReaderSwipeDismiss] = new("ReaderSwipeDismissTip", "Close Reader", "Press Esc to close the reader", "\uE74A"),
        [AppTip.RtlSlider] = new("RTLSliderTip", "Right-to-Left Mode", "Slider direction is also reversed in RTL mode", "\uE76B"),
        [AppTip.GachaSwipe] = new("GachaSwipeTip", "Close Result", "Press Esc or swipe left or right to close", "\uE8B0"),
        [AppTip.AutoSave] = new("AutoSaveTip", "Auto-save", "Viewed works are automatically saved locally", "\uE896"),
        [AppTip.HorizontalReader] = new("HorizontalReaderTip", "Click Edges to Turn Pages", "Click left/right edges to turn pages. Click center to show controls", "\uE7C9"),
        [AppTip.SpreadMode] = new("SpreadModeTip", "Spread Mode", "Widen the window for a 2-page spread. Double-click to zoom", "\uE736"),
        [AppTip.NhentaiSearch] = new("NhentaiSearchTip", "nhentai Search", "Titles auto-wrap in quotes for phrase search. Use group:name for tag search", "\uE721"),
        [AppTip.FavoritesSync] = new("FavoritesSyncTip", "Sync Favorites", "Click ↻ to sync nhentai favorites. Cached for instant display next time", "\uEB52"),
        [AppTip.RemovedGallery] = new("RemovedGalleryTip", "Recover Removed Gallery", "Auto-search across nhentai, nyahentai, hitomi.la. Copy title for manual search", "\uE7A7"),
    };

    /// Raised after "Show Tips Again" (tips already on screen may reopen).
    public static event Action? TipsReset;

    public static Def Get(AppTip tip) => Defs[tip];

    public static bool ShouldShow(AppTip tip) => !Settings.GetBool(Keys.TipDismissed(Defs[tip].Name));

    public static void Dismiss(AppTip tip) => Settings.Set(Keys.TipDismissed(Defs[tip].Name), true);

    public static void ResetAll()
    {
        foreach (var d in Defs.Values) Settings.Remove(Keys.TipDismissed(d.Name));
        TipsReset?.Invoke();
    }

    /// An inline tip. Open only while not dismissed; the close button dismisses it for good.
    public static InfoBar CreateInfoBar(AppTip tip)
    {
        var d = Defs[tip];
        var bar = new InfoBar
        {
            Title = d.Title,
            Message = d.Message,
            Severity = InfoBarSeverity.Informational,
            IconSource = new FontIconSource { Glyph = d.Glyph },
            IsClosable = true,
            IsOpen = ShouldShow(tip),
        };
        bar.CloseButtonClick += (_, _) => Dismiss(tip);
        void OnReset() => Shell.OnUi(() => bar.IsOpen = true);
        bar.Loaded += (_, _) => TipsReset += OnReset;
        bar.Unloaded += (_, _) => TipsReset -= OnReset;
        return bar;
    }

    /// A TeachingTip pointing at `target` (shown at once when not dismissed). Add it to a panel in the
    /// target's visual tree (or set XamlRoot) before calling.
    public static TeachingTip? CreateTeachingTip(AppTip tip, FrameworkElement? target)
    {
        if (!ShouldShow(tip)) return null;
        var d = Defs[tip];
        var t = new TeachingTip
        {
            Title = d.Title,
            Subtitle = d.Message,
            IconSource = new FontIconSource { Glyph = d.Glyph },
            Target = target,
            IsLightDismissEnabled = false,
        };
        t.Closed += (_, _) => Dismiss(tip);
        return t;
    }
}
