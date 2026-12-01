using CortEX.Views.Common;

namespace CortEX.Services.Nhentai;

/// The gallery's language for the cover wedge: language tags (names, or the well-known tag ids that
/// v2 list items carry instead of tags), then the title's markers.
public static class NhLanguage
{
    public static GalleryLanguage? Of(NhGallery g)
    {
        var names = g.LanguageNames.ToList();
        if (g.TagIDs is { } ids)
        {
            if (ids.Contains(NhTagIds.Chinese)) names.Add("chinese");
            if (ids.Contains(NhTagIds.English)) names.Add("english");
            if (ids.Contains(NhTagIds.Japanese)) names.Add("japanese");
        }
        return GalleryLanguageDetector.Detect(names, g.DisplayTitle + " " + g.EnglishTitle);
    }
}
