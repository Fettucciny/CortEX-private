using System.Text.Json;
using System.Text.RegularExpressions;
using CortEX.Services.Common;

namespace CortEX.Services.Nhentai;

/// "For You" recommendations (nhentai). Taste profile from the cached favorites' tags / languages and
/// the tag: / language: tokens of recent nhentai searches; each refresh samples seed tags by weight,
/// runs 2-3 popular-sorted searches and returns 6 picks. The For You page (library area) calls
/// `RecommendAsync(recentlyShown)` and shows `NhRateLimiter.Status` while a request waits.
public static partial class ForYouRecommender
{
    public sealed class Profile
    {
        public Dictionary<string, double> TagWeights { get; } = [];
        public Dictionary<string, double> LanguageWeights { get; } = [];
        public List<string> ExcludedTags { get; } = [];
        public HashSet<int> FavoriteIDs { get; set; } = [];
        public string? PreferredLanguage => LanguageWeights.Count == 0 ? null : LanguageWeights.MaxBy(kv => kv.Value).Key;
        public List<string> TopTags(int n) => TagWeights.OrderByDescending(kv => kv.Value).Take(n).Select(kv => kv.Key).ToList();
    }

    public sealed record Result(List<NhGallery> Galleries, List<string> SeedTags, string? Language);

    /// Four rows of four on Windows (iOS shows 6).
    public const int Count = 16;
    private static readonly HashSet<string> IgnoredLanguages = ["translated", "rewrite", "speechless", "text cleaned"];
    private static void Log(string m) => LogManager.Shared.Log("ForYou", m);

    // MARK: profile

    public static async Task<Profile> BuildProfileAsync(CancellationToken ct = default)
    {
        var profile = new Profile();
        var favorites = NhentaiFavoritesCache.Load();
        profile.FavoriteIDs = [.. favorites.Select(g => g.Id)];
        var tagCache = LoadTagCache();
        var unresolved = new HashSet<int>();
        foreach (var fav in favorites)
        {
            if (fav.Tags is { Count: > 0 } tags)
            {
                foreach (var t in tags) { tagCache[t.Id] = (t.Type, t.Name); Add(t.Type, t.Name, 1, profile); }
            }
            else if (fav.TagIDs is { } ids)
            {
                foreach (var id in ids)
                    if (tagCache.TryGetValue(id, out var info)) Add(info.Type, info.Name, 1, profile);
                    else unresolved.Add(id);
            }
        }
        if (unresolved.Count > 0)
        {
            var resolved = await ResolveTagsAsync(unresolved.ToList(), ct);
            foreach (var (id, info) in resolved) tagCache[id] = info;
            foreach (var fav in favorites.Where(f => f.Tags is not { Count: > 0 }))
                foreach (var id in fav.TagIDs ?? [])
                    if (resolved.TryGetValue(id, out var info)) Add(info.Type, info.Name, 1, profile);
        }
        SaveTagCache(tagCache);

        var history = NhSearchHistory.Entries().Take(30).ToList();
        for (var i = 0; i < history.Count; i++)
        {
            var w = 3.0 / (1.0 + i * 0.15);
            foreach (var tok in ParseTokens(history[i].Text))
            {
                switch (tok.Negated, tok.Namespace)
                {
                    case (false, "tag"): profile.TagWeights[tok.Value] = profile.TagWeights.GetValueOrDefault(tok.Value) + w; break;
                    case (false, "language") when !IgnoredLanguages.Contains(tok.Value):
                        profile.LanguageWeights[tok.Value] = profile.LanguageWeights.GetValueOrDefault(tok.Value) + w; break;
                    case (true, "tag") when !profile.ExcludedTags.Contains(tok.Value): profile.ExcludedTags.Add(tok.Value); break;
                }
            }
            foreach (var lang in history[i].Languages.Select(l => l.ToLowerInvariant()).Where(l => !IgnoredLanguages.Contains(l)))
                profile.LanguageWeights[lang] = profile.LanguageWeights.GetValueOrDefault(lang) + w;
        }
        foreach (var t in profile.ExcludedTags) profile.TagWeights.Remove(t);
        if (AIContentFilter.IsEnabled) profile.TagWeights.Remove("ai generated");
        var excluded = ExcludedTags.Entries;
        foreach (var t in profile.TagWeights.Keys.Where(t => excluded.Any(e => ExcludedTags.MatchesNh("tag", t, e))).ToList())
            profile.TagWeights.Remove(t);
        return profile;
    }

    private static void Add(string type, string name, double weight, Profile p)
    {
        var n = name.ToLowerInvariant();
        if (type == "tag") p.TagWeights[n] = p.TagWeights.GetValueOrDefault(n) + weight;
        else if (type == "language" && !IgnoredLanguages.Contains(n)) p.LanguageWeights[n] = p.LanguageWeights.GetValueOrDefault(n) + weight;
    }

    public readonly record struct Token(bool Negated, string Namespace, string Value);

    /// `tag:x`, `-tag:"two words"`, `language:english` …
    public static List<Token> ParseTokens(string text)
    {
        var list = new List<Token>();
        foreach (Match m in TokenRx().Matches(text))
        {
            var raw = m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value;
            var value = raw.ToLowerInvariant().Trim().Trim('$');
            if (!value.Contains(' ')) value = value.Replace('-', ' ');
            if (value.Length > 0) list.Add(new Token(m.Groups[1].Value.Length > 0, m.Groups[2].Value.ToLowerInvariant(), value));
        }
        return list;
    }

    // MARK: tag id cache (file: %LOCALAPPDATA%\CortEX\Data\nhTagInfoCache.v1.json, { "<id>": [type, name] })

    private static string TagCacheFile => Path.Combine(AppPaths.Data, "nhTagInfoCache.v1.json");

    internal static Dictionary<int, (string Type, string Name)> LoadTagCache()
    {
        var result = new Dictionary<int, (string, string)>();
        try
        {
            if (!File.Exists(TagCacheFile)) return result;
            var raw = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(TagCacheFile)) ?? [];
            foreach (var (k, v) in raw)
                if (v.Length == 2 && int.TryParse(k, out var id)) result[id] = (v[0], v[1]);
        }
        catch { }
        return result;
    }

    internal static void SaveTagCache(Dictionary<int, (string Type, string Name)> cache)
    {
        try
        {
            var raw = cache.ToDictionary(kv => kv.Key.ToString(), kv => new[] { kv.Value.Type, kv.Value.Name });
            File.WriteAllText(TagCacheFile, JsonSerializer.Serialize(raw));
        }
        catch { }
    }

    /// GET /api/v2/tags/ids, 100 per request, at most 300 ids per run; stops on the first error.
    internal static async Task<Dictionary<int, (string Type, string Name)>> ResolveTagsAsync(List<int> ids, CancellationToken ct)
    {
        var result = new Dictionary<int, (string, string)>();
        foreach (var chunk in ids.Take(300).Chunk(100))
        {
            try
            {
                foreach (var t in await NhentaiClient.FetchTagsAsync(chunk, ct)) result[t.Id] = (t.Type, t.Name);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                Log($"tag id lookup failed: {e.Message}");
                break;
            }
        }
        Log($"resolved {result.Count}/{ids.Count} tag ids");
        return result;
    }

    // MARK: recommendations

    /// `recentlyShown`: ids shown in the last few refreshes (avoided when at least 3 others remain).
    public static async Task<Result> RecommendAsync(IReadOnlySet<int> recentlyShown, CancellationToken ct = default)
    {
        await NhBlacklist.RefreshIfNeededAsync();
        await ExcludedTags.ResolveNhentaiIDsAsync(ct);
        var profile = await BuildProfileAsync(ct);
        var language = profile.PreferredLanguage;
        var pool = profile.TopTags(25);
        var seeds = WeightedSample(pool.Select(t => (t, profile.TagWeights.GetValueOrDefault(t, 1))).ToList(), 3);

        string Q(IEnumerable<string> tags)
        {
            var parts = tags.Select(t => "tag:" + Quoted(t)).ToList();
            if (language is not null) parts.Add("language:" + Quoted(language));
            parts.AddRange(profile.ExcludedTags.Take(3).Select(t => "-tag:" + Quoted(t)));
            if (AIContentFilter.IsEnabled) parts.Add(AIContentFilter.NhentaiQueryToken);
            parts.AddRange(ExcludedTags.NhentaiQueryTokens().Where(t => !parts.Contains(t)).ToList());
            return string.Join(" ", parts);
        }

        var queries = new List<(string Query, string Sort, int MaxPage)>();
        if (seeds.Count >= 2) queries.Add((Q(seeds.Take(2)), Pick("popular-week", "popular-month", "popular"), 3));
        if (seeds.Count >= 1) queries.Add((Q([seeds[^1]]), Pick("popular-week", "popular"), 5));
        if (seeds.Count >= 3) queries.Add((Q([seeds[0]]), "popular-month", 4));
        if (queries.Count == 0)
        {
            var q = Q([]);
            queries.Add((q.Length == 0 ? "\"\"" : q, "popular-week", 3));
        }

        var buckets = new List<List<NhGallery>>();
        for (var i = 0; i < queries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (query, sort, maxPage) = queries[i];
            var page = Random.Shared.Next(1, maxPage + 1);
            var items = (await NhentaiClient.SearchAsync(query, page, sort, ct)).Result;
            if (items.Count == 0 && page > 1)
            {
                page = 1;
                items = (await NhentaiClient.SearchAsync(query, page, sort, ct)).Result;
            }
            var fresh = AIContentFilter.Filtered(items).Where(g => !profile.FavoriteIDs.Contains(g.Id)).ToList();
            var unseen = fresh.Where(g => !recentlyShown.Contains(g.Id)).ToList();
            var bucket = (unseen.Count >= 3 ? unseen : fresh).OrderBy(_ => Random.Shared.Next()).ToList();
            buckets.Add(bucket);
            Log($"query[{i}] '{query}' sort={sort} page={page}: {items.Count} → {fresh.Count} usable");
            if (i >= 1 && buckets.Sum(b => b.Count) >= Count * 2) break;
        }

        var picked = new List<NhGallery>();
        var seen = new HashSet<int>();
        for (var idx = 0; picked.Count < Count && buckets.Any(b => idx < b.Count); idx++)
            foreach (var b in buckets)
                if (idx < b.Count && picked.Count < Count && seen.Add(b[idx].Id)) picked.Add(b[idx]);
        return new Result(picked, seeds, language);
    }

    private static string Pick(params string[] options) => options[Random.Shared.Next(options.Length)];
    private static string Quoted(string s) => s.Contains(' ') ? $"\"{s}\"" : s;

    private static List<string> WeightedSample(List<(string Item, double Weight)> items, int count)
    {
        var pool = items.Where(x => x.Weight > 0).ToList();
        var result = new List<string>();
        while (result.Count < count && pool.Count > 0)
        {
            var r = Random.Shared.NextDouble() * pool.Sum(x => x.Weight);
            var chosen = pool.Count - 1;
            for (var i = 0; i < pool.Count; i++)
            {
                r -= pool[i].Weight;
                if (r < 0) { chosen = i; break; }
            }
            result.Add(pool[chosen].Item);
            pool.RemoveAt(chosen);
        }
        return result;
    }

    [GeneratedRegex("(-?)(tag|language|artist|group|parody|character|category):(?:\"([^\"]+)\"|(\\S+))", RegexOptions.IgnoreCase)]
    private static partial Regex TokenRx();
}
