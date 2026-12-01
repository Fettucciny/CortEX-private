using CortEX.Services;
using CortEX.Services.EHentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace CortEX.Views.EHentai;

/// Grid card (GalleryGridCellView): 2:3 cover, pages badge, full-colour corner, 2-line title,
/// category badge + stars. Click → detail, right-click / press-and-hold → page preview.
public sealed partial class EhGalleryGridCell : UserControl
{
    private EhGallery? _gallery;
    private readonly EhStarBar _stars = new() { StarSize = 8 };

    public EhGalleryGridCell()
    {
        InitializeComponent();
        EhGalleryCellBehavior.Attach(this, () => _gallery, Card);
        Loaded += (_, _) => { ReadHistoryStore.Changed += OnReadChanged; UpdateRead(); };
        Unloaded += (_, _) => ReadHistoryStore.Changed -= OnReadChanged;
    }

    public EhGallery? Gallery
    {
        get => _gallery;
        set
        {
            _gallery = value;
            if (value is null) return;
            Cover.DecodeHeight = 330;
            Cover.SetCover(value.CoverURL);
            TitleText.Text = value.Title;
            PagesBadge.Visibility = value.PageCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            PagesText.Text = $"{value.PageCount}P";
            RainbowHost.Children.Clear();
            if (value.IsFullColor) RainbowHost.Children.Add(new EhRainbowCorner(34));
            if (CortEX.Views.Common.GalleryLanguageDetector.Detect(value.Tags, value.Title, untaggedIsJapanese: true) is { } lang)
                RainbowHost.Children.Add(new CortEX.Views.Common.LanguageCorner(lang, 34));
            MetaRow.Children.Clear();
            MetaRow.Children.Add(EhUi.CategoryBadge(value.Cat, 9, shortName: true));
            if (value.Rating > 0) { _stars.Rating = value.Rating; MetaRow.Children.Add(_stars); }
            UpdateRead();
            AutomationProperties_SetName(value.Title);
        }
    }

    protected override Microsoft.UI.Xaml.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        new EhInvokePeer(this, () => { if (_gallery is not null) EhNav.OpenDetail(_gallery); });

    private void AutomationProperties_SetName(string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, name);

    private void OnReadChanged() => Shell.OnUi(UpdateRead);

    private void UpdateRead()
    {
        if (_gallery is null) return;
        var dim = ReadHistoryStore.GrayOutRead && ReadHistoryStore.IsRead(_gallery.ReadKey);
        TitleText.Foreground = dim ? EhUi.Secondary : EhUi.Primary;
    }
}

/// Shared click / context behaviour of gallery cards and rows.
public static class EhGalleryCellBehavior
{
    public static void Attach(Control cell, Func<EhGallery?> gallery, Panel hoverTarget)
    {
        cell.Tapped += (_, e) =>
        {
            if (gallery() is { } g) { e.Handled = true; EhNav.OpenDetail(g); }
        };
        cell.KeyDown += (_, e) =>
        {
            if (e.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space && gallery() is { } g)
            { e.Handled = true; EhNav.OpenDetail(g); }
        };
        cell.RightTapped += (_, e) =>
        {
            if (gallery() is { } g) { e.Handled = true; EhNav.ShowPreview(cell, g); }
        };
        cell.Holding += (_, e) =>
        {
            if (e.HoldingState == Microsoft.UI.Input.HoldingState.Started && gallery() is { } g) { e.Handled = true; EhNav.ShowPreview(cell, g); }
        };
        Microsoft.UI.Xaml.Media.Brush? normal = null;
        var hovering = false;
        cell.PointerEntered += (_, _) =>
        {
            if (hovering) return;
            hovering = true;
            normal = hoverTarget.Background;
            hoverTarget.Background = EhUi.Res("CardBackgroundFillColorSecondaryBrush");
        };
        void Exit() { if (!hovering) return; hovering = false; hoverTarget.Background = normal; }
        cell.PointerExited += (_, _) => Exit();
        cell.PointerCanceled += (_, _) => Exit();
    }
}
