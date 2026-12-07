using System.Text.Json;
using CortEX.Services;
using CortEX.Services.Nhentai;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;

namespace CortEX.Views.Nhentai;

/// nhentai login (visible WebView2 on /login/, shared profile) and CDN verification (loads the image
/// CDN hosts so Cloudflare sets cf_clearance). The user solves Cloudflare and presses the login button.
public sealed class NhLoginWindow : Window
{
    public enum Mode { Login, CdnVerify, SiteVerify }

    private enum CdnPhase { Idle, Verifying, Done, Failed }

    private readonly Mode _mode;
    private readonly WebView2 _web = new();
    private readonly TextBlock _title = new() { Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _done = new() { Content = "Done", Style = (Style)Application.Current.Resources["AccentButtonStyle"], Visibility = Visibility.Collapsed };
    private readonly Grid _loading = new();
    private readonly Grid _cdnOverlay = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _cdnHeadline = new() { Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"], HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _cdnCaption = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _cdnStatus = new() { HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.7 };
    private readonly ProgressRing _cdnRing = new() { IsActive = true, Width = 40, Height = 40 };
    private readonly FontIcon _cdnCheck = new() { Glyph = "", FontSize = 48, Foreground = new SolidColorBrush(Colors.Green), Visibility = Visibility.Collapsed };

    private CdnPhase _phase = CdnPhase.Idle;
    private bool _loginDetected;
    private bool _cfCaptured;
    private int _cdnIndex;
    private bool _cdnHandled;
    private static readonly string[] CdnDomains = ["i.nhentai.net", "t.nhentai.net"];

    /// Open the login window (or the CDN verification window). `closed` runs on the UI thread.
    public static NhLoginWindow Open(Mode mode, Action? closed = null)
    {
        var w = new NhLoginWindow(mode);
        if (closed is not null) w.Closed += (_, _) => closed();
        if (MainWindow.IsHiddenTestRun)
        {
            // automated test runs: never show site content
            w.AppWindow.IsShownInSwitchers = false;
            w.AppWindow.Move(new Windows.Graphics.PointInt32(-32000, -32000));
            w.AppWindow.Hide();
            return w;
        }
        w.Activate();
        return w;
    }

    /// Shows nhentai's Cloudflare check so the user can pass it. Completes when the window closes
    /// (it closes itself once the site loads) or after three minutes.
    public static async Task VerifySiteAsync()
    {
        var closed = new TaskCompletionSource();
        var w = Open(Mode.SiteVerify, () => closed.TrySetResult());
        if (await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromMinutes(3))) != closed.Task)
            try { w.Close(); } catch { }
    }

    private NhLoginWindow(Mode mode)
    {
        _mode = mode;
        Title = mode switch { Mode.Login => "nhentai Login", Mode.SiteVerify => "nhentai Verification", _ => "CDN Verification" };
        SystemBackdrop = new MicaBackdrop();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(560, 860));
        try { AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico")); } catch { }

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new Grid { Padding = new Thickness(12, 8, 12, 8), ColumnSpacing = 8 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var close = new Button { Content = "Close" };
        close.Click += (_, _) => Close();
        _done.Click += (_, _) => Close();
        bar.Children.Add(close);
        Grid.SetColumn(_title, 1);
        _title.HorizontalAlignment = HorizontalAlignment.Center;
        bar.Children.Add(_title);
        Grid.SetColumn(_done, 2);
        bar.Children.Add(_done);
        root.Children.Add(bar);

        var content = new Grid();
        Grid.SetRow(content, 1);
        content.Children.Add(_web);
        _loading.Background = (Brush)Application.Current.Resources["AcrylicInAppFillColorDefaultBrush"];
        _loading.Children.Add(new ProgressRing { IsActive = true });
        content.Children.Add(_loading);

        var cdnPanel = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        cdnPanel.Children.Add(_cdnRing);
        cdnPanel.Children.Add(_cdnCheck);
        cdnPanel.Children.Add(_cdnHeadline);
        cdnPanel.Children.Add(_cdnCaption);
        cdnPanel.Children.Add(_cdnStatus);
        _cdnOverlay.Background = (Brush)Application.Current.Resources["AcrylicInAppFillColorDefaultBrush"];
        _cdnOverlay.Children.Add(cdnPanel);
        content.Children.Add(_cdnOverlay);
        root.Children.Add(content);
        Content = root;
        UpdateTitle();
        _ = StartAsync();
    }

    private void UpdateTitle() =>
        _title.Text = _mode == Mode.SiteVerify ? "Confirm you are human. This window then closes."
            : _mode == Mode.CdnVerify || _phase != CdnPhase.Idle ? "CDN Verification" : "nhentai Login";

    private async Task StartAsync()
    {
        try
        {
            var env = await NhWebEnvironment.GetAsync();
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            NhWebEnvironment.UserAgent = core.Settings.UserAgent;
            core.NavigationStarting += (_, _) => { if (_phase == CdnPhase.Idle) _loading.Visibility = Visibility.Visible; };
            core.NavigationCompleted += OnNavigationCompleted;
            if (_mode == Mode.CdnVerify) StartCdnVerification();
            else core.Navigate(_mode == Mode.SiteVerify ? "https://nhentai.net/" : "https://nhentai.net/login/");
        }
        catch (Exception e)
        {
            LogManager.Shared.Log("nhAuth", $"login WebView failed: {e.Message}");
            _loading.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (_mode == Mode.SiteVerify)
        {
            // the check page stays up for the user; once the site itself loads, keep the clearance and leave
            var title = await NhWebEnvironment.ExecuteStringAsync(sender, "document.title");
            if (NhWebEnvironment.IsChallengeTitle(title) || !args.IsSuccess) { _loading.Visibility = Visibility.Collapsed; return; }
            await ExtractCdnCookiesAsync();
            LogManager.Shared.Log("nhAuth", "site check passed");
            Close();
            return;
        }
        _loading.Visibility = Visibility.Collapsed;
        if (_phase == CdnPhase.Verifying) { await OnCdnNavigationAsync(args.IsSuccess); return; }
        try
        {
            if (Uri.TryCreate(sender.Source, UriKind.Absolute, out var u) && u.AbsolutePath.Contains("/login")) Autofill();
            await ExtractLoginCookiesAsync();
        }
        catch (Exception e) { LogManager.Shared.Log("nhAuth", $"login page handling failed: {e.Message}"); }
    }

    // MARK: login

    private async Task ExtractLoginCookiesAsync()
    {
        var cookies = (await NhentaiWebBridge.GetCookiesOn(_web.CoreWebView2)).Where(c => c.Domain.Contains("nhentai.net")).ToList();
        var cookieString = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
        if (cookies.Any(c => c.Name == "cf_clearance"))
        {
            _cfCaptured = true;
            NhentaiCookieManager.SaveCookies(cookieString);
        }
        var real = cookies.Any(c => c.Name is "sessionid" or "access_token");
        if (!real)
        {
            LogManager.Shared.Log("nhAuth", $"login page: anonymous cookies [{string.Join(",", cookies.Select(c => c.Name))}]");
            return;
        }
        if (cookies.FirstOrDefault(c => c.Name == "access_token" && c.Value.Length > 0) is { } at)
            NhentaiCookieManager.SaveToken(Uri.UnescapeDataString(at.Value));
        NhentaiCookieManager.SaveCookies(cookieString);
        NhentaiCookieManager.SaveAuthCookies(cookies.Select(c => (c.Name, c.Value, c.Domain, c.Path, c.Secure, c.HttpOnly)));
        await ScanStorageTokenAsync();
        if (!_loginDetected)
        {
            _loginDetected = true;
            LogManager.Shared.Log("nhAuth", $"login detected [{string.Join(",", cookies.Select(c => c.Name))}]");
            NhentaiWebBridge.Shared.Reset();
            _done.Visibility = Visibility.Visible;
            if (!_cfCaptured)
            {
                await Task.Delay(1000);
                if (_phase == CdnPhase.Idle) StartCdnVerification();
            }
        }
    }

    private const string StorageScanJs = """
        (function() {
            var result = {};
            for (var i = 0; i < localStorage.length; i++) {
                var key = localStorage.key(i);
                if (key.toLowerCase().includes('token') || key.toLowerCase().includes('auth') || key.toLowerCase().includes('user')) {
                    result['ls_' + key] = localStorage.getItem(key);
                }
            }
            for (var i = 0; i < sessionStorage.length; i++) {
                var key = sessionStorage.key(i);
                if (key.toLowerCase().includes('token') || key.toLowerCase().includes('auth') || key.toLowerCase().includes('user')) {
                    result['ss_' + key] = sessionStorage.getItem(key);
                }
            }
            return JSON.stringify(result);
        })()
        """;

    private async Task ScanStorageTokenAsync()
    {
        try
        {
            var json = await NhWebEnvironment.ExecuteStringAsync(_web.CoreWebView2, StorageScanJs);
            if (string.IsNullOrEmpty(json)) return;
            using var doc = JsonDocument.Parse(json);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (!p.Name.Contains("token", StringComparison.OrdinalIgnoreCase)) continue;
                if (p.Value.GetString() is { Length: > 0 } v)
                {
                    NhentaiCookieManager.SaveToken(v);
                    LogManager.Shared.Log("nhAuth", $"storage token saved from {p.Name[..3]}... (len={v.Length})");
                    return;
                }
            }
        }
        catch { }
    }

    private async void Autofill()
    {
        var user = NhentaiCookieManager.Username;
        var pass = NhentaiCookieManager.Password;
        if (user.Length == 0 && pass.Length == 0) return;
        var js = $$"""
            (function(){
                var u = document.querySelector('input[name="username_or_email"]') || document.querySelector('input[name="username"]') || document.querySelector('input[type="text"]') || document.querySelector('input[type="email"]');
                var p = document.querySelector('input[name="password"]') || document.querySelector('input[type="password"]');
                if (u) {
                    u.focus();
                    u.value = {{JsonSerializer.Serialize(user)}};
                    u.dispatchEvent(new Event('input', { bubbles: true }));
                    u.dispatchEvent(new Event('change', { bubbles: true }));
                }
                if (p) {
                    p.focus();
                    p.value = {{JsonSerializer.Serialize(pass)}};
                    p.dispatchEvent(new Event('input', { bubbles: true }));
                    p.dispatchEvent(new Event('change', { bubbles: true }));
                }
                return (u ? 'u' : '') + (p ? 'p' : '') + ':' + (u ? u.value.length : 0) + ',' + (p ? p.value.length : 0);
            })();
            """;
        double last = 0;
        foreach (var at in new[] { 0.2, 0.8, 1.8, 3.0 })
        {
            await Task.Delay(TimeSpan.FromSeconds(at - last));
            last = at;
            if (_web.CoreWebView2 is null) return;
            var r = await NhWebEnvironment.ExecuteStringAsync(_web.CoreWebView2, js);
            if (r.StartsWith("up") && !r.EndsWith(":0,0")) return;
        }
    }

    // MARK: CDN verification

    private void StartCdnVerification()
    {
        _phase = CdnPhase.Verifying;
        _cdnIndex = 0;
        UpdateTitle();
        _cdnOverlay.Visibility = Visibility.Visible;
        _cdnRing.Visibility = Visibility.Visible;
        _cdnCheck.Visibility = Visibility.Collapsed;
        _cdnHeadline.Text = "Verifying CDN...";
        _cdnCaption.Text = "Solving Cloudflare challenge";
        _cdnStatus.Text = "Verifying CDN domains...";
        LoadCdnDomain();
    }

    private void LoadCdnDomain()
    {
        if (_cdnIndex >= CdnDomains.Length) { _ = FinishCdnAsync(); return; }
        _cdnHandled = false;
        _cdnStatus.Text = $"Verifying {CdnDomains[_cdnIndex]}...";
        _web.CoreWebView2.Navigate($"https://{CdnDomains[_cdnIndex]}/");
    }

    private async Task OnCdnNavigationAsync(bool success)
    {
        if (_cdnHandled) return;
        if (!success) { _cdnHandled = true; await ExtractCdnCookiesAsync(); await NextDomainAsync(); return; }
        var title = await NhWebEnvironment.ExecuteStringAsync(_web.CoreWebView2, "document.title");
        _cdnHandled = true;
        if (NhWebEnvironment.IsChallengeTitle(title))
        {
            await Task.Delay(3000);
            if (!await ExtractCdnCookiesAsync())
            {
                await Task.Delay(5000);
                await ExtractCdnCookiesAsync();
            }
        }
        else await ExtractCdnCookiesAsync();
        await NextDomainAsync();
    }

    private async Task NextDomainAsync()
    {
        await Task.Delay(1000);
        _cdnIndex++;
        LoadCdnDomain();
    }

    /// True when cf_clearance was captured.
    private async Task<bool> ExtractCdnCookiesAsync()
    {
        if (_web.CoreWebView2 is null) return false;
        var cookies = (await NhentaiWebBridge.GetCookiesOn(_web.CoreWebView2)).Where(c => c.Domain.Contains("nhentai.net")).ToList();
        var s = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
        if (cookies.Any(c => c.Name == "cf_clearance"))
        {
            NhentaiCookieManager.SaveCookies(s);
            NhentaiCookieManager.SaveAuthCookies(cookies.Select(c => (c.Name, c.Value, c.Domain, c.Path, c.Secure, c.HttpOnly)));
            _cfCaptured = true;
            return true;
        }
        if (cookies.Any(c => c.Name is "sessionid" or "csrftoken")) NhentaiCookieManager.SaveCookies(s);
        return false;
    }

    private async Task FinishCdnAsync()
    {
        await ExtractCdnCookiesAsync();
        if (NhentaiCookieManager.HasCfClearance)
        {
            _phase = CdnPhase.Done;
            NhentaiWebBridge.Shared.Reset();
            _cdnRing.Visibility = Visibility.Collapsed;
            _cdnCheck.Visibility = Visibility.Visible;
            _cdnHeadline.Text = "CDN Verified";
            _cdnCaption.Text = "Image download is now available";
            _cdnStatus.Text = "";
            LogManager.Shared.Log("nhAuth", "CDN verified");
            if (_mode == Mode.CdnVerify)
            {
                await Task.Delay(2000);
                Close();
                return;
            }
            await Task.Delay(1500);
            _phase = CdnPhase.Idle;
            _cdnOverlay.Visibility = Visibility.Collapsed;
            UpdateTitle();
            _web.CoreWebView2.Navigate("https://nhentai.net/");
        }
        else
        {
            // iOS has no UI for this phase; show it so the window doesn't look stuck
            _phase = CdnPhase.Failed;
            _cdnRing.Visibility = Visibility.Collapsed;
            _cdnHeadline.Text = "CDN verification failed";
            _cdnCaption.Text = "No Cloudflare clearance was issued. Images usually load without it.";
            _cdnStatus.Text = "";
            LogManager.Shared.Log("nhAuth", "CDN verification: no cf_clearance");
        }
    }
}
