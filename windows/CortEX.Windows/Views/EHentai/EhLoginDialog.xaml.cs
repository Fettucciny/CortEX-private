using CortEX.Services;
using CortEX.Services.EHentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CortEX.Views.EHentai;

/// E-H login (LoginView): cookie entry, browser login, clear browser cookies, help.
public sealed partial class EhLoginDialog : ContentDialog
{
    public EhLoginDialog()
    {
        InitializeComponent();
        var (m, h, i) = EhCredentials.FormPrefill();
        MemberBox.Text = m;
        HashBox.Text = h;
        IgneousBox.Text = i;
    }

    private void HashBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (HashBox.Text.Length > 32)
        {
            // a double paste (64 chars = the same 32 twice) collapses to one copy
            var t = HashBox.Text.Trim();
            HashBox.Text = t.Length == 64 && t[..32] == t[32..] ? t[..32] : t[..Math.Min(32, t.Length)];
            HashBox.SelectionStart = HashBox.Text.Length;
        }
    }

    private void Dialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var member = MemberBox.Text.Trim();
        var hash = HashBox.Text.Trim();
        if (member.Length == 0 || hash.Length == 0)
        {
            ErrorText.Text = "Please enter your ID and pass hash";
            ErrorText.Visibility = Visibility.Visible;
            args.Cancel = true;
            return;
        }
        if (hash.Length == 64 && hash[..32] == hash[32..]) hash = hash[..32];
        var ig = IgneousBox.Text.Trim();
        EhCredentials.Save(member, hash, ig.Length == 0 ? null : ig);
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void BrowserLogin_Click(object sender, RoutedEventArgs e)
    {
        var w = new EhWebLoginWindow((member, hash, igneous) =>
        {
            Shell.OnUi(() =>
            {
                MemberBox.Text = member;
                HashBox.Text = hash;
                if (igneous is not null) IgneousBox.Text = igneous;
                ErrorText.Visibility = Visibility.Collapsed;
            });
        });
        if (!MainWindow.IsHiddenTestRun) w.Activate();
    }

    private async void ClearCookies_Click(object sender, RoutedEventArgs e)
    {
        ClearCookiesButton.IsEnabled = false;
        var web = new WebView2 { Width = 1, Height = 1 };
        HiddenWebHost.Children.Add(web);
        try
        {
            await web.EnsureCoreWebView2Async(await EhWebEnv.GetAsync());
            var n = await EhWebEnv.ClearEhCookiesAsync(web.CoreWebView2);
            ClearCookiesText.Text = $"Cleared ({n})";
        }
        catch (Exception ex)
        {
            LogManager.Shared.Log("Auth", $"clear browser cookies failed: {ex.Message}");
            ClearCookiesText.Text = "Failed";
        }
        finally
        {
            try { web.Close(); } catch { }
            HiddenWebHost.Children.Remove(web);
        }
        await Task.Delay(2500);
        ClearCookiesText.Text = "Clear EH cookies in the browser";
        ClearCookiesButton.IsEnabled = true;
    }
}
