using CortEX.Services;
using CortEX.Services.EHentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Views.EHentai;

/// List row (GalleryCardView): 80×110 cover | title, category + uploader link, stars + rating, date.
/// ShowChrome = card background (list / favourites); off for tag-search results.
public sealed partial class EhGalleryRow : UserControl
{
    private EhGallery? _gallery;
    private readonly EhStarBar _stars = new() { StarSize = 10 };

    public EhGalleryRow()
    {
        InitializeComponent();
        EhGalleryCellBehavior.Attach(this, () => _gallery, Card);
        StarsHost.Content = _stars;
        Loaded += (_, _) => { ReadHistoryStore.Changed += OnReadChanged; UpdateRead(); };
        Unloaded += (_, _) => ReadHistoryStore.Changed -= OnReadChanged;
    }

    public bool ShowChrome
    {
        set
        {
            Card.Background = value ? EhUi.CardBackground : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            Card.BorderThickness = new Thickness(value ? 1 : 0);
        }
    }

    public EhGallery? Gallery
    {
        get => _gallery;
        set
        {
            _gallery = value;
            if (value is null) return;
            Cover.SetCover(value.CoverURL);
            TitleText.Text = value.Title;
            PagesBadge.Visibility = value.PageCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            PagesText.Text = $"{value.PageCount}P";
            RainbowHost.Children.Clear();
            if (value.IsFullColor) RainbowHost.Children.Add(new EhRainbowCorner(28));
            if (CortEX.Views.Common.GalleryLanguageDetector.Detect(value.Tags, value.Title, untaggedIsJapanese: true) is { } lang)
                RainbowHost.Children.Add(new CortEX.Views.Common.LanguageCorner(lang, 28));
            CatHost.Content = EhUi.CategoryBadge(value.Cat, 10);
            UploaderLink.Content = value.Uploader ?? "";
            UploaderLink.Visibility = string.IsNullOrEmpty(value.Uploader) ? Visibility.Collapsed : Visibility.Visible;
            _stars.Rating = value.Rating;
            StarsHost.Visibility = RatingText.Visibility = value.Rating > 0 ? Visibility.Visible : Visibility.Collapsed;
            RatingText.Text = value.Rating.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            DateText.Text = value.PostedDate;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, value.Title);
            UpdateRead();
        }
    }

    protected override Microsoft.UI.Xaml.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        new EhInvokePeer(this, () => { if (_gallery is not null) EhNav.OpenDetail(_gallery); });

    private void OnReadChanged() => Shell.OnUi(UpdateRead);

    private void UpdateRead()
    {
        if (_gallery is null) return;
        var dim = ReadHistoryStore.GrayOutRead && ReadHistoryStore.IsRead(_gallery.ReadKey);
        TitleText.Foreground = dim ? EhUi.Secondary : EhUi.Primary;
    }

    private void UploaderLink_Click(object sender, RoutedEventArgs e)
    {
        if (_gallery?.Uploader is { Length: > 0 } u) EhNav.OpenSearch(EhSearchRequest.Uploader(u));
    }
}
