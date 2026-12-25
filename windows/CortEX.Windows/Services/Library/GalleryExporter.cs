using System.IO.Compression;
using System.Text;
using CortEX.Services.Downloads;

namespace CortEX.Services.Library;

/// .cortex export / import (iOS GalleryExporter): a stored (uncompressed) ZIP64 of the gallery folder with
/// metadata.json, cover.jpg and page_%04d.jpg entries.
public static class GalleryExporter
{
    private static void Log(string msg) => LogManager.Shared.Log("Export", msg);

    /// Delete leftover *.cortex exports and import_* scratch folders in the temp folder.
    public static void CleanupOldExportFiles()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(LibraryPaths.Temp, "*.cortex"))
                try { File.Delete(f); } catch { }
            foreach (var d in Directory.EnumerateDirectories(LibraryPaths.Temp, "import_*"))
                try { Directory.Delete(d, true); } catch { }
        }
        catch { }
    }

    public static string SuggestedFileName(DownloadedGallery m) => LibraryPaths.SafeName(m.Title) + ".cortex";

    /// Stream the gallery folder of `gid` into `destPath` (default: temp\<safeName>.cortex). Progress = files.
    public static async Task<string> ExportAsZipStreaming(long gid, string? destPath = null,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        await DownloadManager.Shared.FlushWrites().ConfigureAwait(false);
        var dir = DownloadManager.Shared.GalleryDir(gid);
        if (!Directory.Exists(dir)) throw new IOException($"Gallery folder not found (gid={gid})");
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)).ToList();
        }
        catch { throw new IOException("Failed to list the gallery folder"); }
        if (files.Count == 0) throw new IOException("The gallery has no files");

        if (destPath is null)
        {
            CleanupOldExportFiles();
            var title = DownloadManager.Shared.Get(gid)?.Title ?? gid.ToString();
            destPath = Path.Combine(LibraryPaths.Temp, LibraryPaths.SafeName(title) + ".cortex");
        }
        var tmp = destPath + ".part";
        try
        {
            await Task.Run(() =>
            {
                using var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 18);
                var w = new ZipStreamWriter(fs);
                var done = 0;
                foreach (var f in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = Path.GetRelativePath(dir, f).Replace('\\', '/');
                    w.AddFile(name, f, ct);
                    progress?.Report((++done, files.Count));
                }
                w.Finish();
            }, ct).ConfigureAwait(false);
            File.Move(tmp, destPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
        Log($"exported gid={gid} files={files.Count} → {Path.GetFileName(destPath)}");
        return destPath;
    }

    /// iOS importFromZip: extract, find metadata.json, copy the folder into the downloads. Returns the gid.
    public static async Task<long?> ImportFromZip(string path, CancellationToken ct = default)
    {
        var scratch = Path.Combine(LibraryPaths.Temp, "import_" + Guid.NewGuid().ToString("N"));
        try
        {
            var extracted = await Task.Run(() => ExtractAll(path, scratch, ct), ct).ConfigureAwait(false);
            if (extracted == 0) { Log("import: nothing extracted"); return null; }
            string? source = File.Exists(Path.Combine(scratch, "metadata.json")) ? scratch : null;
            source ??= Directory.EnumerateDirectories(scratch).OrderBy(d => d, StringComparer.Ordinal)
                .FirstOrDefault(d => File.Exists(Path.Combine(d, "metadata.json")));
            if (source is null) { Log("import: no metadata.json"); return null; }
            var meta = DownloadedGallery.FromBytes(await File.ReadAllBytesAsync(Path.Combine(source, "metadata.json"), ct).ConfigureAwait(false));
            if (meta is null) { Log("import: metadata.json could not be decoded"); return null; }

            var dm = DownloadManager.Shared;
            if (dm.IsActive(meta.Gid)) dm.CancelDownload(meta.Gid);
            var dest = dm.ImportDirectory(meta.Gid);
            await Task.Run(() =>
            {
                // the old copy stays until the new one is whole
                var fresh = dest + ".importing";
                if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
                try { CopyDirectory(source, fresh); }
                catch { try { Directory.Delete(fresh, true); } catch { } throw; }
                if (Directory.Exists(dest)) Directory.Delete(dest, true);
                Directory.Move(fresh, dest);
            }, ct).ConfigureAwait(false);
            dm.RegisterImported(meta, dest);
            Log($"import complete gid={meta.Gid} pages={meta.DownloadedPages.Count}");
            return meta.Gid;
        }
        catch (Exception e)
        {
            Log($"import failed: {e.Message}");
            return null;
        }
        finally
        {
            try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch { }
        }
    }

    private static int ExtractAll(string zipPath, string dest, CancellationToken ct)
    {
        Directory.CreateDirectory(dest);
        var root = Path.GetFullPath(dest) + Path.DirectorySeparatorChar;
        var count = 0;
        using var za = ZipFile.OpenRead(zipPath);
        foreach (var e in za.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (e.FullName.EndsWith('/') || e.FullName.EndsWith('\\')) continue;
            var target = Path.GetFullPath(Path.Combine(dest, e.FullName.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // path traversal
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            e.ExtractToFile(target, overwrite: true);
            count++;
        }
        return count;
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, f);
            var target = Path.Combine(to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(f, target, overwrite: true);
        }
    }
}

/// Stored ZIP64 writer with the byte layout of the iOS ZipStreamWriter (spec 7.2).
public sealed class ZipStreamWriter(Stream output)
{
    private sealed record Entry(byte[] Name, uint Crc, ulong Size, ulong Offset);
    private readonly List<Entry> _entries = [];
    private readonly BinaryWriter _w = new(output, Encoding.UTF8, leaveOpen: true);

    public void AddFile(string entryName, string path, CancellationToken ct = default)
    {
        // pre-scan: CRC-32 and size
        uint crc;
        ulong size;
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 18))
        {
            (crc, size) = Crc32.Compute(f, ct);
        }
        var name = Encoding.UTF8.GetBytes(entryName);
        var offset = (ulong)output.Position;
        _w.Write(0x04034b50u);
        _w.Write((ushort)45); // version needed
        _w.Write((ushort)0);  // flags
        _w.Write((ushort)0);  // method: stored
        _w.Write((ushort)0);  // time
        _w.Write((ushort)0);  // date
        _w.Write(crc);
        _w.Write(0xFFFFFFFFu);
        _w.Write(0xFFFFFFFFu);
        _w.Write((ushort)name.Length);
        _w.Write((ushort)20);
        _w.Write(name);
        _w.Write((ushort)0x0001);
        _w.Write((ushort)16);
        _w.Write(size);
        _w.Write(size);
        _w.Flush();
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 18))
        {
            var buf = new byte[256 * 1024];
            int n;
            while ((n = f.Read(buf, 0, buf.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                output.Write(buf, 0, n);
            }
        }
        _entries.Add(new Entry(name, crc, size, offset));
    }

    public void Finish()
    {
        var cdOffset = (ulong)output.Position;
        foreach (var e in _entries)
        {
            _w.Write(0x02014b50u);
            _w.Write((ushort)45); // made by
            _w.Write((ushort)45); // needed
            _w.Write((ushort)0);
            _w.Write((ushort)0);
            _w.Write((ushort)0);
            _w.Write((ushort)0);
            _w.Write(e.Crc);
            _w.Write(0xFFFFFFFFu);
            _w.Write(0xFFFFFFFFu);
            _w.Write((ushort)e.Name.Length);
            _w.Write((ushort)28);
            _w.Write((ushort)0); // comment
            _w.Write((ushort)0); // disk
            _w.Write((ushort)0); // internal attrs
            _w.Write(0u);        // external attrs
            _w.Write(0xFFFFFFFFu);
            _w.Write(e.Name);
            _w.Write((ushort)0x0001);
            _w.Write((ushort)24);
            _w.Write(e.Size);
            _w.Write(e.Size);
            _w.Write(e.Offset);
        }
        _w.Flush();
        var cdSize = (ulong)output.Position - cdOffset;
        var z64Offset = (ulong)output.Position;
        _w.Write(0x06064b50u);
        _w.Write(44UL);
        _w.Write((ushort)45);
        _w.Write((ushort)45);
        _w.Write(0u);
        _w.Write(0u);
        _w.Write((ulong)_entries.Count);
        _w.Write((ulong)_entries.Count);
        _w.Write(cdSize);
        _w.Write(cdOffset);
        _w.Write(0x07064b50u);
        _w.Write(0u);
        _w.Write(z64Offset);
        _w.Write(1u);
        _w.Write(0x06054b50u);
        _w.Write((ushort)0);
        _w.Write((ushort)0);
        _w.Write((ushort)0xFFFF);
        _w.Write((ushort)0xFFFF);
        _w.Write(0xFFFFFFFFu);
        _w.Write(0xFFFFFFFFu);
        _w.Write((ushort)0);
        _w.Flush();
    }
}

/// zlib CRC-32.
public static class Crc32
{
    private static readonly uint[] Table = Build();

    private static uint[] Build()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    public static (uint Crc, ulong Size) Compute(Stream s, CancellationToken ct = default)
    {
        var crc = 0xFFFFFFFFu;
        ulong size = 0;
        var buf = new byte[256 * 1024];
        int n;
        while ((n = s.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < n; i++) crc = Table[(crc ^ buf[i]) & 0xFF] ^ (crc >> 8);
            size += (ulong)n;
        }
        return (crc ^ 0xFFFFFFFFu, size);
    }
}
