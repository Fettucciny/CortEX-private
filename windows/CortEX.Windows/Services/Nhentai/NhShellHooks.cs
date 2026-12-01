using System.Runtime.CompilerServices;
using CortEX.Services.AppShell;

namespace CortEX.Services.Nhentai;

/// nhentai's part of ShellHooks (lock-screen cover wall, character census). Only assigns delegates;
/// LogoutAll is set by the lead.
internal static class NhShellHooks
{
#pragma warning disable CA2255 // module initializer in an app: only assigns delegates
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Init()
    {
        ShellHooks.NhFavoriteCoverUrls = FavoriteCoverUrls;
        ShellHooks.CensusNhFavorites = CensusAsync;
    }

    /// Card cover URLs (the ImageCache keys) of the cached favourites.
    private static IEnumerable<string> FavoriteCoverUrls() =>
        NhentaiFavoritesCache.Load().Select(NhentaiClient.CardCoverURL).OfType<string>().ToList();

    /// Favourites with their character tags. API list items carry only tag ids: those are resolved
    /// through the tag cache (nhTagInfoCache.v1) and GET /api/v2/tags/ids (at most 300 new ids per run).
    private static async Task<IReadOnlyList<CensusGallery>> CensusAsync(CancellationToken ct)
    {
        var favorites = NhentaiFavoritesCache.Load();
        var cache = ForYouRecommender.LoadTagCache();
        foreach (var t in favorites.SelectMany(f => f.Tags ?? [])) cache[t.Id] = (t.Type, t.Name);
        var unresolved = favorites.Where(f => f.Tags is not { Count: > 0 })
            .SelectMany(f => f.TagIDs ?? []).Where(id => !cache.ContainsKey(id)).Distinct().ToList();
        if (unresolved.Count > 0)
        {
            foreach (var (id, info) in await ForYouRecommender.ResolveTagsAsync(unresolved, ct)) cache[id] = info;
            ForYouRecommender.SaveTagCache(cache);
        }
        var result = new List<CensusGallery>();
        foreach (var g in favorites)
        {
            var characters = g.Tags is { Count: > 0 } tags
                ? tags.Where(t => t.Type == "character").Select(t => t.Name)
                : (g.TagIDs ?? []).Select(id => cache.TryGetValue(id, out var i) ? i : default)
                    .Where(i => i.Type == "character").Select(i => i.Name);
            var gallery = g;
            result.Add(new CensusGallery("nhentai", g.Id, g.DisplayTitle, NhentaiClient.CardCoverURL(g),
                characters.Distinct().ToList(),
                () => Shell.Navigate(typeof(Views.Nhentai.NhentaiDetailPage), gallery)));
        }
        return result;
    }
}
