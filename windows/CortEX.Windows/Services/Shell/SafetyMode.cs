namespace CortEX.Services.AppShell;

/// Anti-ban mode (iOS SafetyMode). ON by default: the key is written as true the first time it is read
/// while missing. Turning it off while ECO is on is refused silently.
///
/// Effects live in the other areas (thumbnail connections 6 vs 20, 2 s request delays, URL-resolving
/// cooldowns, prefetch limits...): read `IsEnabled` / `IsEnabledSnapshot` and await `Delay`.
public static class SafetyMode
{
    private static bool _last;

    /// Raised with the new value whenever it changes (from any code path). May be raised on any thread.
    public static event Action<bool>? Changed;

    static SafetyMode()
    {
        _last = IsEnabledSnapshot;
        Settings.Changed += key =>
        {
            if (key != Keys.SafetyModeKey) return;
            var v = IsEnabledSnapshot;
            if (v == _last) return;
            _last = v;
            LogManager.Shared.Log("App", $"safety mode {(v ? "ON" : "OFF")}");
            Changed?.Invoke(v);
        };
    }

    public static bool IsEnabled
    {
        get
        {
            if (!Settings.Has(Keys.SafetyModeKey)) { Settings.Set(Keys.SafetyModeKey, true); return true; }
            return Settings.GetBool(Keys.SafetyModeKey, true);
        }
        set
        {
            if (!value && EcoMode.IsEnabled) value = true; // ECO forces safety on
            Settings.Set(Keys.SafetyModeKey, value);
        }
    }

    /// Thread-safe read (missing = true), without writing the default.
    public static bool IsEnabledSnapshot => Settings.GetBool(Keys.SafetyModeKey, true);

    /// Sleeps only when Safety Mode is on. Swallows cancellation: callers check their token afterwards.
    public static async Task Delay(TimeSpan duration, CancellationToken ct = default)
    {
        if (!IsEnabledSnapshot) return;
        try { await Task.Delay(duration, ct); } catch (OperationCanceledException) { }
    }

    /// The standard 2 s request delay.
    public static Task Delay(CancellationToken ct = default) => Delay(TimeSpan.FromSeconds(2), ct);
}
