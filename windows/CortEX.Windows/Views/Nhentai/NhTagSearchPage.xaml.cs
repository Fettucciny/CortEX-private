using CortEX.Services.Common;
using CortEX.Services.Nhentai;
using CortEX.Services.Reader;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace CortEX.Views.Nhentai;

/// Results for a tag chip (`type:name-with-dashes`), date order, optional language filter.
public sealed partial class NhTagSearchPage : Page
{
    private NhTagSearch _search = new("tag", "");
    private readonly HashSet<string> _languages = [];
    private NhPagedList? _model;

    public NhTagSearchPage()
    {
        InitializeComponent();
        List.IsListLayout = true;
        List.PreviewRoute = LaunchRoute.NhDetailPreview;
        List.LoadingMessage = "Searching...";
        List.FooterFormatter = n => $"{n} total";
        List.EmptyStateProvider = () => ("", "No results", null);
        List.RefreshRequested += () => _ = _model?.LoadAsync();
        var acc = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F5 };
        acc.Invoked += (s, e) => { _ = _model?.LoadAsync(); e.Handled = true; };
        KeyboardAccelerators.Add(acc);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.NavigationMode == NavigationMode.Back && _model is not null && e.Parameter is NhTagSearch same && same == _search) return;
        if (e.Parameter is NhTagSearch s) _search = s;
        _languages.Clear();
        JapaneseBox.IsChecked = EnglishBox.IsChecked = ChineseBox.IsChecked = false;
        FilterIcon.Glyph = "";
        TitleText.Text = _search.DisplayTitle;
        _model = new NhPagedList { Fetcher = (page, ct) => NhentaiClient.SearchAsync(EffectiveQuery(), page, null, ct) };
        List.Model = _model;
        _ = _model.LoadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _model?.CancelEnrichment();
    }

    /// Language part: none -> nothing; japanese or 2+ selected -> exclude the unselected; one other -> language:x.
    private string LanguageQuery()
    {
        if (_languages.Count == 0) return "";
        string[] all = ["chinese", "english", "japanese"];
        if (_languages.Contains("japanese") || _languages.Count >= 2)
            return string.Join(" ", all.Where(l => !_languages.Contains(l)).Order().Select(l => $"-language:{l}"));
        return $"language:{_languages.First()}";
    }

    private string EffectiveQuery()
    {
        var parts = new List<string> { _search.Query };
        var lang = LanguageQuery();
        if (lang.Length > 0) parts.Add(lang);
        if (AIContentFilter.IsEnabled) parts.Add(AIContentFilter.NhentaiQueryToken);
        parts.AddRange(ExcludedTags.NhentaiQueryTokens());
        return string.Join(" ", parts);
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        _languages.Clear();
        if (JapaneseBox.IsChecked == true) _languages.Add("japanese");
        if (EnglishBox.IsChecked == true) _languages.Add("english");
        if (ChineseBox.IsChecked == true) _languages.Add("chinese");
        FilterIcon.Glyph = _languages.Count > 0 ? "" : "";
        FilterFlyout.Hide();
        _model?.Clear();
        _ = _model?.LoadAsync();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        JapaneseBox.IsChecked = EnglishBox.IsChecked = ChineseBox.IsChecked = false;
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = _model?.LoadAsync();
}
