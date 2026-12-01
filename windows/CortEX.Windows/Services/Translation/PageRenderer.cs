using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Windows.Foundation;
using Windows.UI;

namespace CortEX.Services.Translation;

/// Finds the speech bubble around each text block and writes the translation inside it, wrapped to
/// the bubble's own shape at about the original character size. Only the original lines are erased,
/// in the bubble's / background's own colour, and a backing sits exactly behind the written text.
/// (Port of the iOS PageTranslationRenderer; drawing with Win2D.)
public static class PageRenderer
{
    // MARK: entry

    /// verticalCjk: the target is Chinese / Japanese, so vertical source blocks are written as real
    /// vertical text (upright characters, columns top-to-bottom, right-to-left).
    public static CanvasRenderTarget Render(CanvasBitmap page, IReadOnlyList<TextGroup> groups, bool verticalCjk, string targetLang)
    {
        var w = page.SizeInPixels.Width; var h = page.SizeInPixels.Height;
        var size = new Size(w, h);
        var full = page.GetPixelBytes();                 // BGRA, for the lettering colour
        var pixels = PagePixels.From(page);              // downscaled, for bubble detection
        var fonts = new Fonts(page.Device, targetLang);
        var target = new CanvasRenderTarget(page.Device, w, h, 96);
        using var ds = target.CreateDrawingSession();
        ds.Antialiasing = CanvasAntialiasing.Antialiased;
        ds.TextAntialiasing = CanvasTextAntialiasing.Grayscale;
        ds.DrawImage(page, 0, 0);

        // typical dialogue size on this page: much bigger text outside bubbles is sound effects
        var sizes = groups.Select(g => g.CharSize).OrderBy(s => s).ToList();
        var typical = sizes.Count == 0 ? 0 : sizes[sizes.Count / 2];
        var drawn = groups.Where(g => g.Translated.Length > 0).ToList();
        var shapes = drawn.Select(g => TextShapeFor(g, pixels, size)).ToList();
        // several texts in one bubble: each writes beside its own lines, not across the whole bubble
        var bubbles = shapes.Select(s => s.Bubble).ToList();
        for (var i = 0; i < drawn.Count; i++)
        {
            if (bubbles[i] is not Rect b) continue;
            var others = Enumerable.Range(0, drawn.Count)
                .Where(j => j != i && bubbles[j] is Rect bj && RectExt.OverlapRatio(bj, b) > 0.8).ToList();
            if (others.Count > 0) shapes[i] = OwnArea(drawn[i], shapes[i], others.Select(j => drawn[j].Box));
        }
        for (var i = 0; i < drawn.Count; i++)
            Draw(drawn[i], shapes[i], ds, size, full, w, h, pixels, typical, verticalCjk, fonts);
        return target;
    }

    // MARK: page pixels

    /// Downscaled BGRA copy of the page (bubble detection, background colours).
    public sealed class PagePixels
    {
        public int W, H;
        /// page pixels per buffer pixel
        public double Scale;
        public byte[] Px = [];

        public static PagePixels? From(CanvasBitmap page)
        {
            var pw = page.SizeInPixels.Width; var ph = page.SizeInPixels.Height;
            var s = Math.Max(1, Math.Max(pw, ph) / 1200.0);
            var w = Math.Max(1, (int)Math.Ceiling(pw / s)); var h = Math.Max(1, (int)Math.Ceiling(ph / s));
            try
            {
                using var rt = new CanvasRenderTarget(page.Device, w, h, 96);
                using (var ds = rt.CreateDrawingSession())
                {
                    ds.Clear(Microsoft.UI.Colors.White);
                    ds.DrawImage(page, new Rect(0, 0, w, h), new Rect(0, 0, pw, ph), 1, CanvasImageInterpolation.Linear);
                }
                return new PagePixels { W = w, H = h, Scale = s, Px = rt.GetPixelBytes() };
            }
            catch { return null; }
        }

        public int Lum(int x, int y)
        {
            var i = (y * W + x) * 4; // B G R A
            return (Px[i + 2] * 3 + Px[i + 1] * 6 + Px[i]) / 10;
        }

        /// Median colour of a thin ring just outside r (page coordinates)
        public Color? RingColor(Rect r)
        {
            int x0 = Math.Max(0, (int)(r.X / Scale) - 1), x1 = Math.Min(W - 1, (int)(r.MaxX() / Scale) + 1);
            int y0 = Math.Max(0, (int)(r.Y / Scale) - 1), y1 = Math.Min(H - 1, (int)(r.MaxY() / Scale) + 1);
            if (x0 >= x1 || y0 >= y1) return null;
            var rs = new List<int>(); var gs = new List<int>(); var bs = new List<int>();
            void Add(int x, int y) { var i = (y * W + x) * 4; bs.Add(Px[i]); gs.Add(Px[i + 1]); rs.Add(Px[i + 2]); }
            for (var x = x0; x <= x1; x++) { Add(x, y0); Add(x, y1); }
            for (var y = y0 + 1; y < y1; y++) { Add(x0, y); Add(x1, y); }
            rs.Sort(); gs.Sort(); bs.Sort();
            var m = rs.Count / 2;
            return Color.FromArgb(255, (byte)rs[m], (byte)gs[m], (byte)bs[m]);
        }
    }

    // MARK: text area

    /// Where a translation may be written: the inside of its speech bubble (following the bubble's
    /// outline, with a margin), or a plain rectangle around the original text when it isn't in a bubble.
    public sealed class TextShape
    {
        public Rect Rect;
        /// the bubble's inside, null when the text isn't in a closed bubble
        public Rect? Bubble;
        public Color Paper, Backing, Ink;
        public double S = 1;
        public int Ox, Oy;
        public int[] RowL = [], RowR = [], ColT = [], ColB = [];
        public int[] InsideL = [], InsideR = [];
        /// only the text's own part of its bubble (see OwnArea)
        public bool Own;

        public TextShape Copy() => (TextShape)MemberwiseClone();

        /// Horizontal room for a line between y0 and y1
        public (double, double)? HSpan(double y0, double y1)
        {
            if (y0 < Rect.Y - 0.5 || y1 > Rect.MaxY() + 0.5) return null;
            if (RowL.Length == 0) return (Rect.X, Rect.MaxX());
            if (Span(RowL, RowR, y0 / S - Oy, y1 / S - Oy) is not var (a, b)) return null;
            return ((a + Ox) * S, (b + Ox + 1) * S);
        }

        /// Vertical room for a column between x0 and x1
        public (double, double)? VSpan(double x0, double x1)
        {
            if (x0 < Rect.X - 0.5 || x1 > Rect.MaxX() + 0.5) return null;
            if (ColT.Length == 0) return (Rect.Y, Rect.MaxY());
            if (Span(ColT, ColB, x0 / S - Ox, x1 / S - Ox) is not var (a, b)) return null;
            return ((a + Oy) * S, (b + Oy + 1) * S);
        }

        private static (int, int)? Span(int[] lo, int[] hi, double a, double b)
        {
            var i0 = Math.Max(0, (int)Math.Floor(a));
            var i1 = Math.Min(lo.Length - 1, Math.Max(i0, (int)Math.Ceiling(b) - 1));
            if (i0 >= lo.Length || i0 > i1) return null;
            int l = int.MinValue, h = int.MaxValue;
            for (var i = i0; i <= i1; i++)
            {
                if (lo[i] < 0) return null;
                l = Math.Max(l, lo[i]); h = Math.Min(h, hi[i]);
            }
            return l <= h ? (l, h) : null;
        }
    }

    private static double Luminance(Color c) => (c.R * 0.3 + c.G * 0.6 + c.B * 0.1) / 255.0;

    /// Plain area: the original block (widened for narrow vertical blocks), white backing on light
    /// backgrounds, black on dark ones.
    private static TextShape PlainShape(TextGroup g, PagePixels? pixels, Size page)
    {
        var r = g.Box.Inset(-g.CharSize * 0.3, -g.CharSize * 0.2);
        if (g.IsVertical)
        {
            var w = Math.Max(r.Width, Math.Min(r.Height * 0.7, page.Width * 0.3));
            r = new Rect(r.MidX() - w / 2, r.Y, w, r.Height);
        }
        var clipped = r.Isect(new Rect(0, 0, page.Width, page.Height));
        if (!clipped.IsEmpty && clipped.Width > 1 && clipped.Height > 1) r = clipped;
        var bg = pixels?.RingColor(g.Box.Inset(-g.CharSize * 0.3, -g.CharSize * 0.3)) ?? Microsoft.UI.Colors.White;
        var dark = Luminance(bg) < 0.43;
        return new TextShape
        {
            Rect = r, Bubble = null, Paper = bg,
            Backing = dark ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White,
            Ink = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black,
        };
    }

    /// The text's own lines with a little room around them, inside its bubble, as a plain rectangle,
    /// stepping out of the way of the other texts in the same bubble (others = their boxes).
    public static TextShape OwnArea(TextGroup g, TextShape shape, IEnumerable<Rect> others)
    {
        var r = g.Box.Inset(-g.CharSize * 0.3, -g.CharSize * 0.3).Isect(shape.Bubble ?? shape.Rect);
        if (r.IsEmpty || r.Width < 1 || r.Height < 1) r = g.Box;
        var gap = g.CharSize * 0.15;
        foreach (var o in others)
        {
            if (r.Isect(o).Area() <= 0) continue;
            // this text is the small one inside the other's box: it keeps its own box
            if (g.Box.Area() < o.Area() && g.Box.Isect(o).Area() >= 0.3 * g.Box.Area()) continue;
            var cuts = new[]
            {
                RectExt.Make(r.X, r.Y, o.X - gap - r.X, r.Height),
                RectExt.Make(o.MaxX() + gap, r.Y, r.MaxX() - o.MaxX() - gap, r.Height),
                RectExt.Make(r.X, r.Y, r.Width, o.Y - gap - r.Y),
                RectExt.Make(r.X, o.MaxY() + gap, r.Width, r.MaxY() - o.MaxY() - gap),
            }.Where(c => !c.IsEmpty && c.Width >= g.CharSize && c.Height >= g.CharSize).ToList();
            if (cuts.Count > 0) r = cuts.MaxBy(c => c.Area());
        }
        var s = shape.Copy();
        s.Rect = r;
        s.RowL = []; s.RowR = []; s.ColT = []; s.ColB = [];
        s.Own = true;
        return s;
    }

    /// Flood-fills the light paper around the text. A fill that stays enclosed is a speech bubble.
    public static TextShape TextShapeFor(TextGroup g, PagePixels? p, Size page)
    {
        var fallback = PlainShape(g, p, page);
        if (p is null) return fallback;
        var s = p.Scale;
        int gx0 = Math.Max(0, (int)(g.Box.X / s)), gy0 = Math.Max(0, (int)(g.Box.Y / s));
        int gx1 = Math.Min(p.W, (int)Math.Ceiling(g.Box.MaxX() / s)), gy1 = Math.Min(p.H, (int)Math.Ceiling(g.Box.MaxY() / s));
        if (gx1 - gx0 < 2 || gy1 - gy0 < 2) return fallback;
        var grow = (int)(Math.Max(gx1 - gx0, gy1 - gy0) * 1.3) + 6;
        int x0 = Math.Max(0, gx0 - grow), y0 = Math.Max(0, gy0 - grow);
        int x1 = Math.Min(p.W, gx1 + grow), y1 = Math.Min(p.H, gy1 + grow);
        int bw = x1 - x0, bh = y1 - y0;

        // paper level = the bright pixels between the characters
        var lums = new List<int>((gx1 - gx0) * (gy1 - gy0));
        for (var y = gy0; y < gy1; y++) for (var x = gx0; x < gx1; x++) lums.Add(p.Lum(x, y));
        lums.Sort();
        var paperLum = lums[lums.Count * 9 / 10];
        if (paperLum < 150) return fallback;
        var threshold = Math.Max(120, paperLum - 55);

        // the original lines count as paper (their dark glyphs would block the fill)
        var inText = new bool[bw * bh];
        foreach (var r in g.LineRects)
        {
            int rx0 = Math.Max(0, (int)(r.X / s) - x0 - 1), rx1 = Math.Min(bw, (int)Math.Ceiling(r.MaxX() / s) - x0 + 1);
            int ry0 = Math.Max(0, (int)(r.Y / s) - y0 - 1), ry1 = Math.Min(bh, (int)Math.Ceiling(r.MaxY() / s) - y0 + 1);
            if (rx0 >= rx1 || ry0 >= ry1) continue;
            for (var y = ry0; y < ry1; y++) for (var x = rx0; x < rx1; x++) inText[y * bw + x] = true;
        }
        var bright = new bool[bw * bh];
        for (var y = 0; y < bh; y++) for (var x = 0; x < bw; x++) bright[y * bw + x] = p.Lum(x + x0, y + y0) >= threshold;
        // paper needs paper on all four sides, which closes small breaks in thin bubble outlines
        bool IsOpen(int i)
        {
            if (inText[i]) return true;
            if (!bright[i]) return false;
            int x = i % bw, y = i / bw;
            return (x == 0 || bright[i - 1]) && (x == bw - 1 || bright[i + 1])
                && (y == 0 || bright[i - bw]) && (y == bh - 1 || bright[i + bw]);
        }

        var seen = new bool[bw * bh];
        var queue = new List<int>();
        for (var y = gy0 - y0; y < gy1 - y0; y++)
            for (var x = gx0 - x0; x < gx1 - x0; x++)
            {
                var i = y * bw + x;
                if (IsOpen(i)) { seen[i] = true; queue.Add(i); }
            }
        var head = 0;
        long sr = 0, sg = 0, sb = 0, sn = 0;
        void Visit(int n) { if (!seen[n] && IsOpen(n)) { seen[n] = true; queue.Add(n); } }
        while (head < queue.Count)
        {
            var i = queue[head++];
            int x = i % bw, y = i / bw;
            // reached the search limit: open background, not a closed bubble. The page's own edge
            // counts as a border (bubbles cut off by the page).
            bool atLeft = x == 0, atRight = x == bw - 1, atTop = y == 0, atBottom = y == bh - 1;
            if ((atLeft && x0 > 0) || (atTop && y0 > 0) || (atRight && x1 < p.W) || (atBottom && y1 < p.H)) return fallback;
            if (!inText[i])
            {
                var k = ((y + y0) * p.W + x + x0) * 4;
                sb += p.Px[k]; sg += p.Px[k + 1]; sr += p.Px[k + 2]; sn++;
            }
            if (!atLeft) Visit(i - 1);
            if (!atRight) Visit(i + 1);
            if (!atTop) Visit(i - bw);
            if (!atBottom) Visit(i + bw);
        }

        var rawL = Enumerable.Repeat(-1, bh).ToArray(); var rawR = Enumerable.Repeat(-1, bh).ToArray();
        var rawT = Enumerable.Repeat(-1, bw).ToArray(); var rawB = Enumerable.Repeat(-1, bw).ToArray();
        foreach (var i in queue)
        {
            int x = i % bw, y = i / bw;
            if (rawL[y] < 0 || x < rawL[y]) rawL[y] = x;
            if (x > rawR[y]) rawR[y] = x;
            if (rawT[x] < 0 || y < rawT[x]) rawT[x] = y;
            if (y > rawB[x]) rawB[x] = y;
        }
        int top = Array.FindIndex(rawL, v => v >= 0), bottom = Array.FindLastIndex(rawL, v => v >= 0);
        int left = Array.FindIndex(rawT, v => v >= 0), right = Array.FindLastIndex(rawT, v => v >= 0);
        if (top < 0 || left < 0) return fallback;
        var bubble = new Rect((left + x0) * s, (top + y0) * s, (right - left + 1) * s, (bottom - top + 1) * s);

        // keep the text off the outline: shrink the inside by a margin, following its curve
        var m = Math.Max(1, (int)Math.Round(Math.Min(right - left, bottom - top) * 0.07));
        (int[], int[]) Erode(int[] lo, int[] hi)
        {
            var l = Enumerable.Repeat(-1, lo.Length).ToArray(); var hh = Enumerable.Repeat(-1, lo.Length).ToArray();
            for (var i = 0; i < lo.Length; i++)
            {
                if (i - m < 0 || i + m >= lo.Length) continue;
                int a = int.MinValue, b = int.MaxValue; var ok = true;
                for (var j = i - m; j <= i + m; j++)
                {
                    if (lo[j] < 0) { ok = false; break; }
                    a = Math.Max(a, lo[j]); b = Math.Min(b, hi[j]);
                }
                if (ok && a + m <= b - m) { l[i] = a + m; hh[i] = b - m; }
            }
            return (l, hh);
        }
        var (rowL, rowR) = Erode(rawL, rawR);
        var (colT, colB) = Erode(rawT, rawB);
        int r0 = Array.FindIndex(rowL, v => v >= 0), r1 = Array.FindLastIndex(rowL, v => v >= 0);
        int c0 = Array.FindIndex(colT, v => v >= 0), c1 = Array.FindLastIndex(colT, v => v >= 0);
        if (r0 < 0 || c0 < 0) return fallback;
        var usable = new Rect((c0 + x0) * s, (r0 + y0) * s, (c1 - c0 + 1) * s, (r1 - r0 + 1) * s);
        if (usable.Width < g.CharSize || usable.Height < g.CharSize) return fallback;

        var paper = sn > 0
            ? Color.FromArgb(255, (byte)(sr / sn), (byte)(sg / sn), (byte)(sb / sn))
            : Microsoft.UI.Colors.White;
        return new TextShape
        {
            Rect = usable, Bubble = bubble, Paper = paper, Backing = paper, Ink = Microsoft.UI.Colors.Black,
            S = s, Ox = x0, Oy = y0, RowL = rowL, RowR = rowR, ColT = colT, ColB = colB,
            InsideL = rawL, InsideR = rawR,
        };
    }

    // MARK: drawing

    /// Sound effects drawn on the art (not in a bubble): big lettering, or a few kana only. Left as they are.
    private static bool IsSoundEffect(TextGroup g, double typicalSize)
    {
        // trailing-off dots: a voice ("ヘルタぁ…", "あっ…") in a bubble too faint to detect
        if (g.Text.Any(c => c is '…' or '⋯' or '‥')) return false;
        var letters = g.Text.EnumerateRunes().Where(r => !System.Text.Rune.IsPunctuation(r) && !System.Text.Rune.IsSymbol(r) && !System.Text.Rune.IsWhiteSpace(r)).ToList();
        // sound effects are kana; big lettering with kanji is shouted dialogue ("ヘルタ！出すよ!!")
        var kanaOnly = letters.All(TextRules.IsKana);
        if (typicalSize > 0 && g.CharSize > typicalSize * 1.6) return kanaOnly;
        if (letters.Count > 4) return false;
        return kanaOnly;
    }

    /// The original lettering's colour: the average of the darkest pixels inside its lines.
    private static Color? InkColor(TextGroup g, byte[] full, int pw, int ph)
    {
        var lums = new List<int>(); var rs = new List<int>(); var gs = new List<int>(); var bs = new List<int>();
        foreach (var rect in g.LineRects)
        {
            int x0 = Math.Max(0, (int)Math.Floor(rect.X)), y0 = Math.Max(0, (int)Math.Floor(rect.Y));
            int x1 = Math.Min(pw, (int)Math.Ceiling(rect.MaxX())), y1 = Math.Min(ph, (int)Math.Ceiling(rect.MaxY()));
            int w = x1 - x0, h = y1 - y0;
            if (w < 2 || h < 2) continue;
            var step = Math.Max(1, w * h / 40_000);
            for (var i = 0; i < w * h; i += step)
            {
                int x = x0 + i % w, y = y0 + i / w;
                var k = (y * pw + x) * 4;
                int b = full[k], gg = full[k + 1], r = full[k + 2];
                lums.Add((r * 3 + gg * 6 + b) / 10); rs.Add(r); gs.Add(gg); bs.Add(b);
            }
        }
        if (lums.Count < 20) return null;
        var cut = lums.OrderBy(v => v).ElementAt(lums.Count / 10);
        long sr = 0, sg = 0, sb = 0, n = 0;
        for (var i = 0; i < lums.Count; i++)
            if (lums[i] <= cut) { sr += rs[i]; sg += gs[i]; sb += bs[i]; n++; }
        if (n == 0) return null;
        return Color.FromArgb(255, (byte)(sr / n), (byte)(sg / n), (byte)(sb / n));
    }

    private static void Draw(TextGroup g, TextShape shape, CanvasDrawingSession ds, Size page, byte[] full, uint pw, uint ph,
                             PagePixels? pixels, double typicalSize, bool cjkTarget, Fonts fonts)
    {
        shape = shape.Copy();
        // a few bare kana on a "bubble" that isn't white (skin, clothes): a sound effect drawn on the art
        var paperMin = Math.Min(shape.Paper.R, Math.Min(shape.Paper.G, shape.Paper.B)) / 255.0;
        var bareKana = IsSoundEffect(g, 0) && !g.Text.Any(c => "…⋯‥！？!?～~".Contains(c));
        if ((shape.Bubble is null && IsSoundEffect(g, typicalSize)) || (bareKana && paperMin < 0.9))
        {
            LogManager.Shared.Log("Translation", $"left as sound effect: {g.Text}");
            return;
        }
        // write in the original lettering's colour (pink, orange…) when it stands out from the backing
        if (InkColor(g, full, (int)pw, (int)ph) is Color ink && Math.Abs(Luminance(ink) - Luminance(shape.Backing)) >= 0.3)
            shape.Ink = ink;
        var pad = Math.Max(1.5, g.CharSize * 0.18);
        // outside a bubble, no bigger than the page's dialogue
        var sizeCap = shape.Bubble is null && typicalSize > 0 ? typicalSize * 1.1 : double.MaxValue;

        // 1. erase the original lines only, in the local paper / background colour
        using (shape.Bubble is Rect clip ? ds.CreateLayer(1f, clip) : null)
        {
            foreach (var r in g.LineRects)
            {
                var patch = r.Inset(-pad, -pad);
                var color = pixels?.RingColor(patch) ?? shape.Paper;
                if (shape.Bubble is not null && Luminance(color) < Luminance(shape.Paper) - 0.16) color = shape.Paper;
                var radius = (float)(Math.Min(patch.Width, patch.Height) * 0.3);
                ds.FillRoundedRectangle(patch, radius, radius, color);
            }
        }

        // 2. the translation. An odd-shaped "bubble" (a see-through caption box, art showing through)
        //    can leave less room than the original lines had: then it goes over the original lines
        //    instead, where it fits bigger.
        var alt = shape.Bubble is not null && !shape.Own ? OwnArea(g, shape, []) : null;
        if (cjkTarget && g.IsVertical)
        {
            var best = LayoutColumns(g, shape, page, sizeCap, fonts);
            if (alt is not null && LayoutColumns(g, alt, page, sizeCap, fonts) is { } b && b.Font > (best?.Font ?? 0) * 1.15) best = b;
            if (best is not null) PaintColumns(best, shape, ds, fonts);
        }
        else
        {
            var best = LayoutLines(g, shape, page, cjkTarget, sizeCap, fonts);
            if (alt is not null && LayoutLines(g, alt, page, cjkTarget, sizeCap, fonts) is { } b && b.Font > (best?.Font ?? 0) * 1.15) best = b;
            if (best is not null) PaintLines(best, shape, ds, page, fonts);
        }
    }

    // MARK: fonts

    /// Text measuring with the target language's UI font (YaHei for Simplified Chinese, etc.).
    public sealed class Fonts(CanvasDevice device, string lang)
    {
        public readonly string Family = lang switch
        {
            var l when l.StartsWith("zh-Hant") => "Microsoft JhengHei UI",
            var l when l.StartsWith("zh") => "Microsoft YaHei UI",
            var l when l.StartsWith("ja") => "Yu Gothic UI",
            var l when l.StartsWith("ko") => "Malgun Gothic",
            _ => "Segoe UI",
        };
        private readonly Dictionary<(string, int), Size> _cache = [];

        public CanvasTextFormat Format(double size) => new()
        {
            FontFamily = Family, FontSize = (float)size, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            WordWrapping = CanvasWordWrapping.NoWrap,
        };

        public Size Measure(string text, double size)
        {
            var key = (text, (int)Math.Round(size * 4));
            if (_cache.TryGetValue(key, out var v)) return v;
            using var f = Format(size);
            using var layout = new CanvasTextLayout(device, text, f, float.MaxValue, float.MaxValue);
            var b = layout.LayoutBounds;
            var r = new Size(b.Width, b.Height);
            _cache[key] = r;
            return r;
        }

        public double LineHeight(double size) => Measure("国Ag", size).Height;
    }

    // MARK: horizontal lines

    /// Wrapping units: words, or single characters for Chinese / Japanese (Latin words and closing
    /// punctuation stay attached).
    private static List<string> Tokens(string text, bool cjk)
    {
        if (!cjk) return text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).ToList();
        var noLineStart = "，、。！？：；」』）】》…⋯ー～,.!?):;";
        var output = new List<string>();
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            var latin = ch < 128 && char.IsLetterOrDigit(ch);
            if (output.Count > 0 && (noLineStart.Contains(ch) ||
                (latin && output[^1][^1] < 128 && char.IsLetterOrDigit(output[^1][^1]))))
                output[^1] += ch;
            else
                output.Add(ch.ToString());
        }
        return output;
    }

    public sealed record PlacedLine(string Text, double X, double Y, double Width);
    public sealed record LineLayout(List<PlacedLine> Lines, double Font, double Lh);

    /// Greedy wrap starting at top, each line as wide as the bubble allows at its height.
    /// strict: every line inside the shape, no word split, at most maxLines.
    private static List<PlacedLine>? Place(List<string> toks, double[] widths, double space, string joiner, double lh,
                                           double top, int maxLines, TextShape shape, bool strict)
    {
        var lines = new List<PlacedLine>();
        double y = top; var i = 0;
        while (i < toks.Count)
        {
            if (lines.Count >= maxLines) return null;
            (double, double)? loose = strict ? null : (shape.Rect.X, shape.Rect.MaxX());
            if ((shape.HSpan(y, y + lh) ?? loose) is not var (s0, s1)) return null;
            var room = s1 - s0;
            var first = i;
            double used = 0;
            while (i < toks.Count)
            {
                var add = i == first ? widths[i] : used + space + widths[i];
                if (add > room) break;
                used = add; i++;
            }
            if (i == first)
            {
                if (strict) return null;
                used = widths[i]; i++;
            }
            lines.Add(new PlacedLine(string.Join(joiner, toks.GetRange(first, i - first)), (s0 + s1) / 2 - used / 2, y, used));
            y += lh;
        }
        return lines;
    }

    /// Horizontal lines, centred in the bubble, at the largest size (up to about the original
    /// character size) that fits inside it.
    private static LineLayout? LayoutLines(TextGroup g, TextShape shape, Size page, bool cjk, double sizeCap, Fonts fonts)
    {
        var toks = Tokens(g.Translated, cjk);
        if (toks.Count == 0) return null;
        var joiner = cjk ? "" : " ";
        var area = shape.Rect;

        LineLayout? Attempt(double size, bool strict)
        {
            var widths = toks.Select(t => fonts.Measure(t, size).Width).ToArray();
            var space = joiner.Length == 0 ? 0 : fonts.Measure("a a", size).Width - fonts.Measure("aa", size).Width;
            var lh = Math.Ceiling(fonts.LineHeight(size) * 0.95);
            List<PlacedLine>? Run(double top, int maxLines, bool st) => Place(toks, widths, space, joiner, lh, top, maxLines, shape, st);
            if (strict)
            {
                var maxLines = Math.Max(1, (int)(area.Height / lh));
                for (var n = 1; n <= maxLines; n++)
                {
                    if (Run(area.MidY() - n * lh / 2, n, true) is not { } lines) continue;
                    if (lines.Count < n && Run(area.MidY() - lines.Count * lh / 2, lines.Count, true) is { } tighter)
                        return new LineLayout(tighter, size, lh);
                    return new LineLayout(lines, size, lh);
                }
                return null;
            }
            // doesn't fit even at the smallest size: centred on the bubble, running past it if it must
            var count = Run(area.Y, int.MaxValue, false)?.Count ?? 1;
            var t0 = area.MidY() - count * lh / 2;
            t0 = Math.Max(0, Math.Min(t0, page.Height - count * lh));
            return Run(t0, int.MaxValue, false) is { } ls ? new LineLayout(ls, size, lh) : null;
        }

        var floor = Math.Max(8, page.Width / 110);
        var hi = Math.Max(floor, Math.Min(Math.Min(g.CharSize * 1.05, page.Width / 16), sizeCap));
        var best = Attempt(hi, true);
        if (best is null)
        {
            if (Attempt(floor, true) is { } ok)
            {
                double lo = floor, topSize = hi;
                for (var k = 0; k < 7; k++)
                {
                    var mid = (lo + topSize) / 2;
                    if (Attempt(mid, true) is { } r) { ok = r; lo = mid; } else topSize = mid;
                }
                best = ok;
            }
            else best = Attempt(floor, false);
        }
        return best;
    }

    private static void PaintLines(LineLayout layout, TextShape shape, CanvasDrawingSession ds, Size page, Fonts fonts)
    {
        using var format = fonts.Format(layout.Font);
        var textHeight = fonts.LineHeight(layout.Font);
        var drawn = new List<(string, double, double, double)>();
        foreach (var l in layout.Lines)
        {
            var w = fonts.Measure(l.Text, layout.Font).Width;
            var x = l.X + l.Width / 2 - w / 2;
            x = Math.Max(0, Math.Min(x, page.Width - w));
            drawn.Add((l.Text, x, l.Y, w));
        }
        // backing exactly the size of the written text (inside a bubble it's the bubble's own colour)
        foreach (var (_, x, y, w) in drawn) ds.FillRectangle(new Rect(x, y, w, textHeight), shape.Backing);
        foreach (var (text, x, y, _) in drawn) ds.DrawText(text, (float)x, (float)y, shape.Ink, format);
    }

    // MARK: vertical columns

    /// Vertical presentation forms for punctuation in vertical CJK text
    private static readonly Dictionary<char, char> VerticalForms = new()
    {
        ['，'] = '︐', ['、'] = '︑', ['。'] = '︒', ['：'] = '︓', ['；'] = '︔', ['！'] = '︕', ['？'] = '︖',
        ['「'] = '﹁', ['」'] = '﹂', ['『'] = '﹃', ['』'] = '﹄', ['（'] = '︵', ['）'] = '︶', ['('] = '︵', [')'] = '︶',
        ['【'] = '︻', ['】'] = '︼', ['《'] = '︽', ['》'] = '︾', ['〈'] = '︿', ['〉'] = '﹀',
        ['…'] = '︙', ['⋯'] = '︙', ['—'] = '︱', ['–'] = '︲', ['ー'] = '丨', ['~'] = '≀', ['～'] = '≀',
    };

    public sealed record PlacedColumn(double X, double Top, char[] Chars);
    public sealed record ColumnLayout(double Font, List<PlacedColumn> Cols);

    /// Chinese / Japanese translation written vertically like the original: upright characters,
    /// columns top-to-bottom, first column on the right, each column as tall as the bubble allows.
    private static ColumnLayout? LayoutColumns(TextGroup g, TextShape shape, Size page, double sizeCap, Fonts fonts)
    {
        var chars = g.Translated.Where(c => !char.IsWhiteSpace(c)).ToArray();
        if (chars.Length == 0) return null;
        var area = shape.Rect;

        List<PlacedColumn>? PlaceColumns(double f, double right, int maxCols, bool strict)
        {
            double colW = f * 1.12, step = f * 1.06;
            // a column slot squeezed by a notch in the outline stays empty rather than holding a
            // character or two (which reads as random characters next to the full columns)
            var minPer = Math.Max(2, (int)(area.Height / step * 0.4));
            var cols = new List<PlacedColumn>();
            int i = 0, slot = 0;
            while (i < chars.Length)
            {
                if (slot >= maxCols) return null;
                double x1 = right - slot * colW, x0 = x1 - colW;
                slot++;
                (double, double)? loose = strict ? null : (area.Y, area.MaxY());
                if ((shape.VSpan(x0, x1) ?? loose) is not var (s0, s1)) return null;
                var per = (int)((s1 - s0) / step);
                if (strict && per < minPer && chars.Length - i > per) continue;
                var take = Math.Min(Math.Max(1, per), chars.Length - i);
                var top = s0;
                if (cols.Count == 0 && take == chars.Length) top = (s0 + s1) / 2 - take * step / 2; // one short column: centred
                cols.Add(new PlacedColumn(x0, top, chars[i..(i + take)]));
                i += take;
            }
            return cols;
        }

        List<PlacedColumn>? Attempt(double f, bool strict)
        {
            var colW = f * 1.12;
            if (strict)
            {
                var maxCols = Math.Max(1, (int)(area.Width / colW));
                for (var n = 1; n <= maxCols; n++)
                {
                    if (PlaceColumns(f, area.MidX() + n * colW / 2, n, true) is not { } cols) continue;
                    if (cols.Count < n && PlaceColumns(f, area.MidX() + cols.Count * colW / 2, cols.Count, true) is { } tighter)
                        return tighter;
                    return cols;
                }
                return null;
            }
            var count = PlaceColumns(f, area.MaxX(), int.MaxValue, false)?.Count ?? 1;
            var right = area.MidX() + count * colW / 2;
            right = Math.Min(page.Width, Math.Max(count * colW, right));
            return PlaceColumns(f, right, int.MaxValue, false);
        }

        var floor = Math.Max(8, page.Width / 110);
        var hi = Math.Max(floor, Math.Min(Math.Min(g.CharSize * 0.98, page.Width / 16), sizeCap));
        var font = hi;
        var best = Attempt(hi, true);
        if (best is null)
        {
            if (Attempt(floor, true) is { } ok)
            {
                double lo = floor, topSize = hi;
                for (var k = 0; k < 7; k++)
                {
                    var mid = (lo + topSize) / 2;
                    if (Attempt(mid, true) is { } r) { ok = r; lo = mid; } else topSize = mid;
                }
                best = ok; font = lo;
            }
            else { best = Attempt(floor, false); font = floor; }
        }
        return best is null ? null : new ColumnLayout(font, best);
    }

    private static void PaintColumns(ColumnLayout layout, TextShape shape, CanvasDrawingSession ds, Fonts fonts)
    {
        var font = layout.Font;
        double colW = font * 1.12, step = font * 1.06;
        // backing exactly the size of each written column
        foreach (var c in layout.Cols)
            ds.FillRectangle(new Rect(c.X + (colW - font) / 2, c.Top, font, c.Chars.Length * step), shape.Backing);
        using var format = fonts.Format(font);
        foreach (var c in layout.Cols)
            for (var r = 0; r < c.Chars.Length; r++)
            {
                var ch = c.Chars[r];
                var glyph = (VerticalForms.TryGetValue(ch, out var v) ? v : ch).ToString();
                var size = fonts.Measure(glyph, font);
                double cx = c.X + colW / 2, cy = c.Top + r * step + step / 2;
                ds.DrawText(glyph, (float)(cx - size.Width / 2), (float)(cy - size.Height / 2), shape.Ink, format);
            }
    }
}
