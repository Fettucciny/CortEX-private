using Windows.Networking.Connectivity;

namespace CortEX.Services.AppShell;

/// Connection state (iOS NetworkMonitor on NWPathMonitor). "Cellular" on Windows means a mobile
/// broadband profile or a metered connection. State changes are applied on the UI thread.
public static class NetworkMonitor
{
    private static bool _started;
    private static bool _wasConnected = true;
    private static bool _wasWiFi;

    public static bool IsConnected { get; private set; } = true;
    public static bool IsWiFi { get; private set; }
    /// mobile broadband or a metered connection
    public static bool IsCellular { get; private set; }
    public static bool ShowOfflineBanner => !IsConnected;
    /// Set when Wi-Fi was replaced by a metered connection and downloads aren't allowed there. The
    /// shell shows the "Mobile Data" dialog and clears it.
    public static bool ShowCellularPrompt { get; set; }

    /// Raised on the UI thread after every state update.
    public static event Action? Changed;

    public static bool AllowCellularDownload
    {
        get => Settings.GetBool(Keys.AllowCellularDownload);
        set => Settings.Set(Keys.AllowCellularDownload, value);
    }

    /// Downloads should wait: offline, or ECO on a metered connection without Wi-Fi.
    public static bool ShouldPauseDownload => !IsConnected || (EcoMode.IsEnabled && IsCellular && !IsWiFi);

    public static void Start()
    {
        if (_started) return;
        _started = true;
        try
        {
            var (c, w, m, status) = Read();
            IsConnected = c; IsWiFi = w; IsCellular = m;
            _wasConnected = c; _wasWiFi = w;
            LogManager.Shared.Log("Network", $"pathUpdate: status={status} connected={c} wifi={w} cellular={m} wasConnected=true");
            NetworkInformation.NetworkStatusChanged += _ => Update();
        }
        catch (Exception e) { LogManager.Shared.Log("Network", $"monitor failed: {e.Message}"); }
    }

    private static (bool connected, bool wifi, bool cellular, string status) Read()
    {
        var p = NetworkInformation.GetInternetConnectionProfile();
        if (p is null) return (false, false, false, "unsatisfied");
        var level = p.GetNetworkConnectivityLevel();
        // constrained = captive portal or a blocked connectivity probe; treat it as online
        var connected = level is NetworkConnectivityLevel.InternetAccess or NetworkConnectivityLevel.ConstrainedInternetAccess;
        var wifi = p.IsWlanConnectionProfile;
        var cost = p.GetConnectionCost()?.NetworkCostType ?? NetworkCostType.Unknown;
        var cellular = p.IsWwanConnectionProfile || cost is NetworkCostType.Fixed or NetworkCostType.Variable;
        return (connected, wifi, cellular, level.ToString());
    }

    private static void Update()
    {
        (bool c, bool w, bool m, string status) s;
        try { s = Read(); } catch { return; }
        Shell.OnUi(() =>
        {
            LogManager.Shared.Log("Network", $"pathUpdate: status={s.status} connected={s.c} wifi={s.w} cellular={s.m} wasConnected={_wasConnected}");
            IsConnected = s.c; IsWiFi = s.w; IsCellular = s.m;
            if (s.c && !s.w && s.m && _wasWiFi && !AllowCellularDownload)
            {
                ShowCellularPrompt = true;
                LogManager.Shared.Log("Network", "WiFi -> Cellular, prompting user");
            }
            if (s.c && !_wasConnected) LogManager.Shared.Log("Network", $"connection restored (wifi={s.w} cellular={s.m})");
            else if (!s.c && _wasConnected) LogManager.Shared.Log("Network", "connection lost");
            _wasConnected = s.c;
            _wasWiFi = s.w;
            Changed?.Invoke();
        });
    }
}
