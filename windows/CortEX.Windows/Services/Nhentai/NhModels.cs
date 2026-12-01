using System.Text.Json;
using System.Text.Json.Nodes;

namespace CortEX.Services.Nhentai;

/// Titles of a gallery (all optional).
public sealed record NhTitle(string? English, string? Japanese, string? Pretty)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject();
        if (English is not null) o["english"] = English;
        if (Japanese is not null) o["japanese"] = Japanese;
        if (Pretty is not null) o["pretty"] = Pretty;
        return o;
    }

    public static NhTitle FromJson(JsonObject o) =>
        new(NhJson.Str(o, "english"), NhJson.Str(o, "japanese"), NhJson.Str(o, "pretty"));
}

/// One page (or the cover / thumbnail) of a gallery. `T`: j=jpg, p=png, g=gif, w=webp.
public sealed record NhPage(string T, int W, int H, string? Path = null, string? ThumbPath = null)
{
    /// File extension: from `Path` when present, else from `T`.
    public string Ext
    {
        get
        {
            if (Path is { } p)
            {
                var dot = p.LastIndexOf('.');
                if (dot >= 0 && dot < p.Length - 1) return p[(dot + 1)..];
            }
            return T switch { "p" => "png", "g" => "gif", "w" => "webp", _ => "jpg" };
        }
    }

    public static NhPage FromJson(JsonObject o)
    {
        var path = NhJson.Str(o, "path");
        // v2 writes "thumbnail"; the app's own cache writes "thumbPath" (read both: iOS lost it on round-trip).
        var thumb = NhJson.Str(o, "thumbnail") ?? NhJson.Str(o, "thumbPath");
        if (NhJson.Int(o, "width") is int width)
        {
            var t = path switch
            {
                { } p when p.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) => "w",
                { } p when p.EndsWith(".png", StringComparison.OrdinalIgnoreCase) => "p",
                { } p when p.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) => "g",
                _ => "j",
            };
            return new NhPage(t, width, NhJson.Int(o, "height") ?? 0, path, thumb);
        }
        return new NhPage(NhJson.Str(o, "t") ?? "j", NhJson.Int(o, "w") ?? 0, NhJson.Int(o, "h") ?? 0, path, thumb);
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["t"] = T, ["w"] = W, ["h"] = H };
        if (Path is not null) o["path"] = Path;
        if (ThumbPath is not null) o["thumbPath"] = ThumbPath;
        return o;
    }
}

public sealed record NhImages(IReadOnlyList<NhPage> Pages, NhPage? Cover, NhPage? Thumbnail)
{
    public static NhImages FromJson(JsonObject o)
    {
        var pages = (o["pages"] as JsonArray)?.OfType<JsonObject>().Select(NhPage.FromJson).ToList() ?? [];
        return new NhImages(pages,
            o["cover"] is JsonObject c ? NhPage.FromJson(c) : null,
            o["thumbnail"] is JsonObject t ? NhPage.FromJson(t) : null);
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["pages"] = new JsonArray(Pages.Select(p => (JsonNode)p.ToJson()).ToArray()) };
        if (Cover is not null) o["cover"] = Cover.ToJson();
        if (Thumbnail is not null) o["thumbnail"] = Thumbnail.ToJson();
        return o;
    }
}

/// A tag. `Type`: tag, artist, group, parody, character, language, category.
public sealed record NhTag(int Id, string Type, string Name, string? Url = null, int? Count = null, string? Slug = null)
{
    public static NhTag? FromJson(JsonObject o)
    {
        if (NhJson.Int(o, "id") is not int id) return null;
        return new NhTag(id, NhJson.Str(o, "type") ?? "tag", NhJson.Str(o, "name") ?? "",
            NhJson.Str(o, "url"), NhJson.Int(o, "count"), NhJson.Str(o, "slug"));
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["id"] = Id, ["type"] = Type, ["name"] = Name };
        if (Url is not null) o["url"] = Url;
        if (Count is not null) o["count"] = Count;
        if (Slug is not null) o["slug"] = Slug;
        return o;
    }
}

/// An nhentai gallery. Decodes API v1, v2 (list items and full galleries) and the app's cache encoding.
/// Equality is by id only.
public sealed class NhGallery : IEquatable<NhGallery>
{
    public int Id { get; init; }
    public string MediaId { get; init; } = "";
    public NhTitle Title { get; init; } = new(null, null, null);
    public NhImages? Images { get; init; }
    public int NumPages { get; init; }
    public IReadOnlyList<NhTag>? Tags { get; init; }
    /// v2 list items: cover thumbnail path, e.g. "galleries/123/thumb.webp".
    public string? ThumbnailPath { get; init; }
    /// Numeric tag ids (v2 list items have only these).
    public IReadOnlyList<int>? TagIDs { get; init; }

    public string DisplayTitle => Title.Japanese ?? Title.English ?? Title.Pretty ?? Id.ToString();
    public string EnglishTitle => Title.English ?? Title.Pretty ?? Id.ToString();

    public IEnumerable<NhTag> TagsOfType(string type) =>
        Tags?.Where(t => t.Type == type) ?? [];

    public IEnumerable<string> LanguageNames => TagsOfType("language").Select(t => t.Name);

    public bool Equals(NhGallery? other) => other is not null && other.Id == Id;
    public override bool Equals(object? obj) => obj is NhGallery g && g.Id == Id;
    public override int GetHashCode() => Id;
    public override string ToString() => DisplayTitle;

    public static NhGallery? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        int id = 0;
        if (o["id"] is JsonValue idv)
        {
            if (idv.TryGetValue<int>(out var i)) id = i;
            else if (idv.TryGetValue<long>(out var l)) id = (int)l;
            else if (idv.TryGetValue<double>(out var d)) id = (int)d;
            else if (idv.TryGetValue<string>(out var s) && int.TryParse(s, out var si)) id = si;
        }
        var mediaId = o["media_id"] is JsonValue mv
            ? (mv.TryGetValue<string>(out var ms) ? ms : mv.ToJsonString())
            : null;
        if (mediaId is null) return null;

        NhTitle title = o["title"] is JsonObject to
            ? NhTitle.FromJson(to)
            : new NhTitle(NhJson.Str(o, "english_title"), NhJson.Str(o, "japanese_title"), NhJson.Str(o, "english_title"));

        NhImages? images;
        if (o["images"] is JsonObject io) images = NhImages.FromJson(io);
        else
        {
            var pages = (o["pages"] as JsonArray)?.OfType<JsonObject>().Select(NhPage.FromJson).ToList() ?? [];
            var cover = o["cover"] is JsonObject co ? NhPage.FromJson(co) : null;
            var thumb = o["thumbnail"] is JsonObject tho ? NhPage.FromJson(tho) : null;
            images = pages.Count > 0 || cover is not null ? new NhImages(pages, cover, thumb) : null;
        }

        var tags = (o["tags"] as JsonArray)?.OfType<JsonObject>().Select(NhTag.FromJson).OfType<NhTag>().ToList();
        List<int>? tagIds = IntList(o["tag_ids"]) ?? IntList(o["tagIDs"]) ?? tags?.Select(t => t.Id).ToList();
        var thumbPath = NhJson.Str(o, "thumbnail") ?? NhJson.Str(o, "thumbnailPath");

        return new NhGallery
        {
            Id = id, MediaId = mediaId, Title = title, Images = images,
            NumPages = NhJson.Int(o, "num_pages") ?? 0, Tags = tags, ThumbnailPath = thumbPath, TagIDs = tagIds,
        };
    }

    private static List<int>? IntList(JsonNode? n) =>
        n is JsonArray a ? a.Select(x => x is JsonValue v && v.TryGetValue<int>(out var i) ? i : (int?)null).OfType<int>().ToList() : null;

    /// The app's encoding (favorites cache, history file): id, media_id, title, images, num_pages, tags, thumbnailPath, tagIDs.
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["id"] = Id, ["media_id"] = MediaId, ["title"] = Title.ToJson() };
        if (Images is not null) o["images"] = Images.ToJson();
        o["num_pages"] = NumPages;
        if (Tags is not null) o["tags"] = new JsonArray(Tags.Select(t => (JsonNode)t.ToJson()).ToArray());
        if (ThumbnailPath is not null) o["thumbnailPath"] = ThumbnailPath;
        if (TagIDs is not null) o["tagIDs"] = new JsonArray(TagIDs.Select(i => (JsonNode)i).ToArray());
        return o;
    }

    public static List<NhGallery> ListFromJson(JsonNode? node) =>
        node is JsonArray a ? a.Select(FromJson).OfType<NhGallery>().Where(g => g.Id > 0).ToList() : [];

    public static JsonArray ListToJson(IEnumerable<NhGallery> list) =>
        new(list.Select(g => (JsonNode)g.ToJson()).ToArray());

    /// Stub used when only id/title are known (downloads, backups): the detail page refetches.
    public static NhGallery Stub(int id, string mediaId = "", string? title = null, int numPages = 0) =>
        new() { Id = id, MediaId = mediaId, Title = new NhTitle(null, title, null), NumPages = numPages };
}

/// Shape of /api/v2/search, /api/v2/galleries, /api/v2/favorites.
public sealed record NhSearchResult(List<NhGallery> Result, int NumPages, int PerPage, int? Total)
{
    public static NhSearchResult Parse(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new NhentaiException("nhentai: unexpected search response");
        var list = NhGallery.ListFromJson(root["result"]);
        return new NhSearchResult(list, NhJson.Int(root, "num_pages") ?? 0, NhJson.Int(root, "per_page") ?? 0, NhJson.Int(root, "total"));
    }
}

/// Sort for browsing and search (persisted as `nhSortMode`).
public enum NhSortMode { Recent, PopularToday, PopularWeek, Popular }

public static class NhSortModeExt
{
    public static string RawValue(this NhSortMode m) => m switch
    {
        NhSortMode.PopularToday => "popular-today",
        NhSortMode.PopularWeek => "popular-week",
        NhSortMode.Popular => "popular",
        _ => "recent",
    };

    public static string? ApiSort(this NhSortMode m) => m == NhSortMode.Recent ? null : m.RawValue();

    public static string ShortLabel(this NhSortMode m) => m switch
    {
        NhSortMode.PopularToday => "Today",
        NhSortMode.PopularWeek => "Week",
        NhSortMode.Popular => "All time",
        _ => "Recent",
    };

    public static string Label(this NhSortMode m) => m switch
    {
        NhSortMode.PopularToday => "Popular today",
        NhSortMode.PopularWeek => "Popular this week",
        NhSortMode.Popular => "Popular all time",
        _ => "Recent",
    };

    public static NhSortMode FromRaw(string? raw) => raw switch
    {
        "popular-today" => NhSortMode.PopularToday,
        "popular-week" => NhSortMode.PopularWeek,
        "popular" => NhSortMode.Popular,
        _ => NhSortMode.Recent,
    };

    public static readonly NhSortMode[] All = [NhSortMode.Recent, NhSortMode.PopularToday, NhSortMode.PopularWeek, NhSortMode.Popular];
}

/// Tag search (tapping a tag chip): query "type:name-with-dashes".
public sealed record NhTagSearch(string Type, string Name)
{
    public string Query => $"{Type}:{Name.Replace(' ', '-')}";
    public string DisplayTitle => $"{Type}: {Name}";
}

/// Well-known tag ids.
public static class NhTagIds
{
    public const int AiGenerated = 145703;
    public const int FullColor = 20905;
    public const int Chinese = 29963;
    public const int English = 12227;
    public const int Japanese = 6346;
}

public class NhentaiException(string message, int status = 0) : Exception(message)
{
    public int Status { get; } = status;
}

/// Authenticated request failure; the message is shown to the user.
public sealed class NhAuthFetchException(int status, string detail) : NhentaiException(Describe(status, detail), status)
{
    public string Detail { get; } = detail;

    private static string Describe(int s, string detail) => s switch
    {
        401 or 403 => $"nhentai rejected the login (HTTP {s}). Log in to nhentai again in Settings.",
        429 => "nhentai rate limit (HTTP 429). Wait a minute and try again.",
        0 => $"nhentai request failed: {detail}",
        _ => $"nhentai returned HTTP {s}",
    };
}

internal static class NhJson
{
    public static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static int? Int(JsonObject o, string key)
    {
        if (o[key] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return (int)l;
        if (v.TryGetValue<double>(out var d)) return (int)d;
        if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var si)) return si;
        return null;
    }

    public static readonly JsonSerializerOptions Indented = new() { WriteIndented = false };
}
