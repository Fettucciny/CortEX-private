using CortEX.Services.AppShell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;

namespace CortEX.Views.Settings;

/// 4-dot PIN pad (iOS PINInputView). Digits by click, number row, numpad; Backspace deletes.
/// `Completed` fires 0.1 s after the 4th digit.
public sealed partial class PinInputView : UserControl
{
    private const int Length = 4;
    private string _pin = "";
    private bool _completing;
    private bool _error;
    private readonly List<Ellipse> _dots = [];

    public event Action<string>? Completed;

    public PinInputView()
    {
        InitializeComponent();
        for (var i = 0; i < Length; i++)
        {
            var e = new Ellipse { Width = 16, Height = 16, StrokeThickness = 2 };
            _dots.Add(e);
            Dots.Children.Add(e);
        }
        for (var r = 0; r < 4; r++) Pad.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var c = 0; c < 3; c++) Pad.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        string[] keys = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "", "0", "del"];
        for (var i = 0; i < keys.Length; i++)
        {
            var k = keys[i];
            FrameworkElement cell;
            if (k.Length == 0) cell = new Border { Width = 72, Height = 72 };
            else
            {
                var b = new Button
                {
                    Width = 72, Height = 72, CornerRadius = new CornerRadius(36), Padding = new Thickness(0),
                    HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                    BorderThickness = new Thickness(0), IsTabStop = false,
                };
                if (k == "del")
                {
                    b.Content = new FontIcon { Glyph = "\uE750", FontSize = 22 };
                    b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                    AutomationProperties_SetName(b, "Delete");
                    b.Click += (_, _) => Delete();
                }
                else
                {
                    b.Content = new TextBlock { Text = k, FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.Medium };
                    b.Background = Palette.WithAlpha(Palette.GrayColor, 0.15);
                    AutomationProperties_SetName(b, k);
                    b.Click += (_, _) => Append(k[0]);
                }
                cell = b;
            }
            Grid.SetRow(cell, i / 3);
            Grid.SetColumn(cell, i % 3);
            Pad.Children.Add(cell);
        }
        KeyDown += OnKeyDown;
        Loaded += (_, _) => { Render(); Focus(FocusState.Programmatic); };
        ActualThemeChanged += (_, _) => Render();
    }

    private static void AutomationProperties_SetName(DependencyObject o, string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(o, name);

    public string Title
    {
        get => TitleText.Text;
        set => TitleText.Text = value;
    }

    public void Clear()
    {
        _pin = "";
        _completing = false;
        Render();
    }

    public void FocusPad() => Focus(FocusState.Programmatic);

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var k = e.Key;
        if (k >= VirtualKey.Number0 && k <= VirtualKey.Number9) { Append((char)('0' + (k - VirtualKey.Number0))); e.Handled = true; }
        else if (k >= VirtualKey.NumberPad0 && k <= VirtualKey.NumberPad9) { Append((char)('0' + (k - VirtualKey.NumberPad0))); e.Handled = true; }
        else if (k is VirtualKey.Back or VirtualKey.Delete) { Delete(); e.Handled = true; }
    }

    private async void Append(char digit)
    {
        if (_completing || _pin.Length >= Length) return;
        _error = false;
        _pin += digit;
        Render();
        if (_pin.Length < Length) return;
        _completing = true;
        await Task.Delay(100);
        var pin = _pin;
        _completing = false;
        Completed?.Invoke(pin);
    }

    private void Delete()
    {
        if (_completing || _pin.Length == 0) return;
        _pin = _pin[..^1];
        Render();
    }

    /// Red dots, shake, cleared after 0.5 s (iOS showError()).
    public async void ShowError()
    {
        _error = true;
        Render();
        var anim = new DoubleAnimationUsingKeyFrames();
        var t = 0.0;
        foreach (var x in new[] { -10.0, 10, -10, 10, 0 })
        {
            t += 0.06;
            anim.KeyFrames.Add(new LinearDoubleKeyFrame { Value = x, KeyTime = TimeSpan.FromSeconds(t) });
        }
        Storyboard.SetTarget(anim, DotsShift);
        Storyboard.SetTargetProperty(anim, "X");
        var sb = new Storyboard();
        sb.Children.Add(anim);
        sb.Begin();
        await Task.Delay(500);
        _error = false;
        _pin = "";
        Render();
    }

    private void Render()
    {
        Brush primary = _error ? Palette.Red
            : new SolidColorBrush(ActualTheme == ElementTheme.Dark
                ? Windows.UI.Color.FromArgb(0xF0, 255, 255, 255)
                : Windows.UI.Color.FromArgb(0xE4, 0, 0, 0));
        for (var i = 0; i < _dots.Count; i++)
        {
            _dots[i].Stroke = primary;
            _dots[i].Fill = i < _pin.Length ? primary : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
    }
}
