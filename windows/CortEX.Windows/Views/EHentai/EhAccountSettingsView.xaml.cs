using CortEX.Services;
using CortEX.Services.EHentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CortEX.Views.EHentai;

/// Settings › E-Hentai: login state with Login / Logout, plus the favourites cache rows
/// (count, "Reload all favorites"). Hosted by the settings page.
public sealed partial class EhAccountSettingsView : UserControl
{
    public EhAccountSettingsView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            EhCredentials.Changed += OnChanged;
            EhFavoritesCache.Changed += Update;
            EhFavoritesModel.Shared.StateChanged += Update;
            Update();
        };
        Unloaded += (_, _) =>
        {
            EhCredentials.Changed -= OnChanged;
            EhFavoritesCache.Changed -= Update;
            EhFavoritesModel.Shared.StateChanged -= Update;
        };
    }

    /// Show the favourites-cache rows (Settings section "Favorites"). Default false: the settings page
    /// builds that section itself through ShellHooks.
    public bool ShowFavoritesSection
    {
        get => FavoritesSection.Visibility == Visibility.Visible;
        set => FavoritesSection.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnChanged() => Shell.OnUi(Update);

    private void Update()
    {
        var loggedIn = EhCredentials.IsLoggedIn;
        StateIcon.Glyph = loggedIn ? "" : "";
        StateIcon.Foreground = EhUi.Brush(loggedIn ? EhUi.Green : EhUi.Red);
        StateText.Text = loggedIn ? "Logged in" : "Not logged in";
        LoginButton.Visibility = loggedIn ? Visibility.Collapsed : Visibility.Visible;
        LogoutButton.Visibility = loggedIn ? Visibility.Visible : Visibility.Collapsed;
        CacheCountText.Text = $"{EhFavoritesCache.Count} items";
        var m = EhFavoritesModel.Shared;
        ReloadButton.IsEnabled = !m.IsLoading;
        ProgressPanel.Visibility = m.IsLoading ? Visibility.Visible : Visibility.Collapsed;
        ProgressText.Text = $"Fetching favorites... {m.TotalLoaded}";
    }

    private async void Login_Click(object sender, RoutedEventArgs e) => await EhNav.ShowLoginAsync();

    private void Logout_Click(object sender, RoutedEventArgs e) => EhCredentials.Logout();

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (!await CortEX.Services.AppShell.Dialogs.Confirm("Reload all favorites", "Fetch all pages from server. May cause BAN. Continue?", "Execute")) return;
        await EhFavoritesModel.Shared.FullRefreshFromServerAsync();
        Update();
    }
}
