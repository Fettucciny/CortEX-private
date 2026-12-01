using CortEX.Services;
using CortEX.Services.Downloads;
using CortEX.Services.Library;
using CortEX.Services.Reader;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Views.Library;

using Settings = CortEX.Services.Settings;

/// Running download row (spec 4.3): cover, title, phase-dependent status lines, cancel, progress bar.
public sealed partial class DownloadRowView : UserControl
{
    public long Gid { get; }
    private readonly LocalImage _cover = new() { Width = 50, Height = 70, CornerRadius = new CornerRadius(4), DecodeWidth = 100 };
    private readonly TextBlock _title = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _line1 = new() { FontSize = 12 };
    private readonly TextBlock _remaining = new() { FontSize = 12, Foreground = LibUi.Brush(LibUi.Orange) };
    private readonly TextBlock _line2 = new() { FontSize = 11 };
    private readonly TextBlock _eta = new() { FontSize = 11, Foreground = LibUi.Brush(LibUi.Green) };
    private readonly TextBlock _speed = new() { FontSize = 11, Foreground = LibUi.Brush(LibUi.Blue) };
    private readonly StackPanel _note = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly TextBlock _noteText = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxLines = 2, Foreground = LibUi.Brush(LibUi.Orange) };
    private readonly FontIcon _noteIcon = new() { FontSize = 12, Foreground = LibUi.Brush(LibUi.Orange) };
    private readonly ProgressBar _bar = new() { Maximum = 1, Margin = new Thickness(0, 6, 0, 0) };
    private readonly ProgressRing _spinner = new() { Width = 14, Height = 14, IsActive = true };
    private DateTime _lastBytesUpdate = DateTime.MinValue;

    public DownloadRowView(long gid)
    {
        Gid = gid;
        var g = new Grid { ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(_cover);
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        titleRow.Children.Add(_title);
        titleRow.Children.Add(_spinner);
        text.Children.Add(titleRow);
        var l1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        l1.Children.Add(_line1);
        l1.Children.Add(_remaining);
        text.Children.Add(l1);
        var l2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        l2.Children.Add(_line2);
        l2.Children.Add(_eta);
        l2.Children.Add(_speed);
        text.Children.Add(l2);
        _note.Children.Add(_noteIcon);
        _note.Children.Add(_noteText);
        text.Children.Add(_note);
        Grid.SetColumn(text, 1);
        g.Children.Add(text);
        var cancel = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 18, Foreground = LibUi.Brush(LibUi.Red) },
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(cancel, "Stop Download");
        cancel.Click += (_, _) => DownloadManager.Shared.CancelDownload(Gid);
        Grid.SetColumn(cancel, 2);
        g.Children.Add(cancel);

        var root = new StackPanel
        {
            Padding = new Thickness(12, 8, 12, 10), CornerRadius = new CornerRadius(10),
            Background = LibUi.CardBackground, BorderBrush = LibUi.CardStroke, BorderThickness = new Thickness(1),
        };
        root.Children.Add(g);
        root.Children.Add(_bar);
        Content = root;
        _line1.Foreground = LibUi.Secondary;
        _line2.Foreground = LibUi.Secondary;

        Tapped += (_, e) =>
        {
            e.Handled = true;
            if (DownloadManager.Shared.Get(Gid) is { } m) _ = LibraryActions.OpenLocal(m, 0, true, LaunchRoute.LibraryLiveDL, live: true);
        };
        var menu = new MenuFlyout();
        menu.Items.Add(LibUi.Item("Stop Download", "", () => DownloadManager.Shared.CancelDownload(Gid)));
        menu.Items.Add(LibUi.Item("Delete", "", () => DownloadManager.Shared.DeleteDownload(Gid), destructive: true));
        ContextFlyout = menu;
        Update();
    }

    /// Refresh texts and bar (called every 0.5 s by the page).
    public void Update()
    {
        var dm = DownloadManager.Shared;
        var meta = dm.Get(Gid);
        _title.Text = meta?.Title ?? "Downloading...";
        var cover = dm.CoverPath(Gid);
        if (File.Exists(cover)) _cover.SetFile(cover);
        var p = dm.Progress(Gid);
        if (p is null) return;
        _remaining.Text = "";
        _line2.Text = _eta.Text = _speed.Text = "";
        _note.Visibility = Visibility.Collapsed;
        _bar.Visibility = Visibility.Visible;
        _bar.Value = p.Fraction;
        switch (p.Phase)
        {
            case DownloadPhase.Preparing or DownloadPhase.Cooling:
                if (p.Total > 0 && p.Phase == DownloadPhase.Preparing || p.Phase == DownloadPhase.Cooling)
                {
                    _line1.Text = $"Resolving URL {p.Current}/{p.Total}";
                    _line2.Text = "Please keep the app active";
                }
                else
                {
                    _line1.Text = "Preparing download…";
                    _bar.Visibility = Visibility.Collapsed;
                }
                SetBar(p.Phase == DownloadPhase.Cooling ? LibUi.Orange : Windows.UI.Color.FromArgb(255, 140, 140, 140));
                if (p.Phase == DownloadPhase.Cooling && p.CoolingUntil is { } until)
                {
                    var left = Math.Max(0, (int)Math.Ceiling((until - DateTime.UtcNow).TotalSeconds));
                    _noteIcon.Glyph = "";
                    _noteText.Text = $"Avoiding BAN — {left} seconds left. Force resume by turning Safety OFF in settings.";
                    _note.Visibility = Visibility.Visible;
                }
                break;
            default:
                _line1.Text = $"{p.Current} / {p.Total} pages";
                var rem = p.Total - p.Current;
                _remaining.Text = rem > 0 ? $"{rem} remaining" : "";
                if (DateTime.UtcNow - _lastBytesUpdate >= TimeSpan.FromMilliseconds(450))
                {
                    _lastBytesUpdate = DateTime.UtcNow;
                    var bps = dm.SampleBytesPerSecond(Gid);
                    long? remainingBytes;
                    if (p.Phase == DownloadPhase.Retrying) remainingBytes = dm.EstimatedRemainingBytes(Gid);
                    else
                    {
                        var est = dm.EstimatedTotalBytes(Gid);
                        var live = dm.LiveDownloadedBytes(Gid);
                        remainingBytes = est is { } e && e > live ? e - live : null;
                    }
                    if (remainingBytes is { } r)
                    {
                        _line2.Text = $"~{DownloadFormat.ByteSize(r)} remaining";
                        if (bps > 0) _eta.Text = DownloadFormat.Eta(r / bps);
                    }
                    if (bps > 0) _speed.Text = DownloadFormat.Speed(bps);
                }
                if (p.Phase == DownloadPhase.Retrying)
                {
                    _noteIcon.Glyph = "";
                    _noteText.Text = "Retrying via alternate mirror…";
                    _note.Visibility = Visibility.Visible;
                    SetBar(LibUi.Orange);
                }
                else SetBar(LibUi.Blue);
                break;
        }
    }

    private void SetBar(Windows.UI.Color c) => _bar.Foreground = LibUi.Brush(c);
}
