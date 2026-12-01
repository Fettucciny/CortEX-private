using Microsoft.Windows.System.Power;

namespace CortEX.Services.AppShell;

/// ECO mode (iOS EcoMode). Turning it on forces Safety Mode on. Optionally follows Windows energy saver
/// (only on changes, not evaluated at launch, like iOS Low Power Mode).
///
/// Effects elsewhere: skip AI classification / recommendations, bypass reader filters and hide the
/// filter panel, reader concurrency 3, pause downloads on metered networks, fewer gacha effects.
public static class EcoMode
{
    private static bool _last;
    private static bool _started;

    /// Raised with the new value whenever it changes. May be raised on any thread.
    public static event Action<bool>? Changed;

    static EcoMode()
    {
        _last = IsEnabled;
        Settings.Changed += key =>
        {
            if (key != Keys.EcoMode) return;
            var v = IsEnabled;
            if (v == _last) return;
            _last = v;
            Changed?.Invoke(v);
        };
    }

    public static bool IsEnabled
    {
        get => Settings.GetBool(Keys.EcoMode);
        set
        {
            Settings.Set(Keys.EcoMode, value);
            if (value) SafetyMode.IsEnabled = true;
        }
    }

    /// "Sync with Windows Energy Saver"
    public static bool LinkLowPower
    {
        get => Settings.GetBool(Keys.EcoLinkLowPower);
        set => Settings.Set(Keys.EcoLinkLowPower, value);
    }

    public static void Start()
    {
        if (_started) return;
        _started = true;
        try { PowerManager.EnergySaverStatusChanged += OnEnergySaverChanged; }
        catch (Exception e) { LogManager.Shared.Log("ECO", $"energy saver watch failed: {e.Message}"); }
    }

    private static void OnEnergySaverChanged(object? sender, object e)
    {
        if (!LinkLowPower) return;
        bool on;
        try { on = PowerManager.EnergySaverStatus == EnergySaverStatus.On; } catch { return; }
        Shell.OnUi(() =>
        {
            IsEnabled = on;
            LogManager.Shared.Log("ECO", on ? "auto-enabled (Windows energy saver ON)" : "auto-disabled (Windows energy saver OFF)");
        });
    }
}
