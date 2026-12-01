using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace CortEX.Services.EHentai;

/// Cuts one page thumbnail out of an E-H sprite sheet and re-encodes it as JPEG (≤360 px, never upscaled).
public static class EhSpriteCropper
{
    private static readonly SemaphoreSlim Queue = new(2, 2);
    public const int MaxSide = 360;

    /// width == 0 (individual image) → the whole image, scaled down.
    public static async Task<byte[]?> CropAsync(byte[] sprite, EhThumbnailInfo info, CancellationToken ct = default)
    {
        await Queue.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var input = new InMemoryRandomAccessStream();
            await input.WriteAsync(sprite.AsBuffer()).AsTask(ct).ConfigureAwait(false);
            input.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(input).AsTask(ct).ConfigureAwait(false);
            int sw = (int)decoder.PixelWidth, sh = (int)decoder.PixelHeight;
            if (sw <= 0 || sh <= 0) return null;

            int x = 0, w = sw, h = sh;
            if (info.IsSprite)
            {
                x = Math.Min(Math.Abs(info.OffsetX), sw - 1);
                w = Math.Min(info.Width, sw - x);
                h = Math.Min(info.Height, sh);
            }
            if (w <= 0 || h <= 0) return null;

            var transform = new BitmapTransform { Bounds = new BitmapBounds { X = (uint)x, Y = 0, Width = (uint)w, Height = (uint)h } };
            using var bmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);

            using var output = new InMemoryRandomAccessStream();
            var props = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.85, Windows.Foundation.PropertyType.Single) };
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, props).AsTask(ct).ConfigureAwait(false);
            encoder.SetSoftwareBitmap(bmp);
            var scale = Math.Min(1.0, (double)MaxSide / Math.Max(w, h));
            if (scale < 1.0)
            {
                encoder.BitmapTransform.ScaledWidth = (uint)Math.Max(1, Math.Round(w * scale));
                encoder.BitmapTransform.ScaledHeight = (uint)Math.Max(1, Math.Round(h * scale));
                encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
            }
            await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
            output.Seek(0);
            using var ms = new MemoryStream((int)output.Size);
            await output.AsStreamForRead().CopyToAsync(ms, ct).ConfigureAwait(false);
            return ms.ToArray();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            LogManager.Shared.Log("Sprite", $"crop failed: {e.Message}");
            return null;
        }
        finally { Queue.Release(); }
    }
}
