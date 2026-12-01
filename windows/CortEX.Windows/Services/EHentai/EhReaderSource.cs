using CortEX.Services.Reader;

namespace CortEX.Services.EHentai;

/// Online E-H gallery for the reader. Pages: /s/ page URL (from the gallery's detail pages) → image URL
/// (cached per page) → bytes through ImageCache; on failure the image page is re-read with the `nl`
/// mirror token. Thumbnails come from the sprite sheets.
public sealed class EhReaderSource : IReaderSource
{
    private readonly EhGalleryContext _ctx;
    private int _pageCount;

    public EhReaderSource(EhGallery gallery, EhHost host) : this(EhGalleryContext.For(gallery, host)) { }

    public EhReaderSource(EhGalleryContext ctx)
    {
        _ctx = ctx;
        _pageCount = ctx.PageCount;
        ctx.Changed += OnContextChanged;
        if (_pageCount == 0) _ = LoadDetailForCount();
    }

    public EhGalleryContext Context => _ctx;
    public EhGallery Gallery => _ctx.Gallery;
    public string Id => $"eh:{_ctx.Gallery.Gid}";
    public string Title => _ctx.Gallery.Title;
    public int PageCount => _pageCount;
    public event Action? PageCountChanged;
    public string? SourceLanguage => _ctx.SourceLanguage;

    private static void Log(string msg) => LogManager.Shared.Log("Reader", msg);

    private void OnContextChanged()
    {
        var n = Math.Max(_ctx.PageCount, _ctx.KnownUrlCount);
        if (n == _pageCount) return;
        _pageCount = n;
        PageCountChanged?.Invoke();
    }

    private async Task LoadDetailForCount()
    {
        try { await _ctx.LoadDetailAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception e) { Log($"eh detail for page count failed: {e.Message}"); }
    }

    public async Task<byte[]?> LoadPageAsync(int index, IProgress<double>? progress, CancellationToken ct)
    {
        string? pageUrl;
        try { pageUrl = await _ctx.GetPageUrlAsync(index, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { Log($"eh page url {index} failed: {e.Message}"); return null; }
        if (pageUrl is null) { Log($"eh page url {index} missing"); return null; }

        try
        {
            var imageUrl = _ctx.ResolvedImageUrl(index);
            if (imageUrl is null)
            {
                imageUrl = await EhClient.FetchImageUrl(pageUrl, ct).ConfigureAwait(false);
                _ctx.SetResolved(index, imageUrl);
            }
            if (await LoadImage(imageUrl, progress, ct).ConfigureAwait(false) is { } data) return data;
        }
        catch (OperationCanceledException) { throw; }
        catch (EhException e) when (e.Kind == EhErrorKind.Banned) { Log($"eh page {index}: {e.Message}"); return null; }
        catch (Exception e) { Log($"eh page {index} failed: {e.Message} → mirror"); }

        return await LoadFromMirror(index, pageUrl, progress, ct).ConfigureAwait(false);
    }

    public async Task<byte[]?> ReloadPageAsync(int index, CancellationToken ct)
    {
        string? pageUrl;
        try { pageUrl = await _ctx.GetPageUrlAsync(index, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
        return pageUrl is null ? null : await LoadFromMirror(index, pageUrl, null, ct).ConfigureAwait(false);
    }

    private async Task<byte[]?> LoadFromMirror(int index, string pageUrl, IProgress<double>? progress, CancellationToken ct)
    {
        try
        {
            _ctx.SetResolved(index, null);
            var url = await EhClient.FetchImageUrlWithMirror(pageUrl, ct).ConfigureAwait(false);
            _ctx.SetResolved(index, url);
            return await LoadImage(url, progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { Log($"eh page {index} mirror failed: {e.Message}"); return null; }
    }

    private Task<byte[]?> LoadImage(string url, IProgress<double>? progress, CancellationToken ct) =>
        ImageCache.Shared.Get(url, async c =>
        {
            var data = await EhClient.FetchImageData(url, _ctx.Host, progress, c).ConfigureAwait(false);
            if (EhClient.Is509Image(url, data)) { Log("509 bandwidth image"); return null; }
            return data;
        }, ct);

    public async Task<byte[]?> LoadThumbAsync(int index, CancellationToken ct)
    {
        try { return await _ctx.GetThumbAsync(index, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    public void OnPageShown(int index)
    {
        ReadHistoryStore.MarkRead(ReadHistoryStore.EhKey(_ctx.Gallery.Gid));
        EhHooks.RecordReadPosition(_ctx.Gallery, _ctx.Host, index);
    }

    public void OnReaderClosed(int lastIndex)
    {
        _ctx.Changed -= OnContextChanged;
        EhHooks.ReaderClosed(_ctx.Gallery, _ctx.Host, lastIndex);
    }
}
