namespace CortEX.Services.Reader;

/// Two-page spread pairing (spec §3.3, ported exactly) and the page label (§6.3).
/// Page 0 (cover) is alone, wide pages are alone, other pages pair (1,2), (3,4)… restarting after a
/// wide page. Unloaded pages count as not wide.
public sealed class SpreadLayout(int total, bool spread, bool rtl, Func<int, bool> isWide)
{
    public int Total { get; } = total;
    public bool Spread { get; } = spread;
    public bool Rtl { get; } = rtl;

    public int Normalize(int index)
    {
        if (!Spread || index <= 0) return index;
        if (isWide(index)) return index;
        int pairStart = 1, i = 1;
        while (i <= index)
        {
            if (isWide(i)) { i += 1; pairStart = i; continue; }
            if (i == index) return pairStart;
            var next = i + 1;
            // fix: the iOS loop skipped past a pair whose second page is `index` and returned `index`
            // itself, so a jump to the second page of a pair shifted every following pair by one
            if (next == index && !isWide(next) && next < Total) return i;
            if (next <= index && !isWide(next)) { i = next + 1; pairStart = i; }
            else { i += 1; pairStart = i; }
        }
        return index;
    }

    /// (left, right) on screen. In RTL the higher page is on the left.
    public (int left, int? right) Pages(int index)
    {
        if (!Spread || index == 0 || isWide(index)) return (index, null);
        var norm = Normalize(index);
        var r = norm + 1;
        if (r >= Total || isWide(r)) return (norm, null);
        return Rtl ? (r, norm) : (norm, r);
    }

    /// The pages of the group containing `index`, lowest first.
    public (int first, int last) Group(int index)
    {
        var (l, r) = Pages(index);
        return r is int rr ? (Math.Min(l, rr), Math.Max(l, rr)) : (l, l);
    }

    public int? Next(int index)
    {
        var norm = Normalize(index);
        var advance = norm + (Pages(norm).right is null ? 1 : 2);
        return advance >= Total ? null : advance;
    }

    /// Start of the previous group. (iOS stepped back by the current group's size, which could skip
    /// a wide page; the group containing norm − 1 is always the previous one.)
    public int? Prev(int index)
    {
        var norm = Normalize(index);
        if (norm <= 0) return null;
        return Normalize(norm - 1);
    }

    public string Label(int page, bool horizontal)
    {
        if (!horizontal || !Spread || page == 0 || isWide(page)) return $"{page + 1} / {Total}";
        var (first, last) = Group(page);
        return first == last ? $"{first + 1} / {Total}" : $"{first + 1}-{last + 1} / {Total}";
    }
}
