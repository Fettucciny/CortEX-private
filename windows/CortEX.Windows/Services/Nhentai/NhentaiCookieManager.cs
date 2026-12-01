using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.Messaging;

namespace CortEX.Services.Nhentai;

/// nhentai credentials (iOS NhentaiCookieManager): DPAPI-protected through SecretStore, same key names
/// as the iOS Keychain items. Logs never contain values, only names and lengths.
public static class NhentaiCookieManager
{
    public const string CookiesKey = "nh_cookies";
    public const string ApiTokenKey = "nh_api_token";
    public const string ApiKeyKey = "nh_api_key";
    public const string AuthCookiesKey = "nh_auth_cookies";
    public const string UsernameKey = "nh_username";
    public const string PasswordKey = "nh_password";
    private const string LegacySettingsKey = "lastNhCookies";

    /// Raised (any thread) when cookies / API key change (iOS `nhentaiLoginStateChanged`).
    public static event Action? LoginStateChanged;

    private static void NotifyChanged()
    {
        LoginStateChanged?.Invoke();
        try { WeakReferenceMessenger.Default.Send(new LoginStateChangedMessage("nhentai")); } catch { }
    }

    // MARK: cookie string

    public static string? Cookies => SecretStore.Get(CookiesKey);

    public static void SaveCookies(string cookieString)
    {
        SecretStore.Set(CookiesKey, cookieString);
        Settings.Remove(LegacySettingsKey);
        LogManager.Shared.Log("nhAuth", $"cookies saved (len={cookieString.Length})");
        NotifyChanged();
    }

    public static bool IsLoggedIn
    {
        get
        {
            var c = Cookies;
            return c is not null && (c.Contains("sessionid") || c.Contains("csrftoken") || c.Contains("access_token"));
        }
    }

    public static bool HasCfClearance => Cookies?.Contains("cf_clearance") == true;

    // MARK: token / API key

    public static string? ApiToken => SecretStore.Get(ApiTokenKey);
    public static void SaveToken(string token) => SecretStore.Set(ApiTokenKey, token);

    public static string? ApiKey
    {
        get
        {
            var k = SecretStore.Get(ApiKeyKey)?.Trim();
            return string.IsNullOrEmpty(k) ? null : k;
        }
    }

    public static bool HasApiKey => ApiKey is not null;

    public static void SaveApiKey(string key)
    {
        var k = key.Trim();
        SecretStore.Set(ApiKeyKey, k.Length == 0 ? null : k);
        LogManager.Shared.Log("nhAuth", k.Length == 0 ? "API key removed" : $"API key saved (len={k.Length})");
        NotifyChanged();
    }

    public static bool CanUseAccount => IsLoggedIn || HasApiKey;

    // MARK: logout / reset

    /// Logout: cookies + tokens (the API key is kept; WebView cookies are not cleared, as on iOS).
    public static void ClearCookies()
    {
        SecretStore.Delete(CookiesKey);
        SecretStore.Delete(ApiTokenKey);
        SecretStore.Delete(AuthCookiesKey);
        Settings.Remove(LegacySettingsKey);
        LogManager.Shared.Log("nhAuth", "cookies cleared (logout)");
        NotifyChanged();
    }

    /// Full app reset.
    public static void DeleteAllCredentials()
    {
        foreach (var k in new[] { CookiesKey, ApiTokenKey, ApiKeyKey, AuthCookiesKey }) SecretStore.Delete(k);
        Settings.Remove(LegacySettingsKey);
        NotifyChanged();
    }

    // MARK: auth cookie backup ({ name: {value, domain, path, secure, httpOnly, savedAt} })

    public sealed record AuthCookieRecord(string Value, string Domain, string Path, bool Secure, bool HttpOnly, long SavedAt);

    public static readonly string[] AuthCookieNames = ["access_token", "refresh_token"];

    public static Dictionary<string, AuthCookieRecord> LoadAuthCookies()
    {
        var result = new Dictionary<string, AuthCookieRecord>();
        try
        {
            if (SecretStore.Get(AuthCookiesKey) is not { } json || JsonNode.Parse(json) is not JsonObject o) return result;
            foreach (var (name, node) in o)
            {
                if (node is not JsonObject r) continue;
                var value = NhJson.Str(r, "value");
                if (string.IsNullOrEmpty(value)) continue;
                result[name] = new AuthCookieRecord(value, NhJson.Str(r, "domain") ?? "", NhJson.Str(r, "path") ?? "/",
                    NhJson.Str(r, "secure") == "1", NhJson.Str(r, "httpOnly") == "1",
                    long.TryParse(NhJson.Str(r, "savedAt"), out var t) ? t : 0);
            }
        }
        catch { }
        return result;
    }

    /// Merge auth cookies (access_token / refresh_token of an nhentai domain, non-empty) into the backup.
    public static void SaveAuthCookies(IEnumerable<(string Name, string Value, string Domain, string Path, bool Secure, bool HttpOnly)> cookies)
    {
        var current = LoadAuthCookies();
        var changed = new List<string>();
        foreach (var c in cookies)
        {
            if (!AuthCookieNames.Contains(c.Name) || !c.Domain.Contains("nhentai") || string.IsNullOrEmpty(c.Value)) continue;
            current[c.Name] = new AuthCookieRecord(c.Value, c.Domain, c.Path, c.Secure, c.HttpOnly, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            changed.Add($"{c.Name}(len={c.Value.Length})");
        }
        if (changed.Count == 0) return;
        var o = new JsonObject();
        foreach (var (name, r) in current)
        {
            o[name] = new JsonObject
            {
                ["value"] = r.Value, ["domain"] = r.Domain, ["path"] = r.Path,
                ["secure"] = r.Secure ? "1" : "0", ["httpOnly"] = r.HttpOnly ? "1" : "0",
                ["savedAt"] = r.SavedAt.ToString(),
            };
        }
        SecretStore.Set(AuthCookiesKey, o.ToJsonString());
        LogManager.Shared.Log("nhAuth", "auth cookie backup: " + string.Join(", ", changed));
    }

    /// `name=value` pairs of the saved cookie string.
    public static List<(string Name, string Value)> ParseCookieString(string? s)
    {
        var list = new List<(string, string)>();
        if (string.IsNullOrEmpty(s)) return list;
        foreach (var part in s.Split("; "))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            list.Add((part[..eq].Trim(), part[(eq + 1)..]));
        }
        return list;
    }

    // MARK: saved login (autofill)

    public static string Username => SecretStore.Get(UsernameKey) ?? "";
    public static string Password => SecretStore.Get(PasswordKey) ?? "";

    public static void SaveLogin(string username, string password)
    {
        SecretStore.Set(UsernameKey, username);
        SecretStore.Set(PasswordKey, password);
    }

    public static void ClearLogin()
    {
        SecretStore.Delete(UsernameKey);
        SecretStore.Delete(PasswordKey);
    }
}
