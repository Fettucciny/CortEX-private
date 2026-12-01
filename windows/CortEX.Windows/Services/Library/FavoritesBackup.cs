using System.Text.Json;
using System.Text.Json.Nodes;
using CortEX.Services.Downloads;
using CortEX.Services.EHentai;
using CortEX.Services.Nhentai;

namespace CortEX.Services.Library;

/// PHOENIX MODE (iOS FavoritesBackup): the local favourites indexes of both sites as one JSON file.
public static class FavoritesBackup
{
    private static void Log(string msg) => LogManager.Shared.Log("Favorites", msg);

    public static (int Eh, int Nh) Counts() => (EhFavoritesCache.Count, NhentaiFavoritesCache.Load().Count);

    /// Writes Documents\CortEX\favorites_backup_<yyyy-MM-dd>.json (pretty printed, keys sorted). Null = nothing to save.
    public static async Task<string?> CreateAsync()
    {
        return await Task.Run(() =>
        {
            var eh = EhFavoritesCache.BackupEntries();
            var nh = NhentaiFavoritesCache.Load();
            if (eh.Count == 0 && nh.Count == 0) { Log("backup: nothing to export"); return null; }
            var root = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["count"] = eh.Count,
                ["entries"] = eh.Select(e => new SortedDictionary<string, object?>(e, StringComparer.Ordinal)).ToList(),
                ["exportDate"] = DateTime.Now.ToString("yyyy-MM-dd"),
            };
            if (nh.Count > 0)
            {
                root["nhentaiEntries"] = nh.Select(g =>
                {
                    var d = new SortedDictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["id"] = g.Id, ["mediaId"] = g.MediaId, ["numPages"] = g.NumPages,
                        ["tags"] = g.Tags?.Select(t => t.Name).ToList() ?? [],
                    };
                    if (g.Title.English is not null) d["titleEnglish"] = g.Title.English;
                    if (g.Title.Japanese is not null) d["titleJapanese"] = g.Title.Japanese;
                    if (g.Title.Pretty is not null) d["titlePretty"] = g.Title.Pretty;
                    return d;
                }).ToList();
            }
            var json = JsonSerializer.Serialize(root, new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            Directory.CreateDirectory(LibraryPaths.DocumentsCortex);
            var path = Path.Combine(LibraryPaths.DocumentsCortex, $"favorites_backup_{DateTime.Now:yyyy-MM-dd}.json");
            File.WriteAllText(path, json);
            Settings.Set(LibraryKeys.PhoenixBackupDone, true);
            Log($"backup written: E-H {eh.Count}, nhentai {nh.Count}");
            return path;
        }).ConfigureAwait(false);
    }

    /// Adds entries not in the local caches (server favourites are untouched). Returns the number added.
    public static async Task<int> RestoreAsync(string path)
    {
        return await Task.Run(() =>
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(File.ReadAllBytes(path)); }
            catch (Exception e) { Log($"restore: decode failed: {e.Message}"); return 0; }
            using (doc)
            {
                var added = 0;
                if (doc.RootElement.TryGetProperty("entries", out var entries))
                    added += EhFavoritesCache.ImportBackupEntries(entries);
                if (doc.RootElement.TryGetProperty("nhentaiEntries", out var nh) && nh.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<NhGallery>();
                    foreach (var e in nh.EnumerateArray())
                    {
                        try
                        {
                            string? S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                            list.Add(new NhGallery
                            {
                                Id = e.GetProperty("id").GetInt32(),
                                MediaId = S("mediaId") ?? "",
                                Title = new NhTitle(S("titleEnglish"), S("titleJapanese"), S("titlePretty")),
                                Images = new NhImages([], null, null),
                                NumPages = e.TryGetProperty("numPages", out var np) && np.ValueKind == JsonValueKind.Number ? np.GetInt32() : 0,
                            });
                        }
                        catch { }
                    }
                    added += NhentaiFavoritesCache.Import(list);
                }
                Log($"restore: {added} entries added");
                return added;
            }
        }).ConfigureAwait(false);
    }
}
