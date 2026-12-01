using System.Text.RegularExpressions;

namespace CortEX.Services.Nhentai;

/// Shown by For You while a request waits for nhentai's per-minute limit.
public sealed record NhRateLimitStatus(string Bucket, DateTime WaitingUntil);

/// Client-side throttle for /api/v2/* (per bucket, 60 s sliding window, one request headroom).
public static partial class NhRateLimiter
{
    private sealed record Rule(string Bucket, int Anon, int Authed, string? Prefix = null, Regex? Pattern = null);

    private static readonly Rule[] Rules =
    [
        new("search", 10, 20, "/api/v2/search"),
        new("tagged", 15, 30, "/api/v2/galleries/tagged"),
        new("popular", 8, 8, "/api/v2/galleries/popular"),
        new("random", 20, 30, "/api/v2/galleries/random"),
        new("related", 12, 30, Pattern: RelatedRx()),
        new("favorite", 15, 15, Pattern: FavoriteRx()),
        new("gallery", 20, 45, Pattern: GalleryRx()),
        new("list", 15, 30, Pattern: ListRx()),
        new("tagids", 15, 15, "/api/v2/tags/ids"),
        new("favorites", 15, 15, "/api/v2/favorites"),
        new("blacklist", 45, 45, "/api/v2/blacklist"),
        new("user", 45, 45, "/api/v2/user"),
    ];

    private static readonly Dictionary<string, List<DateTime>> Windows = [];
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static NhRateLimitStatus? Status { get; private set; }
    public static event Action? StatusChanged;

    public static async Task ThrottleAsync(string url, bool authed, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        var path = uri.AbsolutePath;
        if (!path.StartsWith("/api/v2/")) return;
        var rule = Rules.FirstOrDefault(r => r.Prefix is { } p ? path.StartsWith(p) : r.Pattern!.IsMatch(path));
        if (rule is null) return;
        var limit = Math.Max(1, (authed ? rule.Authed : rule.Anon) - 1);
        while (true)
        {
            TimeSpan wait;
            await Gate.WaitAsync(ct);
            try
            {
                var now = DateTime.UtcNow;
                if (!Windows.TryGetValue(rule.Bucket, out var stamps)) Windows[rule.Bucket] = stamps = [];
                stamps.RemoveAll(t => (now - t).TotalSeconds >= 60);
                if (stamps.Count < limit)
                {
                    stamps.Add(now);
                    if (Status is { } s && s.WaitingUntil <= now.AddSeconds(0.2)) SetStatus(null);
                    return;
                }
                var secs = Math.Max(0.2, 60 - (now - stamps.Min()).TotalSeconds + 0.1);
                wait = TimeSpan.FromSeconds(secs);
                SetStatus(new NhRateLimitStatus(rule.Bucket, DateTime.Now + wait));
            }
            finally { Gate.Release(); }
            LogManager.Shared.Log("nhBridge", $"rate limit {rule.Bucket}: waiting {wait.TotalSeconds:0.0}s");
            await Task.Delay(wait, ct);
        }
    }

    private static void SetStatus(NhRateLimitStatus? s)
    {
        Status = s;
        StatusChanged?.Invoke();
    }

    [GeneratedRegex(@"^/api/v2/galleries/\d+/related")] private static partial Regex RelatedRx();
    [GeneratedRegex(@"^/api/v2/galleries/\d+/favorite")] private static partial Regex FavoriteRx();
    [GeneratedRegex(@"^/api/v2/galleries/\d+/?$")] private static partial Regex GalleryRx();
    [GeneratedRegex(@"^/api/v2/galleries/?$")] private static partial Regex ListRx();
}
