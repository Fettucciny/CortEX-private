using CortEX.Services;
using CortEX.Services.EHentai;
using AppSettings = CortEX.Services.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Views.EHentai;

/// E-H advanced search (AdvancedSearchView, E-H mode). After ShowAsync, check `Applied`.
public sealed partial class EhAdvancedSearchDialog : ContentDialog
{
    private readonly EhHost _host;
    private readonly HashSet<EhCategory> _cats = [];
    private readonly HashSet<string> _langs = [];
    private int _minRating;
    private readonly Dictionary<EhCategory, Border> _catChips = [];
    private readonly Dictionary<string, CheckBox> _langBoxes = [];

    public bool Applied { get; private set; }
    public string Text { get; private set; } = "";
    public int? CategoryFilter { get; private set; }
    public string? BaseQuery { get; private set; }
    public int? MinRating { get; private set; }
    public IReadOnlyCollection<string> Languages => _langs;

    /// lastLanguages: languages of the last applied search (kept by the browse view).
    public EhAdvancedSearchDialog(EhHost host, IEnumerable<string> lastLanguages)
    {
        InitializeComponent();
        _host = host;
        KeywordBox.PlaceholderText = host == EhHost.ExHentai ? "Search ExHentai" : "Search E-Hentai";
        foreach (var l in lastLanguages) _langs.Add(l);

        for (var i = 1; i <= 5; i++)
        {
            var star = i;
            var b = new Button { Padding = new Thickness(2), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), Tag = i };
            ToolTipService.SetToolTip(b, $"★{i}");
            b.Click += (_, _) => { _minRating = _minRating == star ? 0 : star; UpdateStars(); };
            StarsPanel.Children.Add(b);
        }
        UpdateStars();

        AiToggle.IsOn = CortEX.Services.Common.AIContentFilter.IsEnabled;
        AiToggle.Toggled += (_, _) => AppSettings.Set(Keys.ExcludeAIGenerated, AiToggle.IsOn);

        foreach (var c in EhCategory.All)
        {
            var cat = c;
            var chip = new Border
            {
                Width = 118, Padding = new Thickness(12, 8, 12, 8), CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1),
                Child = new TextBlock { Text = c.Raw.ToUpperInvariant(), FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis },
            };
            chip.Tapped += (_, _) => { if (!_cats.Remove(cat)) _cats.Add(cat); UpdateCats(); };
            _catChips[c] = chip;
            CategoryPanel.Children.Add(chip);
        }
        UpdateCats();

        foreach (var (code, label) in EhLanguages.All)
        {
            var cb = new CheckBox { Content = label, MinWidth = 120, IsChecked = _langs.Contains(code) };
            var lc = code;
            cb.Checked += (_, _) => { _langs.Add(lc); UpdateLangs(); };
            cb.Unchecked += (_, _) => { _langs.Remove(lc); UpdateLangs(); };
            _langBoxes[code] = cb;
            LanguagePanel.Children.Add(cb);
        }
        UpdateLangs();
        BuildHistory();
        Opened += (_, _) => KeywordBox.Focus(FocusState.Programmatic);
    }

    private void UpdateStars()
    {
        foreach (var b in StarsPanel.Children.OfType<Button>())
        {
            var i = (int)b.Tag;
            b.Content = new FontIcon { Glyph = i <= _minRating ? "" : "", FontSize = 22, Foreground = EhUi.Brush(EhUi.Yellow) };
        }
        RatingCaption.Text = _minRating >= 2 ? $"★{_minRating} and up only" : "Any";
    }

    private void UpdateCats()
    {
        foreach (var (c, chip) in _catChips)
        {
            var on = _cats.Contains(c);
            chip.Background = on ? EhUi.Brush(c.Color) : EhUi.Brush(Microsoft.UI.Colors.Gray, 0.18);
            chip.BorderBrush = on ? EhUi.Brush(c.Color) : EhUi.Brush(Microsoft.UI.Colors.Gray, 0.3);
            ((TextBlock)chip.Child).Foreground = on ? new SolidColorBrush(Microsoft.UI.Colors.White) : EhUi.Primary;
        }
    }

    private void UpdateLangs() => ClearLangsButton.Visibility = _langs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private void SelectAllCats_Click(object sender, RoutedEventArgs e) { foreach (var c in EhCategory.All) _cats.Add(c); UpdateCats(); }
    private void ClearCats_Click(object sender, RoutedEventArgs e) { _cats.Clear(); UpdateCats(); }

    private void ClearLangs_Click(object sender, RoutedEventArgs e)
    {
        foreach (var cb in _langBoxes.Values) cb.IsChecked = false;
        _langs.Clear();
        UpdateLangs();
    }

    private void BuildHistory()
    {
        HistoryPanel.Children.Clear();
        var entries = EhSearchHistory.Entries(_host.HistoryKey());
        HistorySection.Visibility = entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var e in entries)
        {
            var entry = e;
            var sp = new StackPanel { Spacing = 1 };
            sp.Children.Add(new TextBlock { Text = e.DisplayLabel, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
            sp.Children.Add(new TextBlock { Text = EhSearchHistory.Relative(e.SavedAtUtc), FontSize = 11, Foreground = EhUi.Secondary });
            var b = new Button
            {
                Content = sp, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), Padding = new Thickness(8, 4, 8, 4),
            };
            b.Click += (_, _) => ApplyHistory(entry);
            HistoryPanel.Children.Add(b);
        }
    }

    private void ApplyHistory(EhSearchHistoryEntry e)
    {
        LogManager.Shared.Log("AdvSearch", $"applyHistory tap: '{e.DisplayLabel}' host={e.HostKey}");
        KeywordBox.Text = e.Text;
        _cats.Clear();
        foreach (var c in EhCategory.All.Where(c => e.Categories.Contains(c.Raw))) _cats.Add(c);
        _langs.Clear();
        foreach (var l in e.Languages) _langs.Add(l);
        Apply();
        Hide();
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        EhSearchHistory.Clear(_host.HistoryKey());
        BuildHistory();
    }

    private void KeywordBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        Apply();
        Hide();
    }

    private void Dialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args) => Apply();

    private void Apply()
    {
        var text = KeywordBox.Text.Trim();
        EhSearchHistory.Record(_host.HistoryKey(), text,
            _cats.Select(c => c.Raw).OrderBy(s => s, StringComparer.Ordinal).ToList(),
            _langs.OrderBy(s => s, StringComparer.Ordinal).ToList());
        Text = text;
        CategoryFilter = _cats.Count == 0 || _cats.Count == EhCategory.All.Count ? null : EhCategory.ExcludeAllExcept(_cats);
        BaseQuery = EhLanguages.BaseQuery(_langs);
        MinRating = _minRating >= 2 ? _minRating : null;
        Applied = true;
    }
}
