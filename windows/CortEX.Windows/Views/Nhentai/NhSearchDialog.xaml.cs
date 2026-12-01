using CortEX.Services;
using CortEX.Services.Nhentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace CortEX.Views.Nhentai;

/// The nhentai search form (iOS NhentaiSearchView) as a dialog. Result: Form + Sort, or a history entry.
public sealed partial class NhSearchDialog : ContentDialog
{
    public NhSearchForm Form { get; private set; }
    public NhSortMode Sort { get; private set; }
    /// Set when a history row was chosen (the caller applies it as keywords-only).
    public string? HistoryQuery { get; private set; }
    public bool Applied { get; private set; }

    private bool _loading = true;

    public NhSearchDialog(NhSearchForm form, NhSortMode sort)
    {
        InitializeComponent();
        Form = form.Clone();
        Sort = sort;
        foreach (var m in NhSortModeExt.All) SortBox.Items.Add(m.Label());
        SortBox.SelectedIndex = Array.IndexOf(NhSortModeExt.All, sort);
        foreach (var (label, _) in NhSearchForm.Languages) LanguageBox.Items.Add(label);
        foreach (var (label, _) in NhSearchForm.Categories) CategoryBox.Items.Add(label);
        KeywordsBox.Text = Form.Keywords;
        IncludeBox.Text = Form.IncludeTags;
        ExcludeBox.Text = Form.ExcludeTags;
        ArtistBox.Text = Form.Artists;
        GroupBox.Text = Form.Groups;
        ParodyBox.Text = Form.Parodies;
        CharacterBox.Text = Form.Characters;
        MinPagesBox.Text = Form.MinPages;
        MaxPagesBox.Text = Form.MaxPages;
        LanguageBox.SelectedIndex = Math.Max(0, Array.FindIndex(NhSearchForm.Languages, l => l.Value == Form.Language));
        CategoryBox.SelectedIndex = Math.Max(0, Array.FindIndex(NhSearchForm.Categories, c => c.Value == Form.Category));
        AiToggle.IsOn = Services.Settings.GetBool(Keys.ExcludeAIGenerated);
        AiToggle.Toggled += (_, _) => Services.Settings.Set(Keys.ExcludeAIGenerated, AiToggle.IsOn);
        PrimaryButtonClick += (_, _) => Apply();
        Opened += (_, _) => KeywordsBox.Focus(FocusState.Programmatic);
        _loading = false;
        LoadHistory();
        UpdateQuery();
    }

    private void ReadForm()
    {
        Form.Keywords = KeywordsBox.Text;
        Form.IncludeTags = IncludeBox.Text;
        Form.ExcludeTags = ExcludeBox.Text;
        Form.Artists = ArtistBox.Text;
        Form.Groups = GroupBox.Text;
        Form.Parodies = ParodyBox.Text;
        Form.Characters = CharacterBox.Text;
        Form.MinPages = MinPagesBox.Text;
        Form.MaxPages = MaxPagesBox.Text;
        Form.Language = NhSearchForm.Languages[Math.Max(0, LanguageBox.SelectedIndex)].Value;
        Form.Category = NhSearchForm.Categories[Math.Max(0, CategoryBox.SelectedIndex)].Value;
        Sort = NhSortModeExt.All[Math.Max(0, SortBox.SelectedIndex)];
    }

    private void UpdateQuery()
    {
        if (_loading) return;
        ReadForm();
        var q = Form.Query;
        QueryText.Text = q;
        QuerySection.Visibility = q.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadHistory()
    {
        var entries = NhSearchHistory.Entries();
        HistorySection.Visibility = entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryList.Items.Clear();
        foreach (var e in entries)
        {
            var row = new Grid { ColumnSpacing = 8, Tag = e };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = e.DisplayLabel, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
            var time = new TextBlock
            {
                Text = e.RelativeTime, VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            };
            Grid.SetColumn(time, 1);
            row.Children.Add(time);
            HistoryList.Items.Add(row);
        }
    }

    private void Apply()
    {
        ReadForm();
        NhSearchHistory.Record(Form.Query);
        Applied = true;
    }

    private void Field_Changed(object sender, TextChangedEventArgs e) => UpdateQuery();
    private void Combo_Changed(object sender, SelectionChangedEventArgs e) => UpdateQuery();

    private void Field_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        Apply();
        Hide();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _loading = true;
        foreach (var box in new[] { KeywordsBox, IncludeBox, ExcludeBox, ArtistBox, GroupBox, ParodyBox, CharacterBox, MinPagesBox, MaxPagesBox })
            box.Text = "";
        LanguageBox.SelectedIndex = 0;
        CategoryBox.SelectedIndex = 0;
        _loading = false;
        UpdateQuery();
    }

    private void HistoryList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not Grid { Tag: SearchHistoryEntry entry }) return;
        ReadForm();
        var q = NhSearchHistory.QueryFor(entry);
        NhSearchHistory.Record(q);
        HistoryQuery = q;
        Form = new NhSearchForm { Keywords = q };
        Applied = true;
        Hide();
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        NhSearchHistory.Clear();
        LoadHistory();
    }
}
