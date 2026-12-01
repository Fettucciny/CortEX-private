using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;

namespace CortEX.Services.Nhentai;

/// One CoreWebView2Environment (user-data folder AppPaths.WebView) shared by every nhentai WebView2
/// (bridge, login, CDN verification, favorites render, favorite click) so they share cookies.
public static class NhWebEnvironment
{
    private static Task<CoreWebView2Environment>? _env;
    private static readonly object Gate = new();

    /// Call from the UI thread.
    public static Task<CoreWebView2Environment> GetAsync()
    {
        lock (Gate)
        {
            if (_env is { IsFaulted: false, IsCanceled: false }) return _env;
            return _env = CoreWebView2Environment.CreateWithOptionsAsync("", AppPaths.WebView, new CoreWebView2EnvironmentOptions()).AsTask();
        }
    }

    /// WebView2's own user agent (no spoofing: Turnstile cross-checks the engine). Mirrored on all
    /// direct HttpClient requests because cf_clearance is bound to the UA. Persisted so CDN requests
    /// made before the bridge starts use it too.
    public static string UserAgent
    {
        get
        {
            var ua = Settings.GetString(NhKeys.UserAgent);
            return string.IsNullOrEmpty(ua) ? FallbackUserAgent : ua;
        }
        set
        {
            if (!string.IsNullOrEmpty(value) && value != Settings.GetString(NhKeys.UserAgent))
                Settings.Set(NhKeys.UserAgent, value);
        }
    }

    private const string FallbackUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36 Edg/142.0.0.0";

    public static DispatcherQueue? Dispatcher => App.Window?.DispatcherQueue;

    /// Run `work` on the UI thread and await its result from any thread.
    public static Task<T> OnUiAsync<T>(Func<Task<T>> work)
    {
        var q = Dispatcher ?? throw new InvalidOperationException("no UI dispatcher");
        if (q.HasThreadAccess) return work();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!q.TryEnqueue(async () =>
            {
                try { tcs.SetResult(await work()); }
                catch (Exception e) { tcs.SetException(e); }
            }))
            tcs.SetException(new InvalidOperationException("UI dispatcher unavailable"));
        return tcs.Task;
    }

    /// Evaluate an async JS function body with JSON-literal arguments through CDP Runtime.evaluate
    /// (awaits promises, unlike ExecuteScriptAsync). Returns the string the function returns, or null.
    /// `paramNames` / `args` must have the same length. UI thread.
    public static async Task<string?> EvaluateAsync(CoreWebView2 web, string body, string[] paramNames, object?[] args)
    {
        var argList = string.Join(", ", args.Select(a => JsonSerializer.Serialize(a)));
        var expression = $"(async ({string.Join(", ", paramNames)}) => {{\n{body}\n}})({argList})";
        var param = JsonSerializer.Serialize(new { expression, awaitPromise = true, returnByValue = true });
        var raw = await web.CallDevToolsProtocolMethodAsync("Runtime.evaluate", param);
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.TryGetProperty("exceptionDetails", out var ex))
        {
            var text = ex.TryGetProperty("text", out var t) ? t.GetString() : "exception";
            throw new NhentaiException($"JS error: {text}");
        }
        if (doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
            return v.GetString();
        return null;
    }

    /// Evaluate a synchronous expression (document.title, document.cookie) and unquote the result. UI thread.
    public static async Task<string> ExecuteStringAsync(CoreWebView2 web, string expression)
    {
        try
        {
            var raw = await web.ExecuteScriptAsync(expression);
            if (string.IsNullOrEmpty(raw) || raw == "null") return "";
            return JsonSerializer.Deserialize<string>(raw) ?? "";
        }
        catch { return ""; }
    }

    public static bool IsChallengeTitle(string title)
    {
        var t = title.ToLowerInvariant();
        return t.Contains("just a moment") || t.Contains("cloudflare") || t.Contains("checking");
    }
}

/// Settings keys of the nhentai area (iOS UserDefaults names; windows-only ones prefixed "win.").
public static class NhKeys
{
    public const string BlacklistIDs = "nhBlacklistIDs";
    public const string BlacklistFetchedAt = "nhBlacklistFetchedAt";
    public const string HideBlacklisted = "nhHideBlacklisted";
    public const string AiGeneratedTagIDs = "aiGeneratedTagIDs.nhentai";
    public const string TagInfoCache = "nhTagInfoCache.v1";
    public const string SearchHistory = "advancedSearchHistory.v1";
    public const string UserAgent = "win.nhUserAgent";
    public const string SearchTipDismissed = "tips.NhentaiSearchTip.dismissed";
    public const string FavoritesTipDismissed = "tips.FavoritesSyncTip.dismissed";
    public const string FavoritesSort = "win.nhFavoritesSort";
}
