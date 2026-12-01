using System.Text.Json.Nodes;
using CortEX.Services.EHentai;
using CortEX.Services.Nhentai;

namespace CortEX.Services.Library;

/// E-H browsing history entry (history.json).
public sealed class HistoryEntry
{
    public long Gid { get; set; }
    public string Token { get; set; } = "";
    public string Title { get; set; } = "";
    public string? CoverURL { get; set; }
    public string? Category { get; set; }
    public double Rating { get; set; }
    public int PageCount { get; set; }
    public int LastReadPage { get; set; }
    public DateTimeOffset ViewedDate { get; set; }

    public EhGallery ToGallery() => new()
    {
        Gid = Gid, Token = Token, Title = Title, CoverURL = CoverURL, Category = Category, Rating = Rating, PageCount = PageCount,
    };

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["gid"] = Gid, ["token"] = Token, ["title"] = Title };
        if (CoverURL is not null) o["coverURL"] = CoverURL;
        if (Category is not null) o["category"] = Category;
        o["rating"] = Rating;
        o["pageCount"] = PageCount;
        o["lastReadPage"] = LastReadPage;
        o["viewedDate"] = DownloadedGallery.ToRefSeconds(ViewedDate);
        return o;
    }

    public static HistoryEntry? FromJson(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        try
        {
            return new HistoryEntry
            {
                Gid = o["gid"]!.GetValue<long>(),
                Token = o["token"]?.GetValue<string>() ?? "",
                Title = o["title"]?.GetValue<string>() ?? "",
                CoverURL = o["coverURL"]?.GetValue<string>(),
                Category = o["category"]?.GetValue<string>(),
                Rating = o["rating"] is JsonValue r && r.TryGetValue<double>(out var rd) ? rd : 0,
                PageCount = o["pageCount"] is JsonValue p && p.TryGetValue<int>(out var pi) ? pi : 0,
                LastReadPage = o["lastReadPage"] is JsonValue l && l.TryGetValue<int>(out var li) ? li : 0,
                ViewedDate = o["viewedDate"] is JsonValue v && v.TryGetValue<double>(out var vd) ? DownloadedGallery.FromRefSeconds(vd) : DateTimeOffset.UtcNow,
            };
        }
        catch { return null; }
    }
}

/// nhentai browsing history entry (history_nh.json).
public sealed class NhHistoryEntry
{
    public required NhGallery Gallery { get; set; }
    public int LastReadPage { get; set; }
    public DateTimeOffset ViewedDate { get; set; }

    public JsonObject ToJson() => new()
    {
        ["gallery"] = Gallery.ToJson(),
        ["lastReadPage"] = LastReadPage,
        ["viewedDate"] = DownloadedGallery.ToRefSeconds(ViewedDate),
    };

    public static NhHistoryEntry? FromJson(JsonNode? n)
    {
        if (n is not JsonObject o || NhGallery.FromJson(o["gallery"]) is not { Id: > 0 } g) return null;
        return new NhHistoryEntry
        {
            Gallery = g,
            LastReadPage = o["lastReadPage"] is JsonValue l && l.TryGetValue<int>(out var li) ? li : 0,
            ViewedDate = o["viewedDate"] is JsonValue v && v.TryGetValue<double>(out var vd) ? DownloadedGallery.FromRefSeconds(vd) : DateTimeOffset.UtcNow,
        };
    }
}

/// One row of the merged history list.
public sealed record HistoryItem(string Id, HistoryEntry? Eh, NhHistoryEntry? Nh)
{
    public DateTimeOffset ViewedDate => Eh?.ViewedDate ?? Nh!.ViewedDate;
    public string Title => Eh?.Title ?? Nh!.Gallery.DisplayTitle;
    public int LastReadPage => Eh?.LastReadPage ?? Nh!.LastReadPage;
    public int PageCount => Eh?.PageCount ?? Math.Max(Nh!.Gallery.NumPages, Nh.Gallery.Images?.Pages.Count ?? 0);
}

/// Browsing history (iOS HistoryManager): newest first, 500 entries per site, saved after each change.
public sealed class HistoryManager
{
    public static HistoryManager Shared { get; } = new();
    public const int Limit = 500;

    private readonly object _gate = new();
    private List<HistoryEntry>? _eh;
    private List<NhHistoryEntry>? _nh;
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    /// Raised on the UI thread after a change.
    public event Action? Changed;

    private List<HistoryEntry> Eh => _eh ??= LoadEh();
    private List<NhHistoryEntry> Nh => _nh ??= LoadNh();

    private static List<HistoryEntry> LoadEh()
    {
        try
        {
            if (File.Exists(LibraryPaths.HistoryFile) && JsonNode.Parse(File.ReadAllBytes(LibraryPaths.HistoryFile)) is JsonArray a)
                return a.Select(HistoryEntry.FromJson).OfType<HistoryEntry>().ToList();
        }
        catch (Exception e) { LogManager.Shared.Log("History", $"load failed: {e.Message}"); }
        return [];
    }

    private static List<NhHistoryEntry> LoadNh()
    {
        try
        {
            if (File.Exists(LibraryPaths.NhHistoryFile) && JsonNode.Parse(File.ReadAllBytes(LibraryPaths.NhHistoryFile)) is JsonArray a)
                return a.Select(NhHistoryEntry.FromJson).OfType<NhHistoryEntry>().ToList();
        }
        catch (Exception e) { LogManager.Shared.Log("History", $"nh load failed: {e.Message}"); }
        return [];
    }

    public List<HistoryEntry> EhEntries { get { lock (_gate) return [.. Eh]; } }
    public List<NhHistoryEntry> NhEntries { get { lock (_gate) return [.. Nh]; } }

    /// Both lists by viewedDate, newest first. Ids "eh_<gid>" / "nh_<id>".
    public List<HistoryItem> Merged()
    {
        lock (_gate)
        {
            return Eh.Select(e => new HistoryItem($"eh_{e.Gid}", e, null))
                .Concat(Nh.Select(n => new HistoryItem($"nh_{n.Gallery.Id}", null, n)))
                .OrderByDescending(i => i.ViewedDate).ToList();
        }
    }

    public bool IsEmpty { get { lock (_gate) return Eh.Count == 0 && Nh.Count == 0; } }

    public void Record(EhGallery g, int page = 0)
    {
        lock (_gate)
        {
            var list = Eh;
            var i = list.FindIndex(e => e.Gid == g.Gid);
            HistoryEntry entry;
            if (i >= 0)
            {
                entry = list[i];
                list.RemoveAt(i);
                entry.ViewedDate = DateTimeOffset.UtcNow;
                entry.LastReadPage = Math.Max(entry.LastReadPage, page);
                entry.Title = g.Title;
                entry.CoverURL = g.CoverURL ?? entry.CoverURL;
                if (g.PageCount > 0) entry.PageCount = g.PageCount;
                if (g.Category is not null) entry.Category = g.Category;
                if (g.Rating > 0) entry.Rating = g.Rating;
                if (g.Token.Length > 0) entry.Token = g.Token;
            }
            else
            {
                entry = new HistoryEntry
                {
                    Gid = g.Gid, Token = g.Token, Title = g.Title, CoverURL = g.CoverURL, Category = g.Category,
                    Rating = g.Rating, PageCount = g.PageCount, LastReadPage = page, ViewedDate = DateTimeOffset.UtcNow,
                };
            }
            list.Insert(0, entry);
            if (list.Count > Limit) list.RemoveRange(Limit, list.Count - Limit);
        }
        SaveEh();
    }

    public void RecordNh(NhGallery g, int page = 0)
    {
        lock (_gate)
        {
            var list = Nh;
            var i = list.FindIndex(e => e.Gallery.Id == g.Id);
            var last = page;
            if (i >= 0)
            {
                last = Math.Max(list[i].LastReadPage, page);
                // keep richer data when the new gallery is a list stub
                if (g.Images is null && list[i].Gallery.Images is not null && g.Tags is null) g = list[i].Gallery;
                list.RemoveAt(i);
            }
            list.Insert(0, new NhHistoryEntry { Gallery = g, LastReadPage = last, ViewedDate = DateTimeOffset.UtcNow });
            if (list.Count > Limit) list.RemoveRange(Limit, list.Count - Limit);
        }
        SaveNh();
    }

    /// Advance lastReadPage (only forward).
    public void UpdateLastPage(long gid, int page)
    {
        lock (_gate)
        {
            var e = Eh.FirstOrDefault(x => x.Gid == gid);
            if (e is null || page <= e.LastReadPage) return;
            e.LastReadPage = page;
        }
        SaveEh();
    }

    public void UpdateLastPageNh(int id, int page)
    {
        lock (_gate)
        {
            var e = Nh.FirstOrDefault(x => x.Gallery.Id == id);
            if (e is null || page <= e.LastReadPage) return;
            e.LastReadPage = page;
        }
        SaveNh();
    }

    public void Remove(HistoryItem item)
    {
        lock (_gate)
        {
            if (item.Eh is { } e) Eh.RemoveAll(x => x.Gid == e.Gid);
            if (item.Nh is { } n) Nh.RemoveAll(x => x.Gallery.Id == n.Gallery.Id);
        }
        SaveEh();
        SaveNh();
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            Eh.Clear();
            Nh.Clear();
        }
        SaveEh();
        SaveNh();
    }

    private void SaveEh()
    {
        string json;
        lock (_gate) json = new JsonArray(Eh.Select(e => (JsonNode)e.ToJson()).ToArray()).ToJsonString();
        _ = Write(LibraryPaths.HistoryFile, json);
    }

    private void SaveNh()
    {
        string json;
        lock (_gate) json = new JsonArray(Nh.Select(e => (JsonNode)e.ToJson()).ToArray()).ToJsonString();
        _ = Write(LibraryPaths.NhHistoryFile, json);
    }

    private async Task Write(string path, string json)
    {
        await _saveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var tmp = path + ".tmp";
            await File.WriteAllTextAsync(tmp, json).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e) { LogManager.Shared.Log("History", $"save failed: {e.Message}"); }
        finally { _saveGate.Release(); }
        Shell.OnUi(() => Changed?.Invoke());
    }
}
