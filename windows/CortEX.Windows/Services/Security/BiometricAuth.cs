using Windows.Foundation;
using Windows.Security.Credentials.UI;

namespace CortEX.Services.Security;

/// App lock state and Windows Hello (iOS BiometricAuth on LocalAuthentication). Use from the UI
/// thread; `Changed` is raised after every state change.
public static class BiometricAuth
{
    public const string PromptReason = "Unlock app";
    private const int MaxFaceIdAttempts = 2;

    private static bool _isAuthenticating;
    private static int _retryAfterCancel;

    public static bool IsUnlocked { get; private set; }
    public static bool AuthFailed { get; private set; }
    public static bool ShowPinInput { get; private set; }
    public static int FaceIdFailCount { get; private set; }
    public static string? UnavailableReason { get; private set; }

    /// Windows Hello is set up and usable (refreshed by RefreshAvailability).
    public static bool HelloAvailable { get; private set; }

    public static event Action? Changed;

    public static bool IsEnabled
    {
        get => Settings.GetBool(Keys.BiometricLockEnabled);
        set { Settings.Set(Keys.BiometricLockEnabled, value); Changed?.Invoke(); }
    }

    public static bool IsLockActive => IsEnabled || PinManager.HasPin;

    public static string BiometryName => HelloAvailable ? "Windows Hello" : "Passcode";
    /// Segoe Fluent glyph: Fingerprint / Lock
    public static string BiometryGlyph => HelloAvailable ? "\uE928" : "\uE72E";

    public static async Task RefreshAvailability()
    {
        try { HelloAvailable = await UserConsentVerifier.CheckAvailabilityAsync() == UserConsentVerifierAvailability.Available; }
        catch { HelloAvailable = false; }
        Changed?.Invoke();
    }

    private static IAsyncOperation<UserConsentVerificationResult> Request(string message)
    {
        var hwnd = App.Window is { } w ? WinRT.Interop.WindowNative.GetWindowHandle(w) : IntPtr.Zero;
        return hwnd != IntPtr.Zero
            ? UserConsentVerifierInterop.RequestVerificationForWindowAsync(hwnd, message)
            : UserConsentVerifier.RequestVerificationAsync(message);
    }

    private static string? ReasonFor(UserConsentVerifierAvailability a) => a switch
    {
        UserConsentVerifierAvailability.Available => null,
        UserConsentVerifierAvailability.NotConfiguredForUser => "Windows Hello isn't set up for this account.",
        UserConsentVerifierAvailability.DeviceBusy => "Windows Hello is busy. Try again in a moment.",
        _ => "Windows Hello is turned off or not available on this PC.",
    };

    public static async void Authenticate()
    {
        try { await AuthenticateAsync(); }
        catch (Exception e)
        {
            _isAuthenticating = false;
            LogManager.Shared.Log("BioAuth", $"authenticate error: {e.Message}");
            AuthFailed = true;
            if (PinManager.HasPin) ShowPinInput = true;
            Changed?.Invoke();
        }
    }

    private static async Task AuthenticateAsync()
    {
        if (!IsLockActive)
        {
            IsUnlocked = true;
            Changed?.Invoke();
            return;
        }
        if (FaceIdFailCount >= MaxFaceIdAttempts && PinManager.HasPin)
        {
            ShowPinInput = true;
            Changed?.Invoke();
            return;
        }
        if (!IsEnabled)
        {
            // PIN-only lock
            ShowPinInput = true;
            Changed?.Invoke();
            return;
        }
        if (_isAuthenticating) return; // duplicate call on launch
        if (MainWindow.IsHiddenTestRun)
        {
            // never pop up the system Windows Hello prompt during hidden test runs
            UnavailableReason = "Windows Hello is skipped in hidden test runs.";
            AuthFailed = true;
            if (PinManager.HasPin) ShowPinInput = true;
            Changed?.Invoke();
            return;
        }

        var availability = await UserConsentVerifier.CheckAvailabilityAsync();
        HelloAvailable = availability == UserConsentVerifierAvailability.Available;
        if (!HelloAvailable)
        {
            UnavailableReason = ReasonFor(availability);
            LogManager.Shared.Log("BioAuth", $"canEvaluatePolicy=false code={availability}");
            if (PinManager.HasPin) ShowPinInput = true;
            AuthFailed = true;
            Changed?.Invoke();
            return;
        }

        UnavailableReason = null;
        _isAuthenticating = true;
        Changed?.Invoke();
        var result = await Request(PromptReason);
        _isAuthenticating = false;
        switch (result)
        {
            case UserConsentVerificationResult.Verified:
                IsUnlocked = true;
                AuthFailed = false;
                ShowPinInput = false;
                FaceIdFailCount = 0;
                _retryAfterCancel = 0;
                break;
            case UserConsentVerificationResult.Canceled when IsWindowMinimized():
                // system cancel: retry shortly while still locked
                AuthFailed = false;
                if (_retryAfterCancel < 2)
                {
                    _retryAfterCancel++;
                    _ = RetryLater();
                }
                break;
            case UserConsentVerificationResult.Canceled:
                // user cancel: no fallback button on Windows, "Unlock with PIN" covers it
                AuthFailed = true;
                LogManager.Shared.Log("BioAuth", $"evaluatePolicy failed code={result}");
                break;
            default:
                FaceIdFailCount++;
                AuthFailed = true;
                if (FaceIdFailCount >= MaxFaceIdAttempts && PinManager.HasPin) ShowPinInput = true;
                LogManager.Shared.Log("BioAuth", $"evaluatePolicy failed code={result}");
                break;
        }
        Changed?.Invoke();
    }

    private static async Task RetryLater()
    {
        await Task.Delay(500);
        if (!IsUnlocked) Authenticate();
    }

    private static bool IsWindowMinimized() =>
        App.Window?.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter
        { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };

    /// Settings toggle: turn Windows Hello lock on after one successful verification.
    public static async Task<(bool ok, string? message)> EnableWithCheck()
    {
        UserConsentVerifierAvailability availability;
        try { availability = await UserConsentVerifier.CheckAvailabilityAsync(); }
        catch (Exception e) { IsEnabled = false; return (false, e.Message); }
        HelloAvailable = availability == UserConsentVerifierAvailability.Available;
        if (!HelloAvailable)
        {
            IsEnabled = false;
            return (false, availability switch
            {
                UserConsentVerifierAvailability.NotConfiguredForUser => "Windows Hello isn't set up for this account.",
                UserConsentVerifierAvailability.DeviceNotPresent or UserConsentVerifierAvailability.DisabledByPolicy
                    => "Windows Hello isn't available on this PC.",
                _ => "Windows Hello isn't available.",
            });
        }
        UserConsentVerificationResult result;
        try { result = await Request(PromptReason); }
        catch (Exception e) { IsEnabled = false; return (false, e.Message); }
        var ok = result == UserConsentVerificationResult.Verified;
        IsEnabled = ok;
        if (ok) IsUnlocked = true; // verified just now
        return (ok, ok ? null : "Windows Hello check failed.");
    }

    public static void RetryFaceId()
    {
        FaceIdFailCount = 0;
        ShowPinInput = false;
        AuthFailed = false;
        Changed?.Invoke();
        Authenticate();
    }

    public static void PinVerified()
    {
        IsUnlocked = true;
        AuthFailed = false;
        ShowPinInput = false;
        FaceIdFailCount = 0;
        Changed?.Invoke();
    }

    /// Show the PIN pad (lock screen "Unlock with PIN").
    public static void RequestPinInput()
    {
        ShowPinInput = true;
        Changed?.Invoke();
    }

    public static void Lock()
    {
        if (!IsLockActive) return;
        _retryAfterCancel = 0;
        IsUnlocked = false;
        AuthFailed = false;
        ShowPinInput = false;
        FaceIdFailCount = 0;
        Changed?.Invoke();
    }
}
