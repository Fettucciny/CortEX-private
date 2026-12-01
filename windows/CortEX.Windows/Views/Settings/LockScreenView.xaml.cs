using CortEX.Services;
using CortEX.Services.AppShell;
using CortEX.Services.Security;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace CortEX.Views.Settings;

/// The app lock screen (iOS ContentView lock UI): a blurred, slowly scrolling wall of cached favourite
/// covers with the Windows Hello screen or the PIN pad on top.
public sealed partial class LockScreenView : UserControl
{
    private static readonly Random Rng = new();
    private readonly List<BitmapImage> _images = [];
    private readonly List<(Image img, double baseY)> _tiles = [];
    private double _offset, _tileH, _totalH;
    private TimeSpan? _lastFrame;
    private bool _rendering;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _lockoutTimer;

    public bool HasWall => _images.Count > 0;

    public LockScreenView()
    {
        InitializeComponent();
        PinInput.Completed += OnPinCompleted;
        Loaded += (_, _) =>
        {
            BiometricAuth.Changed += Render;
            Render();
            if (_images.Count == 0) _ = LoadWall();
        };
        Unloaded += (_, _) =>
        {
            BiometricAuth.Changed -= Render;
            StopAnimation();
            _lockoutTimer?.Stop();
        };
        SizeChanged += (_, _) => BuildTiles();
    }

    /// Called each time the app locks: sharp → blurred, new greeting.
    public void PrepareLocked()
    {
        Greeting.Text = PickGreeting(DateTime.Now.Hour);
        Blur.Amount = 30;
        PinInput.Clear();
        StartAnimation();
        Render();
    }

    /// Unlocked: remove the blur (0.3 s ease-out).
    public void PlayUnlock() => Blur.AnimateTo(0, TimeSpan.FromMilliseconds(300));

    public void StopAnimation()
    {
        if (!_rendering) return;
        CompositionTarget.Rendering -= OnRendering;
        _rendering = false;
        _lastFrame = null;
    }

    private void StartAnimation()
    {
        if (_rendering || _tiles.Count == 0) return;
        CompositionTarget.Rendering += OnRendering;
        _rendering = true;
    }

    // ---- state ----

    private void Render()
    {
        var bioName = BiometricAuth.BiometryName;
        var glyph = BiometricAuth.BiometryGlyph;
        var showPin = BiometricAuth.ShowPinInput;
        BioPanel.Visibility = showPin ? Visibility.Collapsed : Visibility.Visible;
        PinPanel.Visibility = showPin ? Visibility.Visible : Visibility.Collapsed;

        // Hello screen
        BioIcon.Glyph = glyph;
        var reason = BiometricAuth.UnavailableReason;
        ReasonText.Text = reason ?? "";
        ReasonText.Visibility = reason is null ? Visibility.Collapsed : Visibility.Visible;
        FailedText.Visibility = reason is null && BiometricAuth.AuthFailed ? Visibility.Visible : Visibility.Collapsed;
        PinButton.Visibility = BiometricAuth.AuthFailed && PinManager.HasPin ? Visibility.Visible : Visibility.Collapsed;
        BioButtonIcon.Glyph = glyph;
        if (BiometricAuth.AuthFailed)
        {
            BioButtonText.Text = $"Retry with {bioName}";
            BioButton.Background = Palette.WithAlpha(Palette.GrayColor, 0.15);
            BioButton.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
        }
        else
        {
            BioButtonText.Text = "Unlock";
            BioButton.Background = new SolidColorBrush(Palette.FromHex(0x0A84FF));
            BioButton.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
        }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(BioButton, BioButtonText.Text);

        // PIN screen
        var locked = PinManager.IsLockedOut;
        LockoutPanel.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        PinInput.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        LockoutText.Text = $"Retry in {PinManager.LockoutRemaining} seconds";
        var failed = PinManager.FailedAttempts;
        WrongText.Text = $"Wrong PIN ({PinManager.MaxAttempts - failed} attempts left)";
        WrongText.Visibility = !locked && failed > 0 ? Visibility.Visible : Visibility.Collapsed;
        PinReasonText.Text = reason ?? "";
        PinReasonText.Visibility = reason is null ? Visibility.Collapsed : Visibility.Visible;
        RetryBioButton.Visibility = BiometricAuth.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        RetryBioIcon.Glyph = glyph;
        RetryBioText.Text = $"Retry with {bioName}";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(RetryBioButton, RetryBioText.Text);

        if (locked) StartLockoutTimer();
        if (showPin && !locked && Visibility == Visibility.Visible) PinInput.FocusPad();
    }

    private void StartLockoutTimer()
    {
        if (_lockoutTimer is { IsRunning: true }) return;
        _lockoutTimer ??= DispatcherQueue.CreateTimer();
        _lockoutTimer.Interval = TimeSpan.FromSeconds(1);
        _lockoutTimer.Tick -= OnLockoutTick;
        _lockoutTimer.Tick += OnLockoutTick;
        _lockoutTimer.Start();
    }

    private void OnLockoutTick(Microsoft.UI.Dispatching.DispatcherQueueTimer t, object _)
    {
        if (!PinManager.IsLockedOut) t.Stop();
        Render();
    }

    private void OnPinCompleted(string pin)
    {
        if (PinManager.Verify(pin))
        {
            BiometricAuth.PinVerified();
            return;
        }
        PinInput.Clear();
        Render();
    }

    private void PinButton_Click(object sender, RoutedEventArgs e) => BiometricAuth.RequestPinInput();
    private void BioButton_Click(object sender, RoutedEventArgs e) => BiometricAuth.Authenticate();
    private void RetryBioButton_Click(object sender, RoutedEventArgs e) => BiometricAuth.RetryFaceId();

    // ---- greeting ----

    private static string PickGreeting(int hour)
    {
        string[] options = hour switch
        {
            >= 5 and <= 8 => ["Good morning", "Early bird!", "Morning read?"],
            >= 9 and <= 11 => ["Good morning", "What shall we read?"],
            >= 12 and <= 13 => ["Lunch break?", "A quick read?"],
            >= 14 and <= 16 => ["Good afternoon", "Maybe something good"],
            >= 17 and <= 20 => ["Welcome back", "Evening read?"],
            >= 21 or 0 => ["Still up?", "How about a pick?", "Night owl?"],
            _ => ["It's late...", "Time to sleep?", "Take care"],
        };
        return options[Rng.Next(options.Length)];
    }

    // ---- cover wall ----

    private async Task LoadWall()
    {
        List<byte[]> picked;
        try
        {
            picked = await Task.Run(() =>
            {
                var result = new List<byte[]>();
                void Fill(IEnumerable<string>? urls)
                {
                    if (urls is null) return;
                    foreach (var u in urls.OrderBy(_ => Rng.Next()))
                    {
                        if (result.Count >= 20) return;
                        if ((ImageCache.Shared.Memory(u) ?? ImageCache.Shared.Disk(u)) is { Length: > 0 } b) result.Add(b);
                    }
                }
                try { Fill(ShellHooks.NhFavoriteCoverUrls?.Invoke()); } catch { }
                try { Fill(ShellHooks.EhFavoriteCoverUrls?.Invoke()); } catch { }
                return result;
            });
        }
        catch { return; }
        foreach (var bytes in picked)
        {
            try
            {
                var bmp = new BitmapImage { DecodePixelWidth = 320 };
                using var ms = new MemoryStream(bytes);
                await bmp.SetSourceAsync(ms.AsRandomAccessStream());
                _images.Add(bmp);
            }
            catch { }
        }
        BuildTiles();
        if (Visibility == Visibility.Visible) StartAnimation();
    }

    private void BuildTiles()
    {
        Wall.Children.Clear();
        _tiles.Clear();
        var w = ActualWidth;
        var h = ActualHeight;
        if (_images.Count == 0 || w <= 0 || h <= 0) return;
        var tileW = w / 4;
        _tileH = tileW * 1.4;
        var rows = Math.Max(12, (int)Math.Ceiling(h * 3 / _tileH));
        _totalH = rows * _tileH;
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < 4; c++)
            {
                var img = new Image
                {
                    Source = _images[(r * 4 + c) % _images.Count], Width = tileW, Height = _tileH,
                    Stretch = Stretch.UniformToFill,
                };
                Canvas.SetLeft(img, c * tileW);
                _tiles.Add((img, r * _tileH));
                Wall.Children.Add(img);
            }
        Place();
    }

    private void OnRendering(object? sender, object e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        var dt = _lastFrame is { } last ? (now - last).TotalSeconds : 1 / 60.0;
        _lastFrame = now;
        _offset -= 0.5 * Math.Clamp(dt, 0, 0.1) * 60; // 0.5 px per 60 Hz frame
        if (_totalH > 0) _offset %= _totalH;
        Place();
    }

    private void Place()
    {
        if (_totalH <= 0) return;
        foreach (var (img, baseY) in _tiles)
        {
            var y = (baseY + _offset + _tileH) % _totalH;
            if (y < 0) y += _totalH;
            Canvas.SetTop(img, y - _tileH);
        }
    }
}
