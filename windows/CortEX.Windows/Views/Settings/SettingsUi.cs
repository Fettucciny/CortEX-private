using CortEX.Services.AppShell;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Views.Settings;

/// Small builders for settings-style cards and rows (SettingsCard look without the toolkit).
internal static class SettingsUi
{
    public static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    public static Brush Res(string key) => (Brush)Application.Current.Resources[key];
    public static Brush Secondary => Res("TextFillColorSecondaryBrush");

    /// Section header above a card; optional glyph and colour (e.g. "ECO MODE" in green).
    public static FrameworkElement Header(string text, string? glyph = null, Brush? color = null)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(4, 22, 0, 6) };
        if (glyph is not null) p.Children.Add(Icon(glyph, 14, color));
        var t = new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 14 };
        if (color is not null) t.Foreground = color;
        AutomationProperties.SetHeadingLevel(t, AutomationHeadingLevel.Level2);
        p.Children.Add(t);
        return p;
    }

    /// A card holding rows, with thin dividers between them.
    public static Border Card(IEnumerable<UIElement?> rows)
    {
        var stack = new StackPanel();
        var first = true;
        foreach (var r in rows)
        {
            if (r is null) continue;
            if (!first) stack.Children.Add(new Border { Height = 1, Background = Res("DividerStrokeColorDefaultBrush") });
            first = false;
            stack.Children.Add(r);
        }
        return new Border
        {
            Child = stack,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = Res("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = Res("CardStrokeColorDefaultBrush"),
        };
    }

    public static Border Card(params UIElement?[] rows) => Card((IEnumerable<UIElement?>)rows);

    /// header (+ description) on the left, a control on the right.
    public static Grid Row(string header, UIElement? trailing = null, string? description = null,
                           string? glyph = null, Brush? glyphColor = null, Brush? headerColor = null)
    {
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        var h = new TextBlock { Text = header, TextWrapping = TextWrapping.Wrap };
        if (headerColor is not null) h.Foreground = headerColor;
        texts.Children.Add(h);
        if (description is not null) texts.Children.Add(Caption(description));
        return Row(texts, trailing, glyph, glyphColor);
    }

    public static Grid Row(UIElement left, UIElement? trailing, string? glyph = null, Brush? glyphColor = null)
    {
        var g = new Grid { Padding = new Thickness(16, 10, 16, 10), MinHeight = 52, ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (glyph is not null)
        {
            var icon = Icon(glyph, 16, glyphColor);
            icon.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(icon);
        }
        Grid.SetColumn((FrameworkElement)left, 1);
        g.Children.Add(left);
        if (trailing is FrameworkElement t)
        {
            t.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(t, 2);
            g.Children.Add(t);
        }
        return g;
    }

    /// Free content inside a row's padding.
    public static Border Pad(UIElement content, double vertical = 10) =>
        new() { Child = content, Padding = new Thickness(16, vertical, 16, vertical) };

    public static TextBlock Caption(string text, Brush? color = null, bool bold = false, double size = 12)
    {
        var t = new TextBlock
        {
            Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
            Foreground = color ?? Secondary,
        };
        if (bold) t.FontWeight = FontWeights.Bold;
        return t;
    }

    public static Border CaptionRow(string text, Brush? color = null, bool bold = false) => Pad(Caption(text, color, bold), 8);

    /// A label row with an icon in front (e.g. green check + "PIN set").
    public static Grid StatusRow(string glyph, Brush color, string text, Brush? textColor = null, bool bold = false, double size = 14)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (textColor is not null) t.Foreground = textColor;
        if (bold) t.FontWeight = FontWeights.Bold;
        return Row(t, null, glyph, color);
    }

    public static ToggleSwitch Toggle(bool value, Action<bool> changed, string? name = null)
    {
        // plain left-to-right switch: the mirrored (RightToLeft) version used to put "On"/"Off" on the
        // left flickered while on
        var t = new ToggleSwitch { IsOn = value, MinWidth = 0, OnContent = "On", OffContent = "Off" };
        if (name is not null) AutomationProperties.SetName(t, name);
        t.Toggled += (_, _) => changed(t.IsOn);
        return t;
    }

    public static ComboBox Combo<T>(IReadOnlyList<(string label, T value)> items, T current, Action<T> changed, string? name = null,
                                    double minWidth = 200)
    {
        var c = new ComboBox { MinWidth = minWidth };
        foreach (var (label, _) in items) c.Items.Add(label);
        var idx = -1;
        for (var i = 0; i < items.Count; i++) if (EqualityComparer<T>.Default.Equals(items[i].value, current)) idx = i;
        c.SelectedIndex = idx;
        if (name is not null) AutomationProperties.SetName(c, name);
        var last = current;
        c.SelectionChanged += (_, _) =>
        {
            if (c.SelectedIndex < 0) return;
            var v = items[c.SelectedIndex].value;
            if (EqualityComparer<T>.Default.Equals(v, last)) return;
            last = v;
            changed(v);
        };
        return c;
    }

    /// iOS segmented picker → horizontal radio buttons.
    public static RadioButtons Segmented<T>(IReadOnlyList<(string label, T value)> items, T current, Action<T> changed, string? name = null)
    {
        var r = new RadioButtons { MaxColumns = items.Count };
        foreach (var (label, _) in items) r.Items.Add(label);
        for (var i = 0; i < items.Count; i++) if (EqualityComparer<T>.Default.Equals(items[i].value, current)) r.SelectedIndex = i;
        if (name is not null) AutomationProperties.SetName(r, name);
        // RadioButtons raises SelectionChanged for the initial selection once it's loaded; only real
        // changes count (handlers that rebuild their section would otherwise loop and flicker)
        var last = current;
        r.SelectionChanged += (_, _) =>
        {
            if (r.SelectedIndex < 0) return;
            var v = items[r.SelectedIndex].value;
            if (EqualityComparer<T>.Default.Equals(v, last)) return;
            last = v;
            changed(v);
        };
        return r;
    }

    public static Button Btn(string text, Action click, Brush? color = null, string? glyph = null, bool accent = false)
    {
        object content = text;
        if (glyph is not null)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            sp.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14 });
            sp.Children.Add(new TextBlock { Text = text });
            content = sp;
        }
        var b = new Button { Content = content };
        if (color is not null) b.Foreground = color;
        if (accent && Application.Current.Resources.TryGetValue("AccentButtonStyle", out var s)) b.Style = (Style)s;
        AutomationProperties.SetName(b, text);
        b.Click += (_, _) => click();
        return b;
    }

    /// A full-width tappable row that acts as a button (text on the left, optional trailing glyph).
    public static Button ButtonRow(string text, Action click, Brush? color = null, string? glyph = null, Brush? glyphColor = null,
                                   string? trailingGlyph = null, string? description = null)
    {
        if (description is not null)
        {
            var b2 = ButtonRow(text, click, color, glyph, glyphColor, trailingGlyph);
            var g2 = (Grid)b2.Content;
            var label = (TextBlock)g2.Children.First(c => c is TextBlock);
            g2.Children.Remove(label);
            var sp = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(label);
            sp.Children.Add(Caption(description));
            Grid.SetColumn(sp, 1);
            g2.Children.Add(sp);
            return b2;
        }
        var g = new Grid { ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (glyph is not null)
        {
            g.Children.Add(Icon(glyph, 16, glyphColor));
        }
        var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        if (color is not null) t.Foreground = color;
        Grid.SetColumn(t, 1);
        g.Children.Add(t);
        if (trailingGlyph is not null)
        {
            var tr = new FontIcon { Glyph = trailingGlyph, FontSize = 12, Foreground = Secondary };
            Grid.SetColumn(tr, 2);
            g.Children.Add(tr);
        }
        var b = new Button
        {
            Content = g, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(16, 14, 16, 14), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(0),
        };
        AutomationProperties.SetName(b, text);
        b.Click += (_, _) => click();
        return b;
    }

    public static TextBox Field(string text, string placeholder, Action<string> changed, string? name = null, double width = 320)
    {
        var t = new TextBox { Text = text, PlaceholderText = placeholder, Width = width, IsSpellCheckEnabled = false };
        AutomationProperties.SetName(t, name ?? placeholder);
        t.TextChanged += (_, _) => changed(t.Text);
        return t;
    }

    /// Segoe Fluent glyph, or a colour emoji (surrogate pair) such as the ECO leaf.
    public static FontIcon Icon(string glyph, double size, Brush? color = null)
    {
        var i = new FontIcon { Glyph = glyph, FontSize = size };
        if (glyph.Length > 0 && char.IsSurrogate(glyph[0])) i.FontFamily = new FontFamily("Segoe UI Emoji");
        if (color is not null) i.Foreground = color;
        return i;
    }

    /// A DataTemplate parsed at run time (no bindings; fill it in ContainerContentChanging).
    public static DataTemplate Template(string innerXaml) =>
        (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>" + innerXaml + "</DataTemplate>");

    public static string Mb(long bytes) => $"{bytes / 1048576}MB";
}
