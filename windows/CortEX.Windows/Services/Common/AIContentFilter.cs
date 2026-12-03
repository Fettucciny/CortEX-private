using System.Text.Json;
using System.Text.RegularExpressions;
using CortEX.Services.Nhentai;

namespace CortEX.Services.Common;

/// "Exclude AI-generated" filter shared by the nhentai and E-Hentai lists and searches.
/// Server side: a negative tag token appended to the query. Client side: drop results whose tags say
/// "ai generated" or whose title has a standalone "AI" token. nhentai v2 list items only carry tag ids;
/// the AI tag's id is learned from full galleries (`Learn`) and remembered.
public static partial class AIContentFilter
{
    public static bool IsEnabled => Settings.GetBool(Keys.ExcludeAIGenerated);

    public const string NhentaiQueryToken = "-tag:\"ai generated\"";
    public const string EhentaiQueryToken = "-other:\"ai generated$\"";
    public static readonly IReadOnlySet<int> KnownNhentaiAITagIDs = new HashSet<int> { NhTagIds.AiGenerated };

    public static bool IsAITagName(string name)
    {
        var n = name.ToLowerInvariant();
        return n.Contains("ai generated") || n.Contains("ai-generated") || n.Contains("ai_generated");
    }

    public static bool TitleLooksAIGenerated(string? title) =>
        !string.IsNullOrEmpty(title) && (UpperAiRx().IsMatch(title) || SpelledAiRx().IsMatch(title));

    public static bool IsAIGenerated(NhGallery g)
    {
        if (g.Tags?.Any(t => IsAITagName(t.Name)) == true) return true;
        if (g.TagIDs is { Count: > 0 } ids)
        {
            var learned = LearnedNhentaiTagIDs;
            if (ids.Any(learned.Contains)) return true;
        }
        return TitleLooksAIGenerated(g.Title.English) || TitleLooksAIGenerated(g.Title.Japanese) || TitleLooksAIGenerated(g.Title.Pretty);
    }

    /// E-Hentai: any tag ("namespace:name" or name) or the title says AI.
    public static bool IsAIGenerated(IEnumerable<string> tags, string? title) =>
        tags.Any(IsAITagName) || TitleLooksAIGenerated(title);

    /// nhentai list without blacklisted works (blacklist on) and AI works (filter on).
    /// Also drops works with a globally excluded tag (ExcludedTags).
    public static List<NhGallery> Filtered(IEnumerable<NhGallery> galleries)
    {
        var ai = IsEnabled;
        var blacklist = NhBlacklist.ActiveIDs;
        var excluded = ExcludedTags.Entries;
        if (!ai && blacklist.Count == 0 && excluded.Count == 0) return galleries.ToList();
        var excludedIds = ExcludedTags.NhentaiIDs(excluded);
        return galleries.Where(g => !NhBlacklist.IsBlacklisted(g, blacklist)
                                    && !ExcludedTags.IsExcluded(g, excluded, excludedIds)
                                    && !(ai && IsAIGenerated(g))).ToList();
    }

    /// Generic E-Hentai filter: `tagsOf` / `titleOf` read the gallery. Also drops excluded tags.
    public static List<T> Filtered<T>(IEnumerable<T> galleries, Func<T, IEnumerable<string>> tagsOf, Func<T, string?> titleOf)
    {
        var ai = IsEnabled;
        var excluded = ExcludedTags.Entries;
        if (!ai && excluded.Count == 0) return galleries.ToList();
        return galleries.Where(g => !ExcludedTags.IsExcluded(tagsOf(g), excluded)
                                    && !(ai && IsAIGenerated(tagsOf(g), titleOf(g)))).ToList();
    }

    // MARK: learned tag ids

    public static HashSet<int> LearnedNhentaiTagIDs
    {
        get
        {
            var set = new HashSet<int>(KnownNhentaiAITagIDs);
            set.UnionWith(Settings.Get<List<int>>(NhKeys.AiGeneratedTagIDs, []));
            return set;
        }
    }

    public static void Learn(NhGallery full)
    {
        if (full.Tags is null) return;
        var ids = full.Tags.Where(t => IsAITagName(t.Name)).Select(t => t.Id).ToList();
        if (ids.Count == 0) return;
        var known = LearnedNhentaiTagIDs;
        var before = known.Count;
        known.UnionWith(ids);
        if (known.Count == before) return;
        Settings.Set(NhKeys.AiGeneratedTagIDs, known.OrderBy(i => i).ToList());
        LogManager.Shared.Log("AIFilter", $"learned nhentai ai-generated tag ids: [{string.Join(", ", known.OrderBy(i => i))}]");
    }

    [GeneratedRegex("(?<![A-Za-z])(AI|ＡＩ)(?![A-Za-z])")] private static partial Regex UpperAiRx();
    [GeneratedRegex("(?<![A-Za-z])ai[ _-]?(generated|gen|art)(?![A-Za-z])", RegexOptions.IgnoreCase)] private static partial Regex SpelledAiRx();
}

/// The user's nhentai tag blacklist (GET /api/v2/blacklist/ids, needs the API key or login).
public static class NhBlacklist
{
    public static bool IsEnabled => Settings.GetBool(NhKeys.HideBlacklisted, true);
    public static HashSet<int> Ids => [.. Settings.Get<List<int>>(NhKeys.BlacklistIDs, [])];
    public static HashSet<int> ActiveIDs => IsEnabled ? Ids : [];

    public static bool IsBlacklisted(NhGallery g, IReadOnlySet<int> ids) =>
        ids.Count > 0 && g.TagIDs is { } t && t.Any(ids.Contains);

    private static int _running;

    public static async Task RefreshIfNeededAsync(bool force = false)
    {
        if (!NhentaiCookieManager.CanUseAccount) return;
        var last = Settings.GetDouble(NhKeys.BlacklistFetchedAt);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        if (!force && now - last < 1800) return;
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        Settings.Set(NhKeys.BlacklistFetchedAt, now);
        try
        {
            var body = await NhentaiWebBridge.Shared.FetchAuthenticatedAsync("https://nhentai.net/api/v2/blacklist/ids");
            var list = JsonSerializer.Deserialize<List<int>>(body) ?? [];
            Settings.Set(NhKeys.BlacklistIDs, list);
            LogManager.Shared.Log("nhFav", $"blacklist: {list.Count} tag ids");
        }
        catch (Exception e)
        {
            LogManager.Shared.Log("nhFav", $"blacklist fetch failed: {e.Message}");
        }
        finally { Interlocked.Exchange(ref _running, 0); }
    }
}
