using CommunityToolkit.Mvvm.Messaging;

namespace CortEX.Services.EHentai;

/// E-H login cookies (iOS CookieManager + KeychainService). Stored with SecretStore under the cookie names.
/// Values are never logged (lengths only).
public static class EhCredentials
{
    public const string MemberIdKey = "ipb_member_id";
    public const string PassHashKey = "ipb_pass_hash";
    public const string IgneousKey = "igneous";
    /// Logout backups for form prefill (iOS keeps these in plain UserDefaults; here they stay encrypted).
    private const string LastMemberKey = "lastMemberID";
    private const string LastHashKey = "lastPassHash";
    private const string LastIgneousKey = "lastIgneous";

    /// Raised (on the caller's thread) when login state or cookies change.
    public static event Action? Changed;

    // decrypted once, then kept in memory (every request builds a cookie header)
    private static readonly object Gate = new();
    private static bool _loaded;
    private static string? _member, _hash, _igneous;

    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded) return;
            _member = SecretStore.Get(MemberIdKey);
            _hash = SecretStore.Get(PassHashKey);
            _igneous = SecretStore.Get(IgneousKey);
            _loaded = true;
        }
    }

    private static void Invalidate() { lock (Gate) _loaded = false; }

    public static string? MemberId { get { EnsureLoaded(); return _member; } }
    public static string? PassHash { get { EnsureLoaded(); return _hash; } }
    public static string? Igneous { get { EnsureLoaded(); return _igneous; } }

    public static bool IsLoggedIn => !string.IsNullOrEmpty(MemberId) && !string.IsNullOrEmpty(PassHash);

    /// Host the UI browses: ExHentai when logged in.
    public static EhHost CurrentHost => IsLoggedIn ? EhHost.ExHentai : EhHost.EHentai;

    public static void Save(string memberId, string passHash, string? igneous)
    {
        SecretStore.Set(MemberIdKey, memberId);
        SecretStore.Set(PassHashKey, passHash);
        if (!string.IsNullOrEmpty(igneous)) SecretStore.Set(IgneousKey, igneous);
        Invalidate();
        LogManager.Shared.Log("Auth", $"E-H credentials saved (member {memberId.Length} chars, hash {passHash.Length} chars, igneous {(igneous?.Length ?? 0)} chars)");
        RaiseChanged();
    }

    /// Store a refreshed igneous (no login-state change).
    public static void SaveIgneous(string igneous)
    {
        SecretStore.Set(IgneousKey, igneous);
        Invalidate();
        LogManager.Shared.Log("Auth", $"igneous refreshed ({igneous.Length} chars)");
    }

    public static void Clear()
    {
        SecretStore.Delete(MemberIdKey);
        SecretStore.Delete(PassHashKey);
        SecretStore.Delete(IgneousKey);
        Invalidate();
        LogManager.Shared.Log("Auth", "E-H credentials cleared");
        RaiseChanged();
    }

    /// iOS AuthViewModel.logout(): keep the values for the form, then clear.
    public static void Logout()
    {
        SecretStore.Set(LastMemberKey, MemberId);
        SecretStore.Set(LastHashKey, PassHash);
        SecretStore.Set(LastIgneousKey, Igneous);
        Clear();
    }

    /// Form prefill: stored values, else the logout backups.
    public static (string Member, string Hash, string Igneous) FormPrefill() =>
        (MemberId ?? SecretStore.Get(LastMemberKey) ?? "",
         PassHash ?? SecretStore.Get(LastHashKey) ?? "",
         Igneous ?? SecretStore.Get(LastIgneousKey) ?? "");

    /// Cookie header (iOS buildCookieHeader). forImageFetch drops uh/iir so originals are served.
    public static string BuildCookieHeader(EhHost host, bool forImageFetch = false)
    {
        var parts = new List<string>(8);
        if (MemberId is { Length: > 0 } m) parts.Add($"ipb_member_id={m}");
        if (PassHash is { Length: > 0 } p) parts.Add($"ipb_pass_hash={p}");
        if (host == EhHost.ExHentai)
        {
            if (Igneous is { Length: > 0 } i) parts.Add($"igneous={i}");
            parts.Add("yay=lousy");
        }
        parts.Add("nw=1");
        if (!forImageFetch) { parts.Add("uh=1280"); parts.Add("iir=3"); }
        return string.Join("; ", parts);
    }

    private static void RaiseChanged()
    {
        Changed?.Invoke();
        try { WeakReferenceMessenger.Default.Send(new LoginStateChangedMessage("ehentai")); } catch { }
    }
}

/// Safety Mode (UD `safetyMode`, default ON; ECO forces it ON). Owned by settings; read here.
public static class EhSafety
{
    public static bool IsEnabled =>
        Settings.GetBool(Keys.EcoMode) || !Settings.Has("safetyMode") || Settings.GetBool("safetyMode", true);

    /// Sleep only when Safety Mode is on. Swallows cancellation (callers check the token afterwards).
    public static async Task Delay(int ms, CancellationToken ct = default)
    {
        if (!IsEnabled) return;
        try { await Task.Delay(ms, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
    }
}
