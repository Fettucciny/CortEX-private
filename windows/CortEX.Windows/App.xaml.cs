using CortEX.Services;
using CortEX.Services.AppShell;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppNotifications;

namespace CortEX;

public partial class App : Application
{
    public static MainWindow? Window { get; private set; }

    public App()
    {
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // notifications first: they must be registered before the activation arguments are read
        RegisterNotifications();

        // single instance: a second launch (cortex:// link, .cortex file, shortcut) goes to the running app
        if (await AppActivation.RedirectIfSecondary())
        {
            Exit();
            return;
        }

        LaunchTasks.Run();
        Window = new MainWindow();
        if (!MainWindow.IsHiddenTestRun)
        {
            // home server: start loading the OCR and translation models when the app opens or comes back
            Window.Activated += (_, e) =>
            {
                if (e.WindowActivationState != WindowActivationState.Deactivated)
                    CortEX.Services.Translation.ServerOcr.WarmUp();
            };
        }
        Window.Activate();
        AppActivation.HandleInitial();
    }

    private static void RegisterNotifications()
    {
        if (MainWindow.IsHiddenTestRun) return;
        try
        {
            var manager = AppNotificationManager.Default;
            manager.NotificationInvoked += (_, _) => Shell.OnUi(AppActivation.BringToFront);
            manager.Register();
            LogManager.Shared.Log("Notification", "auth granted: true");
        }
        catch (Exception e)
        {
            LogManager.Shared.Log("Notification", $"auth error: {e.Message}");
        }
    }
}
