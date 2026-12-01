using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CortEX.Services.AppShell;

/// Update checks (iOS UpdateChecker + UpstreamChecker).
/// - Own builds: GitHub Releases of Fettucciny/CortEX-private whose tag starts with "win-" (zip asset),
///   anonymous, at most once a day at launch; compared with BuildInfo.Version. Tags are expected as
///   "win-<major>.<minor>.<build>" (an optional "v" after "win-" is accepted).
/// - Upstream: the original app's latest release (CielDevApp/CortEX), at most once an hour.
public static class UpdateChecker
{
    public const string ReleaseTag = "v02a-f47";
    public const string OwnRepo = "Fettucciny/CortEX-private";
    public const string OwnReleasesPage = "https://github.com/Fettucciny/CortEX-private/releases";
    private const string UpstreamRepo = "CielDevApp/CortEX";

    public sealed record Release(string Tag, string Url, string? Title, DateTimeOffset? Published, Version? Version);

    public static string Installed => BuildInfo.Version;

    /// "Cort:EX 0.1.0 (based on ver.02a f47)"
    public static string DisplayName => $"Cort:EX {Installed} (based on {ReleaseTag.Replace("v02a-f", "ver.02a f")})";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("CortEX-Windows");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        h.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        return h;
    }

    public static bool CheckDisabled
    {
        get => Settings.GetBool(Keys.UpdateCheckDisabled);
        set => Settings.Set(Keys.UpdateCheckDisabled, value);
    }

    public static bool UpstreamCheckDisabled
    {
        get => Settings.GetBool(Keys.UpstreamCheckDisabled);
        set => Settings.Set(Keys.UpstreamCheckDisabled, value);
    }

    /// "win-0.2.1" / "win-v0.2.1" → 0.2.1; null when there are no digits.
    public static Version? ParseWinTag(string tag)
    {
        var s = tag.StartsWith("win-", StringComparison.OrdinalIgnoreCase) ? tag[4..] : tag;
        s = s.TrimStart('v', 'V');
        var digits = new string(s.TakeWhile(c => char.IsAsciiDigit(c) || c == '.').ToArray()).Trim('.');
        if (digits.Length == 0) return null;
        if (!digits.Contains('.')) digits += ".0";
        return Version.TryParse(digits, out var v) ? v : null;
    }

    private static Version InstalledVersion => Version.TryParse(Installed, out var v) ? v : new Version(0, 0);

    public static bool IsNewer(Release r) => r.Version is { } v && Normalize(v) > Normalize(InstalledVersion);

    private static Version Normalize(Version v) =>
        new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    /// Latest Windows release. ok = false when the request failed; latest = null when none exists.
    public static async Task<(bool ok, Release? latest)> FetchLatest()
    {
        try
        {
            var json = await Http.GetStringAsync($"https://api.github.com/repos/{OwnRepo}/releases?per_page=30");
            if (JsonNode.Parse(json) is not JsonArray arr) return (false, null);
            Release? best = null;
            foreach (var r in arr)
            {
                if (r is null) continue;
                var tag = r["tag_name"]?.GetValue<string>();
                if (tag is null || !tag.StartsWith("win-", StringComparison.OrdinalIgnoreCase)) continue;
                if (r["draft"]?.GetValue<bool>() == true || r["prerelease"]?.GetValue<bool>() == true) continue;
                var rel = new Release(tag, r["html_url"]?.GetValue<string>() ?? OwnReleasesPage,
                    r["name"]?.GetValue<string>(), ParseDate(r["published_at"]?.GetValue<string>()), ParseWinTag(tag));
                if (rel.Version is null) continue;
                if (best is null || rel.Version > best.Version) best = rel;
            }
            return (true, best);
        }
        catch (Exception e)
        {
            LogManager.Shared.Log("App", $"update check failed: {e.Message}");
            return (false, null);
        }
    }

    /// The original app's latest release, or null.
    public static async Task<Release?> FetchUpstream()
    {
        try
        {
            var json = await Http.GetStringAsync($"https://api.github.com/repos/{UpstreamRepo}/releases/latest");
            var r = JsonNode.Parse(json);
            var tag = r?["tag_name"]?.GetValue<string>();
            if (tag is null) return null;
            return new Release(tag, r!["html_url"]?.GetValue<string>() ?? $"https://github.com/{UpstreamRepo}/releases/latest",
                r["name"]?.GetValue<string>() ?? tag, ParseDate(r["published_at"]?.GetValue<string>()), null);
        }
        catch (Exception e)
        {
            LogManager.Shared.Log("App", $"upstream check failed: {e.Message}");
            return null;
        }
    }

    /// Substring after the last 'f', leading digits and dots: "v02a-f47" → 47, "v02a-f11.1" → 11.1.
    public static double ParseUpstream(string tag)
    {
        var i = tag.LastIndexOf('f');
        if (i < 0) return 0;
        var s = new string(tag[(i + 1)..].TakeWhile(c => char.IsAsciiDigit(c) || c == '.').ToArray());
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }

    private static DateTimeOffset? ParseDate(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static double Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // ---- launch prompts (12.3) ----

    /// Runs once at launch: both checks in parallel, then the prompts after the lock screen is gone.
    public static async Task RunLaunchCheck()
    {
        Task<(bool ok, Release? latest)> own = Task.FromResult<(bool, Release?)>((false, null));
        if (!CheckDisabled && Now - Settings.GetDouble(Keys.UpdateLastCheck) >= 86400)
        {
            Settings.Set(Keys.UpdateLastCheck, Now);
            own = FetchLatest();
        }
        Task<Release?> upstream = Task.FromResult<Release?>(null);
        if (!UpstreamCheckDisabled && Now - Settings.GetDouble(Keys.UpstreamLastCheck) >= 3600)
        {
            Settings.Set(Keys.UpstreamLastCheck, Now);
            upstream = FetchUpstream();
        }
        await Task.WhenAll(own, upstream);

        Release? pendingUpstream = null;
        if (upstream.Result is { } up && ParseUpstream(up.Tag) > ParseUpstream(ReleaseTag)
            && Settings.GetString(Keys.UpstreamSkippedTag) != up.Tag) pendingUpstream = up;

        Release? newer = null;
        if (own.Result is (true, { } latest) && IsNewer(latest) && Settings.GetString(Keys.UpdateSkippedTag) != latest.Tag)
            newer = latest;
        if (newer is null && pendingUpstream is null) return;

        await Dialogs.WhenLockScreenDismissed();
        if (newer is not null)
        {
            LogManager.Shared.Log("App", $"update available: {newer.Tag} (installed {Installed})");
            await ShowOwnPrompt(newer);
            if (pendingUpstream is not null) await Task.Delay(500);
        }
        if (pendingUpstream is not null) await ShowUpstreamPrompt(pendingUpstream);
    }

    private static string OwnMessage(Release r) =>
        $"Cort:EX {r.Tag} is available on the releases page.\nInstalled: {Installed}";

    /// Alert A: Update / Skip this version / Never check again / Later.
    private static async Task ShowOwnPrompt(Release r)
    {
        var never = false;
        var d = new ContentDialog
        {
            Title = "A new version is available",
            PrimaryButtonText = "Update",
            SecondaryButtonText = "Skip this version",
            CloseButtonText = "Later",
            DefaultButton = ContentDialogButton.Primary,
        };
        var neverButton = new HyperlinkButton
        {
            Content = "Never check again", Padding = new Thickness(0), Margin = new Thickness(0, 12, 0, 0),
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xFF, 0x45, 0x3A)),
        };
        neverButton.Click += (_, _) => { never = true; d.Hide(); };
        d.Content = new StackPanel { Children = { Dialogs.Body(OwnMessage(r)), neverButton } };
        var result = await Dialogs.Show(d);
        if (never) { CheckDisabled = true; return; }
        switch (result)
        {
            case ContentDialogResult.Primary: await Open(r.Url); break;
            case ContentDialogResult.Secondary: Settings.Set(Keys.UpdateSkippedTag, r.Tag); break;
        }
    }

    /// Alert B: View release / Skip this version / Later.
    private static async Task ShowUpstreamPrompt(Release r)
    {
        var lines = new List<string>
        {
            $"{r.Tag} was released in the original repo (CielDevApp/CortEX)" +
            (r.Published is { } p ? $" on {p.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}" : "") + ".",
        };
        if (!string.IsNullOrWhiteSpace(r.Title) && r.Title != r.Tag) lines.Add(r.Title!);
        lines.Add($"Your build is based on {ReleaseTag}, so its changes aren't in your build yet.");
        var d = new ContentDialog
        {
            Title = "Original Cort:EX has a new release",
            Content = Dialogs.Body(string.Join("\n\n", lines)),
            PrimaryButtonText = "View release",
            SecondaryButtonText = "Skip this version",
            CloseButtonText = "Later",
            DefaultButton = ContentDialogButton.Primary,
        };
        switch (await Dialogs.Show(d))
        {
            case ContentDialogResult.Primary: await Open(r.Url); break;
            case ContentDialogResult.Secondary: Settings.Set(Keys.UpstreamSkippedTag, r.Tag); break;
        }
    }

    /// Settings > "Check for updates".
    public static async Task CheckManually()
    {
        var (ok, latest) = await FetchLatest();
        if (!ok)
        {
            await Dialogs.Alert("Updates", "Check failed. Check your connection.");
            return;
        }
        if (latest is not null && IsNewer(latest))
        {
            var d = new ContentDialog
            {
                Title = "Updates", Content = Dialogs.Body(OwnMessage(latest)),
                PrimaryButtonText = "Update", CloseButtonText = "OK", DefaultButton = ContentDialogButton.Primary,
            };
            if (await Dialogs.Show(d) == ContentDialogResult.Primary) await Open(latest.Url);
            return;
        }
        await Dialogs.Alert("Updates", $"Up to date ({Installed})");
    }

    public static async Task Open(string url)
    {
        try { await Windows.System.Launcher.LaunchUriAsync(new Uri(url)); }
        catch (Exception e) { LogManager.Shared.Log("App", $"open url failed: {e.Message}"); }
    }
}
