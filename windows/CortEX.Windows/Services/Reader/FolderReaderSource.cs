using System.Text.RegularExpressions;

namespace CortEX.Services.Reader;

/// Reads the image files of a folder as a gallery (natural file-name order: 2.png before 10.png).
/// Used for local galleries and for testing the reader without a site.
public sealed partial class FolderReaderSource : IReaderSource
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".avif", ".jfif",
    };

    private readonly List<string> _files;

    public string Folder { get; }
    public string Id { get; }
    public string Title { get; }
    public int PageCount => _files.Count;
    public string? SourceLanguage { get; }

    public event Action? PageCountChanged { add { } remove { } }

    /// Raised from OnPageShown (e.g. for a local bookmark).
    public event Action<int>? PageShown;
    public event Action<int>? Closed;

    public FolderReaderSource(string folder, string? title = null, string? id = null, string? sourceLanguage = null)
    {
        Folder = Path.GetFullPath(folder);
        Title = title ?? Path.GetFileName(Folder.TrimEnd(Path.DirectorySeparatorChar));
        Id = id ?? $"folder:{Folder}";
        SourceLanguage = sourceLanguage;
        _files = Directory.Exists(Folder)
            ? Directory.EnumerateFiles(Folder).Where(f => Extensions.Contains(Path.GetExtension(f)))
                .OrderBy(f => NaturalKey(Path.GetFileName(f)), StringComparer.OrdinalIgnoreCase).ToList()
            : [];
    }

    public string PagePath(int index) => _files[index];

    public async Task<byte[]?> LoadPageAsync(int index, IProgress<double>? progress, CancellationToken ct)
    {
        if (index < 0 || index >= _files.Count) return null;
        progress?.Report(0);
        var data = await File.ReadAllBytesAsync(_files[index], ct);
        progress?.Report(1);
        return data;
    }

    /// Local files: the page itself (the reader decodes it small).
    public Task<byte[]?> LoadThumbAsync(int index, CancellationToken ct) => LoadPageAsync(index, null, ct);

    public void OnPageShown(int index) => PageShown?.Invoke(index);
    public void OnReaderClosed(int lastIndex) => Closed?.Invoke(lastIndex);

    /// Pads every digit run so string order equals numeric order.
    private static string NaturalKey(string name) => Digits().Replace(name, m => m.Value.PadLeft(12, '0'));

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();
}
