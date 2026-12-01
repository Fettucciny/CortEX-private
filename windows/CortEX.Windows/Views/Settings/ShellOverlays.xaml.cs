using System.Diagnostics;
using CortEX.Services;
using CortEX.Services.AppShell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Prefs = CortEX.Services.Settings;

namespace CortEX.Views.Settings;

/// Global overlays (spec section 6): Safety-off border, safe-again flash, debug HUD, import toast,
/// ECO pill and Offline pill. Not hit-testable.
public sealed partial class ShellOverlays : UserControl
{
    private Storyboard? _pulse;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _hudTimer;
    private long _peakMb;
    private bool _suppressed;

    public ShellOverlays()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            SafetyMode.Changed += OnSafetyChanged;
            EcoMode.Changed += OnEcoChanged;
            NetworkMonitor.Changed += Refresh;
            Prefs.Changed += OnSetting;
            AppActivation.ImportToastChanged += ShowImportToast;
            ActualThemeChanged += (_, _) => ApplyColors();
            ApplyColors();
            Refresh();
        };
    }

    /// Hide the border and pills while the full-window reader is open (iOS covers them).
    public void SetSuppressed(bool suppressed)
    {
        _suppressed = suppressed;
        Refresh();
    }

    private void OnSetting(string key)
    {
        if (key == Keys.DebugLogEnabled) Shell.OnUi(Refresh);
    }

    private void OnEcoChanged(bool _) => Shell.OnUi(Refresh);

    private void OnSafetyChanged(bool on) => Shell.OnUi(() =>
    {
        Refresh();
        if (on) PlaySafeFlash();
    });

    private void ApplyColors()
    {
        DangerBorder.BorderBrush = Palette.Red;
        SafeFlash.BorderBrush = Palette.Green;
        ImportToast.Background = Palette.WithAlpha(Palette.GreenColor, 0.9);
        EcoPill.Background = Palette.WithAlpha(Palette.GreenColor, 0.15);
        EcoText.Foreground = Palette.Green;
        OfflinePill.Background = Palette.WithAlpha(Palette.RedColor, 0.85);
    }

    private void Refresh()
    {
        var danger = !SafetyMode.IsEnabledSnapshot && !_suppressed;
        if (danger && DangerBorder.Visibility != Visibility.Visible)
        {
            DangerBorder.Visibility = Visibility.Visible;
            _pulse ??= Pulse(DangerBorder);
            _pulse.Begin();
        }
        else if (!danger && DangerBorder.Visibility == Visibility.Visible)
        {
            _pulse?.Stop();
            DangerBorder.Visibility = Visibility.Collapsed;
        }
        SetShown(EcoPill, EcoMode.IsEnabled && !_suppressed);
        SetShown(OfflinePill, NetworkMonitor.ShowOfflineBanner && !_suppressed);

        var debug = Prefs.GetBool(Keys.DebugLogEnabled);
        Hud.Visibility = debug ? Visibility.Visible : Visibility.Collapsed;
        if (debug)
        {
            _hudTimer ??= CreateHudTimer();
            if (!_hudTimer.IsRunning) { _hudTimer.Start(); SampleHud(); }
        }
        else _hudTimer?.Stop();
    }

    private static Storyboard Pulse(UIElement target)
    {
        var a = new DoubleAnimation
        {
            From = 0.5, To = 1.0, Duration = TimeSpan.FromSeconds(1.5), AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(a, target);
        Storyboard.SetTargetProperty(a, "Opacity");
        var sb = new Storyboard();
        sb.Children.Add(a);
        return sb;
    }

    private void PlaySafeFlash()
    {
        if (_suppressed) return;
        SafeFlash.Visibility = Visibility.Visible;
        var a = new DoubleAnimationUsingKeyFrames();
        void K(double t, double v, EasingMode mode) => a.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = TimeSpan.FromSeconds(t), Value = v, EasingFunction = new QuadraticEase { EasingMode = mode },
        });
        a.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = 0 });
        K(0.4, 1, EasingMode.EaseIn);
        K(0.8, 0, EasingMode.EaseOut);
        a.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.FromSeconds(0.9), Value = 0 });
        K(1.3, 1, EasingMode.EaseIn);
        K(1.7, 0, EasingMode.EaseOut);
        Storyboard.SetTarget(a, SafeFlash);
        Storyboard.SetTargetProperty(a, "Opacity");
        var sb = new Storyboard();
        sb.Children.Add(a);
        sb.Completed += (_, _) => SafeFlash.Visibility = Visibility.Collapsed;
        sb.Begin();
    }

    /// Move in from the top with a fade (0.3 s ease-out), or out again.
    private static void SetShown(FrameworkElement e, bool show)
    {
        var visible = e.Visibility == Visibility.Visible && e.Tag is not "hiding";
        if (show == visible) return;
        var tt = (TranslateTransform)e.RenderTransform;
        var sb = new Storyboard();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation { To = show ? 1 : 0, Duration = TimeSpan.FromSeconds(0.3), EasingFunction = ease };
        var move = new DoubleAnimation { To = show ? 0 : -20, Duration = TimeSpan.FromSeconds(0.3), EasingFunction = ease };
        Storyboard.SetTarget(fade, e); Storyboard.SetTargetProperty(fade, "Opacity");
        Storyboard.SetTarget(move, tt); Storyboard.SetTargetProperty(move, "Y");
        sb.Children.Add(fade); sb.Children.Add(move);
        if (show)
        {
            e.Tag = null;
            e.Opacity = 0; tt.Y = -20;
            e.Visibility = Visibility.Visible;
        }
        else
        {
            e.Tag = "hiding";
            sb.Completed += (_, _) => { if (e.Tag is "hiding") { e.Visibility = Visibility.Collapsed; e.Tag = null; } };
        }
        sb.Begin();
    }

    private void ShowImportToast(string? text) => Shell.OnUi(() =>
    {
        if (text is not null) ImportToastText.Text = text;
        SetShown(ImportToast, text is not null);
    });

    // ---- debug vitals ----

    private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateHudTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromSeconds(1);
        t.Tick += (_, _) => SampleHud();
        return t;
    }

    private void SampleHud()
    {
        long mb;
        using (var p = Process.GetCurrentProcess()) mb = p.PrivateMemorySize64 / 1048576;
        _peakMb = Math.Max(_peakMb, mb);
        HudMem.Text = $"{mb}MB (peak {_peakMb})";
        HudMem.Foreground = new SolidColorBrush(mb > 800 ? Palette.RedColor : mb > 500 ? Palette.OrangeColor : Microsoft.UI.Colors.White);
        var dl = ShellHooks.ActiveDownloadCount?.Invoke() ?? 0;
        HudDlRow.Visibility = dl > 0 ? Visibility.Visible : Visibility.Collapsed;
        HudDl.Text = $"{dl}DL";
    }
}
