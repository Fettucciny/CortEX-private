using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace CortEX.Services.Translation;

/// Finding and reading the text on a page through the home server (comic-text-detector finds the
/// blocks, manga-ocr reads them, vertical or horizontal, ignoring furigana). Japanese pages only.
/// The page is sent as a JPEG; the reply is one block per bubble with its line boxes and text.
public static class ServerOcr
{
    public const string DefaultUrl = "http://192.168.50.250:11435";

    public static bool Handles(string source) => ServerTranslator.IsEnabled && source.StartsWith("ja");

    public static Uri? BaseUrl() => ServerTranslator.ParseBase(Settings.GetString(Keys.TranslationOCRURL, DefaultUrl));

    public sealed class Health
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("device")] public string? Device { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
    }

    /// GET /health with a 3-second limit. Ok is false while the models are still loading.
    public static async Task<Health?> GetHealth(Uri baseUrl)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var r = await ServerTranslator.Http.GetAsync(new Uri(baseUrl, "health"), cts.Token);
            if (!r.IsSuccessStatusCode) return null;
            return JsonSerializer.Deserialize<Health>(await r.Content.ReadAsStringAsync(cts.Token));
        }
        catch { return null; }
    }

    public static async Task<bool> IsReachable(Uri baseUrl) => (await GetHealth(baseUrl))?.Ok == true;

    private static long _lastWarmUp;

    /// When the app opens or its window is activated: ask the server to load its models now. Its
    /// /health starts manga-ocr and Sakura loading side by side (~6 s; they unload after 10 / 30 idle
    /// minutes), so the first page doesn't wait ~15 s for them. Only with the home-server engine, at
    /// most every 2 minutes; quietly does nothing away from home.
    public static void WarmUp()
    {
        if (!ServerTranslator.IsEnabled || BaseUrl() is not { } baseUrl) return;
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastWarmUp);
        if (last != 0 && now - last < 120_000) return;
        Interlocked.Exchange(ref _lastWarmUp, now);
        _ = Task.Run(() => GetHealth(baseUrl));
    }

    public sealed class Block
    {
        [JsonPropertyName("box")] public double[] Box { get; set; } = [];
        [JsonPropertyName("lines")] public double[][][] Lines { get; set; } = [];
        [JsonPropertyName("vertical")] public bool Vertical { get; set; }
        [JsonPropertyName("font_size")] public double FontSize { get; set; }
        [JsonPropertyName("text")] public string Text { get; set; } = "";
        [JsonPropertyName("confidence")] public double? Confidence { get; set; }
    }

    public sealed class Reply
    {
        [JsonPropertyName("width")] public int Width { get; set; }
        [JsonPropertyName("height")] public int Height { get; set; }
        [JsonPropertyName("blocks")] public List<Block> Blocks { get; set; } = [];
    }

    /// POST /v1/ocr with the page JPEG.
    public static async Task<Reply> Read(byte[] jpeg, Uri baseUrl, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        HttpResponseMessage resp;
        try
        {
            var content = new ByteArrayContent(jpeg);
            content.Headers.ContentType = new("image/jpeg");
            resp = await ServerTranslator.Http.PostAsync(new Uri(baseUrl, "v1/ocr"), content, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TranslationFailure("Server unreachable (timed out)", network: true);
        }
        catch (HttpRequestException e)
        {
            throw new TranslationFailure($"Server unreachable ({e.Message})", network: true);
        }
        using (resp)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new TranslationFailure($"Server error HTTP {(int)resp.StatusCode}: {body[..Math.Min(160, body.Length)]}");
            try { return JsonSerializer.Deserialize<Reply>(body) ?? throw new TranslationFailure("Unexpected reply from the server"); }
            catch (JsonException) { throw new TranslationFailure("Unexpected reply from the server"); }
        }
    }

    /// The blocks as text groups in page pixels (pageWidth = the image the groups are for).
    /// Furigana that came back as its own small block is dropped (its lines are still erased with
    /// the block beside it).
    public static List<TextGroup> Groups(Reply reply, int pageWidth)
    {
        var k = reply.Width > 0 ? (double)pageWidth / reply.Width : 1;
        var items = new List<(TextGroup g, bool kanaOnly)>();
        foreach (var b in reply.Blocks)
        {
            if (b.Box.Length != 4) continue;
            var rect = new Rect(b.Box[0] * k, b.Box[1] * k, Math.Max(0, (b.Box[2] - b.Box[0]) * k), Math.Max(0, (b.Box[3] - b.Box[1]) * k));
            var lines = new List<Rect>();
            foreach (var poly in b.Lines)
            {
                var xs = poly.Where(p => p.Length > 0).Select(p => p[0]).ToList();
                var ys = poly.Where(p => p.Length > 1).Select(p => p[1]).ToList();
                if (xs.Count == 0 || ys.Count == 0) continue;
                lines.Add(new Rect(xs.Min() * k, ys.Min() * k, (xs.Max() - xs.Min()) * k, (ys.Max() - ys.Min()) * k));
            }
            if (lines.Count == 0) lines.Add(rect);
            var text = Normalize(b.Text);
            var letters = text.EnumerateRunes().Where(r => !Rune.IsPunctuation(r) && !Rune.IsSymbol(r) && !Rune.IsWhiteSpace(r)).ToList();
            var kanaOnly = letters.Count > 0 && letters.All(TextRules.IsKana);
            items.Add((new TextGroup
            {
                Text = text, Box = rect, LineRects = lines, IsVertical = b.Vertical,
                CharSize = Math.Max(4, b.FontSize * k), Confidence = (float)(b.Confidence ?? 1),
            }, kanaOnly));
        }
        // furigana: short kana, about half the size of a block right next to it
        var drop = new HashSet<int>();
        for (var i = 0; i < items.Count; i++)
        {
            if (!items[i].kanaOnly || items[i].g.Text.Length > 8) continue;
            var small = items[i].g;
            int? best = null;
            for (var j = 0; j < items.Count; j++)
            {
                if (j == i || drop.Contains(j)) continue;
                var big = items[j].g;
                if (small.CharSize >= big.CharSize * 0.65) continue;
                if (big.Box.Inset(-big.CharSize, -big.CharSize).Isect(small.Box).IsEmpty) continue;
                if (best is null || big.CharSize > items[best.Value].g.CharSize) best = j;
            }
            if (best is int jj)
            {
                items[jj].g.LineRects.AddRange(small.LineRects);
                drop.Add(i);
            }
        }
        return items.Where((_, i) => !drop.Contains(i)).Select(x => x.g)
            .Where(g => TextRules.ShouldTranslate(g, "ja")).ToList();
    }

    /// Smaller blocks lying (partly) inside a bigger block's box: manga-ocr reads the bigger block's
    /// whole box, so their text gets mixed into it. Bigger block index → the smaller ones.
    public static List<(int outer, List<int> inner)> Nested(IReadOnlyList<TextGroup> groups)
    {
        var res = new List<(int, List<int>)>();
        for (var i = 0; i < groups.Count; i++)
        {
            var a = groups[i].Box;
            var inner = Enumerable.Range(0, groups.Count).Where(j =>
            {
                var b = groups[j].Box;
                if (j == i || b.Area() >= a.Area()) return false;
                return a.Isect(b).Area() >= 0.3 * b.Area();
            }).ToList();
            if (inner.Count > 0) res.Add((i, inner));
        }
        return res;
    }

    /// The block's box cut from the page, with the given lines painted white and a white margin
    /// around it (the detector needs some paper around the text), as JPEG
    public static async Task<byte[]?> Crop(CanvasBitmap page, Rect box, IEnumerable<Rect> blank, double margin)
    {
        var bounds = new Rect(0, 0, page.SizeInPixels.Width, page.SizeInPixels.Height);
        var r = box.Isect(bounds);
        if (r.IsEmpty || r.Width < 8 || r.Height < 8) return null;
        r = new Rect(Math.Floor(r.X), Math.Floor(r.Y), Math.Ceiling(r.Width), Math.Ceiling(r.Height));
        var m = Math.Max(8, Math.Round(margin));
        using var target = new CanvasRenderTarget(page.Device, (float)(r.Width + 2 * m), (float)(r.Height + 2 * m), 96);
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Microsoft.UI.Colors.White);
            ds.DrawImage(page, new Rect(m, m, r.Width, r.Height), r);
            foreach (var b in blank) ds.FillRectangle(b.Offset(m - r.X, m - r.Y), Microsoft.UI.Colors.White);
        }
        return await Encode(target, CanvasBitmapFileFormat.Jpeg, 0.9f);
    }

    public static async Task<byte[]> Encode(CanvasBitmap bmp, CanvasBitmapFileFormat format, float quality = 0.9f)
    {
        using var stream = new InMemoryRandomAccessStream();
        await bmp.SaveAsync(stream, format, quality);
        var bytes = new byte[stream.Size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }

    /// Reads the bigger blocks again without the smaller blocks inside them. Their lines that belong
    /// to a smaller block are dropped too (that block erases and writes there).
    public static async Task<(List<TextGroup> groups, int reread)> SeparateNested(
        List<TextGroup> groups, CanvasBitmap page, Uri baseUrl, CancellationToken ct)
    {
        var output = groups.Select(g => g.Clone()).ToList();
        var reread = 0;
        foreach (var (i, inner) in Nested(groups))
        {
            var others = inner.Select(j => groups[j]).ToList();
            var blank = others.SelectMany(o => o.LineRects.Select(l => l.Inset(-o.CharSize * 0.2, -o.CharSize * 0.2)));
            var g = groups[i];
            var box = g.Box.Inset(-g.CharSize * 0.3, -g.CharSize * 0.3);
            Reply reply;
            try
            {
                var jpeg = await Crop(page, box, blank, g.CharSize * 1.5);
                if (jpeg is null) continue;
                reply = await Read(jpeg, baseUrl, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { continue; }
            var text = Normalize(string.Concat(reply.Blocks.Select(b => b.Text)));
            if (text.Length == 0) continue;
            output[i].Text = text;
            var kept = g.LineRects.Where(line => !others.Any(o => RectExt.OverlapRatio(line, o.Box) > 0.6)).ToList();
            if (kept.Count > 0) output[i].LineRects = kept;
            reread++;
        }
        return (output, reread);
    }

    /// manga-ocr writes "…" as "．．．"
    public static string Normalize(string s)
    {
        var sb = new StringBuilder();
        var dots = 0;
        void Flush()
        {
            if (dots >= 2) sb.Append("……"); else if (dots == 1) sb.Append('．');
            dots = 0;
        }
        foreach (var ch in s)
        {
            if (ch is '\n' or '\r') continue;
            if (ch is '．' or '.') { dots++; continue; }
            Flush();
            sb.Append(ch);
        }
        Flush();
        return sb.ToString();
    }
}
