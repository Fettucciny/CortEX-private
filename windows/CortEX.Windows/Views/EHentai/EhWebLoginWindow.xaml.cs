using System.Text.Json;
using CortEX.Services;
using CortEX.Services.EHentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;

namespace CortEX.Views.EHentai;

/// WebView2 profile used for the E-H browser login (user data under AppPaths.WebView\eh).
public static class EhWebEnv
{
    public static string Folder => AppPaths.Ensure(Path.Combine(AppPaths.WebView, "eh"));
    private static Task<CoreWebView2Environment>? _env;

    public static Task<CoreWebView2Environment> GetAsync() =>
        _env ??= CoreWebView2Environment.CreateWithOptionsAsync(null, Folder, new CoreWebView2EnvironmentOptions()).AsTask();

    public static async Task<List<CoreWebView2Cookie>> EhCookiesAsync(CoreWebView2 core)
    {
        var all = new List<CoreWebView2Cookie>();
        foreach (var u in new[] { "https://e-hentai.org", "https://exhentai.org", "https://forums.e-hentai.org" })
            all.AddRange(await core.CookieManager.GetCookiesAsync(u));
        return all.Where(c => c.Domain.Contains("e-hentai.org") || c.Domain.Contains("exhentai.org"))
            .GroupBy(c => (c.Name, c.Domain, c.Path)).Select(g => g.First()).ToList();
    }

    /// Delete the e-hentai / exhentai cookies; returns how many were deleted.
    public static async Task<int> ClearEhCookiesAsync(CoreWebView2 core)
    {
        var cookies = await EhCookiesAsync(core);
        foreach (var c in cookies) core.CookieManager.DeleteCookie(c);
        LogManager.Shared.Log("Auth", $"cleared {cookies.Count} EH browser cookies");
        return cookies.Count;
    }
}

/// Browser login (EhExHentaiLoginView): log in at e-hentai.org, read ipb_member_id / ipb_pass_hash, restart
/// the WebView (same profile) and bounce to exhentai.org until igneous is issued. The values are handed
/// to the login form; the user still presses Login there.
public sealed partial class EhWebLoginWindow : Window
{
    private const string StartUrl = "https://e-hentai.org/bounce_login.php";

    private enum Phase { Login, Relaunching, Bouncing, IgneousFailed, Done, SadPanda }

    private readonly Action<string, string, string?> _onCaptured;
    private WebView2? _web;
    private Phase _phase = Phase.Login;
    private bool _relaunched;
    private bool _bounceStarted;
    private int _retries;
    private bool _extracting;
    private string? _member, _hash;
    private bool _closed;

    public EhWebLoginWindow(Action<string, string, string?> onCaptured)
    {
        InitializeComponent();
        _onCaptured = onCaptured;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(560, 900));
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        if (MainWindow.IsHiddenTestRun)
        {
            // automated test runs: never show this window (PORTING.md "Hidden test runs")
            AppWindow.IsShownInSwitchers = false;
            AppWindow.Move(new Windows.Graphics.PointInt32(-32000, -32000));
            Activated += (_, _) => AppWindow.Hide();
        }
        Closed += (_, _) => { _closed = true; DisposeWeb(); };
        SetPhase(Phase.Login, "Please log in at e-hentai.org");
        _ = StartWebAsync();
    }

    private static void Log(string msg) => LogManager.Shared.Log("WebLogin", msg);

    private void SetPhase(Phase p, string status)
    {
        _phase = p;
        StatusText.Text = status;
        Spinner.IsActive = p is Phase.Bouncing or Phase.Relaunching;
        var (glyph, color, title) = p switch
        {
            Phase.Login => ("", EhUi.Orange, _relaunched ? "Re-authenticating..." : "Logging in to e-hentai.org"),
            Phase.Relaunching => ("", EhUi.Orange, "Closing and restarting..."),
            Phase.Bouncing => ("", EhUi.Orange, "Accessing exhentai.org (igneous issuance)"),
            Phase.IgneousFailed => ("", EhUi.Red, "igneous Acquisition Failed"),
            Phase.Done => ("", EhUi.Green, "Cookies Captured"),
            _ => ("", EhUi.Red, "No EXhentai access permission"),
        };
        PhaseIcon.Glyph = glyph;
        PhaseIcon.Foreground = EhUi.Brush(color);
        PhaseTitle.Text = title;
        FailOverlay.Visibility = p == Phase.IgneousFailed ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task StartWebAsync(string url = StartUrl)
    {
        try
        {
            var env = await EhWebEnv.GetAsync();
            if (_closed) return;
            var web = new WebView2();
            WebHost.Children.Add(web);
            _web = web;
            await web.EnsureCoreWebView2Async(env);
            if (_closed || _web != web) return;
            web.CoreWebView2.Settings.UserAgent = EhClient.WebUserAgent;
            web.CoreWebView2.NavigationCompleted += (_, _) => OnNavigationCompleted();
            web.CoreWebView2.HistoryChanged += (_, _) =>
            {
                BackButton.IsEnabled = web.CanGoBack;
                ForwardButton.IsEnabled = web.CanGoForward;
            };
            web.CoreWebView2.Navigate(url);
        }
        catch (Exception e)
        {
            Log($"WebView2 start failed: {e.Message}");
            StatusText.Text = "WebView2 isn't available: " + e.Message;
        }
    }

    private void DisposeWeb()
    {
        if (_web is null) return;
        try { _web.Close(); } catch { }
        WebHost.Children.Remove(_web);
        _web = null;
    }

    private async void OnNavigationCompleted()
    {
        if (_web?.CoreWebView2 is not { } core || _closed) return;
        Uri uri;
        try { uri = new Uri(core.Source); } catch { return; }
        var host = uri.Host;
        var path = uri.AbsolutePath;

        if (host.Contains("e-hentai.org") && !path.Contains("bounce_login") && !path.Contains("login") && _phase == Phase.Login)
        {
            var cookies = await EhWebEnv.EhCookiesAsync(core);
            var member = cookies.FirstOrDefault(c => c.Name == "ipb_member_id")?.Value;
            var hash = cookies.FirstOrDefault(c => c.Name == "ipb_pass_hash")?.Value;
            if (string.IsNullOrEmpty(member) || string.IsNullOrEmpty(hash)) return;
            _member = member;
            _hash = hash;
            _onCaptured(member, hash, null);
            Log($"logged in (member {member.Length} chars, hash {hash.Length} chars)");
            if (!_relaunched)
            {
                // WebView workaround: restart with a fresh view on the same profile so the new session gets igneous
                SetPhase(Phase.Relaunching, "Closing and restarting...");
                DisposeWeb();
                await Task.Delay(500);
                if (_closed) return;
                _relaunched = true;
                SetPhase(Phase.Login, "Please log in at e-hentai.org");
                _ = StartWebAsync();
                return;
            }
            if (_bounceStarted) return;
            _bounceStarted = true;
            SetPhase(Phase.Bouncing, "Navigating to exhentai.org...");
            await Task.Delay(600);
            if (!_closed) _web?.CoreWebView2?.Navigate("https://exhentai.org/");
            return;
        }

        if (host.Contains("exhentai.org") && _phase == Phase.Bouncing && !_extracting)
        {
            _extracting = true;
            try { await ExtractIgneous(core); }
            finally { _extracting = false; }
        }
    }

    private async Task ExtractIgneous(CoreWebView2 core)
    {
        string text;
        try
        {
            var json = await core.ExecuteScriptAsync("document.title + '|' + (document.body ? document.body.innerText.slice(0, 200) : '')");
            text = JsonSerializer.Deserialize<string>(json) ?? "";
        }
        catch { text = ""; }
        var lower = text.ToLowerInvariant();
        if (lower.Contains("sad panda") || text.Trim().Length == 0 || text.Trim() == "|" || lower.Contains("forbidden"))
        {
            SetPhase(Phase.SadPanda, "No EXhentai access.\nCheck that your E-Hentai account has ExHentai access.");
            return;
        }
        await Task.Delay(_retries == 0 ? 3000 : 1500);
        if (_closed) return;
        var cookies = await EhWebEnv.EhCookiesAsync(core);
        var ig = cookies.FirstOrDefault(c => c.Name == "igneous")?.Value;
        if (!string.IsNullOrEmpty(ig) && ig != "mystery")
        {
            var member = cookies.FirstOrDefault(c => c.Name == "ipb_member_id")?.Value ?? _member ?? "";
            var hash = cookies.FirstOrDefault(c => c.Name == "ipb_pass_hash")?.Value ?? _hash ?? "";
            _onCaptured(member, hash, ig);
            Log($"igneous captured ({ig.Length} chars)");
            SetPhase(Phase.Done, "Filled in the login fields.\nCheck the values and press 'Login'.");
            await Task.Delay(1800);
            if (!_closed) Close();
            return;
        }
        if (_retries < 3)
        {
            _retries++;
            StatusText.Text = $"Retrying igneous... ({_retries}/3)";
            core.Navigate("https://exhentai.org/");
            return;
        }
        SetPhase(Phase.IgneousFailed, "igneous was not issued. Please try again.");
    }

    private void FetchAgain_Click(object sender, RoutedEventArgs e)
    {
        _retries = 0;
        SetPhase(Phase.Bouncing, "Re-accessing exhentai.org (issuing igneous)");
        _web?.CoreWebView2?.Navigate("https://exhentai.org/");
    }

    private async void ClearCookies_Click(object sender, RoutedEventArgs e)
    {
        if (_web?.CoreWebView2 is not { } core) return;
        await EhWebEnv.ClearEhCookiesAsync(core);
        _bounceStarted = false;
        _retries = 0;
        SetPhase(Phase.Login, "Cookies cleared. Please log in again.");
        core.Navigate(StartUrl);
    }

    private void Back_Click(object sender, RoutedEventArgs e) { if (_web?.CanGoBack == true) _web.GoBack(); }
    private void Forward_Click(object sender, RoutedEventArgs e) { if (_web?.CanGoForward == true) _web.GoForward(); }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
