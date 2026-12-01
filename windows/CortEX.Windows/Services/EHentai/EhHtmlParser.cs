using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CortEX.Services.EHentai;

/// E-H HTML parsing (iOS HTMLParser). Regexes are the iOS ones verbatim, compiled with Singleline
/// (dot matches newline), case-sensitive, cached per pattern. Pure functions, safe on any thread.
public static class EhHtmlParser
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new();

    private static Regex R(string pattern) =>
        Cache.GetOrAdd(pattern, p => new Regex(p, RegexOptions.Singleline | RegexOptions.CultureInvariant));

    /// Groups of the first match (index 0 = whole match; unmatched group → ""), or null.
    public static string[]? FirstMatch(string s, string pattern)
    {
        var m = R(pattern).Match(s);
        if (!m.Success) return null;
        var g = new string[m.Groups.Count];
        for (var i = 0; i < g.Length; i++) g[i] = m.Groups[i].Success ? m.Groups[i].Value : "";
        return g;
    }

    /// Whole-match strings of every match.
    public static List<string> MatchAll(string s, string pattern) =>
        R(pattern).Matches(s).Select(m => m.Value).ToList();

    private static string? Group1(string s, string pattern) => FirstMatch(s, pattern) is { Length: > 1 } g ? g[1] : null;

    // MARK: list

    public static List<EhGallery> ParseGalleryList(string html)
    {
        var result = new List<EhGallery>();
        foreach (var row in MatchAll(html, @"<tr[^>]*>[\s\S]*?</tr>"))
            if (ParseGalleryRow(row) is { } g) result.Add(g);
        if (result.Count == 0)
            foreach (var block in MatchAll(html, @"<div class=""gl1t""[\s\S]*?(?=<div class=""gl1t""|$)"))
                if (ParseGalleryThumb(block) is { } g) result.Add(g);
        return result;
    }

    private static string? ParseTitle(string html)
    {
        var raw = Group1(html, @"class=""glink""[^>]*>([^<]+)<");
        if (raw is null) return null;
        var t = raw.Trim();
        return t.Length > 0 ? t : raw;
    }

    public static EhGallery? ParseGalleryRow(string row)
    {
        var id = FirstMatch(row, @"href=""https?://[^/]+/g/(\d+)/([a-f0-9]+)/");
        if (id is null || !long.TryParse(id[1], out var gid)) return null;
        var title = ParseTitle(row);
        var pages = Group1(row, @"(\d+)\s*page");
        var tags = new List<string>();
        foreach (var m in MatchAll(row, @"title=""([^""]+)""[^>]*class=""gt[l]?""")
                     .Concat(MatchAll(row, @"class=""gt[l]?""[^>]*title=""([^""]+)""")))
            if (Group1(m, @"title=""([^""]+)""") is { } t) tags.Add(t);
        return new EhGallery
        {
            Gid = gid,
            Token = id[2],
            Title = DecodeHtmlEntities(string.IsNullOrEmpty(title) ? "Unknown" : title),
            CoverURL = ExtractCoverURL(row),
            Category = ExtractCategory(row)?.Raw,
            Rating = ExtractRating(row),
            PageCount = pages is not null && int.TryParse(pages, out var pc) ? pc : 0,
            PostedDate = Group1(row, @"(\d{4}-\d{2}-\d{2}\s*\d{2}:\d{2})") ?? "",
            Uploader = Group1(row, @"href=""[^""]*uploader[^""]*""[^>]*>([^<]+)<"),
            Tags = tags,
        };
    }

    public static EhGallery? ParseGalleryThumb(string block)
    {
        var id = FirstMatch(block, @"href=""https?://[^/]+/g/(\d+)/([a-f0-9]+)/");
        if (id is null || !long.TryParse(id[1], out var gid)) return null;
        var title = Group1(block, @"class=""glink""[^>]*>([^<]+)<")?.Trim();
        return new EhGallery
        {
            Gid = gid,
            Token = id[2],
            Title = DecodeHtmlEntities(string.IsNullOrEmpty(title) ? "Unknown" : title),
            CoverURL = ExtractCoverURL(block),
            Category = ExtractCategory(block)?.Raw,
        };
    }

    // MARK: detail

    private static string? InfoValue(string html, string label)
    {
        var v = Group1(html, $@"class=""gdt1""[^>]*>{label}:?</td>\s*<td[^>]*class=""gdt2""[^>]*>([\s\S]*?)</td>");
        return v is null ? null : DecodeHtmlEntities(StripHtml(v)).Trim();
    }

    public static EhGalleryDetail ParseGalleryDetail(string html, EhGallery gallery)
    {
        var enTitle = Group1(html, @"<h1 id=""gn"">([^<]+)</h1>");
        var jpTitle = Group1(html, @"<h1 id=""gj"">([^<]+)</h1>");
        var cover = Group1(html, @"id=""gd1""[\s\S]*?url\(([^)]+)\)");
        var catText = Group1(html, @"<div id=""gdc""[\s\S]*?>[\s\S]*?<[^>]+>([^<]+)<")?.Trim();
        var uploader = Group1(html, @"<div id=""gdn""[\s\S]*?<a[^>]*>([^<]+)</a>");

        string? language = null;
        if (InfoValue(html, "Language") is { } lang)
            language = lang.Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        var fileSize = InfoValue(html, "File Size");
        int? length = InfoValue(html, "Length") is { } len && Group1(len, @"(\d+)") is { } ls && int.TryParse(ls, out var li) ? li : null;
        int? favCount = null;
        if (InfoValue(html, "Favorited") is { } fav)
        {
            if (Group1(fav, @"(\d+)") is { } fs && int.TryParse(fs, out var fi)) favCount = fi;
            else if (fav.Trim() == "Once") favCount = 1; // quirk 7 fixed: "Once" = 1
        }
        double? rating = null;
        if (Group1(html, @"id=""rating_label""[^>]*>([^<]+)<") is { } rl &&
            double.TryParse(rl.Replace("Average: ", "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var rv))
            rating = rv;
        var posted = InfoValue(html, "Posted");
        var favLink = Group1(html, @"id=""favoritelink""[^>]*>([^<]+)<");

        var tags = new List<KeyValuePair<string, List<string>>>();
        foreach (var block in MatchAll(html, @"id=""td_([^:]+):([^""]+)""[^>]*class=""gt[^""]*""[^>]*>[\s\S]*?</div>"))
        {
            var idm = FirstMatch(block, @"id=""td_([^:]+):([^""]+)""");
            if (idm is null) continue;
            var ns = idm[1];
            var name = Group1(block, @"<a[^>]*>([^<]+)</a>") ?? idm[2].Replace('_', ' ').Replace('+', ' ');
            var idx = tags.FindIndex(kv => kv.Key == ns);
            if (idx < 0) tags.Add(new(ns, [name])); else tags[idx].Value.Add(name);
        }

        var thumbPages = new List<string>();
        foreach (var gdt in MatchAll(html, @"<div id=""gdt""[\s\S]*?</div>\s*</div>"))
            foreach (var a in MatchAll(gdt, @"<a href=""([^""]+)"))
                if (Group1(a, @"href=""([^""]+)""") is { } h) thumbPages.Add(h);

        var updated = gallery with
        {
            Title = enTitle is not null ? DecodeHtmlEntities(enTitle) : gallery.Title,
            CoverURL = cover ?? gallery.CoverURL,
            Category = EhCategory.FromRaw(catText)?.Raw ?? gallery.Category,
            Uploader = uploader is not null ? DecodeHtmlEntities(uploader) : gallery.Uploader,
            PageCount = length ?? gallery.PageCount,
            Rating = rating ?? gallery.Rating,
            PostedDate = posted ?? gallery.PostedDate,
        };
        return new EhGalleryDetail
        {
            Gallery = updated,
            JpnTitle = jpTitle is not null ? DecodeHtmlEntities(jpTitle) : null,
            Language = language,
            FileSize = fileSize,
            FavoritedCount = favCount,
            IsFavorited = favLink is not null && !favLink.Contains("Add to Favorites"),
            NormalizedTags = tags,
            ThumbnailPageURLs = thumbPages,
            Comments = ParseComments(html),
        };
    }

    public static List<EhComment> ParseComments(string html)
    {
        var result = new List<EhComment>();
        var cdiv = Group1(html, @"id=""cdiv""[^>]*>([\s\S]*)");
        if (cdiv is null) return result;
        foreach (var block in MatchAll(cdiv, @"<div class=""c1""[\s\S]*?(?=<div class=""c1""|<div class=""c7""|$)"))
        {
            var c3 = Group1(block, @"<div class=""c3"">([\s\S]*?)</div>");
            if (c3 is null) continue;
            var text = DecodeHtmlEntities(StripHtml(c3)); // fixed: iOS left &nbsp; around the author name
            string author = "", date = "";
            var byIdx = text.IndexOf(" by:", StringComparison.Ordinal);
            if (byIdx >= 0)
            {
                author = text[(byIdx + 4)..].Trim();
                var before = text[..byIdx];
                var p = before.IndexOf("Posted on ", StringComparison.Ordinal);
                if (p >= 0) date = before[(p + 10)..].Trim();
            }
            var score = Group1(block, @"<div class=""c5[^""]*""[^>]*>[\s\S]*?<span[^>]*>([^<]+)</span>");
            var c6 = ExtractC6(block);
            if (c6 is null) continue;
            var content = DecodeHtmlEntities(StripHtml(R(@"<br[^>]*>").Replace(c6, "\n")).Trim());
            if (author.Length == 0 || content.Length == 0) continue;
            result.Add(new EhComment(author, date, score, content));
        }
        return result;
    }

    /// Content of `<div class="c6">` with nested divs balanced (quirk 6 fixed: the iOS lazy `</div>`
    /// truncated comments containing nested divs).
    private static string? ExtractC6(string block)
    {
        var m = R(@"<div class=""c6""[^>]*>").Match(block);
        if (!m.Success) return null;
        var start = m.Index + m.Length;
        var depth = 1;
        var tag = R(@"<div\b[^>]*>|</div>");
        for (var t = tag.Match(block, start); t.Success; t = t.NextMatch())
        {
            depth += t.Value.StartsWith("</", StringComparison.Ordinal) ? -1 : 1;
            if (depth == 0) return block[start..t.Index];
        }
        return Group1(block, @"<div class=""c6""[^>]*>([\s\S]*?)</div>");
    }

    // MARK: image pages / thumbnails

    /// /s/ page URLs on a gallery page (20 per page by default).
    public static List<string> ParseImagePageURLs(string html)
    {
        var block = Group1(html, @"id=""gdt""[\s\S]*?>([\s\S]*?)(?:<div class=""c""|<table class=""ptt"")") ?? html;
        var result = new List<string>();
        foreach (var m in MatchAll(block, @"href=""(https?://[^""]+/s/[^""]+)"""))
            if (Group1(m, @"href=""([^""]+)""") is { } u) result.Add(u);
        return result;
    }

    /// 0-based page index from an /s/{token}/{gid}-{n} URL, or -1.
    public static int PageIndexFromUrl(string url) =>
        Group1(url, @"/s/[^/]+/\d+-(\d+)") is { } n && int.TryParse(n, out var i) ? i - 1 : -1;

    public static List<EhThumbnailInfo> ParseThumbnailInfos(string html)
    {
        var result = new List<EhThumbnailInfo>();
        var block = Group1(html, @"id=""gdt""[\s\S]*?>([\s\S]*?)(?:</div>\s*<div class=""|</div>\s*<table)");
        if (block is null) return result;
        var entries = MatchAll(block, @"<a[^>]*>[\s\S]*?</a>");
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            var sprite = FirstMatch(e, @"url\(([^)]+)\)\s+(-?\d+)px");
            if (sprite is null) continue;
            var w = Group1(e, @"width:\s*(\d+)px") is { } ws && int.TryParse(ws, out var wi) ? wi : 200;
            var h = Group1(e, @"height:\s*(\d+)px") is { } hs && int.TryParse(hs, out var hi) ? hi : 200;
            var page = Group1(e, @"href=""([^""]+)""") is { } href ? PageIndexFromUrl(href) : -1;
            result.Add(new EhThumbnailInfo(i, sprite[1], int.TryParse(sprite[2], out var ox) ? ox : 0, w, h, page));
        }
        if (result.Count == 0)
        {
            var large = MatchAll(block, @"<a[^>]*>[\s\S]*?<img[^>]*src=""([^""]+)""[\s\S]*?</a>");
            for (var i = 0; i < large.Count; i++)
            {
                if (Group1(large[i], @"src=""([^""]+)""") is not { } src) continue;
                var page = Group1(large[i], @"href=""([^""]+)""") is { } href ? PageIndexFromUrl(href) : -1;
                result.Add(new EhThumbnailInfo(i, src, 0, 0, 0, page));
            }
        }
        return result;
    }

    // MARK: pagination / image page

    public static EhPageNumber ParsePageNumber(string html)
    {
        var cur = Group1(html, @"<td class=""ptds""[^>]*><a[^>]*>(\d+)</a>") ?? Group1(html, @"<td class=""ptds""[^>]*>(\d+)</td>");
        var current = cur is not null && int.TryParse(cur, out var c) ? c : 0;
        var joined = string.Concat(MatchAll(html, @"class=""ptt""[\s\S]*?</table>"));
        var max = current;
        foreach (Match m in R(@">(\d+)</a>").Matches(joined))
            if (int.TryParse(m.Groups[1].Value, out var n) && n > max) max = n;
        var next = Group1(html, @"id=""unext""[^>]*href=""([^""]+)""") ?? Group1(html, @"id=""next""[^>]*href=""([^""]+)""");
        return new EhPageNumber(current, max, next is null ? null : DecodeHtmlEntities(next));
    }

    public static string? ParseFullImageURL(string html) =>
        Group1(html, @"id=""img""[^>]*src=""([^""]+)""") ?? Group1(html, @"<img[^>]*id=""img""[^>]*src=""([^""]+)""");

    public static string? ParseNLToken(string html) => Group1(html, @"nl\(['\""]([^'\""]+)['\""]\)");

    // MARK: helpers

    public static string? ExtractCoverURL(string html) =>
        Group1(html, @"<img[^>]*data-src=""([^""]+)")
        ?? Group1(html, @"<img[^>]*src=""(https?://[^""]*(?:hentai|ehgt)[^""]*)")
        ?? Group1(html, @"url\((https?://[^)]+)\)");

    public static EhCategory? ExtractCategory(string html)
    {
        foreach (var c in EhCategory.All)
            if (html.Contains($">{c.Raw}<", StringComparison.Ordinal) || html.Contains($">{c.Raw.ToLowerInvariant()}<", StringComparison.Ordinal))
                return c;
        return EhCategory.FromRaw(Group1(html, @"class=""c[st][^""]*""[^>]*>([^<]+)<")?.Trim());
    }

    public static double ExtractRating(string html)
    {
        var m = FirstMatch(html, @"class=""ir[^""]*""[^>]*style=""background-position:\s*(-?\d+)px\s+(-?\d+)px");
        if (m is null) return 0;
        int.TryParse(m[1], out var x);
        int.TryParse(m[2], out var y);
        double r = x switch { 0 => 5, -16 => 4, -32 => 3, -48 => 2, -64 => 1, _ => 0 };
        if (y == -21) r -= 0.5;
        return Math.Max(0, r);
    }

    public static string StripHtml(string s) => R("<[^>]+>").Replace(s, "");

    private static readonly (string, string)[] Entities =
    [
        ("&amp;", "&"), ("&lt;", "<"), ("&gt;", ">"), ("&quot;", "\""), ("&#39;", "'"), ("&apos;", "'"),
        ("&#x27;", "'"), ("&#x2F;", "/"), ("&nbsp;", " "), ("&ndash;", "–"), ("&mdash;", "—"), ("&laquo;", "«"),
        ("&raquo;", "»"), ("&copy;", "©"), ("&reg;", "®"), ("&trade;", "™"), ("&hellip;", "…"), ("&times;", "×"),
    ];

    /// The iOS decoder, replicated exactly (sequential replacements, then numeric references).
    public static string DecodeHtmlEntities(string s)
    {
        if (!s.Contains('&')) return s;
        var sb = new StringBuilder(s);
        foreach (var (k, v) in Entities) sb.Replace(k, v);
        var r = sb.ToString();
        r = R("&#x([0-9a-fA-F]+);").Replace(r, m =>
            int.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cp) && IsScalar(cp)
                ? char.ConvertFromUtf32(cp) : m.Value);
        r = R(@"&#(\d+);").Replace(r, m =>
            int.TryParse(m.Groups[1].Value, out var cp) && IsScalar(cp) ? char.ConvertFromUtf32(cp) : m.Value);
        return r;
    }

    private static bool IsScalar(int cp) => cp is >= 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF);

    /// "The ban expires in 2 minutes and 23 seconds." → "2 minutes and 23 seconds".
    public static string? ExtractBanRemaining(string body)
    {
        var m = FirstMatch(body, @"The ban expires in (.+?)(?:\.|<|$)");
        if (m is null) return null;
        var t = m[0].Replace("The ban expires in ", "").Replace(".", "").Replace("<", "").Trim();
        return t.Length == 0 ? null : t;
    }
}
