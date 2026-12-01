using System.Text.RegularExpressions;

namespace CortEX.Services.Nhentai;

/// "Find Chinese Version": search nhentai for a Chinese (then English) upload of the same work by title.
public static partial class NhVersionFinder
{
    public static bool IsChinese(NhGallery g) =>
        g.LanguageNames.Any(n => n.ToLowerInvariant().Contains("chinese")) || g.TagIDs?.Contains(NhTagIds.Chinese) == true;

    public static string CleanTitle(string raw)
    {
        var s = SquareRx().Replace(raw, " ");
        s = ParenRx().Replace(s, " ");
        s = CurlyRx().Replace(s, " ");
        s = LenticularRx().Replace(s, " ");
        var bar = s.IndexOf('|');
        if (bar >= 0) s = s[..bar];
        s = s.Replace('"', ' ');
        return SpaceRx().Replace(s, " ").Trim();
    }

    public static List<string> Titles(NhGallery g)
    {
        var list = new List<string>();
        foreach (var t in new[] { g.Title.Pretty, g.Title.English, g.Title.Japanese })
        {
            if (t is null) continue;
            var c = CleanTitle(t);
            if (c.Length >= 3 && !list.Contains(c)) list.Add(c);
        }
        return list.Take(2).ToList();
    }

    /// (language, hits): "chinese" / "english" / "" when nothing was found.
    public static async Task<(string Language, List<NhGallery> Hits)> FindAsync(NhGallery g, CancellationToken ct)
    {
        var titles = Titles(g);
        var artist = g.TagsOfType("artist").FirstOrDefault()?.Name;
        foreach (var language in new[] { "chinese", "english" })
        {
            foreach (var title in titles)
            {
                var queries = new List<string>();
                if (artist is not null) queries.Add($"\"{title}\" artist:\"{artist}\" language:{language}");
                queries.Add($"\"{title}\" language:{language}");
                foreach (var q in queries)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var r = await NhentaiClient.SearchAsync(q, 1, null, ct);
                        // nhentai's search can ignore a quoted Japanese phrase and return unrelated works:
                        // keep only hits whose title shares a real chunk of text with the searched title.
                        var hits = r.Result.Where(x => x.Id != g.Id && LooksRelated(x, title)).ToList();
                        if (hits.Count > 0) return (language, hits);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e) { LogManager.Shared.Log("nhentai", $"version search failed: {e.Message}"); }
                }
            }
        }
        return ("", []);
    }

    /// True when one of the hit's cleaned titles shares a common substring of reasonable length with `title`.
    public static bool LooksRelated(NhGallery hit, string title)
    {
        var need = Math.Min(8, Math.Max(3, title.Length / 3));
        var t = title.ToLowerInvariant();
        foreach (var raw in new[] { hit.Title.Pretty, hit.Title.English, hit.Title.Japanese })
        {
            if (raw is null) continue;
            if (LongestCommonSubstring(CleanTitle(raw).ToLowerInvariant(), t) >= need) return true;
        }
        return false;
    }

    private static int LongestCommonSubstring(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        var best = 0;
        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
            {
                cur[j] = a[i - 1] == b[j - 1] ? prev[j - 1] + 1 : 0;
                if (cur[j] > best) best = cur[j];
            }
            (prev, cur) = (cur, prev);
            Array.Clear(cur);
        }
        return best;
    }

    [GeneratedRegex(@"\[[^\]]*\]")] private static partial Regex SquareRx();
    [GeneratedRegex(@"\([^)]*\)")] private static partial Regex ParenRx();
    [GeneratedRegex(@"\{[^}]*\}")] private static partial Regex CurlyRx();
    [GeneratedRegex(@"【[^】]*】")] private static partial Regex LenticularRx();
    [GeneratedRegex(@"\s+")] private static partial Regex SpaceRx();
}

/// Full-color detection (rainbow corner badge).
public static class FullColorTag
{
    public static bool NameMatches(string name)
    {
        var n = name.ToLowerInvariant();
        return n.Contains("full color") || n.Contains("full colour") || n.Contains("colorized") || n.Contains("colourised") || n.Contains("colorised");
    }

    public static bool IsFullColor(NhGallery g) =>
        g.Tags?.Any(t => NameMatches(t.Name)) == true || g.TagIDs?.Contains(NhTagIds.FullColor) == true;
}
