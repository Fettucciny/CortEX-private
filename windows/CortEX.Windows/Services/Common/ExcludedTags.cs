using System.Text.Json;
using CortEX.Services.Nhentai;

namespace CortEX.Services.Common;

/// Tags the user hides everywhere (Settings > Excluded tags): browse, search, tag pages and For You on
/// both sites. Stored as one tag per line under `Keys.ExcludedTags` (same key and format as iOS); a line
/// is a bare name ("yaoi", any namespace) or "namespace:name" ("female:big breasts", "artist:x").
///
/// Same two layers as AIContentFilter: negative tokens in the search query (the first
/// `MaxQueryTokens` tags) and client-side matching against the tags that come back. nhentai list items
/// only carry tag ids, so each tag's id is learned from full galleries, the For You tag cache, or
/// GET /api/v2/tags/{type}/{slug}, and remembered.
public static class ExcludedTags
{
    public sealed record Entry(string? Namespace, string Name)
    {
        public string Line => Namespace is null ? Name : $"{Namespace}:{Name}";
    }

    public const int MaxQueryTokens = 15;
    private const string IdsKey = "excludedTagIDs.nhentai";

    private static readonly Dictionary<string, string> NamespaceAliases = new()
    {
        ["f"] = "female", ["female"] = "female", ["m"] = "male", ["male"] = "male", ["x"] = "mixed", ["mixed"] = "mixed",
        ["o"] = "other", ["other"] = "other", ["a"] = "artist", ["artist"] = "artist", ["g"] = "group", ["group"] = "group",
        ["circle"] = "group", ["p"] = "parody", ["parody"] = "parody", ["series"] = "parody", ["c"] = "character",
        ["character"] = "character", ["char"] = "character", ["l"] = "language", ["language"] = "language",
        ["lang"] = "language", ["cos"] = "cosplayer", ["cosplayer"] = "cosplayer", ["tag"] = "tag",
        ["category"] = "category", ["reclass"] = "category",
    };

    /// One user-typed tag → entry (null when empty). Strips pasted search syntax (`-`, quotes, `$`).
    public static Entry? Normalize(string text)
    {
        var t = text.Trim().ToLowerInvariant().TrimStart('-');
        string? ns = null;
        var colon = t.IndexOf(':');
        if (colon > 0 && NamespaceAliases.TryGetValue(t[..colon].Trim(), out var alias))
        {
            ns = alias == "tag" ? null : alias;
            t = t[(colon + 1)..];
        }
        t = t.Trim().Trim('"', '\'', '$').Replace('_', ' ');
        t = string.Join(' ', t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return t.Length == 0 ? null : new Entry(ns, t);
    }

    public static List<Entry> Parse(string raw)
    {
        var seen = new HashSet<Entry>();
        return raw.Split(['\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize).OfType<Entry>().Where(seen.Add).ToList();
    }

    public static string Raw => Settings.GetString(Keys.ExcludedTags);
    public static List<Entry> Entries => Parse(Raw);
    public static bool IsActive => Entries.Count > 0;

    public static void Save(IEnumerable<Entry> entries) =>
        Settings.Set(Keys.ExcludedTags, string.Join("\n", entries.Select(e => e.Line)));

    /// "big-breasts", "big_breasts" and "Big Breasts" are the same tag.
    private static string Key(string s) => s.ToLowerInvariant().Replace('-', ' ').Replace('_', ' ').Trim();

    /// nhentai tag type for an entry (null = any). E-Hentai's female/male/mixed/other are "tag" on nhentai.
    private static string? NhentaiType(Entry e) => e.Namespace switch
    {
        null => null,
        "female" or "male" or "mixed" or "other" or "cosplayer" => "tag",
        var ns => ns,
    };

    // MARK: query tokens

    public static List<string> NhentaiQueryTokens(List<Entry>? entries = null) =>
        (entries ?? Entries).Take(MaxQueryTokens).Select(e => $"-{NhentaiType(e) ?? "tag"}:\"{e.Name}\"").ToList();

    public static List<string> EhentaiQueryTokens(List<Entry>? entries = null) =>
        (entries ?? Entries).Take(MaxQueryTokens).Select(e => e.Namespace switch
        {
            null => $"-\"{e.Name}$\"",
            "category" => null,
            var ns => $"-{ns}:\"{e.Name}$\"",
        }).OfType<string>().ToList();

    // MARK: matching

    /// E-Hentai tag string ("female:big breasts" or "big breasts").
    public static bool MatchesEhTag(string tag, Entry e)
    {
        string? ns = null;
        var name = tag;
        var colon = tag.IndexOf(':');
        if (colon >= 0) { ns = tag[..colon].ToLowerInvariant(); name = tag[(colon + 1)..]; }
        if (Key(name) != Key(e.Name)) return false;
        if (e.Namespace is null || ns is null) return true;
        return (NamespaceAliases.GetValueOrDefault(ns) ?? ns) == e.Namespace;
    }

    public static bool MatchesNh(string type, string name, Entry e)
    {
        if (Key(name) != Key(e.Name)) return false;
        return NhentaiType(e) is not { } t || t == type;
    }

    public static bool IsExcluded(IEnumerable<string> ehTags, List<Entry> entries) =>
        entries.Count > 0 && ehTags.Any(tag => entries.Any(e => MatchesEhTag(tag, e)));

    public static bool IsExcluded(NhGallery g, List<Entry> entries, IReadOnlySet<int> ids)
    {
        if (entries.Count == 0) return false;
        if (g.Tags is { Count: > 0 } tags) return tags.Any(t => entries.Any(e => MatchesNh(t.Type, t.Name, e)));
        return ids.Count > 0 && g.TagIDs is { } tagIds && tagIds.Any(ids.Contains);
    }

    public static bool IsExcluded(NhGallery g)
    {
        var e = Entries;
        return IsExcluded(g, e, NhentaiIDs(e));
    }

    // MARK: nhentai tag ids

    private static readonly HashSet<string> Misses = [];
    private static int _resolving;

    private static Dictionary<string, List<int>> Learned => Settings.Get<Dictionary<string, List<int>>>(IdsKey, []);

    public static HashSet<int> NhentaiIDs(List<Entry> entries)
    {
        var map = Learned;
        return [.. entries.SelectMany(e => map.GetValueOrDefault(e.Line) ?? [])];
    }

    private static void Remember(int id, Entry e)
    {
        var map = Learned;
        var list = map.GetValueOrDefault(e.Line) ?? [];
        if (list.Contains(id)) return;
        list.Add(id);
        map[e.Line] = list;
        Settings.Set(IdsKey, map);
        LogManager.Shared.Log("ExcludedTags", $"nhentai tag id {id} for '{e.Line}'");
    }

    /// Remember the ids of excluded tags seen in a full gallery response.
    public static void Learn(NhGallery full)
    {
        if (full.Tags is null) return;
        var entries = Entries;
        if (entries.Count == 0) return;
        foreach (var t in full.Tags)
            foreach (var e in entries.Where(e => MatchesNh(t.Type, t.Name, e)))
                Remember(t.Id, e);
    }

    /// Look up ids for entries that have none yet: the For You tag cache first, then the nhentai API.
    public static async Task ResolveNhentaiIDsAsync(CancellationToken ct = default)
    {
        var map = Learned;
        List<Entry> pending;
        lock (Misses) pending = Entries.Where(e => !map.ContainsKey(e.Line) && !Misses.Contains(e.Line)).ToList();
        if (pending.Count == 0) return;
        if (Interlocked.Exchange(ref _resolving, 1) == 1) return;
        try
        {
            var cache = ForYouRecommender.LoadTagCache();
            foreach (var e in pending)
            {
                var cached = cache.Where(kv => MatchesNh(kv.Value.Type, kv.Value.Name, e)).Select(kv => kv.Key).ToList();
                if (cached.Count > 0) { foreach (var id in cached) Remember(id, e); continue; }

                var found = false;
                var types = NhentaiType(e) is { } only ? [only] : new[] { "tag", "artist", "character", "parody", "group" };
                foreach (var type in types)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var slug = Uri.EscapeDataString(e.Name.Replace(' ', '-'));
                        var body = await NhentaiWebBridge.Shared.FetchAsync($"https://nhentai.net/api/v2/tags/{type}/{slug}", ct: ct);
                        if (System.Text.Json.Nodes.JsonNode.Parse(body) is System.Text.Json.Nodes.JsonObject o
                            && NhTag.FromJson(o) is { } tag && MatchesNh(tag.Type, tag.Name, e))
                        {
                            Remember(tag.Id, e);
                            found = true;
                            break;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
                if (!found)
                {
                    lock (Misses) Misses.Add(e.Line);
                    LogManager.Shared.Log("ExcludedTags", $"no nhentai tag found for '{e.Line}'");
                }
            }
        }
        catch (OperationCanceledException) { }
        finally { Interlocked.Exchange(ref _resolving, 0); }
    }
}
