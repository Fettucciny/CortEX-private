using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CortEX.Services.Nhentai;

/// The nhentai search form. Comma fields accept ",", "、" or newlines.
public sealed partial class NhSearchForm
{
    public string Keywords { get; set; } = "";
    public string IncludeTags { get; set; } = "";
    public string ExcludeTags { get; set; } = "";
    public string Artists { get; set; } = "";
    public string Groups { get; set; } = "";
    public string Parodies { get; set; } = "";
    public string Characters { get; set; } = "";
    /// Category slug or "".
    public string Category { get; set; } = "";
    /// Language name or "".
    public string Language { get; set; } = "";
    public string MinPages { get; set; } = "";
    public string MaxPages { get; set; } = "";

    public static readonly (string Label, string Value)[] Languages =
        [("Any", ""), ("English", "english"), ("Japanese", "japanese"), ("Chinese", "chinese")];

    public static readonly (string Label, string Value)[] Categories =
        [("Any", ""), ("Doujinshi", "doujinshi"), ("Manga", "manga"), ("Artist CG", "artistcg"), ("Western", "western"), ("Non-H", "non-h"), ("Misc", "misc")];

    public NhSearchForm Clone() => (NhSearchForm)MemberwiseClone();

    /// e.g. `glasses tag:"big breasts" -tag:yaoi artist:foo language:english pages:>=20`
    public string Query
    {
        get
        {
            var parts = new List<string>();
            var kw = Keywords.Trim();
            if (kw.Length > 0) parts.Add(kw);
            void AddField(string value, string prefix) => parts.AddRange(Terms(value).Select(t => prefix + t));
            AddField(IncludeTags, "tag:");
            AddField(ExcludeTags, "-tag:");
            AddField(Artists, "artist:");
            AddField(Groups, "group:");
            AddField(Parodies, "parody:");
            AddField(Characters, "character:");
            if (Category.Length > 0) parts.Add($"category:{Category}");
            if (Language.Length > 0) parts.Add($"language:{Language}");
            if (int.TryParse(MinPages.Trim(), out var min) && min > 0) parts.Add($"pages:>={min}");
            if (int.TryParse(MaxPages.Trim(), out var max) && max > 0) parts.Add($"pages:<={max}");
            return string.Join(" ", parts);
        }
    }

    /// Split, trim, lower-case, drop empties and quotes, collapse whitespace, quote when spaced.
    public static IEnumerable<string> Terms(string field) =>
        field.Split([',', '、', '\n', '\r'])
            .Select(t => WhitespaceRx().Replace(t.Trim().ToLowerInvariant().Replace("\"", ""), " ").Trim())
            .Where(t => t.Length > 0)
            .Select(t => t.Contains(' ') ? $"\"{t}\"" : t);

    [GeneratedRegex(@"\s+")] private static partial Regex WhitespaceRx();
}

/// A search history entry (shared `advancedSearchHistory.v1` format with the E-Hentai search).
public sealed class SearchHistoryEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString().ToUpperInvariant();
    [JsonPropertyName("hostKey")] public string HostKey { get; set; } = "";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("categories")] public List<string> Categories { get; set; } = [];
    [JsonPropertyName("languages")] public List<string> Languages { get; set; } = [];
    /// Swift Date encoding: seconds since 2001-01-01T00:00:00Z.
    [JsonPropertyName("savedAt")] public double SavedAt { get; set; }

    public static readonly DateTimeOffset ReferenceDate = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [JsonIgnore] public DateTimeOffset SavedDate => ReferenceDate.AddSeconds(SavedAt);

    [JsonIgnore]
    public string DisplayLabel
    {
        get
        {
            var parts = new List<string>();
            if (Text.Length > 0) parts.Add($"\"{Text}\"");
            if (Categories.Count > 0) parts.Add(string.Join("/", Categories));
            if (Languages.Count > 0) parts.Add(string.Join("/", Languages));
            return parts.Count == 0 ? "(Empty)" : string.Join(" · ", parts);
        }
    }

    [JsonIgnore]
    public string RelativeTime
    {
        get
        {
            var s = (DateTimeOffset.UtcNow - SavedDate).TotalSeconds;
            if (s < 60) return "just now";
            if (s < 3600) return $"{(int)(s / 60)} min ago";
            if (s < 86400) return $"{(int)(s / 3600)} h ago";
            return $"{(int)(s / 86400)} d ago";
        }
    }
}

/// Search history store. Reads and writes the whole shared list each time so entries of other hosts
/// (written by the E-Hentai search) are kept.
public static class NhSearchHistory
{
    public const string HostKey = "nhentai";
    private const int Limit = 20;
    private static readonly object Gate = new();

    private static List<SearchHistoryEntry> LoadAll()
    {
        try
        {
            // stored as a JSON array (or, if another writer stored it as a string, that string)
            var node = Settings.Get<JsonElement?>(NhKeys.SearchHistory, null);
            if (node is { ValueKind: JsonValueKind.Array } a) return a.Deserialize<List<SearchHistoryEntry>>() ?? [];
            if (node is { ValueKind: JsonValueKind.String } s) return JsonSerializer.Deserialize<List<SearchHistoryEntry>>(s.GetString() ?? "[]") ?? [];
        }
        catch { }
        return [];
    }

    private static void SaveAll(List<SearchHistoryEntry> list) => Settings.Set(NhKeys.SearchHistory, list);

    public static List<SearchHistoryEntry> Entries(string hostKey = HostKey)
    {
        lock (Gate) return LoadAll().Where(e => e.HostKey == hostKey).ToList();
    }

    public static void Record(string text, List<string>? categories = null, List<string>? languages = null, string hostKey = HostKey)
    {
        categories ??= []; languages ??= [];
        if (text.Length == 0 && categories.Count == 0 && languages.Count == 0) return;
        lock (Gate)
        {
            var all = LoadAll();
            all.RemoveAll(e => e.HostKey == hostKey && e.Text == text && e.Categories.SequenceEqual(categories) && e.Languages.SequenceEqual(languages));
            all.Insert(0, new SearchHistoryEntry
            {
                HostKey = hostKey, Text = text, Categories = categories, Languages = languages,
                SavedAt = (DateTimeOffset.UtcNow - SearchHistoryEntry.ReferenceDate).TotalSeconds,
            });
            var counts = new Dictionary<string, int>();
            var trimmed = new List<SearchHistoryEntry>();
            foreach (var e in all)
            {
                var c = counts.GetValueOrDefault(e.HostKey) + 1;
                if (c > Limit) continue;
                counts[e.HostKey] = c;
                trimmed.Add(e);
            }
            SaveAll(trimmed);
        }
    }

    public static void Clear(string hostKey = HostKey)
    {
        lock (Gate)
        {
            var all = LoadAll();
            all.RemoveAll(e => e.HostKey == hostKey);
            SaveAll(all);
        }
    }

    /// Text to search for a history entry (legacy categories / languages mapped to query tokens).
    public static string QueryFor(SearchHistoryEntry e)
    {
        var parts = new List<string>();
        if (e.Text.Length > 0) parts.Add(e.Text);
        parts.AddRange(e.Categories.Select(c => $"category:{c.ToLowerInvariant()}"));
        parts.AddRange(e.Languages.Select(l => $"language:{l.ToLowerInvariant()}"));
        return string.Join(" ", parts);
    }
}
