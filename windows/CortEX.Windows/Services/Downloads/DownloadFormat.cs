using System.Globalization;

namespace CortEX.Services.Downloads;

public enum DownloadPhase { Preparing, Cooling, Active, Retrying }

/// Progress of one running download (iOS DownloadProgress).
public sealed record DownloadProgress(int Current, int Total, bool IsCancelled = false,
                                      DownloadPhase Phase = DownloadPhase.Preparing, DateTime? CoolingUntil = null)
{
    public double Fraction => Total > 0 ? (double)Current / Total : 0;
}

/// Size / speed / ETA strings (spec 3.10).
public static class DownloadFormat
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string ByteSize(long bytes) => bytes switch
    {
        >= 1073741824 => (bytes / 1073741824.0).ToString("0.00", Inv) + " GB",
        >= 1048576 => (bytes / 1048576.0).ToString("0.0", Inv) + " MB",
        >= 1024 => (bytes / 1024.0).ToString("0", Inv) + " KB",
        _ => $"{bytes} B",
    };

    public static string Speed(double bps) => bps switch
    {
        >= 1_000_000 => (bps / 1e6).ToString("0.0", Inv) + " MB/s",
        >= 1_000 => (bps / 1e3).ToString("0", Inv) + " KB/s",
        _ => $"{(long)bps} B/s",
    };

    public static string Eta(double seconds)
    {
        var s = (long)Math.Max(0, seconds);
        if (s >= 3600) return $"About {s / 3600}h {s % 3600 / 60}m";
        if (s >= 60) return $"About {s / 60}m {s % 60}s";
        return $"About {s}s";
    }

    /// Pre-cache overlay sizes.
    public static string MB(long bytes)
    {
        var mb = bytes / 1048576.0;
        return mb < 1024 ? mb.ToString("0", Inv) + " MB" : (mb / 1024).ToString("0.00", Inv) + " GB";
    }
}
