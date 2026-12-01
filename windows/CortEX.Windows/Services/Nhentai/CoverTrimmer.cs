namespace CortEX.Services.Nhentai;

/// Removes near-uniform border strips from covers (max 8 % per side). Works on a BGRA8 pixel buffer;
/// the analysis runs on a copy about 96 px wide. Returns the crop rectangle in source pixels, or null.
public static class CoverTrimmer
{
    public readonly record struct Crop(int X, int Y, int Width, int Height);

    public static Crop? Analyze(byte[] bgra, int width, int height, int stride)
    {
        if (width < 16 || height < 16) return null;
        var aw = Math.Min(96, width);
        var ah = Math.Max(8, (int)Math.Round(height * (aw / (double)width)));
        // nearest-neighbour luminance map (3R + 6G + B) / 10
        var lum = new int[aw * ah];
        for (var y = 0; y < ah; y++)
        {
            var sy = Math.Min(height - 1, (int)((y + 0.5) * height / ah));
            for (var x = 0; x < aw; x++)
            {
                var sx = Math.Min(width - 1, (int)((x + 0.5) * width / aw));
                var o = sy * stride + sx * 4;
                lum[y * aw + x] = (3 * bgra[o + 2] + 6 * bgra[o + 1] + bgra[o]) / 10;
            }
        }

        bool Uniform(IEnumerable<int> strip)
        {
            var v = strip.ToArray();
            if (v.Length == 0) return false;
            var sorted = (int[])v.Clone();
            Array.Sort(sorted);
            var median = sorted[sorted.Length / 2];
            var off = v.Count(p => Math.Abs(p - median) > 36);
            return off <= v.Length / 14;
        }
        IEnumerable<int> Row(int y, int x0, int x1) { for (var x = x0; x < x1; x++) yield return lum[y * aw + x]; }
        IEnumerable<int> Col(int x, int y0, int y1) { for (var y = y0; y < y1; y++) yield return lum[y * aw + x]; }

        var maxX = (int)(aw * 0.08);
        var maxY = (int)(ah * 0.08);
        int top = 0, bottom = 0, left = 0, right = 0;
        while (top < maxY && Uniform(Row(top, 0, aw))) top++;
        while (bottom < maxY && Uniform(Row(ah - 1 - bottom, 0, aw))) bottom++;
        while (left < maxX && Uniform(Col(left, top, ah - bottom))) left++;
        while (right < maxX && Uniform(Col(aw - 1 - right, top, ah - bottom))) right++;
        if (top + bottom + left + right == 0) return null;
        // one analysed pixel of extra crop per trimmed side
        if (top > 0) top++;
        if (bottom > 0) bottom++;
        if (left > 0) left++;
        if (right > 0) right++;
        var sx2 = width / (double)aw;
        var sy2 = height / (double)ah;
        var cx = (int)Math.Round(left * sx2);
        var cy = (int)Math.Round(top * sy2);
        var cw = width - cx - (int)Math.Round(right * sx2);
        var ch = height - cy - (int)Math.Round(bottom * sy2);
        if (cw <= width / 2 || ch <= height / 2) return null;
        return new Crop(cx, cy, cw, ch);
    }
}
