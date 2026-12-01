using CortEX.Services.Common;
using CortEX.Services.Nhentai;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace CortEX.Views.Nhentai;

/// Settings: the three nhentai sections (login + CDN, API key + blacklist toggle, saved login info).
public sealed partial class NhAccountSettingsView : UserControl
{
    private bool _checking;
    private bool _loading = true;

    public NhAccountSettingsView()
    {
        InitializeComponent();
        HideBlacklistedToggle.IsOn = NhBlacklist.IsEnabled;
        UserBox.Text = NhentaiCookieManager.Username;
        PassBox.Password = NhentaiCookieManager.Password;
        _loading = false;
        Refresh();
        UpdateCredButtons();
        NhentaiCookieManager.LoginStateChanged += OnLoginStateChanged;
        Unloaded += (_, _) => NhentaiCookieManager.LoginStateChanged -= OnLoginStateChanged;
        Loaded += (_, _) => { NhentaiCookieManager.LoginStateChanged -= OnLoginStateChanged; NhentaiCookieManager.LoginStateChanged += OnLoginStateChanged; Refresh(); };
    }

    private void OnLoginStateChanged() => DispatcherQueue.TryEnqueue(Refresh);

    private static Brush Brush(Windows.UI.Color c) => new SolidColorBrush(c);

    private void Refresh()
    {
        var loggedIn = NhentaiCookieManager.IsLoggedIn;
        LoginIcon.Glyph = loggedIn ? "" : "";
        LoginIcon.Foreground = loggedIn ? Brush(Colors.DarkOrange) : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        LoginText.Text = loggedIn ? "Logged in" : "Not logged in";
        LoginButton.Content = loggedIn ? "Logout" : "Log in to nhentai";
        LoginButton.Foreground = loggedIn ? (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"] : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

        var cdn = NhentaiCookieManager.HasCfClearance;
        CdnIcon.Glyph = cdn ? "" : "";
        CdnIcon.Foreground = Brush(cdn ? Colors.Green : Colors.DarkOrange);
        CdnText.Text = cdn ? "CDN Verified" : "CDN Not Verified";
        CdnButton.Foreground = cdn ? (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"] : Brush(Colors.DarkOrange);

        var hasKey = NhentaiCookieManager.HasApiKey;
        KeySavedRow.Visibility = hasKey ? Visibility.Visible : Visibility.Collapsed;
        KeyBox.PlaceholderText = hasKey ? "Replace with a new API key" : "Paste your API key";
        KeyChecking.IsActive = _checking;
        TestKeyButton.IsEnabled = !_checking;
        SaveKeyButton.IsEnabled = !_checking && KeyBox.Password.Trim().Length > 0;
    }

    private void Login_Click(object sender, RoutedEventArgs e)
    {
        if (NhentaiCookieManager.IsLoggedIn) { NhentaiCookieManager.ClearCookies(); Refresh(); return; }
        NhLoginWindow.Open(NhLoginWindow.Mode.Login, Refresh);
    }

    private void Cdn_Click(object sender, RoutedEventArgs e) => NhLoginWindow.Open(NhLoginWindow.Mode.CdnVerify, Refresh);

    // MARK: API key (never logged or shown)

    private void SetStatus(string text)
    {
        KeyStatus.Text = text;
        KeyStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        KeyStatus.Foreground = Brush(text.StartsWith("Works") ? Colors.Green : Colors.DarkOrange);
    }

    private void KeyBox_PasswordChanged(object sender, RoutedEventArgs e) => Refresh();

    private async void SaveKey_Click(object sender, RoutedEventArgs e)
    {
        var key = KeyBox.Password.Trim();
        if (key.Length == 0 || _checking) return;
        _checking = true; Refresh();
        var status = await NhentaiWebBridge.Shared.CheckApiKeyAsync(key);
        _checking = false;
        switch (status)
        {
            case 200:
                NhentaiCookieManager.SaveApiKey(key);
                KeyBox.Password = "";
                SetStatus("Works: key saved");
                _ = NhBlacklist.RefreshIfNeededAsync(force: true);
                break;
            case 401 or 403: SetStatus($"nhentai rejected this key (HTTP {status}). It was not saved."); break;
            case 0: SetStatus("Couldn't reach nhentai. Try again."); break;
            default: SetStatus($"nhentai returned HTTP {status}. The key was not saved."); break;
        }
        Refresh();
    }

    private async void TestKey_Click(object sender, RoutedEventArgs e)
    {
        if (NhentaiCookieManager.ApiKey is not { } key || _checking) return;
        _checking = true; Refresh();
        var status = await NhentaiWebBridge.Shared.CheckApiKeyAsync(key);
        _checking = false;
        SetStatus(status switch
        {
            200 => "Works",
            0 => "Couldn't reach nhentai",
            _ => $"nhentai rejected the key (HTTP {status})",
        });
        Refresh();
    }

    private void RemoveKey_Click(object sender, RoutedEventArgs e)
    {
        NhentaiCookieManager.SaveApiKey("");
        SetStatus("");
        Refresh();
    }

    private void HideBlacklisted_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_loading) Services.Settings.Set(NhKeys.HideBlacklisted, HideBlacklistedToggle.IsOn);
    }

    // MARK: saved login (autofill only)

    private void UpdateCredButtons()
    {
        var any = UserBox.Text.Length > 0 || PassBox.Password.Length > 0;
        SaveCredButton.IsEnabled = ClearCredButton.IsEnabled = any;
        CopyUserButton.Visibility = UserBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CopyPassButton.Visibility = PassBox.Password.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Cred_Changed(object sender, TextChangedEventArgs e) => UpdateCredButtons();
    private void Pass_Changed(object sender, RoutedEventArgs e) => UpdateCredButtons();

    private async void SaveCred_Click(object sender, RoutedEventArgs e)
    {
        NhentaiCookieManager.SaveLogin(UserBox.Text, PassBox.Password);
        SaveCredButton.Content = "Saved ✓";
        await Task.Delay(2000);
        SaveCredButton.Content = "Save";
    }

    private void ClearCred_Click(object sender, RoutedEventArgs e)
    {
        NhentaiCookieManager.ClearLogin();
        UserBox.Text = "";
        PassBox.Password = "";
        UpdateCredButtons();
    }

    private static void Copy(string s)
    {
        var p = new DataPackage();
        p.SetText(s);
        Clipboard.SetContent(p);
    }

    private void CopyUser_Click(object sender, RoutedEventArgs e) => Copy(UserBox.Text);
    private void CopyPass_Click(object sender, RoutedEventArgs e) => Copy(PassBox.Password);
}
