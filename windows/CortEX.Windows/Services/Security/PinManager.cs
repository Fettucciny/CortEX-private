using System.Security.Cryptography;
using System.Text;

namespace CortEX.Services.Security;

/// The 4-digit app PIN (iOS PINManager). Stored with DPAPI in SecretStore (iOS: Keychain service
/// "ehviewer_pin_code", account "pin", plain text). 3 wrong tries → 30 s lockout; the lockout lives in
/// memory only, so restarting the app clears it (iOS quirk, kept). Never log the PIN.
public static class PinManager
{
    internal const string SecretKey = "ehviewer_pin_code/pin";
    public const int MaxAttempts = 3;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromSeconds(30);

    private static bool? _hasPin;
    private static DateTime? _lockoutEnd;

    public static int FailedAttempts { get; private set; }

    /// Raised when a PIN is set or removed.
    public static event Action? Changed;

    public static bool HasPin => _hasPin ??= !string.IsNullOrEmpty(SecretStore.Get(SecretKey));

    public static bool SetPin(string pin)
    {
        if (pin.Length != 4 || !pin.All(char.IsAsciiDigit)) return false;
        try
        {
            SecretStore.Set(SecretKey, pin);
            var ok = SecretStore.Get(SecretKey) == pin;
            _hasPin = ok;
            Changed?.Invoke();
            return ok;
        }
        catch { _hasPin = null; return false; }
    }

    public static bool IsLockedOut => _lockoutEnd is { } end && DateTime.UtcNow < end;

    public static int LockoutRemaining =>
        _lockoutEnd is { } end ? Math.Max(0, (int)Math.Ceiling((end - DateTime.UtcNow).TotalSeconds)) : 0;

    public static bool Verify(string pin)
    {
        if (IsLockedOut) return false;
        if (SecretStore.Get(SecretKey) is not { Length: > 0 } stored) return false;
        if (Same(stored, pin))
        {
            FailedAttempts = 0;
            _lockoutEnd = null;
            return true;
        }
        FailedAttempts++;
        if (FailedAttempts >= MaxAttempts)
        {
            _lockoutEnd = DateTime.UtcNow + LockoutDuration;
            FailedAttempts = 0;
            LogManager.Shared.Log("Security", "PIN locked out for 30 s");
        }
        return false;
    }

    /// Plain comparison without counting attempts (Change PIN).
    public static bool VerifyCurrentPin(string pin) =>
        SecretStore.Get(SecretKey) is { Length: > 0 } stored && Same(stored, pin);

    /// No confirmation, no current-PIN check (iOS quirk, kept).
    public static void RemovePin()
    {
        SecretStore.Delete(SecretKey);
        _hasPin = false;
        FailedAttempts = 0;
        _lockoutEnd = null;
        Changed?.Invoke();
    }

    private static bool Same(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
