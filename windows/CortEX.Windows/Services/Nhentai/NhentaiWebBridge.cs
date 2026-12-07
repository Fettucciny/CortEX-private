using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using WinRT.Interop;

namespace CortEX.Services.Nhentai;

/// A cookie of the shared WebView2 profile (plain data, usable off the UI thread).
public sealed record NhCookie(string Name, string Value, string Domain, string Path, DateTimeOffset? Expires, bool HttpOnly, bool Secure)
{
    public bool HostOnly => !Domain.StartsWith('.');
}

/// Hidden WebView2 on https://nhentai.net/ that runs the JSON API calls with `fetch()` inside a page that
/// already passed Cloudflare (inherits cf_clearance, the browser TLS fingerprint and UA).
/// The WebView is a CoreWebView2Controller parented to the main window HWND, never visible.
public sealed class NhentaiWebBridge
{
    public static NhentaiWebBridge Shared { get; } = new();

    private const string Home = "https://nhentai.net/";
    private CoreWebView2Controller? _controller;
    private CoreWebView2? _web;
    private volatile bool _ready;
    private Task<bool>? _init;
    private readonly object _initGate = new();
    private DateTime _publicAuthOffUntil = DateTime.MinValue;
    private bool _challengeBlocked;

    public bool IsReady => _ready;

    private static void Log(string m) => LogManager.Shared.Log("nhBridge", m);

    // MARK: lifecycle

    /// Start (or join) the bridge initialization. True when the page is loaded and past Cloudflare.
    public Task<bool> InitializeAsync()
    {
        lock (_initGate)
        {
            if (_ready) return Task.FromResult(true);
            if (_init is { IsCompleted: false }) return _init;
            return _init = NhWebEnvironment.OnUiAsync(InitCoreAsync);
        }
    }

    private async Task<bool> InitCoreAsync()
    {
        if (_ready) return true;
        try
        {
            var hwnd = WindowNative.GetWindowHandle(App.Window ?? throw new InvalidOperationException("no main window"));
            var env = await NhWebEnvironment.GetAsync();
            var controller = await env.CreateCoreWebView2ControllerAsync(CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)hwnd));
            controller.IsVisible = false;
            controller.Bounds = new Windows.Foundation.Rect(0, 0, 1, 1);
            var web = controller.CoreWebView2;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreDefaultScriptDialogsEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            NhWebEnvironment.UserAgent = web.Settings.UserAgent;
            _controller = controller;
            _web = web;

            await SeedCookiesAsync();
            await EnsureAuthCookiesAsync();
            if (await CookieAccessTokenAsync() is { } tok) NhentaiCookieManager.SaveToken(tok);

            var (ok, challenged) = await LoadHomeAsync(web, challengeSeconds: 10);
            if (!ok && challenged && !MainWindow.IsHiddenTestRun)
            {
                // Cloudflare wants a person. A visible window on the same profile lets the user pass the
                // check; its clearance cookie then covers this hidden page too.
                Log("init: the Cloudflare check needs the user, opening the verification window");
                await CortEX.Views.Nhentai.NhLoginWindow.VerifySiteAsync();
                (ok, challenged) = await LoadHomeAsync(web, challengeSeconds: 20);
            }
            if (!ok)
            {
                Log(challenged ? "init failed: Cloudflare check not passed" : "init failed");
                _challengeBlocked = challenged;
                try { controller.Close(); } catch { }       // the next try starts a fresh one
                _web = null; _controller = null;
                return false;
            }
            _challengeBlocked = false;
            var names = await NhWebEnvironment.ExecuteStringAsync(web, "document.cookie.split('; ').map(c => c.split('=')[0]).join(',')");
            Log($"ready; document.cookie names={names}");
            _ready = true;
            _ = Task.Delay(2500).ContinueWith(_ => PersistAuthCookiesAsync(), TaskScheduler.Default);
            return true;
        }
        catch (Exception e)
        {
            Log($"init error: {e.Message}");
            return false;
        }
    }

    /// Loads the home page. `ok` when it loaded past Cloudflare; `challenged` when a Cloudflare check
    /// was shown. Gives up 30 s after the start, or `challengeSeconds` after a check appeared.
    private static async Task<(bool ok, bool challenged)> LoadHomeAsync(CoreWebView2 web, int challengeSeconds)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        DateTime? challengedAt = null;
        async void OnCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (tcs.Task.IsCompleted) return;
            // Cloudflare serves its check page with HTTP 403, which WebView2 reports as a failed
            // navigation. When the check passes the page loads the site again, so keep waiting.
            var title = await NhWebEnvironment.ExecuteStringAsync(sender, "document.title");
            if (NhWebEnvironment.IsChallengeTitle(title) || (!args.IsSuccess && args.HttpStatusCode is 403 or 503))
            {
                if (challengedAt is null) Log($"init: Cloudflare check (HTTP {args.HttpStatusCode}, {title}), waiting");
                challengedAt ??= DateTime.UtcNow;
                return;
            }
            if (!args.IsSuccess) Log($"init navigation failed: {args.WebErrorStatus} (HTTP {args.HttpStatusCode})");
            tcs.TrySetResult(args.IsSuccess);
        }
        web.NavigationCompleted += OnCompleted;
        try
        {
            web.Navigate(Home);
            var started = DateTime.UtcNow;
            while (!tcs.Task.IsCompleted && (DateTime.UtcNow - started).TotalSeconds < 30
                   && !(challengedAt is { } at && (DateTime.UtcNow - at).TotalSeconds > challengeSeconds))
                await Task.WhenAny(tcs.Task, Task.Delay(250));
            if (!tcs.Task.IsCompleted && challengedAt is null) Log("init timed out (30 s)");
            return (tcs.Task.IsCompleted && tcs.Task.Result, challengedAt is not null);
        }
        finally { web.NavigationCompleted -= OnCompleted; }
    }

    /// Drop the WebView; the next call starts a fresh one (after login / CDN verification).
    public void Reset()
    {
        Shell.OnUi(() =>
        {
            try { _web?.Stop(); _controller?.Close(); } catch { }
            _web = null; _controller = null; _ready = false;
            lock (_initGate) _init = null;
            Log("reset");
        });
    }

    private async Task<CoreWebView2> RequireAsync()
    {
        if (!_ready) await InitializeAsync();
        return _ready && _web is { } w ? w : throw new NhentaiException(_challengeBlocked
            ? "nhentai asks to confirm you are human. Refresh to try again, and pass the check in the window that opens."
            : "Cannot connect to nhentai (bridge not ready)");
    }

    // MARK: cookies

    public Task<List<NhCookie>> GetCookiesAsync() => NhWebEnvironment.OnUiAsync(async () =>
    {
        if (_web is null) return new List<NhCookie>();
        return (await GetCookiesOn(_web)).ToList();
    });

    public static async Task<IEnumerable<NhCookie>> GetCookiesOn(CoreWebView2 web)
    {
        var all = await web.CookieManager.GetCookiesAsync("");
        return all.Where(c => c.Domain.Contains("nhentai")).Select(c => new NhCookie(c.Name, c.Value, c.Domain, c.Path,
            c.IsSession ? null : DateTimeOffset.FromUnixTimeMilliseconds((long)(c.Expires * 1000)), c.IsHttpOnly, c.IsSecure)).ToList();
    }

    private Task SetCookieAsync(string name, string value, string domain, string path, bool httpOnly, DateTimeOffset expires) =>
        NhWebEnvironment.OnUiAsync(() =>
        {
            if (_web is null) return Task.FromResult(false);
            var c = _web.CookieManager.CreateCookie(name, value, domain, path);
            c.IsSecure = true;
            c.IsHttpOnly = httpOnly;
            c.Expires = expires.ToUnixTimeMilliseconds() / 1000.0;
            _web.CookieManager.AddOrUpdateCookie(c);
            return Task.FromResult(true);
        });

    private Task DeleteCookieAsync(NhCookie cookie) => NhWebEnvironment.OnUiAsync(async () =>
    {
        if (_web is null) return false;
        foreach (var c in await _web.CookieManager.GetCookiesAsync(""))
            if (c.Name == cookie.Name && c.Domain == cookie.Domain && c.Path == cookie.Path) _web.CookieManager.DeleteCookie(c);
        return true;
    });

    /// Seed non-auth cookies of the saved cookie string that the store doesn't have yet.
    private async Task SeedCookiesAsync()
    {
        var saved = NhentaiCookieManager.ParseCookieString(NhentaiCookieManager.Cookies);
        if (saved.Count == 0) return;
        var have = (await GetCookiesAsync()).Select(c => c.Name).ToHashSet();
        var added = 0;
        foreach (var (name, value) in saved)
        {
            if (have.Contains(name) || NhentaiCookieManager.AuthCookieNames.Contains(name)) continue;
            await SetCookieAsync(name, value, ".nhentai.net", "/", false, DateTimeOffset.UtcNow.AddDays(30));
            added++;
        }
        if (added > 0) Log($"seeded {added} cookie(s) from the saved string");
    }

    /// Session auth cookies -> 30-day persistent; missing ones restored from the DPAPI backup.
    public async Task EnsureAuthCookiesAsync()
    {
        var cookies = await GetCookiesAsync();
        var backup = NhentaiCookieManager.LoadAuthCookies();
        var legacy = NhentaiCookieManager.ParseCookieString(NhentaiCookieManager.Cookies);
        var expires = DateTimeOffset.UtcNow.AddDays(30);
        foreach (var name in NhentaiCookieManager.AuthCookieNames)
        {
            var existing = cookies.Where(c => c.Name == name && c.Value.Length > 0).ToList();
            if (existing.Count > 0)
            {
                foreach (var c in existing.Where(c => c.Expires is null))
                    await SetCookieAsync(c.Name, c.Value, c.Domain, c.Path, c.HttpOnly, expires);
                continue;
            }
            if (backup.TryGetValue(name, out var r))
            {
                var domain = r.Domain.StartsWith('.') ? r.Domain : "nhentai.net";
                await SetCookieAsync(name, r.Value, domain, string.IsNullOrEmpty(r.Path) ? "/" : r.Path, r.HttpOnly, expires);
                Log($"restored {name} from backup (len={r.Value.Length})");
                continue;
            }
            var old = legacy.FirstOrDefault(p => p.Name == name);
            if (!string.IsNullOrEmpty(old.Value))
            {
                await SetCookieAsync(name, old.Value, "nhentai.net", "/", name == "refresh_token", expires);
                Log($"restored {name} from old backup (len={old.Value.Length})");
                continue;
            }
            Log($"{name} missing and no backup");
        }
    }

    public async Task PersistAuthCookiesAsync()
    {
        try
        {
            var cookies = await GetCookiesAsync();
            NhentaiCookieManager.SaveAuthCookies(cookies.Select(c => (c.Name, c.Value, c.Domain, c.Path, c.Secure, c.HttpOnly)));
            await EnsureAuthCookiesAsync();
        }
        catch (Exception e) { Log($"persist auth cookies failed: {e.Message}"); }
    }

    private async Task PruneDuplicateAuthCookiesAsync()
    {
        var cookies = await GetCookiesAsync();
        foreach (var name in NhentaiCookieManager.AuthCookieNames)
        {
            if (!cookies.Any(c => c.Name == name && c.HostOnly)) continue;
            foreach (var dup in cookies.Where(c => c.Name == name && !c.HostOnly))
            {
                await DeleteCookieAsync(dup);
                Log($"pruned stale {name}@{dup.Domain}");
            }
        }
    }

    private static IEnumerable<NhCookie> SortTokens(IEnumerable<NhCookie> cookies) =>
        cookies.Where(c => c.Name == "access_token" && c.Value.Length > 0)
            .OrderBy(c => c.HostOnly ? 0 : 1).ThenByDescending(c => c.Expires ?? DateTimeOffset.MinValue);

    private async Task<string?> CookieAccessTokenAsync()
    {
        var c = SortTokens(await GetCookiesAsync()).FirstOrDefault();
        return c is null ? null : Uri.UnescapeDataString(c.Value);
    }

    private async Task<List<string>> AccessTokenCandidatesAsync()
    {
        var list = new List<string>();
        void Add(string? t)
        {
            if (string.IsNullOrEmpty(t)) return;
            t = Uri.UnescapeDataString(t);
            if (!list.Contains(t)) list.Add(t);
        }
        foreach (var c in SortTokens(await GetCookiesAsync())) Add(c.Value);
        var doc = await DocumentCookieAsync();
        foreach (var (n, v) in NhentaiCookieManager.ParseCookieString(doc)) if (n == "access_token") Add(v);
        Add(NhentaiCookieManager.ApiToken);
        return list;
    }

    private Task<string> DocumentCookieAsync() => NhWebEnvironment.OnUiAsync(async () =>
        _web is null ? "" : await NhWebEnvironment.ExecuteStringAsync(_web, "document.cookie"));

    private async Task LogAuthStateAsync(string label)
    {
        try
        {
            var cookies = await GetCookiesAsync();
            var inv = cookies.Select(c => $"{c.Name}@{c.Domain}{(c.HttpOnly ? " httpOnly" : "")} len={c.Value.Length} exp={(c.Expires?.ToString("O") ?? "session")}").OrderBy(s => s);
            Log($"[{label}] cookies ({cookies.Count}): {string.Join(" | ", inv)}");
            var names = string.Join(",", NhentaiCookieManager.ParseCookieString(await DocumentCookieAsync()).Select(p => p.Name));
            Log($"[{label}] document.cookie names={names}");
            var i = 0;
            foreach (var t in await AccessTokenCandidatesAsync()) Log($"[{label}] token #{i++}: len={t.Length} {JwtExpiryDescription(t)}");
            var key = NhentaiCookieManager.ApiKey;
            Log($"[{label}] stored loggedIn={NhentaiCookieManager.IsLoggedIn} hasToken={NhentaiCookieManager.ApiToken is not null} apiKey={(key is null ? "not set" : $"set (len={key.Length})")}");
            var backup = NhentaiCookieManager.LoadAuthCookies().Select(kv => $"{kv.Key}(len={kv.Value.Value.Length} domain={kv.Value.Domain})");
            Log($"[{label}] login cookie backup: {(backup.Any() ? string.Join(", ", backup) : "none")}");
        }
        catch { }
    }

    public static string JwtExpiryDescription(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return "not a JWT";
        try
        {
            var b64 = parts[1].Replace('-', '+').Replace('_', '/');
            while (b64.Length % 4 != 0) b64 += "=";
            using var doc = JsonDocument.Parse(Convert.FromBase64String(b64));
            if (!doc.RootElement.TryGetProperty("exp", out var exp) || !exp.TryGetDouble(out var e)) return "JWT without exp";
            var diff = e - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var mins = (int)(Math.Abs(diff) / 60);
            return diff > 0 ? $"JWT valid for {mins} min" : $"JWT EXPIRED {mins} min ago";
        }
        catch { return "JWT (unreadable)"; }
    }

    // MARK: requests

    private const string RawRequestJs = """
        try {
            const headers = {'Accept': 'application/json'};
            if (auth) headers['Authorization'] = auth;
            const response = await fetch(targetUrl, {method: method, credentials: 'include', headers: headers});
            const text = await response.text();
            return JSON.stringify({status: response.status, body: text});
        } catch (e) {
            return JSON.stringify({status: 0, body: String(e && e.message || e)});
        }
        """;

    private async Task<(int Status, string Body)> RawRequestAsync(string url, string method, string? auth)
    {
        var web = await RequireAsync();
        var json = await NhWebEnvironment.OnUiAsync(() =>
            NhWebEnvironment.EvaluateAsync(web, RawRequestJs, ["targetUrl", "auth", "method"], [url, auth ?? "", method]));
        if (json is null) throw new NhentaiException("nhentai: bad bridge response");
        try
        {
            using var doc = JsonDocument.Parse(json);
            return (doc.RootElement.GetProperty("status").GetInt32(), doc.RootElement.GetProperty("body").GetString() ?? "");
        }
        catch (Exception e) when (e is not NhentaiException) { throw new NhentaiException("nhentai: bad bridge response"); }
    }

    private async Task<string?> PublicAuthHeaderAsync()
    {
        if (DateTime.UtcNow < _publicAuthOffUntil) return null;
        if (NhentaiCookieManager.ApiKey is { } key) return $"Key {key}";
        return await CookieAccessTokenAsync() is { } t ? $"User {t}" : null;
    }

    private static string Tail(string url, int n) => url.Length <= n ? url : url[^n..];

    /// Public GET (API JSON or HTML). `cookieOnly` sends no Authorization header.
    public async Task<string> FetchAsync(string url, bool cookieOnly = false, CancellationToken ct = default)
    {
        await RequireAsync();
        var header = cookieOnly ? null : await PublicAuthHeaderAsync();
        var attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await NhRateLimiter.ThrottleAsync(url, header is not null, ct);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var (status, body) = await RawRequestAsync(url, "GET", header);
            Log($"GET {Tail(url, 80)}: {status} {body.Length} {sw.ElapsedMilliseconds}ms{(header is null ? "" : " [auth]")}");
            if (status == 200) return body;
            if (status == 401 && header is not null)
            {
                _publicAuthOffUntil = DateTime.UtcNow.AddSeconds(600);
                header = null;
                continue;
            }
            if (status == 429 && attempt < 2)
            {
                await Task.Delay(TimeSpan.FromSeconds((attempt + 1) * 5), ct);
                attempt++;
                continue;
            }
            Log($"  response: {body[..Math.Min(200, body.Length)]}");
            throw new NhentaiException(status == 0 ? $"nhentai request failed: {body[..Math.Min(120, body.Length)]}" : $"nhentai returned HTTP {status}", status);
        }
    }

    /// GET for endpoints that need the account (favorites, blacklist).
    public async Task<string> FetchAuthenticatedAsync(string url, CancellationToken ct = default)
    {
        await RequireAsync();
        await EnsureAuthCookiesAsync();
        await PruneDuplicateAuthCookiesAsync();
        await LogAuthStateAsync("before");
        NhentaiException last = new NhAuthFetchException(401, "no access_token cookie - not logged in");
        var tried = new HashSet<string>();

        async Task<string?> Attempt(string header, string label)
        {
            if (!tried.Add(header)) return null;
            await NhRateLimiter.ThrottleAsync(url, true, ct);
            var o = await RawRequestAsync(url, "GET", header);
            var retries = 0;
            while (o.Status == 429 && retries < 3)
            {
                var wait = 10 * (retries + 1);
                Log($"auth GET 429, waiting {wait}s...");
                await Task.Delay(TimeSpan.FromSeconds(wait), ct);
                retries++;
                o = await RawRequestAsync(url, "GET", header);
            }
            Log($"auth GET [{label}] {Tail(url, 60)}: status={o.Status} size={o.Body.Length}");
            if (o.Status == 200) return o.Body;
            Log($"  response: {o.Body[..Math.Min(160, o.Body.Length)]}");
            last = new NhAuthFetchException(o.Status, o.Body[..Math.Min(200, o.Body.Length)]);
            if (o.Status == 429) throw last;
            return null;
        }

        async Task<string?> TryAll(string round)
        {
            var candidates = await AccessTokenCandidatesAsync();
            Log($"auth {round}: {candidates.Count} token candidate(s)");
            for (var i = 0; i < candidates.Count; i++)
            {
                if (await Attempt($"User {candidates[i]}", $"{round} User #{i}") is { } body)
                {
                    NhentaiCookieManager.SaveToken(candidates[i]);
                    await PersistAuthCookiesAsync();
                    return body;
                }
            }
            return null;
        }

        if (NhentaiCookieManager.ApiKey is { } key)
        {
            if (await Attempt($"Key {key}", "API key") is { } b) return b;
            Log($"API key was rejected (status {last.Status}), trying the login cookies");
        }
        if (await TryAll("initial") is { } b1) return b1;
        if (await SiteRefreshAsync())
        {
            await LogAuthStateAsync("after site refresh");
            if (await TryAll("after site refresh") is { } b2) return b2;
        }
        if (await RefreshAccessTokenAsync() is { } newToken &&
            await Attempt($"User {newToken}", "after API refresh") is { } b3)
        {
            NhentaiCookieManager.SaveToken(newToken);
            return b3;
        }
        var first = (await AccessTokenCandidatesAsync()).FirstOrDefault();
        if (first is not null)
        {
            try
            {
                var probe = await RawRequestAsync("https://nhentai.net/api/v2/user", "GET", $"User {first}");
                Log($"probe GET /api/v2/user [User #0]: status={probe.Status}");
            }
            catch { }
        }
        Log($"auth GET failed: status={last.Status}");
        throw last;
    }

    /// POST / DELETE needing the account (favorite add / remove). Returns the response body.
    public async Task<string> SendAuthenticatedAsync(string url, string method, CancellationToken ct = default)
    {
        await RequireAsync();
        await EnsureAuthCookiesAsync();
        var headers = new List<(string Header, string Label)>();
        if (NhentaiCookieManager.ApiKey is { } key) headers.Add(($"Key {key}", "API key"));
        if (await CookieAccessTokenAsync() is { } token) headers.Add(($"User {token}", "login"));
        NhentaiException last = new NhAuthFetchException(401, "no API key or login");

        async Task<string?> Run(string header, string label)
        {
            await NhRateLimiter.ThrottleAsync(url, true, ct);
            var o = await RawRequestAsync(url, method, header);
            Log($"{method} {Tail(url, 60)} [{label}]: status={o.Status}");
            if (o.Status is >= 200 and < 300) return o.Body;
            last = new NhAuthFetchException(o.Status, o.Body[..Math.Min(200, o.Body.Length)]);
            Log($"  response: {o.Body[..Math.Min(160, o.Body.Length)]}");
            if (o.Status == 429) throw last;
            return null;
        }

        foreach (var (h, label) in headers)
            if (await Run(h, label) is { } body) return body;
        if (last.Status == 401 && await SiteRefreshAsync() && await CookieAccessTokenAsync() is { } t2)
            if (await Run($"User {t2}", "login after refresh") is { } body2) return body2;
        throw last;
    }

    /// GET /api/v2/user with `Key <key>`: the HTTP status (200 = works), 0 on error.
    public async Task<int> CheckApiKeyAsync(string key)
    {
        try
        {
            await RequireAsync();
            const string url = "https://nhentai.net/api/v2/user";
            await NhRateLimiter.ThrottleAsync(url, true);
            var status = (await RawRequestAsync(url, "GET", $"Key {key}")).Status;
            Log($"API key check: status={status}");
            return status;
        }
        catch (Exception e)
        {
            Log($"API key check failed: {e.Message}");
            return 0;
        }
    }

    // MARK: token refresh

    private const string SiteRefreshJs = """
        try {
            const r = await fetch('/auth/refresh', {method: 'POST', credentials: 'include'});
            const t = await r.text();
            let shape = 'len=' + t.length;
            try { const j = JSON.parse(t); shape = 'keys=' + Object.keys(j).join(','); if (j.error || j.detail) shape += ' error=' + String(j.error || j.detail).slice(0, 120); } catch (e) {}
            return JSON.stringify({status: r.status, shape: shape});
        } catch (e) { return JSON.stringify({status: 0, shape: String(e && e.message || e)}); }
        """;

    private async Task<bool> SiteRefreshAsync()
    {
        try
        {
            var web = await RequireAsync();
            var json = await NhWebEnvironment.OnUiAsync(() => NhWebEnvironment.EvaluateAsync(web, SiteRefreshJs, [], []));
            using var doc = JsonDocument.Parse(json ?? "{}");
            var status = doc.RootElement.TryGetProperty("status", out var s) ? s.GetInt32() : 0;
            var shape = doc.RootElement.TryGetProperty("shape", out var sh) ? sh.GetString() : "";
            Log($"site refresh: status={status} {shape}");
            if (status is >= 200 and < 300)
            {
                await PersistAuthCookiesAsync();
                return true;
            }
        }
        catch (Exception e) { Log($"site refresh failed: {e.Message}"); }
        return false;
    }

    private const string ApiRefreshJs = """
        try {
            const resp = await fetch('https://nhentai.net/api/v2/auth/refresh', {
                method: 'POST',
                headers: {'Content-Type': 'application/json'},
                body: JSON.stringify({refresh_token: rt}),
                credentials: 'include'
            });
            const text = await resp.text();
            return JSON.stringify({status: resp.status, body: text});
        } catch(e) {
            return JSON.stringify({status: 0, error: e.message});
        }
        """;

    private async Task<string?> RefreshAccessTokenAsync()
    {
        try
        {
            var web = await RequireAsync();
            var rt = NhentaiCookieManager.ParseCookieString(await DocumentCookieAsync()).FirstOrDefault(p => p.Name == "refresh_token").Value;
            if (string.IsNullOrEmpty(rt))
                rt = (await GetCookiesAsync()).Where(c => c.Name == "refresh_token" && c.Value.Length > 0)
                    .OrderByDescending(c => c.Expires ?? DateTimeOffset.MinValue).FirstOrDefault()?.Value;
            if (string.IsNullOrEmpty(rt)) { Log("API refresh: no refresh_token"); return null; }
            rt = Uri.UnescapeDataString(rt);
            var json = await NhWebEnvironment.OnUiAsync(() => NhWebEnvironment.EvaluateAsync(web, ApiRefreshJs, ["rt"], [rt]));
            using var doc = JsonDocument.Parse(json ?? "{}");
            var status = doc.RootElement.TryGetProperty("status", out var s) ? s.GetInt32() : 0;
            Log($"API refresh: status={status}");
            if (status != 200 || !doc.RootElement.TryGetProperty("body", out var b)) return null;
            using var body = JsonDocument.Parse(b.GetString() ?? "{}");
            if (!body.RootElement.TryGetProperty("access_token", out var at) || at.GetString() is not { Length: > 0 } access) return null;
            var expires = DateTimeOffset.UtcNow.AddDays(30);
            if (body.RootElement.TryGetProperty("refresh_token", out var nrt) && nrt.GetString() is { Length: > 0 } newRt)
                await SetCookieAsync("refresh_token", newRt, "nhentai.net", "/", true, expires);
            await SetCookieAsync("access_token", access, "nhentai.net", "/", false, expires);
            await PersistAuthCookiesAsync();
            return access;
        }
        catch (Exception e)
        {
            Log($"API refresh failed: {e.Message}");
            return null;
        }
    }

    /// Cookie header value for direct CDN requests: the saved string, else the live store.
    public static string? CookieHeader => NhentaiCookieManager.Cookies;

    internal static string Utf8Preview(byte[] data, int max = 200) =>
        Encoding.UTF8.GetString(data, 0, Math.Min(max, data.Length)).Replace('\n', ' ');
}
