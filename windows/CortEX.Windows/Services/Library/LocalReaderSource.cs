using CortEX.Services.Downloads;
using CortEX.Services.Reader;

namespace CortEX.Services.Library;

/// A saved gallery for the reader (iOS LocalReaderView's page source): page_%04d.jpg files of a download,
/// the images of an external folder, or pages extracted from an external .cortex. In live mode (opened
/// from a running download) missing pages are waited for while the download runs.
public sealed class LocalReaderSource : IReaderSource
{
    private readonly DownloadedGallery _meta;
    private readonly bool _external;

    public LocalReaderSource(DownloadedGallery meta, bool liveDownload = false, bool external = false)
    {
        _meta = meta;
        _external = external || meta.IsExternal;
        IsLiveDownload = liveDownload;
        if (liveDownload) DownloadManager.Shared.GalleryChanged += OnGalleryChanged;
    }

    public DownloadedGallery Meta => _meta;
    public bool IsLiveDownload { get; }
    public long Gid => _meta.Gid;
    public string Id => $"local:{_meta.Gid}";
    public string Title => _meta.Title;

    public int PageCount
    {
        get
        {
            var n = _meta.PageCount;
            if (IsLiveDownload && DownloadManager.Shared.Progress(_meta.Gid) is { } p) n = Math.Max(n, p.Total);
            if (_meta.IsExternalZip) n = Math.Max(n, ExternalFolderManager.Shared.ZipPageCount(_meta.Gid));
            return n;
        }
    }

    private int _lastCount = -1;
    public event Action? PageCountChanged;

    private void OnGalleryChanged(long gid)
    {
        if (gid != _meta.Gid) return;
        var n = PageCount;
        if (n == _lastCount) return;
        _lastCount = n;
        PageCountChanged?.Invoke();
    }

    /// Language of the pages for translation: from the E-H tags, nhentai ⇒ unknown.
    public string? SourceLanguage
    {
        get
        {
            var lang = _meta.Tags?.Where(t => t.StartsWith("language:")).Select(t => t[9..])
                .FirstOrDefault(t => t is not ("translated" or "rewrite" or "speechless" or "text cleaned"));
            return lang switch { "english" => "en", "chinese" => "zh-Hans", "japanese" => "ja", null => null, _ => null };
        }
    }

    /// Where page `index` lives (null = not available). External zips are extracted on demand.
    public async Task<string?> PagePathAsync(int index)
    {
        if (_meta.IsExternalZip)
            return ExternalFolderManager.Shared.CachedImagePath(_meta.Gid, index)
                   ?? await ExternalFolderManager.Shared.MaterializedImagePath(_meta.Gid, index).ConfigureAwait(false);
        if (_external && _meta.ExternalPath is not null) return ExternalFolderManager.PagePath(_meta, index);
        return DownloadManager.Shared.PagePath(_meta.Gid, index);
    }

    public async Task<byte[]?> LoadPageAsync(int index, IProgress<double>? progress, CancellationToken ct)
    {
        if (index < 0) return null;
        var path = await PagePathAsync(index).ConfigureAwait(false);
        if (path is not null && File.Exists(path)) return await Read(path, ct).ConfigureAwait(false);
        if (!_external && DownloadManager.Shared.IsActive(_meta.Gid))
            return await WaitForPage(index, ct).ConfigureAwait(false);
        lock (_missingAt) _missingAt[index] = DateTime.UtcNow;
        throw new FileNotFoundException($"Page {index + 1} not found");
    }

    /// When each page was last reported missing: the reader retries a failed page by itself right away
    /// (ReloadPageAsync); only a later "Reload" click starts downloading the missing pages.
    private readonly Dictionary<int, DateTime> _missingAt = [];

    private bool IsAutomaticRetry(int index)
    {
        lock (_missingAt)
            return _missingAt.TryGetValue(index, out var t) && DateTime.UtcNow - t < TimeSpan.FromSeconds(4);
    }

    /// Live download: check every second until the file appears or the download stops.
    private async Task<byte[]?> WaitForPage(int index, CancellationToken ct)
    {
        var path = DownloadManager.Shared.PagePath(_meta.Gid, index);
        while (!ct.IsCancellationRequested)
        {
            if (File.Exists(path) && ImageSniff.IsValidImageFile(path)) return await Read(path, ct).ConfigureAwait(false);
            if (!DownloadManager.Shared.IsActive(_meta.Gid)) break;
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
        if (File.Exists(path)) return await Read(path, ct).ConfigureAwait(false);
        throw new FileNotFoundException($"Page {index + 1} not found");
    }

    private static async Task<byte[]?> Read(string path, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { return await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false); }
            catch (IOException) when (attempt < 2) { await Task.Delay(200, ct).ConfigureAwait(false); }
        }
        return null;
    }

    /// "Reload" on a missing page: download the missing pages again (retryMissingPages), then wait for it.
    public async Task<byte[]?> ReloadPageAsync(int index, CancellationToken ct)
    {
        var path = await PagePathAsync(index).ConfigureAwait(false);
        if (path is not null && File.Exists(path)) return await Read(path, ct).ConfigureAwait(false);
        if (_external) return null;
        var dm = DownloadManager.Shared;
        if (!dm.IsActive(_meta.Gid) && IsAutomaticRetry(index)) throw new FileNotFoundException($"Page {index + 1} not found");
        if (!dm.IsActive(_meta.Gid)) dm.RetryMissingPages(_meta.Gid);
        await Task.Delay(500, ct).ConfigureAwait(false);
        return await WaitForPage(index, ct).ConfigureAwait(false);
    }

    /// Local files: the page itself (the reader decodes it small).
    public async Task<byte[]?> LoadThumbAsync(int index, CancellationToken ct)
    {
        var path = await PagePathAsync(index).ConfigureAwait(false);
        return path is not null && File.Exists(path) ? await Read(path, ct).ConfigureAwait(false) : null;
    }

    /// Local bookmark (both reading directions, quirk 4 fixed).
    public void OnPageShown(int index)
    {
        if (index >= 0) Settings.Set(LibraryKeys.LocalReaderBookmark(_meta.Gid), index);
    }

    public void OnReaderClosed(int lastIndex)
    {
        if (IsLiveDownload) DownloadManager.Shared.GalleryChanged -= OnGalleryChanged;
    }
}
