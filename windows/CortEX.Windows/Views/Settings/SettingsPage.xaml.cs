using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using CortEX.Services;
using CortEX.Services.AppShell;
using CortEX.Services.Security;
using CortEX.Services.Translation;
using CortEX.Views.EHentai;
using CortEX.Views.Nhentai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using static CortEX.Views.Settings.SettingsUi;
using Prefs = CortEX.Services.Settings;

namespace CortEX.Views.Settings;

/// The Settings tab (spec section 7). Sections in iOS order; each section is a host panel rebuilt by
/// `Refresh(id)` when its state changes. Skipped on Windows: Image Processing Engine (Metal/CIFilter),
/// Benchmark, SHIKIGAMI telemetry (the field stays as an inert value).
public sealed partial class SettingsPage : Page
{
    private readonly Dictionary<string, (StackPanel host, Action<StackPanel> build)> _sections = [];
    private readonly StackPanel _advanced = new();
    private EhAccountSettingsView? _eh;
    private NhAccountSettingsView? _nh;

    private int _versionTaps;
    private bool _checkingUpdates;
    private bool _testingServer;
    private string? _testResult;
    private string? _helloMessage;
    private bool _tipsResetShown;
    private string? _backupPath;
    private string? _restoreResult;
    private long _cacheBytes, _animBytes;
    private int _downloads;
    private bool _sizesKnown;

    public SettingsPage()
    {
        InitializeComponent();
        Build();
        Loaded += (_, _) =>
        {
            SafetyMode.Changed += OnSafetyOrEco;
            EcoMode.Changed += OnSafetyOrEco;
            PinManager.Changed += OnSecurityChanged;
            RecomputeSizes();
        };
        Unloaded += (_, _) =>
        {
            SafetyMode.Changed -= OnSafetyOrEco;
            EcoMode.Changed -= OnSafetyOrEco;
            PinManager.Changed -= OnSecurityChanged;
        };
        ActualThemeChanged += (_, _) => RefreshAll();
    }

    private void OnSafetyOrEco(bool _) => DispatcherQueue.TryEnqueue(() => { Refresh("eco"); Refresh("safety"); });
    private void OnSecurityChanged() => DispatcherQueue.TryEnqueue(() => Refresh("security"));

    // ---- section plumbing ----

    private void Build()
    {
        Add("info", BuildInfo);
        Add("support", BuildSupport);
        Add("ehentai", BuildEHentai);
        Add("nhentai", BuildNhentai);
        Add("theme", BuildTheme);
        Add("display", BuildDisplay);
        Add("excludedTags", BuildExcludedTags);
        Add("favorites", BuildFavorites);
        Add("quality", BuildQuality);
        Add("animation", BuildAnimation);
        Add("translation", BuildTranslation);
        Add("engine", BuildEngine);
        Add("security", BuildSecurity);
        Add("eco", BuildEco);
        Add("howto", BuildHowTo);
        Add("advancedToggle", BuildAdvancedToggle);
        Body.Children.Add(_advanced);
        _advanced.Visibility = Prefs.GetBool(Keys.ShowAdvancedSettings) ? Visibility.Visible : Visibility.Collapsed;
        Add("phoenix", BuildPhoenix, _advanced);
        Add("autosave", BuildAutoSave, _advanced);
        // Image Processing Engine (Metal / CIFilter): not on Windows; the key useMetalPipeline is kept
        Add("search", BuildSearch, _advanced);
        Add("network", BuildNetwork, _advanced);
        Add("debug", BuildDebug, _advanced);
        Add("cache", BuildCache, _advanced);
        Add("dlfolder", BuildDownloadFolder, _advanced);
        Add("external", BuildExternal, _advanced);
        // Benchmark (CIFilter vs Metal): not on Windows
        Add("safety", BuildSafety, _advanced);
    }

    private void Add(string id, Action<StackPanel> build, Panel? parent = null)
    {
        var host = new StackPanel();
        (parent ?? Body).Children.Add(host);
        _sections[id] = (host, build);
        Refresh(id);
    }

    private void Refresh(string id)
    {
        if (!_sections.TryGetValue(id, out var s)) return;
        s.host.Children.Clear();
        try { s.build(s.host); }
        catch (Exception e)
        {
            LogManager.Shared.Log("App", $"settings section {id} failed: {e.Message}");
            s.host.Children.Add(Caption($"{id}: {e.Message}", Palette.Red));
        }
    }

    private void RefreshAll()
    {
        foreach (var id in _sections.Keys.ToList()) Refresh(id);
    }

    private static Brush Clear => new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    private static TextBlock Value(string text, Brush? color = null) =>
        new() { Text = text, Foreground = color ?? Secondary, TextWrapping = TextWrapping.Wrap, MaxWidth = 420, TextAlignment = TextAlignment.Right };

    // ---- 7.1 Info ----

    private void BuildInfo(StackPanel h)
    {
        h.Children.Add(Header("Info"));
        var unlocked = Prefs.GetBool(Keys.CortexProtocolUnlocked);
        var version = new TextBlock
        {
            Text = UpdateChecker.DisplayName, FontFamily = Mono, FontSize = 12,
            Foreground = unlocked ? Palette.CustomRed : Secondary, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right,
        };
        var versionRow = Row("Version", version);
        versionRow.Background = Clear;
        versionRow.Tapped += (_, _) => OnVersionTapped();
        if (unlocked)
        {
            var item = new MenuFlyoutItem { Text = "Disable CORTEX PROTOCOL", Icon = new FontIcon { Glyph = "\uE72E" }, Foreground = Palette.Red };
            item.Click += (_, _) =>
            {
                Prefs.Set(Keys.CortexProtocolUnlocked, false);
                _versionTaps = 0;
                Refresh("info");
            };
            versionRow.ContextFlyout = new MenuFlyout { Items = { item } };
        }

        UIElement? shikigami = null;
        if (unlocked)
        {
            var field = Field(Prefs.GetString(Keys.ShikigamiDestination), "SHIKIGAMI target IP:port",
                v => Prefs.Set(Keys.ShikigamiDestination, v.Trim()), width: 220);
            field.FontFamily = Mono;
            field.FontSize = 13;
            shikigami = Row("SHIKIGAMI target", field, "Telemetry isn't sent on Windows.", "\uEC05");
        }

        var upstream = Row("Notify about original Cort:EX releases",
            Toggle(!UpdateChecker.UpstreamCheckDisabled, v => UpdateChecker.UpstreamCheckDisabled = !v, "Notify about original Cort:EX releases"));

        UIElement trailing = _checkingUpdates
            ? new ProgressRing { IsActive = true, Width = 16, Height = 16 }
            : new FontIcon { Glyph = "\uE895", FontSize = 14 };
        var check = ButtonRow("Check for updates", CheckForUpdates);
        ((Grid)check.Content).Children.Add(WithColumn(trailing, 2));
        check.IsEnabled = !_checkingUpdates;

        h.Children.Add(Card(versionRow, shikigami, upstream, check));
    }

    private static FrameworkElement WithColumn(UIElement e, int column)
    {
        var fe = (FrameworkElement)e;
        Grid.SetColumn(fe, column);
        fe.VerticalAlignment = VerticalAlignment.Center;
        return fe;
    }

    private async void OnVersionTapped()
    {
        if (Prefs.GetBool(Keys.CortexProtocolUnlocked)) return;
        _versionTaps++;
        if (_versionTaps < 7) return;
        Prefs.Set(Keys.CortexProtocolUnlocked, true);
        Refresh("info");
        await Dialogs.Alert("CORTEX PROTOCOL",
            ">> HIDDEN SUBSYSTEM UNLOCKED\n>> AGE VERIFICATION: ONLINE\n>> ACCESS LEVEL: ELEVATED\n\n// Age features were added to character management",
            "ACKNOWLEDGE");
    }

    private async void CheckForUpdates()
    {
        if (_checkingUpdates) return;
        _checkingUpdates = true;
        Refresh("info");
        try { await UpdateChecker.CheckManually(); }
        finally
        {
            _checkingUpdates = false;
            Refresh("info");
        }
    }

    // ---- 7.2 support ----

    private void BuildSupport(StackPanel h)
    {
        h.Children.Add(new Border { Height = 22 });
        h.Children.Add(Card(ButtonRow("Support Development (Patreon)",
            () => _ = UpdateChecker.Open("https://www.patreon.com/c/Cielchan"),
            glyph: "\uEB52", glyphColor: Palette.Pink, trailingGlyph: "\uE8A7")));
    }

    // ---- 7.3 / 7.4-7.6 accounts (owned by the site areas) ----

    private void BuildEHentai(StackPanel h)
    {
        h.Children.Add(Header("E-Hentai"));
        h.Children.Add(_eh ??= new EhAccountSettingsView());
    }

    private void BuildNhentai(StackPanel h)
    {
        h.Children.Add(Header("nhentai"));
        h.Children.Add(_nh ??= new NhAccountSettingsView());
    }

    // ---- 7.7 Theme ----

    private void BuildTheme(StackPanel h)
    {
        h.Children.Add(Header("Theme"));
        h.Children.Add(Card(Row("Theme", Segmented<int>([("System", 0), ("Dark", 1), ("Light", 2)],
            Prefs.GetInt(Keys.AppTheme, ThemeManager.DefaultTheme), v => Prefs.Set(Keys.AppTheme, v), "Theme"))));
    }

    // ---- Excluded tags (hidden on both sites; same key and format as iOS) ----

    private bool _focusExcludedInput;

    private void BuildExcludedTags(StackPanel h)
    {
        h.Children.Add(Header("Excluded tags"));
        var entries = CortEX.Services.Common.ExcludedTags.Entries;
        var rows = new List<UIElement?>();

        var box = new TextBox { PlaceholderText = "Add tag, e.g. yaoi or female:futanari", IsSpellCheckEnabled = false };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, "Add excluded tag");
        void AddTags()
        {
            var add = CortEX.Services.Common.ExcludedTags.Parse(box.Text).Where(e => !entries.Contains(e)).ToList();
            box.Text = "";
            if (add.Count == 0) return;
            _focusExcludedInput = true;
            CortEX.Services.Common.ExcludedTags.Save(entries.Concat(add));
            Refresh("excludedTags");
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            AddTags();
        };
        box.Loaded += (_, _) =>
        {
            if (!_focusExcludedInput) return;
            _focusExcludedInput = false;
            box.Focus(FocusState.Programmatic);
        };
        var addButton = Btn("Add", AddTags, accent: true);
        var input = new Grid { ColumnSpacing = 8 };
        input.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        input.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(addButton, 1);
        input.Children.Add(box);
        input.Children.Add(addButton);
        rows.Add(Pad(input));

        foreach (var entry in entries)
        {
            var remove = new Button
            {
                Content = new FontIcon { Glyph = "\uE711", FontSize = 12 },
                Background = Clear, BorderThickness = new Thickness(0), Padding = new Thickness(8),
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(remove, $"Remove {entry.Line}");
            ToolTipService.SetToolTip(remove, "Remove");
            var target = entry;
            remove.Click += (_, _) =>
            {
                CortEX.Services.Common.ExcludedTags.Save(entries.Where(e => e != target));
                Refresh("excludedTags");
            };
            rows.Add(Row(entry.Line, remove, glyph: "\uED1A", glyphColor: Secondary));
        }

        rows.Add(CaptionRow("Works with any of these tags are hidden everywhere: browsing, search, tag pages and For You, on E-Hentai and nhentai. " +
                            "A bare name matches every namespace; use female:, male:, artist:, parody:, character: or group: to be specific. " +
                            "Separate several tags with commas."));
        h.Children.Add(Card(rows));
    }

    // ---- 7.8 Display ----

    private void BuildDisplay(StackPanel h)
    {
        h.Children.Add(Header("Display"));
        var direction = Prefs.GetInt(Keys.ReaderDirection, 0);
        var rows = new List<UIElement?>
        {
            Row("Reading Direction", Segmented<int>([("Vertical Scroll", 0), ("Horizontal Paging", 1)], direction,
                v => { Prefs.Set(Keys.ReaderDirection, v); Refresh("display"); }, "Reading Direction")),
        };
        if (direction == 1)
            rows.Add(Row("Binding", Segmented<int>([("Left to Right", 0), ("Right to Left", 1)], Prefs.GetInt(Keys.ReadingOrder, 1),
                v => Prefs.Set(Keys.ReadingOrder, v), "Binding")));
        rows.Add(ButtonRow("Reset Animated Gallery Mode Choices", ResetAnimatedChoices, Palette.Orange,
            description: "Clears the saved horizontal/vertical choice for every gallery containing animated WebP."));
        rows.Add(Row("Gray out read works", Toggle(ReadHistoryStore.GrayOutRead, v => Prefs.Set(Keys.GrayOutReadGalleries, v), "Gray out read works"),
            "Shows titles of works you've opened in the reader in gray. Turning this off doesn't delete the read history."));
        rows.Add(ButtonRow("Clear read history", ClearReadHistory, Palette.Red,
            description: "Deletes the read history of every work opened in the reader and shows them all as unread."));
        h.Children.Add(Card(rows));
    }

    private async void ResetAnimatedChoices()
    {
        if (!await Dialogs.Confirm("Reset Animated Gallery Mode Choices",
                "All saved horizontal/vertical choices for galleries containing animated WebP will be deleted. The dialog will appear again the next time you open the reader.",
                "Reset", destructive: true)) return;
        if (ShellHooks.ResetAllReaderModeOverrides is { } reset) reset();
        else LogManager.Shared.Log("App", "reset reader mode overrides: not available yet");
        Prefs.Set(Keys.AnimationDialogDontAskDefault, true);
    }

    private async void ClearReadHistory()
    {
        var count = Prefs.Get<List<string>>(Keys.ReadHistoryKeys, []).Count;
        if (!await Dialogs.Confirm("Clear read history",
                $"Deletes {count} read records and marks everything unread. This can't be undone.", "Clear all", destructive: true)) return;
        ReadHistoryStore.Clear();
    }

    // ---- 7.9 Favorites ----

    private void BuildFavorites(StackPanel h)
    {
        h.Children.Add(Header("Favorites"));
        var count = 0;
        try { count = ShellHooks.EhFavoritesCacheCount?.Invoke() ?? 0; } catch { }
        h.Children.Add(Card(
            Row("Cache count", Value($"{count} items")),
            ButtonRow("Reload all favorites", ReloadAllFavorites,
                description: "Fetches all pages from server. Takes time and may cause BAN.")));
    }

    private async void ReloadAllFavorites()
    {
        if (!await Dialogs.Confirm("Reload all favorites", "Fetch all pages from server. May cause BAN. Continue?", "Execute")) return;
        if (ShellHooks.ReloadAllFavorites is not { } reload)
        {
            Shell.ShowToast("Favorites aren't available yet");
            return;
        }
        BusyText.Text = "Fetching favorites... 0";
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            await reload(new Progress<int>(n => BusyText.Text = $"Fetching favorites... {n}"), CancellationToken.None);
        }
        catch (Exception e) { LogManager.Shared.Log("App", $"reload favorites failed: {e.Message}"); }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
            Refresh("favorites");
        }
    }

    // ---- 7.10 Quality ----

    private void BuildQuality(StackPanel h)
    {
        h.Children.Add(Header("Quality Settings"));
        var rows = new List<UIElement?>
        {
            Row("Online Quality", Combo<int>([("Low Quality", 0), ("Low + Super Resolution", 1), ("Standard", 2), ("Standard + Filter", 3)],
                Prefs.GetInt(Keys.OnlineQualityMode, 2), v => Prefs.Set(Keys.OnlineQualityMode, v), "Online Quality")),
            Row("Downloaded Quality", Combo<int>([("Standard", 0), ("Standard + Filter", 1), ("Ultimate", 2)],
                Prefs.GetInt(Keys.DownloadQualityMode, 2), v => Prefs.Set(Keys.DownloadQualityMode, v), "Downloaded Quality")),
            BoolRow("Image Enhancement Filter", Keys.ImageEnhanceFilter),
            BoolRow("HDR-style Enhancement", Keys.HdrEnhancement),
            BoolRow("AI Super Resolution", Keys.AiImageProcessing),
            BoolRow("Person enhancement (NPU/GPU)", Keys.PersonEnhancement,
                description: "Brightens people in every page using the NPU/GPU. Makes page loading slower; off by default."),
        };
        bool? model = null;
        try { model = ShellHooks.UpscalerModelAvailable?.Invoke(); } catch { }
        if (model == false) rows.Add(CaptionRow("AI Super-Resolution: Model not found"));
        h.Children.Add(Card(rows));
    }

    private static Grid BoolRow(string title, string key, bool fallback = false, string? description = null) =>
        Row(title, Toggle(Prefs.GetBool(key, fallback), v => Prefs.Set(key, v), title), description);

    // ---- 7.11 Animation ----

    private void BuildAnimation(StackPanel h)
    {
        h.Children.Add(Header("Animation Playback"));
        h.Children.Add(Card(
            Row("Playback Method", Combo<string>([("WebP Original (recommended)", "webp"), ("MP4 Conversion (legacy)", "mp4")],
                Prefs.GetString(Keys.AnimPlaybackMode, "webp"), v => Prefs.Set(Keys.AnimPlaybackMode, v), "Playback Method")),
            CaptionRow("WebP: decoded frame by frame, no conversion. Supports Boomerang and saves storage.\nMP4: converted ahead of time for stable looping. HDR is applied to the whole video."),
            BoolRow("Preload Playback", Keys.PreloadPlayback, true,
                "After clicking ▶, all frames are decoded in parallel before playback starts. Smooth playback from frame 1 with no initial chase. Progress display + cancellation available during preload. When OFF, playback starts immediately (~5s initial chase)."),
            CaptionRow("Loop playback (Boomerang) moved to the reader's image settings. NPU video enhancement is always applied when the reader's 'No Enhancement Mode' is off.")));
    }

    // ---- 7.12 Real-time Translation ----

    private static readonly (string label, string value)[] TargetLangs =
        [("Japanese", "ja"), ("English", "en"), ("Chinese (Simplified)", "zh"), ("Chinese (Traditional)", "zh-Hant"), ("Korean", "ko")];
    private static readonly (string label, string value)[] SourceLangs =
        [("Auto", "auto"), ("English", "en"), ("Chinese (Simplified)", "zh-Hans"), ("Chinese (Traditional)", "zh-Hant"), ("Japanese", "ja"), ("Korean", "ko")];

    private static string SourceName(string code) => code switch
    {
        "auto" => "Auto", "en" => "English", "zh-Hans" => "Chinese (Simplified)", "zh-Hant" => "Chinese (Traditional)",
        "ja" => "Japanese", "ko" => "한국어", _ => code,
    };

    private static string TargetName(string code) => code switch
    {
        "en" => "English", "zh" => "Chinese (Simplified)", "zh-Hant" => "Chinese (Traditional)", "ja" => "Japanese", "ko" => "한국어", _ => code,
    };

    private void BuildTranslation(StackPanel h)
    {
        h.Children.Add(Header("Real-time Translation"));
        var pack = Value("");
        void UpdatePack() => pack.Text = $"{SourceName(Prefs.GetString(Keys.TranslationSourceLang, "auto"))} → {TargetName(Prefs.GetString(Keys.TranslationLang, "en"))}";
        UpdatePack();
        h.Children.Add(Card(
            BoolRow("Translation Mode", Keys.TranslationMode),
            Row("Target Language", Combo<string>(TargetLangs, Prefs.GetString(Keys.TranslationLang, "en"),
                v => { Prefs.Set(Keys.TranslationLang, v); UpdatePack(); }, "Target Language")),
            Row("Source Language", Combo<string>(SourceLangs, Prefs.GetString(Keys.TranslationSourceLang, "auto"),
                v => { Prefs.Set(Keys.TranslationSourceLang, v); UpdatePack(); }, "Source Language")),
            Row("Language Pack", pack),
            ButtonRow("Reset Translation Cache", () =>
            {
                ShellHooks.RequestTranslationCacheReset();
                Shell.ShowToast("Translation cache cleared");
            }, Palette.Red)));
    }

    // ---- 7.13 Translation Engine ----

    private void BuildEngine(StackPanel h)
    {
        h.Children.Add(Header("Translation Engine"));
        var engine = Prefs.GetString(Keys.TranslationEngine, "apple");
        var rows = new List<UIElement?>
        {
            Row("Engine", Combo<string>([("On-device (OCR only)", "apple"), ("Home server (Sakura)", "server")], engine,
                v => { Prefs.Set(Keys.TranslationEngine, v); Refresh("engine"); }, "Engine")),
            CaptionRow(engine == "server"
                ? "Pages are read and translated by your home server."
                : "Windows has no on-device translator, so pages aren't translated with this engine. Choose Home server (Sakura) to translate Japanese pages to Chinese.",
                engine == "server" ? null : Palette.Orange),
        };
        if (engine == "server")
        {
            rows.Add(Row("Server URL", UrlField(Keys.TranslationServerURL, ServerTranslator.DefaultUrl, "Server URL")));
            rows.Add(Row("Model", UrlField(Keys.TranslationServerModel, ServerTranslator.DefaultModel, "Model")));
            rows.Add(Row("OCR URL", UrlField(Keys.TranslationOCRURL, ServerOcr.DefaultUrl, "OCR URL")));

            var glossary = new TextBox
            {
                Text = Prefs.GetString(Keys.TranslationGlossary), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                FontFamily = Mono, FontSize = 13, MinHeight = 90, MaxHeight = 260, IsSpellCheckEnabled = false,
            };
            ScrollViewer.SetVerticalScrollBarVisibility(glossary, ScrollBarVisibility.Auto);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(glossary, "Glossary");
            glossary.TextChanged += (_, _) => Prefs.Set(Keys.TranslationGlossary, glossary.Text.Replace("\r\n", "\n").Replace('\r', '\n'));
            rows.Add(Pad(new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    Caption("Glossary (one per line, 原文->译文 #备注)"),
                    glossary,
                    Caption("Example: ゆい->结衣   or   先輩->学姐 #女性", size: 11),
                },
            }));

            var result = new TextBlock
            {
                Text = _testResult ?? "", FontSize = 12, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap,
                Foreground = Secondary, Visibility = _testResult is null ? Visibility.Collapsed : Visibility.Visible,
            };
            var ring = new ProgressRing { IsActive = _testingServer, Width = 16, Height = 16, Visibility = _testingServer ? Visibility.Visible : Visibility.Collapsed };
            var test = Btn("Test Server", () => TestServer());
            test.IsEnabled = !_testingServer;
            rows.Add(Pad(new StackPanel
            {
                Spacing = 8,
                Children = { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { test, ring } }, result },
            }));
            rows.Add(CaptionRow("The server reads Japanese pages (manga OCR) and translates them to Chinese (Traditional is converted on the PC). Other language pairs, and pages when the server can't be reached, stay untranslated on Windows. Away from home, the server is reached through your VPN."));
        }
        h.Children.Add(Card(rows));
    }

    /// Empty = use the default (shown as the placeholder).
    private static TextBox UrlField(string key, string fallback, string name)
    {
        var stored = Prefs.Has(key) ? Prefs.GetString(key) : "";
        return Field(stored, fallback, v =>
        {
            if (string.IsNullOrWhiteSpace(v)) Prefs.Remove(key);
            else Prefs.Set(key, v.Trim());
        }, name);
    }

    private async void TestServer()
    {
        if (_testingServer) return;
        if (ServerTranslator.Current() is not { } cfg)
        {
            _testResult = "Enter a valid URL, e.g. http://192.168.50.250:11434";
            Refresh("engine");
            return;
        }
        _testingServer = true;
        _testResult = null;
        Refresh("engine");
        string line1;
        var sw = Stopwatch.StartNew();
        try
        {
            if (!await ServerTranslator.IsReachable(cfg))
                line1 = "Translation failed: Server unreachable (no answer from /api/version)";
            else
            {
                var output = await ServerTranslator.Translate(["おい、待てよ！", "先輩、明日も来てくれますか？"], null, cfg);
                line1 = string.Create(CultureInfo.InvariantCulture, $"Translation OK in {sw.Elapsed.TotalSeconds:F1} s: ") + string.Join(" / ", output);
            }
        }
        catch (Exception e) { line1 = $"Translation failed: {e.Message}"; }

        string line2;
        if (ServerOcr.BaseUrl() is not { } ocr) line2 = "OCR URL invalid";
        else
        {
            var health = await ServerOcr.GetHealth(ocr);
            line2 = health is null ? "OCR server not reachable"
                : health.Ok ? $"OCR OK ({health.Device ?? "?"})"
                : $"OCR not ready: {health.Error ?? "models loading"}";
        }
        _testResult = $"{line1}\n{line2}";
        _testingServer = false;
        Refresh("engine");
    }

    // ---- 7.14 Security ----

    private void BuildSecurity(StackPanel h)
    {
        h.Children.Add(Header("Security"));
        var rows = new List<UIElement?>
        {
            Row("Windows Hello Lock", Toggle(BiometricAuth.IsEnabled, OnHelloToggled, "Windows Hello Lock")),
        };
        if (_helloMessage is not null) rows.Add(CaptionRow(_helloMessage, Palette.Orange));
        if (PinManager.HasPin)
        {
            rows.Add(StatusRow("\uE73E", Palette.Green, "PIN set"));
            rows.Add(ButtonRow("Change PIN", async () => { await PinSetupDialog.Show(change: true); Refresh("security"); }));
            rows.Add(ButtonRow("Delete PIN", () =>
            {
                PinManager.RemovePin();
                LogManager.Shared.Log("Security", "PIN removed");
                Refresh("security");
            }, Palette.Red));
        }
        else
        {
            rows.Add(ButtonRow("Set PIN", async () => { await PinSetupDialog.Show(change: false); Refresh("security"); },
                description: "Fallback authentication when Windows Hello fails"));
        }
        rows.Add(Row("Hide content when the window loses focus",
            Toggle(Prefs.GetBool(Keys.PrivacyOnDeactivate), v => Prefs.Set(Keys.PrivacyOnDeactivate, v), "Hide content when the window loses focus"),
            "The privacy screen always covers the window while it's minimized or the PC is locked."));
        h.Children.Add(Card(rows));
    }

    private async void OnHelloToggled(bool on)
    {
        if (on == BiometricAuth.IsEnabled) return;
        if (on)
        {
            var (_, message) = await BiometricAuth.EnableWithCheck();
            _helloMessage = message;
        }
        else
        {
            BiometricAuth.IsEnabled = false;
            _helloMessage = null;
        }
        Refresh("security");
    }

    // ---- 7.15 ECO ----

    private void BuildEco(StackPanel h)
    {
        var on = EcoMode.IsEnabled;
        h.Children.Add(on ? Header("ECO MODE", "\U0001F343", Palette.Green) : Header("ECO"));
        var rows = new List<UIElement?>
        {
            Row("ECO Mode", Toggle(on, v => { EcoMode.IsEnabled = v; Refresh("eco"); Refresh("safety"); }, "ECO Mode"), glyph: "\U0001F343", glyphColor: Palette.Green),
        };
        if (on) rows.Add(StatusRow("\U0001F343", Palette.Green, "ECO MODE ENABLED", Palette.Green, bold: true, size: 12));
        rows.Add(Row("Sync with Windows Energy Saver", Toggle(EcoMode.LinkLowPower, v => EcoMode.LinkLowPower = v, "Sync with Windows Energy Saver"),
            headerColor: Palette.Green));
        h.Children.Add(Card(rows));
    }

    // ---- 7.16 How to Use ----

    private void BuildHowTo(StackPanel h)
    {
        h.Children.Add(Header("How to Use"));
        var rows = new List<UIElement?>
        {
            ButtonRow("Show Tips Again", ShowTipsAgain, glyph: "\uEA80", glyphColor: Palette.Orange,
                description: "Re-display reader controls and favorites sync tips."),
        };
        if (_tipsResetShown) rows.Add(CaptionRow("Tips will appear next time you open each screen", Palette.Green));
        h.Children.Add(Card(rows));
    }

    private async void ShowTipsAgain()
    {
        AppTips.ResetAll();
        _tipsResetShown = true;
        Refresh("howto");
        await Task.Delay(1500);
        _tipsResetShown = false;
        Refresh("howto");
    }

    // ---- 7.17 Show Advanced Settings ----

    private void BuildAdvancedToggle(StackPanel h)
    {
        h.Children.Add(new Border { Height = 22 });
        h.Children.Add(Card(Row("Show Advanced Settings",
            Toggle(Prefs.GetBool(Keys.ShowAdvancedSettings), v =>
            {
                Prefs.Set(Keys.ShowAdvancedSettings, v);
                AnimateAdvanced(v);
            }, "Show Advanced Settings"))));
    }

    private void AnimateAdvanced(bool show)
    {
        var sb = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = show ? 0 : 1, To = show ? 1 : 0, Duration = TimeSpan.FromSeconds(0.3),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(fade, _advanced);
        Storyboard.SetTargetProperty(fade, "Opacity");
        sb.Children.Add(fade);
        if (show) _advanced.Visibility = Visibility.Visible;
        else sb.Completed += (_, _) => { if (!Prefs.GetBool(Keys.ShowAdvancedSettings)) _advanced.Visibility = Visibility.Collapsed; };
        sb.Begin();
    }

    // ---- 7.18 PHOENIX MODE ----

    private void BuildPhoenix(StackPanel h)
    {
        h.Children.Add(Header("PHOENIX MODE", "\U0001F525", Palette.Orange));
        var rows = new List<UIElement?> { ButtonRow("Create Backup", CreateBackup, glyph: "\uE74E") };
        if (_backupPath is not null)
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            actions.Children.Add(Btn("Export", ExportBackup, glyph: "\uEDE1"));
            actions.Children.Add(Btn("Open folder", () => Process.Start("explorer.exe", $"/select,\"{_backupPath}\""), glyph: "\uE838"));
            rows.Add(Pad(new StackPanel
            {
                Spacing = 6,
                Children = { actions, Caption(Path.GetFileName(_backupPath), Palette.Green, size: 11) },
            }));
        }
        rows.Add(ButtonRow("Restore from Backup", RestoreBackup, glyph: "\uE8E5"));
        if (_restoreResult is not null) rows.Add(CaptionRow(_restoreResult, Palette.Green));
        (int eh, int nh) counts = (0, 0);
        try { counts = ShellHooks.FavoritesIndexCounts?.Invoke() ?? (0, 0); } catch { }
        rows.Add(CaptionRow($"Save E-H: {counts.eh} / nhentai: {counts.nh} index entries as JSON. Data is preserved locally even if banned."));
        h.Children.Add(Card(rows));
    }

    private async void CreateBackup()
    {
        if (ShellHooks.CreateFavoritesBackup is not { } create)
        {
            Shell.ShowToast("Favorites backup isn't available yet");
            return;
        }
        try { _backupPath = await create(); }
        catch (Exception e) { LogManager.Shared.Log("App", $"favorites backup failed: {e.Message}"); }
        Refresh("phoenix");
    }

    private async void ExportBackup()
    {
        if (_backupPath is null || !File.Exists(_backupPath)) return;
        var target = await FilePickers.PickSave(Path.GetFileNameWithoutExtension(_backupPath), "JSON", ".json");
        if (target is null) return;
        try { File.Copy(_backupPath, target, overwrite: true); }
        catch (Exception e) { await Dialogs.Alert("Export", e.Message); }
    }

    private async void RestoreBackup()
    {
        if (ShellHooks.RestoreFavoritesBackup is not { } restore)
        {
            Shell.ShowToast("Favorites backup isn't available yet");
            return;
        }
        var path = await FilePickers.PickOpen(".json");
        if (path is null) return;
        try
        {
            var n = await restore(path);
            _restoreResult = $"{n} entries restored";
        }
        catch (Exception e) { _restoreResult = null; await Dialogs.Alert("Restore from Backup", e.Message); }
        Refresh("phoenix");
    }

    // ---- 7.19 Auto-save ----

    private void BuildAutoSave(StackPanel h)
    {
        h.Children.Add(Header("Auto-save"));
        var on = Prefs.GetBool(Keys.AutoSaveOnRead);
        var rows = new List<UIElement?>
        {
            Row("Auto-save while reading", Toggle(on, v => { Prefs.Set(Keys.AutoSaveOnRead, v); Refresh("autosave"); }, "Auto-save while reading"),
                "Automatically saves viewed images locally. Registered as saved when the reader is closed."),
        };
        if (on) rows.Add(StatusRow("\uEDA2", Palette.Orange, "Please mind storage capacity", Palette.Orange, size: 11));
        h.Children.Add(Card(rows));
    }

    // ---- 7.21 Search / 7.22 Network ----

    private void BuildSearch(StackPanel h)
    {
        h.Children.Add(Header("Search"));
        h.Children.Add(Card(BoolRow("Auto Tag Translation", Keys.TagTranslation,
            description: "Searching in Japanese converts terms to E-Hentai tags automatically (e.g. 巨乳 → female:big breasts)")));
    }

    private void BuildNetwork(StackPanel h)
    {
        h.Children.Add(Header("Network"));
        h.Children.Add(Card(BoolRow("Allow download on mobile data", Keys.AllowCellularDownload,
            description: "When OFF, a confirmation dialog appears when switching from WiFi to a metered/cellular connection.")));
    }

    // ---- 7.23 Debug ----

    private void BuildDebug(StackPanel h)
    {
        h.Children.Add(Header("Debug"));
        var count = LogManager.Shared.Snapshot().Count;
        h.Children.Add(Card(
            BoolRow("Debug Log", Keys.DebugLogEnabled),
            ButtonRow("View Logs", () => Shell.Navigate(typeof(LogViewerPage)), glyph: "\uE9D9", trailingGlyph: "\uE76C"),
            ButtonRow("View Sync Log", () => Shell.Navigate(typeof(SyncLogPage)), glyph: "\uE895", trailingGlyph: "\uE76C"),
            ButtonRow("Clear logs", () => { LogManager.Shared.Clear(); Refresh("debug"); }, Palette.Red),
            CaptionRow($"{count} log entries")));
    }

    // ---- 7.24 Cache Management ----

    private void RecomputeSizes()
    {
        _ = Task.Run(() =>
        {
            var cache = ImageCache.Shared.DiskUsage();
            long anim = 0;
            var downloads = 0;
            try { anim = ShellHooks.AnimatedCacheBytes?.Invoke() ?? 0; } catch { }
            try { downloads = ShellHooks.DownloadsCount?.Invoke() ?? 0; } catch { }
            DispatcherQueue.TryEnqueue(() =>
            {
                _cacheBytes = cache;
                _animBytes = anim;
                _downloads = downloads;
                _sizesKnown = true;
                Refresh("cache");
                Refresh("favorites");
            });
        });
    }

    private void BuildCache(StackPanel h)
    {
        h.Children.Add(Header("Cache Management"));
        var limit = ImageCache.Shared.DiskLimit;
        var over = _cacheBytes > limit;
        var rows = new List<UIElement?>
        {
            Row("Image cache", Value(_sizesKnown ? $"{_cacheBytes / 1048576}MB / {limit / 1048576}MB" : "…", over ? Palette.Red : null),
                "Reader pages and thumbnails"),
            Row("Video Cache", Value(_sizesKnown ? Mb(_animBytes) : "…")),
        };
        if (over) rows.Add(StatusRow("\uE7BA", Palette.Red, "Image cache exceeds limit", Palette.Red, size: 12));
        rows.Add(ButtonRow("Delete image cache", DeleteImageCache, Palette.Red));
        rows.Add(ButtonRow("Delete Video Cache", DeleteVideoCache, Palette.Red));
        rows.Add(Row("Saved galleries", Value($"{_downloads} items")));
        rows.Add(ButtonRow("Delete all downloads", DeleteAllDownloads, Palette.Red));
        rows.Add(ButtonRow("Reset All Data (Factory State)", FactoryReset, Palette.Red,
            description: "Erase saved logins (cookies) / all downloads / cache / favorites / settings. Run before handing this PC to another user."));
        h.Children.Add(Card(rows));
    }

    private async void DeleteImageCache()
    {
        if (!await Dialogs.Confirm("Delete image cache",
                $"Delete image cache ({_cacheBytes / 1048576}MB)? Pages and thumbnails will be downloaded again when needed.",
                "Delete", destructive: true)) return;
        await Task.Run(ImageCache.Shared.ClearDisk);
        RecomputeSizes();
    }

    private async void DeleteVideoCache()
    {
        if (!await Dialogs.Confirm("Delete Video Cache",
                $"Delete the converted MP4 cache ({_animBytes / 1048576}MB)? It will be reconverted on next reader open.",
                "Delete", destructive: true)) return;
        if (ShellHooks.ClearAnimatedCache is { } clear) await Task.Run(clear);
        RecomputeSizes();
    }

    private async void DeleteAllDownloads()
    {
        if (!await Dialogs.Confirm("Delete download data", "Delete all downloaded galleries and metadata?", "Delete all", destructive: true)) return;
        if (ShellHooks.DeleteAllDownloads is { } del)
        {
            try { await del(); } catch (Exception e) { LogManager.Shared.Log("App", $"delete downloads failed: {e.Message}"); }
        }
        RecomputeSizes();
    }

    private async void FactoryReset()
    {
        if (!await Dialogs.Confirm("Reset All Data",
                "All saved logins (cookies), downloads, caches, favorites, and settings will be deleted. This operation cannot be undone.",
                "Delete All", destructive: true)) return;
        LogManager.Shared.Log("Security", "Full reset initiated by user.");
        // logins and cookies (site areas)
        if (ShellHooks.LogoutAll is { } logout)
        {
            try { await logout(); } catch (Exception e) { LogManager.Shared.Log("Security", $"logout failed: {e.Message}"); }
        }
        // every stored secret except the app PIN (iOS: the PIN lives in another Keychain service and survives)
        var pin = SecretStore.Get(PinManager.SecretKey);
        try
        {
            var dir = Path.Combine(AppPaths.Data, "secrets");
            if (Directory.Exists(dir)) foreach (var f in Directory.EnumerateFiles(dir)) File.Delete(f);
        }
        catch (Exception e) { LogManager.Shared.Log("Security", $"secret wipe failed: {e.Message}"); }
        if (!string.IsNullOrEmpty(pin)) SecretStore.Set(PinManager.SecretKey, pin);
        // downloads, caches
        if (ShellHooks.DeleteAllDownloads is { } del)
        {
            try { await del(); } catch (Exception e) { LogManager.Shared.Log("Security", $"delete downloads failed: {e.Message}"); }
        }
        await Task.Run(ImageCache.Shared.ClearDisk);
        ShellHooks.ClearAnimatedCache?.Invoke();
        // settings
        ReadHistoryStore.Clear();
        Prefs.Save();
        try
        {
            if (JsonNode.Parse(File.ReadAllText(AppPaths.Settings)) is JsonObject o)
                foreach (var key in o.Select(kv => kv.Key).ToList()) Prefs.Remove(key);
        }
        catch (Exception e) { LogManager.Shared.Log("Security", $"settings wipe failed: {e.Message}"); }
        Prefs.Save();
        LogManager.Shared.Log("Security", "Full reset completed. App should be restarted.");
        _advanced.Visibility = Visibility.Collapsed;
        RefreshAll();
        RecomputeSizes();
        await Dialogs.Alert("Reset All Data", "All data was deleted. Restart the app.");
    }

    // ---- 7.25 Download folder / External folders ----

    private void BuildDownloadFolder(StackPanel h)
    {
        h.Children.Add(Header("Download folder"));
        var path = Prefs.GetString(Keys.DownloadFolder);
        var set = path.Length > 0;
        var display = new TextBlock
        {
            Text = set ? path : $"Default ({AppPaths.DefaultDownloads})", FontFamily = Mono, FontSize = 12,
            TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, IsTextSelectionEnabled = true,
        };
        var rows = new List<UIElement?> { Row(display, null, "\uE896") };
        if (set && !Directory.Exists(path)) rows.Add(StatusRow("\uE7BA", Palette.Orange, "NAS not connected, using the default", Palette.Orange, size: 12));
        rows.Add(ButtonRow("Change...", ChangeDownloadFolder, glyph: "\uE8B7"));
        if (set) rows.Add(ButtonRow("Reset to default", async () =>
        {
            Prefs.Remove(Keys.DownloadFolder);
            Refresh("dlfolder");
            await Dialogs.Alert("Change download folder", "Restart the app to apply the change.");
        }, Palette.Red));
        rows.Add(CaptionRow("Only new downloads go to the new path. Existing downloads stay where they are (not moved). Restart the app to apply."));
        h.Children.Add(Card(rows));
    }

    private async void ChangeDownloadFolder()
    {
        var folder = await FilePickers.PickFolder();
        if (folder is null) return;
        Prefs.Set(Keys.DownloadFolder, folder);
        Refresh("dlfolder");
        await Dialogs.Alert("Change download folder", "Restart the app to apply the change.");
    }

    private void BuildExternal(StackPanel h)
    {
        h.Children.Add(Header("External folders"));
        var ext = ShellHooks.ExternalFolders;
        var rows = new List<UIElement?>();
        IReadOnlyList<ExternalFolderInfo> list = [];
        try { list = ext?.List() ?? []; } catch { }
        if (list.Count == 0) rows.Add(CaptionRow("None added"));
        foreach (var f in list)
        {
            var info = new StackPanel { Spacing = 2 };
            info.Children.Add(new TextBlock { Text = f.Name, TextTrimming = TextTrimming.CharacterEllipsis });
            info.Children.Add(Caption(f.Added.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) + (f.IsStale ? " · not reachable" : ""), size: 11));
            var trash = new Button { Content = new FontIcon { Glyph = "\uE74D", FontSize = 14, Foreground = Palette.Red }, Background = Clear, BorderThickness = new Thickness(0) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(trash, "Delete");
            var id = f.Id;
            trash.Click += (_, _) => { ext?.Remove(id); Refresh("external"); };
            var row = Row(info, trash, "\uEDA2");
            var del = new MenuFlyoutItem { Text = "Delete", Icon = new FontIcon { Glyph = "\uE74D" } };
            del.Click += (_, _) => { ext?.Remove(id); Refresh("external"); };
            row.ContextFlyout = new MenuFlyout { Items = { del } };
            row.Background = Clear;
            rows.Add(row);
        }
        var add = ButtonRow("Add folder...", AddExternalFolder, glyph: "\uE710");
        add.IsEnabled = ext is not null;
        rows.Add(add);
        rows.Add(CaptionRow("Adds external folders such as a NAS to the library by reference. Files aren't copied, so no Cort:EX storage is used."));
        h.Children.Add(Card(rows));
    }

    private async void AddExternalFolder()
    {
        if (ShellHooks.ExternalFolders is not { } ext) return;
        string? folder;
        try { folder = await FilePickers.PickFolder(); }
        catch (Exception e) { await Dialogs.Alert("External folder", $"Selection failed: {e.Message}"); return; }
        if (folder is null) return;
        try { await ext.Add(folder); }
        catch (Exception e) { await Dialogs.Alert("External folder", $"Failed to add folder: {e.Message}"); }
        Refresh("external");
    }

    // ---- 7.27 Safety Mode ----

    private void BuildSafety(StackPanel h)
    {
        var on = SafetyMode.IsEnabled;
        h.Children.Add(on ? Header("Safety Mode") : Header("Safety Mode", "\uE7BA", Palette.Red));
        h.Children.Add(Card(
            Row("Safety Mode", Toggle(on, OnSafetyToggled, "Safety Mode")),
            on ? StatusRow("\uEA18", Palette.Green, "Safety Mode ON — BAN prevention enabled", Palette.Green, bold: true, size: 12)
               : StatusRow("\uE7BA", Palette.Red, "Safety Mode OFF — BAN risk", Palette.Red, bold: true, size: 12),
            CaptionRow("With Safety Mode ON:\n• Parallel thumbnail connections: 6 (OFF: 20)\n• Thumbnail prefetch: up to 50 (OFF: 100)\n• Download URL resolving: 60s cooldown every 50 screens\n• Ban detection in fetchThumbData\n• 2s delay on all network requests\n\nImage downloads themselves (via H@H) keep normal speed in either mode.")));
    }

    private async void OnSafetyToggled(bool on)
    {
        if (on == SafetyMode.IsEnabled) return;
        if (on) SafetyMode.IsEnabled = true;
        else if (await Dialogs.Confirm("Turn off Safety Mode?",
                     "Turning Safety Mode off disables the anti-ban delays and rate limits. If your E-Hentai account gets banned, the service is unavailable for 1 hour (5 hours for a second ban the same day).\n\nImage downloads themselves aren't affected, but thumbnails, URL resolving and favorites fetching become much more likely to trigger a ban. Proceed at your own risk.",
                     "Turn OFF (at your own risk)", "Keep ON", destructive: true))
            SafetyMode.IsEnabled = false;
        Refresh("safety");
    }
}
