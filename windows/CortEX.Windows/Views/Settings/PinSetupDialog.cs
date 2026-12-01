using CortEX.Services;
using CortEX.Services.AppShell;
using CortEX.Services.Security;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CortEX.Views.Settings;

/// Set / change the app PIN (iOS PINSetupView): [current →] new → confirm.
internal static class PinSetupDialog
{
    private enum Phase { EnterCurrent, EnterNew, Confirm }

    /// True when a PIN was saved.
    public static async Task<bool> Show(bool change)
    {
        var phase = change ? Phase.EnterCurrent : Phase.EnterNew;
        var first = "";
        var saved = false;
        var error = new TextBlock { FontSize = 12, Foreground = Palette.Red, HorizontalAlignment = HorizontalAlignment.Center, MinHeight = 16 };
        var pad = new PinInputView();
        var d = new ContentDialog
        {
            Title = change ? "Change PIN" : "Set PIN",
            CloseButtonText = "Cancel",
            Content = new StackPanel { Spacing = 12, Children = { error, pad } },
        };

        void SetTitle() => pad.Title = phase switch
        {
            Phase.EnterCurrent => "Enter current PIN",
            Phase.EnterNew => change ? "Enter new PIN" : "Set PIN",
            _ => "Re-enter to confirm",
        };
        SetTitle();

        pad.Completed += pin =>
        {
            switch (phase)
            {
                case Phase.EnterCurrent:
                    if (PinManager.VerifyCurrentPin(pin)) { error.Text = ""; phase = Phase.EnterNew; }
                    else error.Text = "Wrong PIN";
                    break;
                case Phase.EnterNew:
                    first = pin;
                    error.Text = "";
                    phase = Phase.Confirm;
                    break;
                case Phase.Confirm:
                    if (pin != first) { error.Text = "PINs don't match"; phase = Phase.EnterNew; }
                    else if (!PinManager.SetPin(pin)) { error.Text = "Failed to save"; phase = Phase.EnterNew; }
                    else
                    {
                        saved = true;
                        LogManager.Shared.Log("Security", change ? "PIN changed" : "PIN set");
                        d.Hide();
                        return;
                    }
                    break;
            }
            pad.Clear();
            SetTitle();
            pad.FocusPad();
        };
        d.Opened += (_, _) => pad.FocusPad();
        await Dialogs.Show(d);
        return saved;
    }
}
