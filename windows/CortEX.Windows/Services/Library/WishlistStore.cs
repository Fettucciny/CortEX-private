using System.Text.Json.Nodes;

namespace CortEX.Services.Library;

public sealed record WishlistItem(Guid Id, string Title, string? Author, string? Isbn, string Source, DateTimeOffset AddedDate)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["id"] = Id.ToString().ToUpperInvariant(), ["title"] = Title };
        if (Author is not null) o["author"] = Author;
        if (Isbn is not null) o["isbn"] = Isbn;
        o["source"] = Source;
        o["addedDate"] = DownloadedGallery.ToRefSeconds(AddedDate);
        return o;
    }

    public static WishlistItem? FromJson(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        try
        {
            return new WishlistItem(
                Guid.TryParse(o["id"]?.GetValue<string>(), out var g) ? g : Guid.NewGuid(),
                o["title"]!.GetValue<string>(),
                o["author"]?.GetValue<string>(),
                o["isbn"]?.GetValue<string>(),
                o["source"]?.GetValue<string>() ?? "manual",
                o["addedDate"] is JsonValue v && v.TryGetValue<double>(out var d) ? DownloadedGallery.FromRefSeconds(d) : DateTimeOffset.UtcNow);
        }
        catch { return null; }
    }
}

/// Wishlist (iOS WishlistStore): wishlist.json, newest first.
public sealed class WishlistStore
{
    public static WishlistStore Shared { get; } = new();
    private readonly object _gate = new();
    private readonly List<WishlistItem> _items = Load();

    public event Action? Changed;

    public List<WishlistItem> Items { get { lock (_gate) return [.. _items]; } }

    private static List<WishlistItem> Load()
    {
        try
        {
            if (File.Exists(LibraryPaths.WishlistFile) && JsonNode.Parse(File.ReadAllBytes(LibraryPaths.WishlistFile)) is JsonArray a)
                return a.Select(WishlistItem.FromJson).OfType<WishlistItem>().ToList();
        }
        catch { }
        return [];
    }

    /// Returns false when the title is empty or the item already exists (same ISBN or same title).
    public bool Add(string title, string? author, string? isbn, string source)
    {
        title = title.Trim();
        if (title.Length == 0) return false;
        lock (_gate)
        {
            if (_items.Any(i => (isbn is { Length: > 0 } && i.Isbn == isbn) || i.Title == title)) return false;
            _items.Insert(0, new WishlistItem(Guid.NewGuid(), title, author, isbn, source, DateTimeOffset.UtcNow));
        }
        Save();
        return true;
    }

    public void Remove(Guid id)
    {
        lock (_gate) _items.RemoveAll(i => i.Id == id);
        Save();
    }

    private void Save()
    {
        string json;
        lock (_gate) json = new JsonArray(_items.Select(i => (JsonNode)i.ToJson()).ToArray()).ToJsonString();
        Changed?.Invoke();
        _ = Task.Run(() =>
        {
            try
            {
                var tmp = LibraryPaths.WishlistFile + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, LibraryPaths.WishlistFile, overwrite: true);
            }
            catch { }
        });
    }
}

/// ISBN → title/author (iOS BookInfoFetcher): openBD first, then Google Books.
public static class BookInfoFetcher
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// Digits only: 13 digits starting 978/979, or 10 digits.
    public static string? NormalizeIsbn(string text)
    {
        var digits = new string(text.Where(c => char.IsAsciiDigit(c) || c is 'X' or 'x').ToArray()).ToUpperInvariant();
        if (digits.Length == 13 && (digits.StartsWith("978") || digits.StartsWith("979")) && digits.All(char.IsAsciiDigit)) return digits;
        if (digits.Length == 10) return digits;
        return null;
    }

    public static async Task<(string Title, string? Author)?> Fetch(string isbn, CancellationToken ct = default)
    {
        try
        {
            var json = await Http.GetStringAsync($"https://api.openbd.jp/v1/get?isbn={Uri.EscapeDataString(isbn)}", ct).ConfigureAwait(false);
            if (JsonNode.Parse(json) is JsonArray a && a.Count > 0 && a[0]?["summary"] is JsonObject s
                && s["title"]?.GetValue<string>() is { Length: > 0 } t)
                return (t, s["author"]?.GetValue<string>() is { Length: > 0 } au ? au : null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        try
        {
            var json = await Http.GetStringAsync($"https://www.googleapis.com/books/v1/volumes?q=isbn:{Uri.EscapeDataString(isbn)}", ct).ConfigureAwait(false);
            if (JsonNode.Parse(json)?["items"] is JsonArray items && items.Count > 0 && items[0]?["volumeInfo"] is JsonObject v
                && v["title"]?.GetValue<string>() is { Length: > 0 } t)
            {
                var authors = v["authors"] is JsonArray aa ? string.Join(", ", aa.Select(x => x?.GetValue<string>()).OfType<string>()) : null;
                return (t, string.IsNullOrEmpty(authors) ? null : authors);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        return null;
    }
}
