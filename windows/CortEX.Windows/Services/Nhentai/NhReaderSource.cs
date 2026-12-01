using CortEX.Services.Reader;

namespace CortEX.Services.Nhentai;

/// nhentai gallery for the reader. Pages: local download file (library hook) -> ImageCache -> CDN
/// fallback chain with progress. Low-quality mode (`onlineQualityMode` <= 1) serves the thumbnails.
public sealed class NhReaderSource : IReaderSource
{
    private NhGallery _gallery;
    private Task? _detailLoad;
    private readonly object _gate = new();

    public NhReaderSource(NhGallery gallery)
    {
        _gallery = gallery;
        ReadHistoryStore.MarkRead(ReadHistoryStore.NhKey(gallery.Id));
    }

    public NhGallery Gallery => _gallery;
    public string Id => $"nh:{_gallery.Id}";
    public string Title => _gallery.DisplayTitle;
    public int PageCount => Math.Max(_gallery.NumPages, _gallery.Images?.Pages.Count ?? 0);
    public event Action? PageCountChanged;

    public string? SourceLanguage => LanguageCode(_gallery);

    /// Translation source language: the first language tag other than translated / rewrite, else tag ids.
    public static string? LanguageCode(NhGallery g)
    {
        var name = g.LanguageNames.Select(n => n.ToLowerInvariant()).FirstOrDefault(n => n != "translated" && n != "rewrite");
        name ??= g.TagIDs switch
        {
            { } ids when ids.Contains(NhTagIds.English) => "english",
            { } ids when ids.Contains(NhTagIds.Chinese) => "chinese",
            { } ids when ids.Contains(NhTagIds.Japanese) => "japanese",
            _ => null,
        };
        return name switch { "japanese" => "ja", "english" => "en", "chinese" => "zh-Hans", _ => null };
    }

    /// List items have no page data: fetch the full gallery once.
    private Task EnsureDetailAsync()
    {
        if (_gallery.Images?.Pages.Count > 0) return Task.CompletedTask;
        lock (_gate)
        {
            return _detailLoad ??= Task.Run(async () =>
            {
                try
                {
                    var before = PageCount;
                    _gallery = await NhentaiClient.FetchGalleryAsync(_gallery.Id);
                    if (PageCount != before) PageCountChanged?.Invoke();
                }
                catch (Exception e)
                {
                    LogManager.Shared.Log("nhLoad", $"reader detail load failed id={_gallery.Id}: {e.Message}");
                    lock (_gate) _detailLoad = null;
                }
            });
        }
    }

    /// Start loading page metadata early (the reader may call it right after opening).
    public Task PrepareAsync() => EnsureDetailAsync();

    private NhPage? PageAt(int index) =>
        _gallery.Images?.Pages is { } p && index >= 0 && index < p.Count ? p[index] : null;

    private static bool LowQuality => Settings.GetInt(Keys.OnlineQualityMode, 2) <= 1;

    public async Task<byte[]?> LoadPageAsync(int index, IProgress<double>? progress, CancellationToken ct)
    {
        await EnsureDetailAsync();
        if (LowQuality) return await LoadThumbAsync(index, ct);
        if (NhHooks.LocalPagePath?.Invoke(_gallery.Id, index) is { } local && File.Exists(local))
        {
            try { return await File.ReadAllBytesAsync(local, ct); } catch (IOException) { }
        }
        var page = PageAt(index);
        if (page is null && _gallery.NumPages <= index) return null;
        var ext = page?.Ext ?? "jpg";
        var key = NhentaiClient.ImageURL(_gallery.MediaId, index + 1, ext, page?.Path);
        if (ImageCache.Shared.Memory(key) is { } m) return m;
        if (await Task.Run(() => ImageCache.Shared.Disk(key), ct) is { } d) { ImageCache.Shared.Store(key, d, disk: false); return d; }
        try
        {
            var data = await NhentaiClient.FetchPageImageAsync(_gallery.Id, _gallery.MediaId, index + 1, ext, page?.Path, progress, ct);
            ImageCache.Shared.Store(key, data);
            return data;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            LogManager.Shared.Log("nhLoad", $"page {index + 1} of {_gallery.Id} failed: {e.Message}");
            return null;
        }
    }

    public async Task<byte[]?> ReloadPageAsync(int index, CancellationToken ct)
    {
        await EnsureDetailAsync();
        var page = PageAt(index);
        var key = NhentaiClient.ImageURL(_gallery.MediaId, index + 1, page?.Ext ?? "jpg", page?.Path);
        try
        {
            var data = await NhentaiClient.FetchPageImageAsync(_gallery.Id, _gallery.MediaId, index + 1, page?.Ext ?? "jpg", page?.Path, null, ct);
            ImageCache.Shared.Store(key, data);
            return data;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    public async Task<byte[]?> LoadThumbAsync(int index, CancellationToken ct)
    {
        await EnsureDetailAsync();
        var page = PageAt(index);
        var key = NhentaiClient.ThumbCacheKey(_gallery.MediaId, index + 1);
        return await ImageCache.Shared.Get(key, async c =>
            await NhentaiClient.FetchReaderThumbAsync(_gallery.Id, _gallery.MediaId, index + 1, page?.Ext ?? "jpg", page?.ThumbPath, c), ct);
    }

    public void OnPageShown(int index) => NhHooks.LastPage(_gallery.Id, index);
}
