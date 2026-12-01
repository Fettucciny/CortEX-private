using System.Collections.ObjectModel;
using CortEX.Services;
using CortEX.Services.AppShell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace CortEX.Views.Settings;

public sealed class LogRow
{
    public string Time { get; init; } = "";
    public string Category { get; init; } = "";
    public string Message { get; init; } = "";
    public Brush Color { get; init; } = SettingsUi.Secondary;
    public string Line => $"[{Time}] [{Category}] {Message}";
}

/// "Debug Log" (iOS LogViewerView): category chips, search, virtualized rows, copy / save / clear.
public sealed partial class LogViewerPage : Page
{
    private static readonly string[] ChipCategories = ["All", "Thumb", "Metal", "CoreML", "Auth", "LiveActivity", "Download", "Pipeline", "Reader", "App"];
    private readonly ObservableCollection<LogRow> _rows = [];
    private List<LogRow> _all = [];
    private string _category = "All";

    public LogViewerPage()
    {
        InitializeComponent();
        // rows are filled in code (x:Bind fails to compile in this project: WMC9999)
        List.ItemTemplate = SettingsUi.Template(
            "<Grid ColumnSpacing='6'><Grid.ColumnDefinitions><ColumnDefinition Width='75'/><ColumnDefinition Width='80'/><ColumnDefinition Width='*'/></Grid.ColumnDefinitions>" +
            "<TextBlock FontFamily='Cascadia Mono, Consolas' FontSize='11' Foreground='{ThemeResource TextFillColorSecondaryBrush}'/>" +
            "<TextBlock Grid.Column='1' FontFamily='Cascadia Mono, Consolas' FontSize='11' FontWeight='Bold' TextTrimming='CharacterEllipsis'/>" +
            "<TextBlock Grid.Column='2' FontFamily='Cascadia Mono, Consolas' FontSize='11' TextWrapping='Wrap' IsTextSelectionEnabled='True'/></Grid>");
        List.ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue || args.Item is not LogRow r || args.ItemContainer.ContentTemplateRoot is not Grid g) return;
            ((TextBlock)g.Children[0]).Text = r.Time;
            ((TextBlock)g.Children[1]).Text = r.Category;
            ((TextBlock)g.Children[1]).Foreground = r.Color;
            ((TextBlock)g.Children[2]).Text = r.Message;
            args.Handled = true;
        };
        List.ItemsSource = _rows;
        foreach (var c in ChipCategories)
        {
            var chip = new ToggleButton
            {
                Content = c, CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 2, 10, 3), FontSize = 11,
                IsChecked = c == _category, MinHeight = 0,
            };
            chip.Click += (_, _) => { _category = c; UpdateChips(); Apply(); };
            Chips.Children.Add(chip);
        }
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        Reload();
        LogManager.Shared.LineAdded += OnLine;
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e) => LogManager.Shared.LineAdded -= OnLine;

    private void OnLine(string line) => DispatcherQueue.TryEnqueue(() =>
    {
        var row = Parse(line);
        _all.Add(row);
        if (Matches(row)) _rows.Add(row);
        UpdateStatus();
    });

    private void Reload()
    {
        _all = LogManager.Shared.Snapshot().Select(Parse).ToList();
        Apply();
    }

    private static LogRow Parse(string line) =>
        LogLine.TryParse(line, out var e)
            ? new LogRow { Time = e.Time, Category = e.Category, Message = e.Message, Color = ColorFor(e.Category) }
            : new LogRow { Message = line };

    /// Category colours from iOS (Thumb blue, Metal green, ...).
    private static Brush ColorFor(string category) => category switch
    {
        "Thumb" => Palette.Blue,
        "Metal" => Palette.Green,
        "CoreML" => new SolidColorBrush(Palette.PurpleColor),
        "Auth" => Palette.Orange,
        "LiveActivity" => Palette.Red,
        "Download" => Palette.Cyan,
        "Pipeline" => new SolidColorBrush(Palette.YellowColor),
        "Reader" => new SolidColorBrush(Palette.MintColor),
        "App" => Palette.Gray,
        _ => SettingsUi.Secondary,
    };

    private bool Matches(LogRow r)
    {
        if (_category != "All" && r.Category != _category) return false;
        var q = Search.Text.Trim();
        return q.Length == 0
               || r.Message.Contains(q, StringComparison.OrdinalIgnoreCase)
               || r.Category.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void Apply()
    {
        _rows.Clear();
        foreach (var r in _all.Where(Matches)) _rows.Add(r);
        UpdateStatus();
        if (_rows.Count > 0) List.ScrollIntoView(_rows[^1]);
    }

    private void UpdateChips()
    {
        foreach (var chip in Chips.Children.OfType<ToggleButton>()) chip.IsChecked = (string)chip.Content == _category;
    }

    private void UpdateStatus() => Status.Text = $"{_rows.Count} / {_all.Count} entries";

    private static string AllText(IEnumerable<LogRow> rows) =>
        $"[Device] {DeviceInfo.Signature}\n" +
        string.Join("\n", rows.Select(r => r.Line));

    private static void CopyText(string text)
    {
        var p = new DataPackage();
        p.SetText(text);
        Clipboard.SetContent(p);
        Shell.ShowToast("Copied");
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e) => Apply();

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        LogManager.Shared.Clear();
        Reload();
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => CopyText(AllText(_all));
    private void CopyFiltered_Click(object sender, RoutedEventArgs e) => CopyText(AllText(_rows));

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = Path.Combine(AppPaths.Logs, $"cortex_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");
            await File.WriteAllTextAsync(path, AllText(_all));
            Shell.ShowToast($"Saved to {path}");
        }
        catch (Exception ex) { await Dialogs.Alert("Debug Log", $"Save failed: {ex.Message}"); }
    }

    private void Done_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }
}
