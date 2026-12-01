using System.Text.Json.Serialization;

namespace CortEX.Services.EHentai;

/// e-hentai.org / exhentai.org (iOS GalleryHost).
public enum EhHost { EHentai, ExHentai }

public static class EhHostExtensions
{
    public static string Domain(this EhHost h) => h == EhHost.ExHentai ? "exhentai.org" : "e-hentai.org";
    public static string BaseUrl(this EhHost h) => "https://" + h.Domain();
    /// Search-history host key ("exhentai" / "ehentai").
    public static string HistoryKey(this EhHost h) => h == EhHost.ExHentai ? "exhentai" : "ehentai";

    /// Host of an E-H page URL ("exhentai" in the host → ExHentai).
    public static EhHost FromUrl(string url)
    {
        try { return new Uri(url).Host.Contains("exhentai") ? EhHost.ExHentai : EhHost.EHentai; }
        catch { return EhHost.EHentai; }
    }
}

/// Gallery category (iOS GalleryCategory). `Bit` is the f_cats bit, `Hex` the badge colour.
public sealed record EhCategory(string Raw, int Bit, string Hex)
{
    public static readonly EhCategory Doujinshi = new("Doujinshi", 2, "FC4C4C");
    public static readonly EhCategory Manga = new("Manga", 4, "F09F17");
    public static readonly EhCategory ArtistCG = new("Artist CG", 8, "D1A918");
    public static readonly EhCategory GameCG = new("Game CG", 16, "59A95E");
    public static readonly EhCategory Western = new("Western", 512, "8DB31E");
    public static readonly EhCategory NonH = new("Non-H", 256, "A5B6C7");
    public static readonly EhCategory ImageSet = new("Image Set", 32, "4B70C2");
    public static readonly EhCategory Cosplay = new("Cosplay", 64, "9E6FC2");
    public static readonly EhCategory AsianPorn = new("Asian Porn", 128, "E396C2");
    public static readonly EhCategory Misc = new("Misc", 1, "777777");

    /// Enumeration order matters (category extraction checks in this order).
    public static readonly IReadOnlyList<EhCategory> All =
        [Doujinshi, Manga, ArtistCG, GameCG, Western, NonH, ImageSet, Cosplay, AsianPorn, Misc];

    public static EhCategory? FromRaw(string? raw) => raw is null ? null : All.FirstOrDefault(c => c.Raw == raw);

    /// E-H f_cats is an exclusion mask: 1023 minus the wanted bits.
    public static int ExcludeAllExcept(IEnumerable<EhCategory> cats) => 1023 - cats.Aggregate(0, (a, c) => a | c.Bit);

    /// Badge text ("Doujinshi" is shortened to "Doujin" in grid cells).
    public string ShortName => this == Doujinshi ? "Doujin" : Raw;

    public Windows.UI.Color Color => Windows.UI.Color.FromArgb(255,
        Convert.ToByte(Hex[..2], 16), Convert.ToByte(Hex[2..4], 16), Convert.ToByte(Hex[4..6], 16));
}

/// One gallery (iOS `Gallery`). JSON shape matches the iOS Codable output (nil optionals omitted).
public sealed record EhGallery
{
    [JsonPropertyName("gid")] public long Gid { get; init; }
    [JsonPropertyName("token")] public string Token { get; init; } = "";
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    [JsonPropertyName("category"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Category { get; init; }
    [JsonPropertyName("coverURL"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CoverURL { get; init; }
    [JsonPropertyName("rating")] public double Rating { get; init; }
    [JsonPropertyName("pageCount")] public int PageCount { get; init; }
    [JsonPropertyName("postedDate")] public string PostedDate { get; init; } = "";
    [JsonPropertyName("uploader"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Uploader { get; init; }
    [JsonPropertyName("tags")] public List<string> Tags { get; init; } = [];

    [JsonIgnore] public EhCategory? Cat => EhCategory.FromRaw(Category);

    public string GalleryUrl(EhHost host) => $"{host.BaseUrl()}/g/{Gid}/{Token}/";

    [JsonIgnore] public string ReadKey => ReadHistoryStore.EhKey(Gid);

    /// Full-colour corner: any tag mentions full colour / colorized.
    [JsonIgnore]
    public bool IsFullColor => Tags.Any(t =>
    {
        var l = t.ToLowerInvariant();
        return l.Contains("full color") || l.Contains("full colour") || l.Contains("colorized")
               || l.Contains("colourised") || l.Contains("colorised");
    });
}

/// Parsed gallery detail page (iOS `GalleryDetail`).
public sealed class EhGalleryDetail
{
    public required EhGallery Gallery { get; init; }
    public string? JpnTitle { get; init; }
    public string? Language { get; init; }
    public string? FileSize { get; init; }
    public int? FavoritedCount { get; init; }
    public bool IsFavorited { get; set; }
    public List<string> ThumbnailPageURLs { get; init; } = [];
    /// namespace → tag names (insertion order kept).
    public List<KeyValuePair<string, List<string>>> NormalizedTags { get; init; } = [];
    public List<EhComment> Comments { get; init; } = [];
}

public sealed record EhComment(string Author, string Date, string? Score, string Content);

public sealed record EhPageNumber(int Current, int Maximum, string? NextURL)
{
    public bool HasNext => NextURL is not null || Current < Maximum;
}

/// One page thumbnail inside a sprite sheet. Width == 0 && Height == 0 → individual image (large-thumb mode).
/// `PageIndex` is the 0-based gallery page parsed from the entry's /s/ link (-1 when unknown).
public sealed record EhThumbnailInfo(int Index, string SpriteURL, int OffsetX, int Width, int Height, int PageIndex = -1)
{
    public bool IsSprite => Width > 0 || Height > 0;
}

public enum EhErrorKind { InvalidUrl, NotLoggedIn, Banned, ParseFailed, GalleryRemoved }

/// iOS EhError; Message is the user-visible text.
public sealed class EhException : Exception
{
    public EhErrorKind Kind { get; }
    public string? Remaining { get; }

    public EhException(EhErrorKind kind, string? remaining = null) : base(Describe(kind, remaining))
    {
        Kind = kind;
        Remaining = remaining;
    }

    private static string Describe(EhErrorKind kind, string? remaining) => kind switch
    {
        EhErrorKind.InvalidUrl => "Invalid URL",
        EhErrorKind.NotLoggedIn => "Login required (ExHentai needs the igneous cookie)",
        EhErrorKind.Banned => remaining is { Length: > 0 } r ? $"Access restricted ({r} remaining)" : "Access restricted",
        EhErrorKind.ParseFailed => "Failed to parse the page",
        EhErrorKind.GalleryRemoved => "This gallery has been removed",
        _ => "Error",
    };
}

public enum EhFavoritesSort { DateDesc, DateAsc, Title }

public static class EhFavoritesSortExtensions
{
    public static string Label(this EhFavoritesSort s) => s switch
    {
        EhFavoritesSort.DateDesc => "Date added (newest)",
        EhFavoritesSort.DateAsc => "Date added (oldest)",
        _ => "Title",
    };
}

/// Parameter for the tag / uploader search page (iOS TagSearch / UploaderSearch / CategoryFilter).
public sealed record EhSearchRequest(string Query, string Title)
{
    public static EhSearchRequest Tag(string ns, string tag) => new($"{ns}:\"{tag}$\"", $"{ns}:{tag}");
    public static EhSearchRequest Uploader(string uploader) => new($"uploader:{uploader}", uploader);
    public static EhSearchRequest Category(EhCategory c) => new("language:japanese", $"{c.Raw} (Japanese)");
}

/// The 11 languages offered by the advanced search / tag filter (code, label).
public static class EhLanguages
{
    public static readonly IReadOnlyList<(string Code, string Label)> All =
    [
        ("japanese", "Japanese"), ("english", "English"), ("chinese", "Chinese"), ("korean", "Korean"),
        ("french", "French"), ("german", "German"), ("italian", "Italian"), ("portuguese", "Portuguese"),
        ("russian", "Russian"), ("ukrainian", "Ukrainian"), ("spanish", "Spanish"),
    ];

    /// Language selection → E-H query fragment (null = no restriction). Japanese or 2+ selections exclude the
    /// others (E-H has no OR); a single non-Japanese language is a strict `language:X$` match.
    public static string? BaseQuery(IReadOnlyCollection<string> selected)
    {
        if (selected.Count == 0) return null;
        if (selected.Contains("japanese") || selected.Count >= 2)
            return string.Join(" ", All.Select(l => l.Code).Where(c => !selected.Contains(c))
                .Select(c => $"-language:{c}").OrderBy(s => s, StringComparer.Ordinal));
        return $"language:{selected.First()}$";
    }
}
