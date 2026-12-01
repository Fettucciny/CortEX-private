using SkiaSharp;

namespace CortEX.Services.Imaging;

public enum ImageKind { Unknown, Jpeg, Png, Gif, WebP, Bmp, Avif }

/// What the reader needs to know about an encoded image before decoding it.
public readonly record struct ImageInfo(ImageKind Kind, int Width, int Height, int FrameCount, bool IsAnimated)
{
    public bool IsAnimatedWebP => IsAnimated && Kind == ImageKind.WebP;
    public bool IsAnimatedGif => IsAnimated && Kind == ImageKind.Gif;
}

/// Header sniffing and size / frame-count probing (spec §15.1). Thread-safe, no UI.
public static class ImageProbe
{
    public static ImageKind Sniff(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ImageKind.Jpeg;
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G') return ImageKind.Png;
        if (b.Length >= 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8') return ImageKind.Gif;
        if (b.Length >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F'
            && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return ImageKind.WebP;
        if (b.Length >= 2 && b[0] == 'B' && b[1] == 'M') return ImageKind.Bmp;
        if (b.Length >= 12 && b[4] == 'f' && b[5] == 't' && b[6] == 'y' && b[7] == 'p'
            && b[8] == 'a' && b[9] == 'v' && b[10] == 'i') return ImageKind.Avif;
        return ImageKind.Unknown;
    }

    /// WebPAnimationDetector header check: RIFF....WEBPVP8X with the ANIM flag (byte 20, bit 1).
    public static bool IsAnimatedWebPHeader(ReadOnlySpan<byte> b) =>
        b.Length >= 21 && Sniff(b) == ImageKind.WebP
        && b[12] == 'V' && b[13] == 'P' && b[14] == '8' && b[15] == 'X'
        && (b[20] & 0x02) != 0;

    /// VP8X canvas size (readCanvasSize), or null.
    public static (int w, int h)? WebPCanvasSize(ReadOnlySpan<byte> b)
    {
        if (b.Length < 30 || Sniff(b) != ImageKind.WebP || b[12] != 'V' || b[15] != 'X') return null;
        var w = 1 + (b[24] | b[25] << 8 | b[26] << 16);
        var h = 1 + (b[27] | b[28] << 8 | b[29] << 16);
        return (w, h);
    }

    /// Size and frame count via SkiaSharp's codec (header parse only). Falls back to the sniffed kind
    /// with zero size when Skia can't read it (the WIC decoder may still manage).
    public static ImageInfo Probe(byte[] data)
    {
        var kind = Sniff(data);
        try
        {
            using var sk = SKData.CreateCopy(data);
            using var codec = SKCodec.Create(sk);
            if (codec is null) return new ImageInfo(kind, 0, 0, 1, kind == ImageKind.WebP && IsAnimatedWebPHeader(data));
            var info = codec.Info;
            var frames = Math.Max(1, codec.FrameCount);
            var (w, h) = (info.Width, info.Height);
            // EXIF rotation swaps width/height for display
            if (codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom) (w, h) = (h, w);
            var animated = kind switch
            {
                // some E-H WebP variants lack the VP8X ANIM flag: frame count is the fallback
                ImageKind.WebP => IsAnimatedWebPHeader(data) || frames > 1,
                ImageKind.Gif or ImageKind.Png => frames > 1,
                _ => false,
            };
            return new ImageInfo(kind, w, h, frames, animated);
        }
        catch
        {
            return new ImageInfo(kind, 0, 0, 1, false);
        }
    }
}
