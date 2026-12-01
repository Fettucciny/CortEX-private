using System.Runtime.CompilerServices;
using CortEX.Services.AppShell;
using CortEX.Services.Reader;

namespace CortEX.Services.EHentai;

/// The E-Hentai side of the shared ShellHooks (settings favourites rows, lock-screen cover wall,
/// character census, cortex://reader/online). Only assigns delegates; nothing runs at load time.
/// LogoutAll and the download / history hooks are wired elsewhere.
public static class EhShellHooks
{
#pragma warning disable CA2255 // module initializer in an app is intended here
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Init()
    {
        ShellHooks.EhFavoritesCacheCount = () => EhFavoritesCache.Count;
        ShellHooks.ReloadAllFavorites = (progress, ct) => EhFavoritesModel.Shared.FullRefreshFromServerAsync(progress, ct);
        ShellHooks.EhFavoriteCoverUrls = () => EhFavoritesCache.All.Select(g => g.CoverURL).OfType<string>().ToList();
        ShellHooks.CensusEhFavorites = CensusAsync;
        ShellHooks.OpenOnlineReader = OpenOnlineReader;
    }

    /// cortex://reader/online: stub gallery "(cortex debug)", 999 pages, host from the link.
    private static void OpenOnlineReader(long gid, string token, int page, bool isExhentai)
    {
        var stub = new EhGallery { Gid = gid, Token = token, Title = "(cortex debug)", PageCount = 999 };
        var host = isExhentai ? EhHost.ExHentai : EhHost.EHentai;
        Shell.OpenReader(new EhReaderSource(stub, host), Math.Max(0, page), LaunchRoute.UrlSchemeOnline);
    }

    /// Favourites with their characters. fetchAllTags: refresh every favourite's tags through api.php
    /// (first run); otherwise only favourites whose cached tags are empty. Tags are written back.
    private static async Task<IReadOnlyList<CensusGallery>> CensusAsync(bool fetchAllTags, CancellationToken ct)
    {
        await EhFavoritesCache.BackfillTagsAsync(all: fetchAllTags, ct).ConfigureAwait(false);
        return EhFavoritesCache.All.Select(g => new CensusGallery(
            "ehentai", g.Gid, g.Title, g.CoverURL,
            g.Tags.Where(t => t.StartsWith("character:", StringComparison.Ordinal)).Select(t => t["character:".Length..]).Distinct().ToList(),
            () => Shell.OnUi(() => Shell.Navigate(typeof(Views.EHentai.EhGalleryDetailPage), g, AppTab.Favorites))))
            .ToList();
    }
}
