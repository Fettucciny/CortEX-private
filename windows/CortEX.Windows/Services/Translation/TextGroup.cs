using System.Text;
using Windows.Foundation;

namespace CortEX.Services.Translation;

/// A speech bubble / caption: its lines, read as one text and translated as one text.
/// Rects are in page pixels, top-left origin.
public sealed class TextGroup
{
    public string Text { get; set; } = "";
    public Rect Box { get; set; }
    public List<Rect> LineRects { get; set; } = [];
    public bool IsVertical { get; set; }
    public double CharSize { get; set; }
    public float Confidence { get; set; } = 1;
    public string Translated { get; set; } = "";

    public TextGroup Clone() => new()
    {
        Text = Text, Box = Box, LineRects = [.. LineRects], IsVertical = IsVertical,
        CharSize = CharSize, Confidence = Confidence, Translated = Translated,
    };
}

public static class RectExt
{
    public static double Area(this Rect r) => r.IsEmpty ? 0 : r.Width * r.Height;
    public static double MinX(this Rect r) => r.X;
    public static double MinY(this Rect r) => r.Y;
    public static double MaxX(this Rect r) => r.X + r.Width;
    public static double MaxY(this Rect r) => r.Y + r.Height;
    public static double MidX(this Rect r) => r.X + r.Width / 2;
    public static double MidY(this Rect r) => r.Y + r.Height / 2;

    /// CGRect.insetBy: positive shrinks, negative grows.
    public static Rect Inset(this Rect r, double dx, double dy)
    {
        var w = r.Width - 2 * dx; var h = r.Height - 2 * dy;
        if (w < 0 || h < 0) return Rect.Empty;
        return new Rect(r.X + dx, r.Y + dy, w, h);
    }

    public static Rect Isect(this Rect a, Rect b)
    {
        if (a.IsEmpty || b.IsEmpty) return Rect.Empty;
        var x0 = Math.Max(a.X, b.X); var y0 = Math.Max(a.Y, b.Y);
        var x1 = Math.Min(a.MaxX(), b.MaxX()); var y1 = Math.Min(a.MaxY(), b.MaxY());
        return x1 >= x0 && y1 >= y0 ? new Rect(x0, y0, x1 - x0, y1 - y0) : Rect.Empty;
    }

    public static Rect Join(this Rect a, Rect b)
    {
        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;
        var x0 = Math.Min(a.X, b.X); var y0 = Math.Min(a.Y, b.Y);
        return new Rect(x0, y0, Math.Max(a.MaxX(), b.MaxX()) - x0, Math.Max(a.MaxY(), b.MaxY()) - y0);
    }

    public static Rect Offset(this Rect r, double dx, double dy) => new(r.X + dx, r.Y + dy, r.Width, r.Height);

    public static Rect Make(double x, double y, double w, double h) =>
        w < 0 || h < 0 ? Rect.Empty : new Rect(x, y, w, h);

    /// Overlap area over the smaller rect's area.
    public static double OverlapRatio(Rect a, Rect b)
    {
        var i = a.Isect(b);
        if (i.IsEmpty || i.Width <= 0 || i.Height <= 0) return 0;
        return i.Area() / Math.Max(1, Math.Min(a.Area(), b.Area()));
    }
}

public static class TextRules
{
    public static bool IsKana(Rune r) => r.Value is >= 0x3040 and <= 0x30FF;

    public static string Letters(string s) =>
        string.Concat(s.EnumerateRunes().Where(r => Rune.IsLetter(r) || Rune.IsDigit(r))
            .Select(r => r.ToString()));

    /// Translate this group at all? (not credits, URLs, plain-ASCII logos on a Japanese page)
    public static bool ShouldTranslate(TextGroup g, string source)
    {
        if (g.Confidence < 0.2) return false;
        if (g.Text.EnumerateRunes().Count(Rune.IsLetter) < 2) return false;
        var lower = g.Text.ToLowerInvariant();
        if (lower.Contains("http") || lower.Contains("www.") || lower.Contains(".com") || lower.Contains('@')) return false;
        if (!source.StartsWith("en") && g.Text.All(c => c < 128)) return false;
        return true;
    }
}
