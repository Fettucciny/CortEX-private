using System.Runtime.InteropServices.WindowsRuntime;
using CortEX.Services.Nhentai;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace CortEX.Views.Nhentai;

/// Decodes image bytes for display: off-thread decode sized to the cell, optional cover trimming.
/// Call from the UI thread.
public static class NhImageLoader
{
    private static readonly Dictionary<string, CoverTrimmer.Crop?> CropCache = [];

    public static async Task<ImageSource?> DecodeAsync(byte[] data, int decodeWidth, bool trim = false, string? cacheKey = null)
    {
        if (data.Length == 0) return null;
        try
        {
            if (!trim)
            {
                var bmp = new BitmapImage();
                if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
                using var s = new InMemoryRandomAccessStream();
                await s.WriteAsync(data.AsBuffer());
                s.Seek(0);
                await bmp.SetSourceAsync(s);
                return bmp;
            }
            var sb = await Task.Run(() => DecodeTrimmed(data, decodeWidth, cacheKey));
            if (sb is null) return null;
            var src = new SoftwareBitmapSource();
            // don't dispose sb: XAML may re-read it when the image re-enters the tree (RO_E_CLOSED crash)
            await src.SetBitmapAsync(sb);
            return src;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<SoftwareBitmap?> DecodeTrimmed(byte[] data, int decodeWidth, string? cacheKey)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(data.AsBuffer());
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var w = decoder.OrientedPixelWidth;
        var h = decoder.OrientedPixelHeight;
        if (w == 0 || h == 0) return null;
        var scale = decodeWidth > 0 && decodeWidth < w ? decodeWidth / (double)w : 1.0;
        var tw = Math.Max(1u, (uint)Math.Round(w * scale));
        var th = Math.Max(1u, (uint)Math.Round(h * scale));
        var transform = new BitmapTransform { ScaledWidth = tw, ScaledHeight = th, InterpolationMode = BitmapInterpolationMode.Fant };
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        var bytes = pixels.DetachPixelData();
        int width = (int)tw, height = (int)th, stride = width * 4;

        CoverTrimmer.Crop? crop;
        bool cached;
        lock (CropCache) cached = cacheKey is not null && CropCache.TryGetValue(cacheKey, out crop);
        if (!cached || cacheKey is null)
        {
            var rel = CoverTrimmer.Analyze(bytes, width, height, stride);
            crop = rel;
            if (cacheKey is not null) lock (CropCache) { if (CropCache.Count > 2000) CropCache.Clear(); CropCache[cacheKey] = rel; }
        }
        else lock (CropCache) crop = CropCache[cacheKey];

        if (crop is { } c && c.X + c.Width <= width && c.Y + c.Height <= height)
        {
            var cropped = new byte[c.Width * c.Height * 4];
            for (var y = 0; y < c.Height; y++)
                System.Buffer.BlockCopy(bytes, (c.Y + y) * stride + c.X * 4, cropped, y * c.Width * 4, c.Width * 4);
            bytes = cropped; width = c.Width; height = c.Height;
        }
        var sb = new SoftwareBitmap(BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
        sb.CopyFromBuffer(bytes.AsBuffer());
        return sb;
    }
}
