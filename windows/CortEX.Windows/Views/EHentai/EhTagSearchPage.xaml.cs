using CortEX.Services;
using CortEX.Services.EHentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace CortEX.Views.EHentai;

/// Tag / uploader search results (TagSearchResultView). Parameter: EhSearchRequest.
public sealed partial class EhTagSearchPage : Page
{
    /// Results survive back navigation (pages aren't cached): one state per request, last few kept.
    private sealed class State
    {
        public EhGalleryListModel Model { get; } = new();
        public double Offset;
        public int MinRating;
        public HashSet<string> Languages { get; } = [];
    }

    private static readonly List<(EhSearchRequest Req, State State)> States = [];

    private EhSearchRequest? _req;
    private State _state = new();
    private readonly UniformGridLayout _layout = new() { MinColumnSpacing = 10, MinRowSpacing = 2, ItemsStretch = UniformGridLayoutItemsStretch.None };
    private readonly EhElementFactory _factory = new(() => new EhGalleryRow { ShowChrome = false }, (el, d) => ((EhGalleryRow)el).Gallery = (EhGallery)d);

    public EhTagSearchPage()
    {
        InitializeComponent();
        Repeater.Layout = _layout;
        Repeater.ItemTemplate = _factory;
        var f5 = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F5 };
        f5.Invoked += (s, e) => { e.Handled = true; _ = _state.Model.RefreshAsync(); };
        KeyboardAccelerators.Add(f5);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not EhSearchRequest req) return;
        _req = req;
        HeaderTitle.Text = req.Title;
        var existing = States.FindIndex(s => s.Req == req);
        if (existing >= 0 && e.NavigationMode == NavigationMode.Back) _state = States[existing].State;
        else
        {
            if (existing >= 0) States.RemoveAt(existing);
            _state = new State();
            States.Add((req, _state));
            while (States.Count > 8) States.RemoveAt(0);
        }
        Repeater.ItemsSource = _state.Model.Galleries;
        _state.Model.StateChanged += UpdateState;
        UpdateFilterIcon();
        if (_state.Model.Galleries.Count == 0)
        {
            _state.Model.Host = EhCredentials.CurrentHost;
            _state.Model.SearchText = req.Query;
            _state.Model.UseFavoritesPlaceholder = false;
            _ = _state.Model.RefreshAsync();
        }
        else
        {
            UpdateState();
            var offset = _state.Offset;
            Scroller.Loaded += (_, _) => Scroller.ChangeView(null, offset, null, true);
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _state.Offset = Scroller.VerticalOffset;
        _state.Model.StateChanged -= UpdateState;
    }

    private void Scroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var (_, w) = EhNav.GridColumns(e.NewSize.Width - 28, 420, 10, 1);
        _factory.SetCellSize(Repeater, _layout, w, 132);
    }

    private void UpdateState()
    {
        var m = _state.Model;
        var count = m.Galleries.Count;
        LoadingOverlay.Visibility = m.IsLoading && count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MoreRing.Visibility = m.HasMore && count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MoreRing.IsActive = m.HasMore;
        FooterText.Visibility = !m.HasMore && count > 0 && !m.IsLoading && !m.IsShowingPlaceholder ? Visibility.Visible : Visibility.Collapsed;
        FooterText.Text = $"Found {count}";
        InlineError.Visibility = m.ErrorMessage is not null && count > 0 ? Visibility.Visible : Visibility.Collapsed;
        InlineError.Text = m.ErrorMessage ?? "";
        EmptyHost.Children.Clear();
        if (!m.IsLoading && count == 0) EmptyHost.Children.Add(EhUi.EmptyState("", "No results", m.ErrorMessage));
        if (!m.IsLoading) DispatcherQueue.TryEnqueue(CheckLoadMore);
    }

    private void Scroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => CheckLoadMore();

    private void CheckLoadMore()
    {
        var m = _state.Model;
        if (!m.HasMore || m.IsLoading || m.Galleries.Count == 0) return;
        if (Scroller.VerticalOffset >= Scroller.ScrollableHeight - Scroller.ViewportHeight * 1.5) _ = m.LoadNextPageAsync();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = _state.Model.RefreshAsync();

    private async void Refresher_RefreshRequested(RefreshContainer sender, RefreshRequestedEventArgs args)
    {
        using var d = args.GetDeferral();
        await _state.Model.RefreshAsync();
    }

    private void UpdateFilterIcon() =>
        FilterIcon.Glyph = _state.MinRating >= 2 || _state.Languages.Count > 0 ? "" : "";

    // MARK: filter sheet

    private async void Filter_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        var rating = _state.MinRating;
        var langs = new HashSet<string>(_state.Languages);

        var panel = new StackPanel { Spacing = 8, MinWidth = 320 };
        panel.Children.Add(new TextBlock { Text = "Minimum rating", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        var stars = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        var caption = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), Foreground = EhUi.Secondary };
        void Paint()
        {
            for (var i = 0; i < 5; i++)
                ((Button)stars.Children[i]).Content = new FontIcon { Glyph = i + 1 <= rating ? "" : "", FontSize = 22, Foreground = EhUi.Brush(EhUi.Yellow) };
            caption.Text = rating >= 2 ? $"★{rating} and up only" : "Any";
        }
        for (var i = 1; i <= 5; i++)
        {
            var s = i;
            var b = new Button { Padding = new Thickness(2), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
            b.Click += (_, _) => { rating = rating == s ? 0 : s; Paint(); };
            stars.Children.Add(b);
        }
        var starRow = new StackPanel { Orientation = Orientation.Horizontal };
        starRow.Children.Add(stars);
        starRow.Children.Add(caption);
        panel.Children.Add(starRow);
        Paint();

        panel.Children.Add(new TextBlock { Text = "Languages to show", Margin = new Thickness(0, 8, 0, 0), Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        var wrap = new EhWrapPanel { HorizontalSpacing = 4, VerticalSpacing = 0 };
        foreach (var (code, label) in EhLanguages.All)
        {
            var c = code;
            var cb = new CheckBox { Content = label, MinWidth = 120, IsChecked = langs.Contains(code) };
            cb.Checked += (_, _) => langs.Add(c);
            cb.Unchecked += (_, _) => langs.Remove(c);
            wrap.Children.Add(cb);
        }
        panel.Children.Add(wrap);
        panel.Children.Add(new TextBlock
        {
            Text = "Show only the selected languages (none selected = all languages). E-H's minimum is ★2.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = EhUi.Secondary,
        });

        var dlg = new ContentDialog
        {
            Title = "Filter", Content = new ScrollViewer { Content = panel, MaxHeight = 520 }, PrimaryButtonText = "Apply", CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = XamlRoot,
        };
        ContentDialogResult res;
        try { res = await dlg.ShowAsync(); } catch { return; }
        if (res != ContentDialogResult.Primary) return;
        _state.MinRating = rating;
        _state.Languages.Clear();
        foreach (var l in langs) _state.Languages.Add(l);
        _state.Model.MinRating = rating >= 2 ? rating : null;
        _state.Model.BaseQuery = EhLanguages.BaseQuery(_state.Languages);
        UpdateFilterIcon();
        _state.Model.Clear();
        _ = _state.Model.RefreshAsync();
    }
}
