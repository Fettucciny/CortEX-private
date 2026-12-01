using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CortEX.Services;
using CortEX.Services.AppShell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Prefs = CortEX.Services.Settings;

namespace CortEX.Views.Settings;

/// One character in the census ranking (rows are filled in code; see CharactersPage.ApplyRow).
public sealed class CharacterStat
{
    private readonly Func<string, int?> _ageOf;
    private ImageSource? _cover;

    internal CharacterStat(string name, int count, int rank, Func<string, int?> ageOf)
    {
        _ageOf = ageOf;
        Name = name;
        Count = count;
        RankText = $"{rank}.";
    }

    /// Re-applies the realized row (age / cover changed).
    internal Action? Changed;

    public string Name { get; }
    public int Count { get; }
    public string RankText { get; }
    public string CountText => $"x{Count}";
    public string? CoverUrl { get; set; }

    public ImageSource? Cover
    {
        get => _cover;
        set { _cover = value; Changed?.Invoke(); }
    }

    internal int? Age => _ageOf(Name);

    public void SearchAge() => _ = UpdateChecker.Open(
        "https://www.google.com/search?q=" + Uri.EscapeDataString($"{Name} Animecharacter Age"));

    public void RaiseAll() => Changed?.Invoke();
}

/// Favorite Character Management (spec section 14, iOS CharacterManagementTab + CharacterCensusView):
/// counts character tags across E-H and nhentai favourites. Favourites come from the site areas
/// through ShellHooks.CensusEhFavorites / CensusNhFavorites.
public sealed partial class CharactersPage : Page
{
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
        { "sensei", "teitoku", "gudao", "producer", "shikikan", "admiral", "master", "commander", "protagonist" };

    private readonly ObservableCollection<CharacterStat> _visible = [];
    private List<CharacterStat> _stats = [];
    private IReadOnlyList<CensusGallery> _eh = [];
    private IReadOnlyList<CensusGallery> _nh = [];
    private Dictionary<string, int> _ages;
    private bool _analyzing;
    private bool _loadedOnce;
    private int _ehWith, _nhWith;

    public CharactersPage()
    {
        InitializeComponent();
        _ages = Prefs.Get(Keys.CortexCharacterAges, new Dictionary<string, int>());
        List.ItemTemplate = SettingsUi.Template(RowXaml);
        List.ContainerContentChanging += OnContainerContentChanging;
        List.ItemsSource = _visible;
        ResetButton.Foreground = Palette.Red;
        CountText.Foreground = Palette.Cyan;
        AnalyzingRing.Foreground = Palette.Cyan;
        var f5 = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F5 };
        f5.Invoked += (s, e) => { e.Handled = true; _ = Analyze(); };
        KeyboardAccelerators.Add(f5);
        Loaded += (_, _) =>
        {
            Prefs.Changed += OnSetting;
            RenderHeader();
            if (!_loadedOnce && _stats.Count == 0) _ = Analyze();
        };
        Unloaded += (_, _) => Prefs.Changed -= OnSetting;
    }

    internal bool Unlocked => Prefs.GetBool(Keys.CortexProtocolUnlocked);

    internal int? AgeOf(string name) => _ages.TryGetValue(name, out var a) ? a : null;

    private void OnSetting(string key)
    {
        if (key != Keys.CortexProtocolUnlocked) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            foreach (var s in _stats) s.RaiseAll();
            RenderHeader();
        });
    }

    // ---- analysis ----

    private async Task Analyze()
    {
        if (_analyzing) return;
        _analyzing = true;
        _loadedOnce = true;
        RenderHeader();
        try
        {
            var ehHook = ShellHooks.CensusEhFavorites;
            var nhHook = ShellHooks.CensusNhFavorites;
            if (ehHook is not null)
            {
                try
                {
                    _eh = await ehHook(!Prefs.GetBool(Keys.CortexEhTagsFetched), CancellationToken.None);
                    Prefs.Set(Keys.CortexEhTagsFetched, true);
                }
                catch (Exception e) { LogManager.Shared.Log("App", $"census: E-H favorites failed: {e.Message}"); }
            }
            if (nhHook is not null)
            {
                try { _nh = await nhHook(CancellationToken.None); }
                catch (Exception e) { LogManager.Shared.Log("App", $"census: nhentai favorites failed: {e.Message}"); }
            }

            var counts = new Dictionary<string, int>();
            foreach (var g in _eh.Concat(_nh))
                foreach (var name in g.Characters.Distinct())
                    if (!Excluded.Contains(name)) counts[name] = counts.GetValueOrDefault(name) + 1;
            _ehWith = _eh.Count(g => g.Characters.Count > 0);
            _nhWith = _nh.Count(g => g.Characters.Count > 0);

            var rank = 0;
            _stats = counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new CharacterStat(kv.Key, kv.Value, ++rank, AgeOf)
                {
                    CoverUrl = _eh.FirstOrDefault(g => g.Characters.Any(c => c.Contains(kv.Key, StringComparison.OrdinalIgnoreCase)))?.CoverUrl
                               ?? _nh.FirstOrDefault(g => g.Characters.Any(c => c.Contains(kv.Key, StringComparison.OrdinalIgnoreCase)))?.CoverUrl,
                })
                .ToList();
            ApplyFilter();
            _ = LoadCovers(_stats);
        }
        finally
        {
            _analyzing = false;
            RenderHeader();
        }
    }

    private async Task LoadCovers(List<CharacterStat> stats)
    {
        foreach (var s in stats)
        {
            if (stats != _stats) return; // re-analysed
            if (s.CoverUrl is not { } url || s.Cover is not null) continue;
            var bytes = await Task.Run(() => ImageCache.Shared.Memory(url) ?? ImageCache.Shared.Disk(url));
            if (bytes is null) continue;
            try
            {
                var bmp = new BitmapImage { DecodePixelWidth = 64 };
                using var ms = new MemoryStream(bytes);
                await bmp.SetSourceAsync(ms.AsRandomAccessStream());
                s.Cover = bmp;
            }
            catch { }
        }
    }

    private void ApplyFilter()
    {
        var q = Search.Text?.Trim() ?? "";
        _visible.Clear();
        foreach (var s in _stats.Where(s => q.Length == 0 || s.Name.Contains(q, StringComparison.OrdinalIgnoreCase))) _visible.Add(s);
    }

    private void RenderHeader()
    {
        CountText.Text = _stats.Count.ToString(CultureInfo.InvariantCulture);
        var unlocked = Unlocked;
        AgePanel.Visibility = unlocked ? Visibility.Visible : Visibility.Collapsed;
        var entered = _stats.Select(s => AgeOf(s.Name)).Where(a => a is > 0).Select(a => a!.Value).ToList();
        if (entered.Count > 0)
        {
            AvgText.Text = entered.Average().ToString("F1", CultureInfo.InvariantCulture);
            AvgText.Foreground = Palette.Green;
            AvgLabel.Text = $"AVG AGE ({entered.Count}/{_stats.Count})";
        }
        else
        {
            AvgText.Text = "---";
            AvgText.Foreground = SettingsUi.Secondary;
            AvgLabel.Text = "AVG AGE";
        }
        AnalyzingPanel.Visibility = _analyzing ? Visibility.Visible : Visibility.Collapsed;
        TaggedText.Text = ShellHooks.CensusEhFavorites is null && ShellHooks.CensusNhFavorites is null
            ? "Favorites aren't available yet."
            : $"E-H: {_ehWith} char-tagged / nh: {_nhWith} char-tagged";

        var hasAges = _ages.Count > 0;
        ExportButton.Visibility = unlocked && hasAges ? Visibility.Visible : Visibility.Collapsed;
        ImportButton.Visibility = unlocked ? Visibility.Visible : Visibility.Collapsed;
        ResetButton.Visibility = unlocked && hasAges ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.IsEnabled = !_analyzing;
    }

    // ---- ages ----

    internal void SetAge(string name, int? age)
    {
        if (age is > 0) _ages[name] = age.Value;
        else _ages.Remove(name);
        SaveAges();
        _stats.FirstOrDefault(s => s.Name == name)?.RaiseAll();
        RenderHeader();
    }

    private void SaveAges() => Prefs.Set(Keys.CortexCharacterAges, new Dictionary<string, int>(_ages));

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickers.PickSave("cortex_character_ages", "JSON", ".json");
        if (path is null) return;
        var sorted = new SortedDictionary<string, int>(_ages, StringComparer.Ordinal);
        try
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(sorted, new JsonSerializerOptions
            {
                WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
        }
        catch (Exception ex) { await Dialogs.Alert("Export", ex.Message); }
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickers.PickOpen(".json");
        if (path is null) return;
        try
        {
            var incoming = JsonSerializer.Deserialize<Dictionary<string, int>>(await File.ReadAllTextAsync(path)) ?? [];
            foreach (var (k, v) in incoming) _ages[k] = v; // new values win
            SaveAges();
            foreach (var s in _stats) s.RaiseAll();
            RenderHeader();
        }
        catch (Exception ex) { await Dialogs.Alert("Import", ex.Message); }
    }

    private async void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (!await Dialogs.Confirm("Reset Age Data", $"Delete all registered age data ({_ages.Count} entries)?", "Delete All", destructive: true)) return;
        _ages.Clear();
        SaveAges();
        foreach (var s in _stats) s.RaiseAll();
        RenderHeader();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = Analyze();

    // ---- rows (built from a run-time template; x:Bind fails to compile in this project) ----

    private const string RowXaml =
        "<Grid ColumnSpacing='10' Padding='0,3'><Grid.ColumnDefinitions><ColumnDefinition Width='32'/><ColumnDefinition Width='32'/>" +
        "<ColumnDefinition Width='*'/><ColumnDefinition Width='Auto'/><ColumnDefinition Width='Auto'/></Grid.ColumnDefinitions>" +
        "<TextBlock FontSize='12' FontFamily='Cascadia Mono, Consolas' TextAlignment='Right' VerticalAlignment='Center' Foreground='{ThemeResource TextFillColorSecondaryBrush}'/>" +
        "<Border Grid.Column='1' Width='32' Height='45' CornerRadius='3' Background='{ThemeResource ControlAltFillColorSecondaryBrush}'><Image Stretch='UniformToFill'/></Border>" +
        "<HyperlinkButton Grid.Column='2' Padding='4,2' VerticalAlignment='Center'/>" +
        "<TextBlock Grid.Column='3' FontSize='12' FontFamily='Cascadia Mono, Consolas' VerticalAlignment='Center'/>" +
        "<StackPanel Grid.Column='4' Orientation='Horizontal' Spacing='6' VerticalAlignment='Center'>" +
        "<Button Padding='8,1' CornerRadius='4' BorderThickness='0' ToolTipService.ToolTip='Remove age'/>" +
        "<Button Width='28' Height='28' Padding='0' CornerRadius='14' BorderThickness='0' ToolTipService.ToolTip='Search age' AutomationProperties.Name='Search age'><FontIcon Glyph='&#xE721;' FontSize='12'/></Button>" +
        "<StackPanel Orientation='Horizontal' Spacing='4'><TextBox Width='70' PlaceholderText='Age' AutomationProperties.Name='Age'/>" +
        "<Button Padding='6,4' AutomationProperties.Name='Save age'><FontIcon Glyph='&#xE73E;' FontSize='12'/></Button></StackPanel>" +
        "</StackPanel></Grid>";

    private sealed class RowParts
    {
        public required TextBlock Rank, Count;
        public required Image Cover;
        public required HyperlinkButton Name;
        public required StackPanel AgeArea, Entry;
        public required Button Badge, Search, Submit;
        public required TextBox Input;
    }

    private readonly Dictionary<Grid, RowParts> _parts = [];

    private RowParts PartsOf(Grid g)
    {
        if (_parts.TryGetValue(g, out var p)) return p;
        var area = (StackPanel)g.Children[4];
        var entry = (StackPanel)area.Children[2];
        p = new RowParts
        {
            Rank = (TextBlock)g.Children[0], Cover = (Image)((Border)g.Children[1]).Child,
            Name = (HyperlinkButton)g.Children[2], Count = (TextBlock)g.Children[3], AgeArea = area,
            Badge = (Button)area.Children[0], Search = (Button)area.Children[1], Entry = entry,
            Input = (TextBox)entry.Children[0], Submit = (Button)entry.Children[1],
        };
        CharacterStat? Stat() => g.Tag as CharacterStat;
        p.Name.Click += (_, _) => { if (Stat() is { } s) ShowWorks(s.Name); };
        p.Badge.Click += (_, _) => { if (Stat() is { } s) SetAge(s.Name, null); };
        p.Search.Click += (_, _) => Stat()?.SearchAge();
        p.Input.TextChanged += (_, _) => p.Submit.IsEnabled = int.TryParse(p.Input.Text.Trim(), out _);
        p.Submit.Click += (_, _) =>
        {
            if (Stat() is { } s && int.TryParse(p.Input.Text.Trim(), out var a) && a > 0) SetAge(s.Name, a);
            p.Input.Text = "";
        };
        _parts[g] = p;
        return p;
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not Grid g) return;
        if (args.InRecycleQueue)
        {
            if (g.Tag is CharacterStat old) old.Changed = null;
            g.Tag = null;
            return;
        }
        if (args.Item is not CharacterStat s) return;
        if (g.Tag is CharacterStat prev && prev != s) prev.Changed = null;
        g.Tag = s;
        s.Changed = () => { if (g.Tag == s) ApplyRow(g, s); };
        ApplyRow(g, s);
        args.Handled = true;
    }

    private void ApplyRow(Grid g, CharacterStat s)
    {
        var p = PartsOf(g);
        p.Rank.Text = s.RankText;
        p.Cover.Source = s.Cover;
        p.Name.Content = s.Name;
        p.Count.Text = s.CountText;
        p.Count.Foreground = Palette.Cyan;
        p.AgeArea.Visibility = Unlocked ? Visibility.Visible : Visibility.Collapsed;
        var age = s.Age;
        p.Badge.Visibility = age is > 0 ? Visibility.Visible : Visibility.Collapsed;
        p.Badge.Content = age?.ToString(CultureInfo.InvariantCulture) ?? "";
        p.Badge.Foreground = Palette.Green;
        p.Badge.Background = Palette.WithAlpha(Palette.GreenColor, 0.2);
        p.Search.Background = Palette.WithAlpha(Palette.CyanColor, 0.18);
        ((FontIcon)p.Search.Content).Foreground = Palette.Cyan;
        ((FontIcon)p.Submit.Content).Foreground = Palette.Green;
        p.Entry.Visibility = age is > 0 ? Visibility.Collapsed : Visibility.Visible;
        p.Submit.IsEnabled = int.TryParse(p.Input.Text.Trim(), out _);
    }

    private void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => ApplyFilter();

    // ---- works sheet ----

    internal async void ShowWorks(string name)
    {
        var eh = _eh.Where(g => g.Characters.Any(c => c.Contains(name, StringComparison.OrdinalIgnoreCase))).ToList();
        var nh = _nh.Where(g => g.Characters.Any(c => c.Contains(name, StringComparison.OrdinalIgnoreCase))).ToList();
        var panel = new StackPanel { Spacing = 6, MinWidth = 380 };
        ContentDialog? dialog = null;
        void Section(string title, List<CensusGallery> items, string idLabel)
        {
            if (items.Count == 0) return;
            panel.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 2) });
            foreach (var g in items) panel.Children.Add(WorkRow(g, idLabel, () => { dialog?.Hide(); g.Open?.Invoke(); }));
        }
        Section($"E-Hentai ({eh.Count})", eh, "GID");
        Section($"nhentai ({nh.Count})", nh, "ID");
        if (eh.Count == 0 && nh.Count == 0)
            panel.Children.Add(new TextBlock { Text = "Gallery not found", Foreground = SettingsUi.Secondary });
        dialog = new ContentDialog
        {
            Title = name, CloseButtonText = "Close",
            Content = new ScrollViewer { Content = panel, MaxHeight = 520 },
        };
        await Dialogs.Show(dialog);
    }

    private static Button WorkRow(CensusGallery g, string idLabel, Action open)
    {
        var image = new Image { Stretch = Stretch.UniformToFill };
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(45) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new Border { Width = 45, Height = 64, CornerRadius = new CornerRadius(4), Child = image,
            Background = SettingsUi.Res("ControlAltFillColorSecondaryBrush") });
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        texts.Children.Add(new TextBlock { Text = g.Title, MaxLines = 2, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis });
        texts.Children.Add(new TextBlock { Text = $"{idLabel}: {g.Id}", FontSize = 11, Foreground = SettingsUi.Secondary });
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        if (g.CoverUrl is { } url) _ = LoadInto(image, url);
        var b = new Button
        {
            Content = grid, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), Padding = new Thickness(4),
            IsEnabled = g.Open is not null,
        };
        b.Click += (_, _) => open();
        return b;
    }

    private static async Task LoadInto(Image image, string url)
    {
        var bytes = await Task.Run(() => ImageCache.Shared.Memory(url) ?? ImageCache.Shared.Disk(url));
        if (bytes is null) return;
        try
        {
            var bmp = new BitmapImage { DecodePixelWidth = 90 };
            using var ms = new MemoryStream(bytes);
            await bmp.SetSourceAsync(ms.AsRandomAccessStream());
            image.Source = bmp;
        }
        catch { }
    }
}
