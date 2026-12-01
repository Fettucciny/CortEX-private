using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CortEX.Services.EHentai;

/// "Exclude AI-generated" for E-H lists (shell spec 9.3). Local helper until the shared
/// Services/Common/AIContentFilter exists; same rules.
public static class EhAiFilter
{
    public const string ServerToken = "-other:\"ai generated$\"";

    public static bool IsEnabled => Settings.GetBool(Keys.ExcludeAIGenerated);

    private static readonly Regex TitleUpper = new(@"(?<![A-Za-z])(AI|ＡＩ)(?![A-Za-z])", RegexOptions.CultureInvariant);
    private static readonly Regex TitleWords = new(@"(?<![A-Za-z])ai[ _-]?(generated|gen|art)(?![A-Za-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsAITagName(string name)
    {
        var l = name.ToLowerInvariant();
        return l.Contains("ai generated") || l.Contains("ai-generated") || l.Contains("ai_generated");
    }

    public static bool TitleLooksAIGenerated(string title) => TitleUpper.IsMatch(title) || TitleWords.IsMatch(title);

    public static bool IsAI(EhGallery g) => g.Tags.Any(IsAITagName) || TitleLooksAIGenerated(g.Title);

    public static List<EhGallery> Filtered(IEnumerable<EhGallery> list) =>
        IsEnabled ? list.Where(g => !IsAI(g)).ToList() : list.ToList();
}

/// Japanese search word → E-H tag (iOS TagTranslator). Longest matching prefix wins (quirk 1 fixed).
public static class EhTagTranslator
{
    public static bool IsEnabled => Settings.GetBool(Keys.TagTranslation);

    private static readonly Dictionary<string, string> Dict = new()
    {
        ["巨乳"] = "female:\"big breasts$\"", ["貧乳"] = "female:\"small breasts$\"", ["爆乳"] = "female:\"huge breasts$\"",
        ["金髪"] = "female:\"blonde hair$\"", ["黒髪"] = "female:\"black hair$\"", ["茶髪"] = "female:\"brown hair$\"",
        ["赤髪"] = "female:\"red hair$\"", ["銀髪"] = "female:\"silver hair$\"", ["白髪"] = "female:\"white hair$\"",
        ["ピンク髪"] = "female:\"pink hair$\"", ["青髪"] = "female:\"blue hair$\"", ["緑髪"] = "female:\"green hair$\"",
        ["ツインテール"] = "female:twintails$", ["ポニーテール"] = "female:ponytail$", ["ショートヘア"] = "female:\"short hair$\"",
        ["ロングヘア"] = "female:\"long hair$\"", ["ロリ"] = "female:lolicon$", ["熟女"] = "female:milf$",
        ["人妻"] = "female:milf$", ["筋肉"] = "female:muscle$", ["褐色"] = "female:\"dark skin$\"",
        ["黒人"] = "male:\"dark-skinned male$\"", ["エルフ"] = "female:elf$", ["獣耳"] = "female:\"animal ears$\"",
        ["猫耳"] = "female:\"cat ears$\"", ["狐耳"] = "female:\"fox ears$\"", ["角"] = "female:horns$",
        ["尻尾"] = "female:tail$", ["眼鏡"] = "female:glasses$", ["メガネ"] = "female:glasses$",
        ["そばかす"] = "female:freckles$", ["妊婦"] = "female:pregnant$", ["妊娠"] = "female:pregnant$",
        ["ふたなり"] = "female:futanari$", ["メイド"] = "female:maid$", ["ナース"] = "female:nurse$",
        ["学生服"] = "female:\"school uniform$\"", ["制服"] = "female:\"school uniform$\"", ["セーラー服"] = "female:\"sailor uniform$\"",
        ["ブレザー"] = "female:blazer$", ["体操着"] = "female:\"gym uniform$\"", ["ブルマ"] = "female:bloomers$",
        ["スク水"] = "female:\"school swimsuit$\"", ["水着"] = "female:swimsuit$", ["水泳服"] = "female:swimsuit$",
        ["ビキニ"] = "female:bikini$", ["レオタード"] = "female:leotard$", ["チャイナドレス"] = "female:\"china dress$\"",
        ["着物"] = "female:kimono$", ["浴衣"] = "female:yukata$", ["バニーガール"] = "female:\"bunny girl$\"",
        ["コスプレ"] = "female:cosplaying$", ["ストッキング"] = "female:stockings$", ["ニーソ"] = "female:\"thigh high boots$\"",
        ["パンスト"] = "female:pantyhose$", ["エプロン"] = "female:apron$", ["中出し"] = "female:nakadashi$",
        ["パイズリ"] = "female:paizuri$", ["フェラ"] = "female:blowjob$", ["アナル"] = "female:anal$",
        ["オナニー"] = "female:masturbation$", ["手コキ"] = "female:handjob$", ["足コキ"] = "female:footjob$",
        ["顔射"] = "female:\"facial cumshot$\"", ["口内射精"] = "female:\"cum in mouth$\"", ["飲精"] = "female:\"cum swallow$\"",
        ["母乳"] = "female:lactation$", ["潮吹き"] = "female:squirting$", ["触手"] = "female:tentacles$",
        ["拘束"] = "female:bondage$", ["調教"] = "female:\"slave training$\"", ["輪姦"] = "female:\"group sex$\"",
        ["乱交"] = "female:\"group sex$\"", ["逆レイプ"] = "female:\"reverse rape$\"", ["和姦"] = "female:vanilla$",
        ["レイプ"] = "female:rape$", ["催眠"] = "female:hypnosis$", ["薬"] = "female:drugs$",
        ["寝取り"] = "female:netorare$", ["寝取られ"] = "female:netorare$", ["NTR"] = "female:netorare$",
        ["百合"] = "female:yuri$", ["ヤンデレ"] = "female:yandere$", ["痴漢"] = "female:chikan$",
        ["女性優位"] = "female:femdom$", ["女性上位"] = "female:femdom$", ["男の娘"] = "male:\"males only$\"",
        ["ショタ"] = "male:shotacon$", ["おねショタ"] = "female:\"age progression$\"", ["ハーレム"] = "female:harem$",
        ["姉妹"] = "female:sisters$", ["母娘"] = "female:\"mother daughter$\"", ["近親"] = "female:incest$",
        ["異世界"] = "parody:\"original work$\"", ["ファンタジー"] = "female:elf$", ["学園"] = "female:\"school uniform$\"",
        ["教師"] = "female:teacher$", ["先生"] = "female:teacher$", ["幼馴染"] = "female:childhood$",
        ["お姫様"] = "female:princess$", ["魔法少女"] = "female:\"magical girl$\"", ["吸血鬼"] = "female:vampire$",
        ["サキュバス"] = "female:succubus$", ["天使"] = "female:angel$", ["悪魔"] = "female:demon$",
        ["ロボット"] = "female:robot$", ["アイドル"] = "female:idol$", ["フルカラー"] = "misc:\"full color$\"",
        ["モノクロ"] = "misc:\"monochrome$\"", ["無修正"] = "misc:uncensored$", ["日本語"] = "language:japanese$",
        ["英語"] = "language:english$", ["中国語"] = "language:chinese$", ["韓国語"] = "language:korean$",
        ["ウクライナ語"] = "language:ukrainian$", ["翻訳"] = "language:translated$", ["東方"] = "parody:\"touhou project$\"",
        ["艦これ"] = "parody:\"kantai collection$\"", ["Fate"] = "parody:\"fate grand order$\"", ["フェイト"] = "parody:\"fate grand order$\"",
        ["アイマス"] = "parody:\"the idolmaster$\"", ["ラブライブ"] = "parody:\"love live$\"", ["プリコネ"] = "parody:\"princess connect$\"",
        ["ブルアカ"] = "parody:\"blue archive$\"", ["原神"] = "parody:\"genshin impact$\"", ["ウマ娘"] = "parody:\"umamusume$\"",
        ["ワンピース"] = "parody:\"one piece$\"", ["ドラゴンボール"] = "parody:\"dragon ball$\"", ["ドラゴン"] = "parody:\"dragon ball$\"",
        ["エヴァ"] = "parody:\"neon genesis evangelion$\"", ["進撃の巨人"] = "parody:\"attack on titan$\"", ["鬼滅"] = "parody:\"kimetsu no yaiba$\"",
        ["呪術廻戦"] = "parody:\"jujutsu kaisen$\"", ["チェンソーマン"] = "parody:\"chainsaw man$\"", ["スパイファミリー"] = "parody:\"spy x family$\"",
        ["リゼロ"] = "parody:\"re zero$\"", ["このすば"] = "parody:konosuba$", ["転スラ"] = "parody:\"tensei shitara slime$\"",
        ["SAO"] = "parody:\"sword art online$\"", ["ホロライブ"] = "parody:hololive$", ["にじさんじ"] = "parody:nijisanji$",
        ["断面図"] = "misc:\"x-ray$\"",
    };

    private static readonly string[] KeysByLength = Dict.Keys.OrderByDescending(k => k.Length).ToArray();

    public static string Translate(string text)
    {
        var words = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", words.Select(TranslateWord));
    }

    private static string TranslateWord(string w)
    {
        if (Dict.TryGetValue(w, out var v)) return v;
        foreach (var k in KeysByLength)
            if (w.StartsWith(k, StringComparison.Ordinal)) return Dict[k];
        return w;
    }
}

/// One search-history row (shared `advancedSearchHistory.v1` format with nhentai / library).
public sealed class EhSearchHistoryEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString().ToUpperInvariant();
    [JsonPropertyName("hostKey")] public string HostKey { get; set; } = "";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("categories")] public List<string> Categories { get; set; } = [];
    [JsonPropertyName("languages")] public List<string> Languages { get; set; } = [];
    /// Seconds since 2001-01-01T00:00:00Z (Swift Date encoding).
    [JsonPropertyName("savedAt")] public double SavedAt { get; set; }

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

    public static readonly DateTime RefDate = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    [JsonIgnore] public DateTime SavedAtUtc => RefDate.AddSeconds(SavedAt);
}

/// Search history (iOS SearchHistoryStore). Entries of other hosts (nhentai) are preserved.
public static class EhSearchHistory
{
    public const string Key = "advancedSearchHistory.v1";
    private const int LimitPerHost = 20;

    private static List<EhSearchHistoryEntry> Load()
    {
        // stored as a JSON array; tolerate a JSON string holding the array (Data written by another port)
        try
        {
            var el = Settings.Get<JsonElement?>(Key, null);
            if (el is not { } e) return [];
            if (e.ValueKind == JsonValueKind.String)
                return JsonSerializer.Deserialize<List<EhSearchHistoryEntry>>(e.GetString() ?? "[]") ?? [];
            return e.Deserialize<List<EhSearchHistoryEntry>>() ?? [];
        }
        catch { return []; }
    }

    private static void Persist(List<EhSearchHistoryEntry> list) => Settings.Set(Key, list);

    public static List<EhSearchHistoryEntry> Entries(string hostKey) => Load().Where(e => e.HostKey == hostKey).ToList();

    public static void Record(string hostKey, string text, List<string> categories, List<string> languages)
    {
        if (text.Length == 0 && categories.Count == 0 && languages.Count == 0) return;
        var list = Load();
        list.RemoveAll(e => e.HostKey == hostKey && e.Text == text && e.Categories.SequenceEqual(categories) && e.Languages.SequenceEqual(languages));
        list.Insert(0, new EhSearchHistoryEntry
        {
            HostKey = hostKey, Text = text, Categories = categories, Languages = languages,
            SavedAt = (DateTime.UtcNow - EhSearchHistoryEntry.RefDate).TotalSeconds,
        });
        var perHost = new Dictionary<string, int>();
        var trimmed = new List<EhSearchHistoryEntry>();
        foreach (var e in list)
        {
            var c = perHost.GetValueOrDefault(e.HostKey) + 1;
            if (c > LimitPerHost) continue;
            perHost[e.HostKey] = c;
            trimmed.Add(e);
        }
        Persist(trimmed);
    }

    public static void Clear(string hostKey)
    {
        var list = Load();
        list.RemoveAll(e => e.HostKey == hostKey);
        Persist(list);
    }

    /// "5 min ago"-style relative time.
    public static string Relative(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        if (d.TotalSeconds < 60) return "just now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours} hr ago";
        if (d.TotalDays < 30) return $"{(int)d.TotalDays} days ago";
        return utc.ToLocalTime().ToString("yyyy-MM-dd");
    }
}
