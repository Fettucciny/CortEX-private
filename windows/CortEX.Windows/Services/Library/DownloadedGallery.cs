using System.Text.Json;
using System.Text.Json.Nodes;

namespace CortEX.Services.Library;

/// One saved gallery (iOS DownloadedGallery), stored as metadata.json in the gallery folder and inside
/// .cortex archives. JSON matches Swift JSONEncoder: dates are seconds since 2001-01-01 (UTC), optional
/// keys are omitted when null, unknown keys are ignored.
public sealed class DownloadedGallery
{
    public long Gid { get; set; }
    public string Token { get; set; } = "";
    public string Title { get; set; } = "";
    public string? CoverFileName { get; set; }
    public int PageCount { get; set; }
    public DateTimeOffset DownloadDate { get; set; } = DateTimeOffset.UtcNow;
    public bool IsComplete { get; set; }
    public List<int> DownloadedPages { get; set; } = [];
    /// null/"ehentai" = E-Hentai, "nhentai", "external", "external_zip"
    public string? Source { get; set; }
    public bool? IsCancelled { get; set; }
    public bool? AutoSaveOnly { get; set; }
    public bool? HasAnimatedWebp { get; set; }
    /// "horizontal" | "vertical"
    public string? ReaderModeOverride { get; set; }
    public List<string>? Tags { get; set; }
    public long? OriginalGid { get; set; }

    /// Windows only, not serialized: folder of an external subfolder gallery / path of an external zip.
    public string? ExternalPath { get; set; }

    public bool IsNhentai => Source == "nhentai" || Token.StartsWith("nh", StringComparison.Ordinal);
    public int? NhentaiId => IsNhentai ? (int)(Gid < 0 ? -Gid : Gid) : null;
    public bool IsExternal => Source is "external" or "external_zip";
    public bool IsExternalZip => Source == "external_zip";

    public bool HasAnimatedTag => Tags?.Any(t => t.ToLowerInvariant().Contains("animated")) ?? false;

    public bool IsAnimatedGallery => HasAnimatedWebp switch
    {
        true => true,
        false => false,
        _ => HasAnimatedTag || Title.Contains("Animated") || Title.Contains("GIF") || Title.Contains("gif") || Title.Contains("🎥"),
    };

    public DownloadedGallery Clone()
    {
        var c = (DownloadedGallery)MemberwiseClone();
        c.DownloadedPages = [.. DownloadedPages];
        c.Tags = Tags is null ? null : [.. Tags];
        return c;
    }

    // MARK: JSON

    /// Apple reference date (2001-01-01T00:00:00Z) in Unix seconds.
    public const double ReferenceDateUnix = 978307200;

    public static double ToRefSeconds(DateTimeOffset d) => d.ToUnixTimeMilliseconds() / 1000.0 - ReferenceDateUnix;
    public static DateTimeOffset FromRefSeconds(double s) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round((s + ReferenceDateUnix) * 1000));

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["gid"] = Gid,
            ["token"] = Token,
            ["title"] = Title,
        };
        if (CoverFileName is not null) o["coverFileName"] = CoverFileName;
        o["pageCount"] = PageCount;
        o["downloadDate"] = ToRefSeconds(DownloadDate);
        o["isComplete"] = IsComplete;
        o["downloadedPages"] = new JsonArray(DownloadedPages.Select(p => (JsonNode)p).ToArray());
        if (Source is not null) o["source"] = Source;
        if (IsCancelled is not null) o["isCancelled"] = IsCancelled;
        if (AutoSaveOnly is not null) o["autoSaveOnly"] = AutoSaveOnly;
        if (HasAnimatedWebp is not null) o["hasAnimatedWebp"] = HasAnimatedWebp;
        if (ReaderModeOverride is not null) o["readerModeOverride"] = ReaderModeOverride;
        if (Tags is not null) o["tags"] = new JsonArray(Tags.Select(t => (JsonNode)t).ToArray());
        if (OriginalGid is not null) o["originalGid"] = OriginalGid;
        return o;
    }

    public string ToJsonString() => ToJson().ToJsonString();

    /// Decode metadata.json. Any missing required key or wrong type = null (the gallery is ignored).
    public static DownloadedGallery? FromJson(string json)
    {
        try { return FromNode(JsonNode.Parse(json)); }
        catch { return null; }
    }

    public static DownloadedGallery? FromBytes(byte[] bytes)
    {
        try { return FromNode(JsonNode.Parse(bytes)); }
        catch { return null; }
    }

    public static DownloadedGallery? FromNode(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        try
        {
            var g = new DownloadedGallery
            {
                Gid = Long(o["gid"]) ?? throw new FormatException(),
                Token = o["token"]!.GetValue<string>(),
                Title = o["title"]!.GetValue<string>(),
                CoverFileName = OptStr(o["coverFileName"]),
                PageCount = (int)(Long(o["pageCount"]) ?? throw new FormatException()),
                DownloadDate = FromRefSeconds(Double(o["downloadDate"]) ?? throw new FormatException()),
                IsComplete = o["isComplete"]!.GetValue<bool>(),
                DownloadedPages = (o["downloadedPages"] as JsonArray ?? throw new FormatException())
                    .Select(n => (int)(Long(n) ?? throw new FormatException())).ToList(),
                Source = OptStr(o["source"]),
                IsCancelled = OptBool(o["isCancelled"]),
                AutoSaveOnly = OptBool(o["autoSaveOnly"]),
                HasAnimatedWebp = OptBool(o["hasAnimatedWebp"]),
                ReaderModeOverride = OptStr(o["readerModeOverride"]) is "horizontal" or "vertical" ? OptStr(o["readerModeOverride"]) : null,
                Tags = o["tags"] is JsonArray ta ? ta.Select(n => n!.GetValue<string>()).ToList() : null,
                OriginalGid = Long(o["originalGid"]),
            };
            return g;
        }
        catch { return null; }
    }

    private static long? Long(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<double>(out var d) && Math.Abs(d % 1) < 1e-9) return (long)d;
        return null;
    }

    private static double? Double(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    private static string? OptStr(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static bool? OptBool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static readonly JsonSerializerOptions Compact = new() { WriteIndented = false };
}

public enum LibrarySortOrder { DateAdded, NameAsc, NameDesc }

public static class LibrarySortOrderExt
{
    public static string Raw(this LibrarySortOrder o) => o switch
    {
        LibrarySortOrder.NameAsc => "nameAsc",
        LibrarySortOrder.NameDesc => "nameDesc",
        _ => "dateAdded",
    };

    public static LibrarySortOrder Parse(string? raw) => raw switch
    {
        "nameAsc" => LibrarySortOrder.NameAsc,
        "nameDesc" => LibrarySortOrder.NameDesc,
        _ => LibrarySortOrder.DateAdded,
    };

    public static string Label(this LibrarySortOrder o) => o switch
    {
        LibrarySortOrder.NameAsc => "Name (A–Z)",
        LibrarySortOrder.NameDesc => "Name (Z–A)",
        _ => "Date added",
    };

    public static IEnumerable<DownloadedGallery> Sorted(this IEnumerable<DownloadedGallery> items, LibrarySortOrder o)
    {
        var cmp = StringComparer.Create(System.Globalization.CultureInfo.CurrentCulture, ignoreCase: true);
        return o switch
        {
            LibrarySortOrder.NameAsc => items.OrderBy(g => g.Title, cmp),
            LibrarySortOrder.NameDesc => items.OrderByDescending(g => g.Title, cmp),
            _ => items.OrderByDescending(g => g.DownloadDate),
        };
    }
}
