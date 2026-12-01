using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using SkiaSharp;
using Windows.Graphics.DirectX;
using Windows.Storage.Streams;

namespace CortEX.Services.Imaging;

/// Which still-image processing a page gets (spec §14.1–14.4). Built from settings by the reader.
public sealed record FilterConfig
{
    /// thumbnail-only modes: scale factor applied before the filters (mode 0 with filters / mode 1: 4×)
    public float Upscale { get; init; } = 1;
    /// mode 1: enhanceLowQuality after the upscale
    public bool LowQualityEnhance { get; init; }
    /// mode 3: sharpenOnly
    public bool SharpenOnly { get; init; }
    /// mode 4: enhanceUltimate (without person segmentation)
    public bool Ultimate { get; init; }
    public bool Denoise { get; init; }
    /// "Image Enhancement Filter"
    public bool Enhance { get; init; }
    /// "HDR-style Enhancement" (ignored when Enhance is on)
    public bool Hdr { get; init; }

    public bool IsIdentity => Upscale <= 1 && !LowQualityEnhance && !SharpenOnly && !Ultimate && !Denoise && !Enhance && !Hdr;

    public static readonly FilterConfig None = new();
}

/// Decoded BGRA8 premultiplied pixels.
public sealed record PixelImage(byte[] Pixels, int Width, int Height);

/// Win2D implementation of the iOS CoreImage chains. Parameters are copied from the spec; the
/// CoreImage filters without a Win2D twin are approximated (noted per function). CoreML super
/// resolution, person segmentation and the Metal pipeline are not ported.
public static class ImageFilters
{
    private static readonly SemaphoreSlim Gate = new(2);

    // CIToneCurve points (Image Enhancement Filter / HDR)
    private static readonly (float x, float y)[] ColorCurve = [(0, 0), (0.15f, 0.10f), (0.5f, 0.5f), (0.85f, 0.95f), (1, 1)];
    private static readonly (float x, float y)[] GrayCurve = [(0, 0), (0.2f, 0.15f), (0.5f, 0.5f), (0.8f, 0.9f), (1, 1)];
    private static readonly float[] ColorLut = BuildLut(ColorCurve);
    private static readonly float[] GrayLut = BuildLut(GrayCurve);

    /// Decode `encoded`, scale (upscale × downsample to `targetWidth` when wider than 1.2× it) and run
    /// the filter chain. Runs on the thread pool, at most two at a time.
    public static async Task<PixelImage?> ProcessAsync(byte[] encoded, int targetWidth, FilterConfig cfg, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            return await Task.Run(async () =>
            {
                var device = CanvasDevice.GetSharedDevice();
                using var bitmap = await LoadBitmap(device, encoded);
                if (bitmap is null) return null;
                ct.ThrowIfCancellationRequested();
                var srcW = (int)bitmap.SizeInPixels.Width;
                var srcH = (int)bitmap.SizeInPixels.Height;
                var scale = cfg.Upscale;
                var outW = srcW * scale;
                if (targetWidth > 0 && outW > targetWidth * 1.2) scale = (float)targetWidth / srcW;
                var w = Math.Max(1, (int)Math.Round(srcW * scale));
                var h = Math.Max(1, (int)Math.Round(srcH * scale));

                ICanvasImage img = bitmap;
                if (Math.Abs(scale - 1) > 0.001)
                    img = new ScaleEffect
                    {
                        Source = img, Scale = new Vector2(scale),
                        InterpolationMode = CanvasImageInterpolation.HighQualityCubic, BorderMode = EffectBorderMode.Hard,
                    };
                // LanczosUpscaler.upscale: Lanczos → CISharpenLuminance(0.4, r 1.5)
                if (cfg.Upscale > 1) img = Sharpen(img, 0.4f, 1.5f);
                // enhanceLowQuality: CINoiseReduction(0.03, 0.5) → sharpen(0.5, r 1.2) → CIColorControls(1.08, 1.05)
                if (cfg.LowQualityEnhance) img = ColorControls(Sharpen(Denoise(img, 0.03f, 0.5f), 0.5f, 1.2f), 1.08f, 1.05f);
                // mode 3 sharpenOnly: CISharpenLuminance(0.4, r 1.0)
                if (cfg.SharpenOnly) img = Sharpen(img, 0.4f, 1.0f);
                // mode 4 enhanceUltimate: CINoiseReduction(0.02, 0.4) → CIColorControls(1.1, 1.05) → sharpen(0.8, r 1.5)
                if (cfg.Ultimate) img = Sharpen(ColorControls(Denoise(img, 0.02f, 0.4f), 1.1f, 1.05f), 0.8f, 1.5f);
                // still pipeline: denoise → enhance | hdr
                if (cfg.Denoise) img = Denoise(img, 0.02f, 0.4f);
                if (cfg.Enhance)
                {
                    var gray = IsGrayscale(device, bitmap);
                    img = ToneChain(img, shadows: gray ? 0.15f : 0.3f, gray);
                }
                else if (cfg.Hdr) img = ToneChain(img, shadows: 0.3f, gray: false);

                using var target = new CanvasRenderTarget(device, w, h, 96);
                using (var ds = target.CreateDrawingSession())
                {
                    ds.Clear(Microsoft.UI.Colors.White);
                    ds.DrawImage(img);
                }
                ct.ThrowIfCancellationRequested();
                return new PixelImage(target.GetPixelBytes(), w, h);
            }, ct);
        }
        finally { Gate.Release(); }
    }

    /// CanvasBitmap from encoded bytes (WIC), falling back to SkiaSharp for formats WIC lacks.
    public static async Task<CanvasBitmap?> LoadBitmap(CanvasDevice device, byte[] encoded)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(encoded.AsBuffer());
            stream.Seek(0);
            return await CanvasBitmap.LoadAsync(device, stream, 96);
        }
        catch
        {
            var px = SkiaDecode(encoded, 0);
            if (px is null) return null;
            return CanvasBitmap.CreateFromBytes(device, px.Pixels, px.Width, px.Height,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Premultiplied);
        }
    }

    /// First frame decoded by SkiaSharp to BGRA premultiplied, downsampled to `maxWidth` (0 = full).
    public static PixelImage? SkiaDecode(byte[] encoded, int maxWidth)
    {
        try
        {
            using var data = SKData.CreateCopy(encoded);
            using var codec = SKCodec.Create(data);
            if (codec is null) return null;
            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var full = new SKBitmap(info);
            var r = codec.GetPixels(info, full.GetPixels());
            if (r is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return null;
            if (maxWidth > 0 && info.Width > maxWidth * 1.2)
            {
                var h = Math.Max(1, (int)Math.Round((double)info.Height * maxWidth / info.Width));
                using var scaled = full.Resize(new SKImageInfo(maxWidth, h, SKColorType.Bgra8888, SKAlphaType.Premul),
                    new SKSamplingOptions(SKCubicResampler.Mitchell));
                if (scaled is not null) return new PixelImage(scaled.Bytes, maxWidth, h);
            }
            return new PixelImage(full.Bytes, info.Width, info.Height);
        }
        catch { return null; }
    }

    // MARK: building blocks

    /// CISharpenLuminance(sharpness, radius) ≈ unsharp mask: (1+s)·src − s·blur(r).
    private static ICanvasImage Sharpen(ICanvasImage src, float sharpness, float radius) =>
        new ArithmeticCompositeEffect
        {
            Source1 = src,
            Source2 = new GaussianBlurEffect { Source = src, BlurAmount = radius, BorderMode = EffectBorderMode.Hard },
            MultiplyAmount = 0, Source1Amount = 1 + sharpness, Source2Amount = -sharpness, Offset = 0, ClampOutput = true,
        };

    /// CINoiseReduction(level, sharpness) has no Win2D twin: a light blur sized by the noise level,
    /// then the edge sharpening at a larger radius (fine noise stays smoothed, structure returns).
    private static ICanvasImage Denoise(ICanvasImage src, float level, float sharpness)
    {
        var blurred = new GaussianBlurEffect { Source = src, BlurAmount = level * 25, BorderMode = EffectBorderMode.Hard };
        return Sharpen(blurred, sharpness, 1.5f);
    }

    /// CIColorControls(contrast, saturation): ContrastEffect + a saturation matrix.
    private static ICanvasImage ColorControls(ICanvasImage src, float contrast, float saturation)
    {
        ICanvasImage img = new ContrastEffect { Source = src, Contrast = Math.Clamp(contrast - 1, -1, 1) };
        if (Math.Abs(saturation - 1) > 0.001) img = Saturate(img, saturation);
        return img;
    }

    /// Saturation as a colour matrix around Rec.709 luminance (s = 1 unchanged). Win2D has no
    /// vibrance effect, so CIVibrance(a) is approximated by a gentler global saturation 1 + 0.6·a.
    private static ICanvasImage Saturate(ICanvasImage src, float s)
    {
        const float lr = 0.2126f, lg = 0.7152f, lb = 0.0722f;
        var k = 1 - s;
        return new ColorMatrixEffect
        {
            Source = src,
            ColorMatrix = new Matrix5x4
            {
                M11 = lr * k + s, M12 = lr * k, M13 = lr * k, M14 = 0,
                M21 = lg * k, M22 = lg * k + s, M23 = lg * k, M24 = 0,
                M31 = lb * k, M32 = lb * k, M33 = lb * k + s, M34 = 0,
                M41 = 0, M42 = 0, M43 = 0, M44 = 1,
                M51 = 0, M52 = 0, M53 = 0, M54 = 0,
            },
            ClampOutput = true,
        };
    }

    /// enhanceFilter / HDREnhancer: CIHighlightShadowAdjust(0.9, shadows) → CIVibrance(0.15) (color
    /// only) → CIToneCurve. (CIToneMapHeadroom is skipped.)
    private static ICanvasImage ToneChain(ICanvasImage src, float shadows, bool gray)
    {
        ICanvasImage img = new HighlightsAndShadowsEffect { Source = src, Highlights = -0.1f, Shadows = shadows };
        if (!gray) img = Saturate(img, 1 + 0.6f * 0.15f);
        var lut = gray ? GrayLut : ColorLut;
        return new TableTransferEffect
        {
            Source = img, RedTable = lut, GreenTable = lut, BlueTable = lut, AlphaDisable = true, ClampOutput = true,
        };
    }

    /// isGrayscaleImage: average (max − min) channel spread on a small sample < 10 → grayscale.
    private static bool IsGrayscale(CanvasDevice device, CanvasBitmap bitmap)
    {
        const int n = 32;
        using var rt = new CanvasRenderTarget(device, n, n, 96);
        using (var ds = rt.CreateDrawingSession())
            ds.DrawImage(bitmap, new Windows.Foundation.Rect(0, 0, n, n), bitmap.Bounds);
        var px = rt.GetPixelBytes();
        double sum = 0;
        for (var i = 0; i < px.Length; i += 4)
        {
            int b = px[i], g = px[i + 1], r = px[i + 2];
            sum += Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
        }
        return sum / (n * n) < 10;
    }

    /// 256-entry LUT through the points with a monotone cubic (Fritsch–Carlson) spline.
    private static float[] BuildLut((float x, float y)[] p)
    {
        var n = p.Length;
        var d = new float[n - 1];
        for (var i = 0; i < n - 1; i++) d[i] = (p[i + 1].y - p[i].y) / (p[i + 1].x - p[i].x);
        var m = new float[n];
        m[0] = d[0]; m[n - 1] = d[n - 2];
        for (var i = 1; i < n - 1; i++) m[i] = d[i - 1] * d[i] <= 0 ? 0 : (d[i - 1] + d[i]) / 2;
        for (var i = 0; i < n - 1; i++)
        {
            if (d[i] == 0) { m[i] = 0; m[i + 1] = 0; continue; }
            var a = m[i] / d[i]; var b = m[i + 1] / d[i];
            var s = a * a + b * b;
            if (s > 9) { var t = 3 / MathF.Sqrt(s); m[i] = t * a * d[i]; m[i + 1] = t * b * d[i]; }
        }
        var lut = new float[256];
        for (var k = 0; k < 256; k++)
        {
            var x = k / 255f;
            var i = 0;
            while (i < n - 2 && x > p[i + 1].x) i++;
            var h = p[i + 1].x - p[i].x;
            var t = (x - p[i].x) / h;
            var t2 = t * t; var t3 = t2 * t;
            var y = (2 * t3 - 3 * t2 + 1) * p[i].y + (t3 - 2 * t2 + t) * h * m[i]
                    + (-2 * t3 + 3 * t2) * p[i + 1].y + (t3 - t2) * h * m[i + 1];
            lut[k] = Math.Clamp(y, 0, 1);
        }
        return lut;
    }
}
