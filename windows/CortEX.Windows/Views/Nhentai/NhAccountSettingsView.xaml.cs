using CortEX.Services.Common;
using CortEX.Services.Nhentai;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using static CortEX.Views.Settings.SettingsUi;

namespace CortEX.Views.Nhentai;

/// Settings, under the page's "nhentai" header: login + CDN card, then the "nhentai API key" and
/// "nhentai login info" sub-sections (SettingsUi cards / rows).
public sealed partial class NhAccountSettingsView : UserControl
{
    private static readonly Brush Orange = new SolidColorBrush(Colors.DarkOrange);
    private static readonly Brush Green = new SolidColorBrush(Colors.Green);

    // nhentai card
    private readonly StackPanel _loginHost = new();
    private readonly StackPanel _cdnHost = new();
    // API key card
    private readonly StackPanel _keySavedHost = new();
    private readonly PasswordBox _keyBox = new() { Width = 320 };
    private readonly Button _saveKey;
    private readonly TextBlock _keyStatus = Caption("");
    private bool _checking;
    // login info card
    private readonly TextBox _user = new() { PlaceholderText = "Username or email", Width = 320, IsSpellCheckEnabled = false };
    private readonly PasswordBox _pass = new() { PlaceholderText = "Password", Width = 320, PasswordRevealMode = PasswordRevealMode.Peek };
    private readonly Button _saveCred;
    private readonly Button _clearCred;
    private readonly Button _copyUser;
    private readonly Button _copyPass;

    public NhAccountSettingsView()
    {
        InitializeComponent();
        AutomationProperties.SetName(_keyBox, "API key");
        AutomationProperties.SetName(_user, "Username or email");
        AutomationProperties.SetName(_pass, "Password");
        _saveKey = Btn("Save API key", SaveKey);
        _saveCred = Btn("Save", SaveCred, accent: true);
        _clearCred = Btn("Clear", ClearCred, color: Res("SystemFillColorCriticalBrush"));
        _copyUser = Btn("Copy Username", () => Copy(_user.Text), glyph: "");
        _copyPass = Btn("Copy Password", () => Copy(_pass.Password), glyph: "");

        // ---- nhentai (header added by SettingsPage) ----
        Root.Children.Add(Card(_loginHost, _cdnHost));

        // ---- nhentai API key ----
        Root.Children.Add(Header("nhentai API key"));
        _keyBox.PasswordChanged += (_, _) => Refresh();
        var keyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        keyRow.Children.Add(_keyBox);
        keyRow.Children.Add(_saveKey);
        var link = new HyperlinkButton { Content = "Create an API key on nhentai.net", Padding = new Thickness(0) };
        link.Click += (_, _) => NhentaiDetailPage.OpenUrl("https://nhentai.net/user/settings#apikeys");
        Root.Children.Add(Card(
            _keySavedHost,
            Pad(keyRow),
            Pad(_keyStatus, 6),
            Pad(link, 6),
            Row("Hide my blacklisted tags", Toggle(NhBlacklist.IsEnabled, v => Services.Settings.Set(NhKeys.HideBlacklisted, v), "Hide my blacklisted tags"))));
        Root.Children.Add(Pad(Caption("Used for favorites sync, the favorite button and nhentai's higher rate limits; the website login stays as a fallback. The key is stored encrypted for your Windows account and never shown in logs. The blacklist is the one set on your nhentai account."), 6));

        // ---- nhentai login info ----
        Root.Children.Add(Header("nhentai login info"));
        _user.Text = NhentaiCookieManager.Username;
        _pass.Password = NhentaiCookieManager.Password;
        _user.TextChanged += (_, _) => UpdateCredButtons();
        _pass.PasswordChanged += (_, _) => UpdateCredButtons();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var b in new[] { _saveCred, _clearCred, _copyUser, _copyPass }) buttons.Children.Add(b);
        Root.Children.Add(Card(Pad(_user), Pad(_pass), Pad(buttons)));
        Root.Children.Add(Pad(Caption("When saved, fields are auto-filled when the login screen opens. Cloudflare bypass and pressing the login button are manual."), 6));

        Refresh();
        UpdateCredButtons();
        Loaded += (_, _) => { NhentaiCookieManager.LoginStateChanged += OnLoginStateChanged; Refresh(); };
        Unloaded += (_, _) => NhentaiCookieManager.LoginStateChanged -= OnLoginStateChanged;
    }

    private void OnLoginStateChanged() => DispatcherQueue.TryEnqueue(Refresh);

    private void Refresh()
    {
        var loggedIn = NhentaiCookieManager.IsLoggedIn;
        _loginHost.Children.Clear();
        _loginHost.Children.Add(loggedIn
            ? Row("Logged in", Btn("Logout", () => { NhentaiCookieManager.ClearCookies(); Refresh(); }, color: Res("SystemFillColorCriticalBrush")), glyph: "", glyphColor: Orange)
            : Row("Not logged in", Btn("Log in to nhentai", () => NhLoginWindow.Open(NhLoginWindow.Mode.Login, Refresh)), glyph: "", glyphColor: Secondary));

        var cdn = NhentaiCookieManager.HasCfClearance;
        _cdnHost.Children.Clear();
        _cdnHost.Children.Add(Row(cdn ? "CDN Verified" : "CDN Not Verified",
            Btn("CDN Auth (for image DL)", () => NhLoginWindow.Open(NhLoginWindow.Mode.CdnVerify, Refresh), color: cdn ? null : Orange),
            glyph: cdn ? "" : "", glyphColor: cdn ? Green : Orange));

        var hasKey = NhentaiCookieManager.HasApiKey;
        _keySavedHost.Children.Clear();
        if (hasKey)
        {
            var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            left.Children.Add(new TextBlock { Text = "API key saved", VerticalAlignment = VerticalAlignment.Center });
            // a new ring each time: an element can't be re-parented while its old panel still holds it
            left.Children.Add(new ProgressRing { IsActive = _checking, Width = 16, Height = 16 });
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var test = Btn("Test API key", TestKey);
            test.IsEnabled = !_checking;
            actions.Children.Add(test);
            actions.Children.Add(Btn("Remove API key", RemoveKey, color: Res("SystemFillColorCriticalBrush")));
            _keySavedHost.Children.Add(Row(left, actions, "", Green));
        }
        _keyBox.PlaceholderText = hasKey ? "Replace with a new API key" : "Paste your API key";
        _saveKey.IsEnabled = !_checking && _keyBox.Password.Trim().Length > 0;
        _keyStatus.Visibility = _keyStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- API key (never logged or shown) ----

    private void SetStatus(string text)
    {
        _keyStatus.Text = text;
        _keyStatus.Foreground = text.StartsWith("Works") ? Green : Orange;
        _keyStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SaveKey()
    {
        var key = _keyBox.Password.Trim();
        if (key.Length == 0 || _checking) return;
        _checking = true; Refresh();
        var status = await NhentaiWebBridge.Shared.CheckApiKeyAsync(key);
        _checking = false;
        switch (status)
        {
            case 200:
                NhentaiCookieManager.SaveApiKey(key);
                _keyBox.Password = "";
                SetStatus("Works: key saved");
                _ = NhBlacklist.RefreshIfNeededAsync(force: true);
                break;
            case 401 or 403: SetStatus($"nhentai rejected this key (HTTP {status}). It was not saved."); break;
            case 0: SetStatus("Couldn't reach nhentai. Try again."); break;
            default: SetStatus($"nhentai returned HTTP {status}. The key was not saved."); break;
        }
        Refresh();
    }

    private async void TestKey()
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

    private void RemoveKey()
    {
        NhentaiCookieManager.SaveApiKey("");
        SetStatus("");
        Refresh();
    }

    // ---- saved login (autofill only) ----

    private void UpdateCredButtons()
    {
        var any = _user.Text.Length > 0 || _pass.Password.Length > 0;
        _saveCred.IsEnabled = _clearCred.IsEnabled = any;
        _copyUser.Visibility = _user.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _copyPass.Visibility = _pass.Password.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SaveCred()
    {
        NhentaiCookieManager.SaveLogin(_user.Text, _pass.Password);
        _saveCred.Content = "Saved ✓";
        await Task.Delay(2000);
        _saveCred.Content = "Save";
    }

    private void ClearCred()
    {
        NhentaiCookieManager.ClearLogin();
        _user.Text = "";
        _pass.Password = "";
        UpdateCredButtons();
    }

    private static void Copy(string s)
    {
        var p = new DataPackage();
        p.SetText(s);
        Clipboard.SetContent(p);
    }
}
