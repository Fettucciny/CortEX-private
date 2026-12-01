using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace CortEX.Views.Common;

/// The gallery's language as a short code for the cover's top-left wedge.
public enum GalleryLanguage { Chinese, Japanese, English }

public static class GalleryLanguageDetector
{
    /// From tag names (with or without a "language:" prefix) and the title's usual markers.
    /// `untaggedIsJapanese`: E-Hentai doesn't tag Japanese originals, so a gallery whose tags are known
    /// but carry no language is Japanese.
    public static GalleryLanguage? Detect(IEnumerable<string>? tags, string? title, bool untaggedIsJapanese = false)
    {
        var langs = (tags ?? []).Select(t => t.ToLowerInvariant().Trim())
            .Select(t => t.StartsWith("language:") ? t["language:".Length..].Trim() : t)
            .ToHashSet();
        if (langs.Contains("chinese")) return GalleryLanguage.Chinese;
        if (langs.Contains("english")) return GalleryLanguage.English;
        if (langs.Contains("japanese")) return GalleryLanguage.Japanese;
        var t0 = title ?? "";
        if (Has(t0, "[chinese]", "中国翻訳", "中國翻譯", "汉化", "漢化", "中国語", "[中文]", "中文")) return GalleryLanguage.Chinese;
        if (Has(t0, "[english]")) return GalleryLanguage.English;
        if (Has(t0, "[japanese]", "日本語")) return GalleryLanguage.Japanese;
        if (untaggedIsJapanese && tags?.Any() == true) return GalleryLanguage.Japanese;
        return null;
    }

    private static bool Has(string s, params string[] marks) =>
        marks.Any(m => s.Contains(m, StringComparison.OrdinalIgnoreCase));

    public static string Code(GalleryLanguage l) => l switch
    {
        GalleryLanguage.Chinese => "CN",
        GalleryLanguage.Japanese => "JP",
        _ => "EN",
    };
}

/// Top-left wedge with the language code (CN / JP / EN), mirroring the full-colour wedge on the right.
/// Place it inside the clipped cover so the rounded corner trims it.
public sealed partial class LanguageCorner : Grid
{
    public LanguageCorner(GalleryLanguage language, double size = 34)
    {
        Width = size; Height = size;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        IsHitTestVisible = false;
        var code = GalleryLanguageDetector.Code(language);
        AutomationProperties.SetName(this, code);
        var color = language switch
        {
            GalleryLanguage.Chinese => Color.FromArgb(255, 0xE5, 0x39, 0x35),
            GalleryLanguage.Japanese => Color.FromArgb(255, 0x39, 0x49, 0xAB),
            _ => Color.FromArgb(255, 0x00, 0x89, 0x7B),
        };
        Children.Add(new Polygon
        {
            Points = [new Point(0, 0), new Point(size, 0), new Point(0, size)],
            Fill = new SolidColorBrush(color),
        });
        Children.Add(new Line
        {
            X1 = size, Y1 = 0, X2 = 0, Y2 = size,
            Stroke = new SolidColorBrush(Color.FromArgb(217, 255, 255, 255)),
            StrokeThickness = Math.Max(1, size / 22),
        });
        // the code along the diagonal, centred in the triangle
        var text = new TextBlock
        {
            Text = code,
            FontSize = Math.Round(size * 0.3),
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new CompositeTransform { Rotation = -45, TranslateX = -size * 0.17, TranslateY = -size * 0.17 },
        };
        Children.Add(text);
    }
}
