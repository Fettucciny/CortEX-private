using Microsoft.Web.WebView2.Core;
using WinRT.Interop;

namespace CortEX.Services.Nhentai;

/// A temporary hidden WebView2 (shared nhentai profile) for page-driven work: the favorites page render
/// fallback and the favorite-button click fallback. All members must be used from the UI thread.
public sealed class NhHeadlessPage : IDisposable
{
    private CoreWebView2Controller? _controller;
    public CoreWebView2 Web => _controller?.CoreWebView2 ?? throw new ObjectDisposedException(nameof(NhHeadlessPage));

    public static async Task<NhHeadlessPage> CreateAsync(int width = 390, int height = 844)
    {
        var hwnd = WindowNative.GetWindowHandle(App.Window ?? throw new InvalidOperationException("no main window"));
        var env = await NhWebEnvironment.GetAsync();
        var controller = await env.CreateCoreWebView2ControllerAsync(CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)hwnd));
        controller.IsVisible = false;
        controller.Bounds = new Windows.Foundation.Rect(0, 0, width, height);
        controller.CoreWebView2.Settings.AreDefaultScriptDialogsEnabled = false;
        return new NhHeadlessPage { _controller = controller };
    }

    /// Navigate and wait for a load that isn't a Cloudflare challenge page. Returns the page title, or
    /// null on failure / timeout.
    public async Task<string?> LoadAsync(string url, TimeSpan timeout)
    {
        var web = Web;
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        async void OnCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            // A Cloudflare challenge comes with HTTP 403 (a failed navigation for WebView2): wait it out.
            var title = await NhWebEnvironment.ExecuteStringAsync(sender, "document.title");
            if (title.ToLowerInvariant() is var t && (t.Contains("just a moment") || t.Contains("cloudflare"))) return;
            if (!args.IsSuccess && args.HttpStatusCode is 403 or 503) return;
            if (!args.IsSuccess) { tcs.TrySetResult(null); return; }
            tcs.TrySetResult(title);
        }
        web.NavigationCompleted += OnCompleted;
        try
        {
            web.Navigate(url);
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout));
            return done == tcs.Task ? tcs.Task.Result : null;
        }
        finally { web.NavigationCompleted -= OnCompleted; }
    }

    public Task<string?> EvaluateAsync(string body, string[] names, object?[] args) =>
        NhWebEnvironment.EvaluateAsync(Web, body, names, args);

    public void Dispose()
    {
        try { _controller?.Close(); } catch { }
        _controller = null;
    }
}
