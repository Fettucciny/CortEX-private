# Porting rules (CortEX for Windows)

The iOS app (`EhViewer/`, Swift) is being ported to a WinUI 3 desktop app in `windows/CortEX.Windows`
(.NET 10, Windows App SDK 1.8, unpackaged, C#). The specs in this folder describe the iOS behaviour;
port it faithfully, adapted to a resizable desktop window (mouse, keyboard, touch).

## Build and run
- Build: in `windows/CortEX.Windows`, run
  `"C:\Program Files\dotnet\dotnet.exe" build -c Debug -p:Platform=x64` — must end with 0 errors.
- Run: `bin\x64\Debug\net10.0-windows10.0.22621.0\win-x64\CortEX.exe`. Start it and make sure it doesn't
  crash on launch or when your screens open (stop it afterwards). There is no UI test harness; logic
  that can be checked without UI (parsers, URL builders, query composition) should be checked with a
  small throwaway console run or careful review.
- Do not log in to any site and never type credentials. Anonymous requests to the real sites for
  checking parsers are fine, but keep them few and slow.

## Ownership (avoid merge conflicts)
Each area owns its folders. Only edit files you own, plus these shared exceptions:
- `CortEX.Windows.csproj`: you may ADD `<PackageReference>` lines (latest stable version that is at
  least two weeks old). Nothing else.
- `Services/Keys.cs`: you may APPEND constants in a block commented with your area name.
If you need a change in someone else's file (MainWindow, Shell, IReaderSource, another area), don't
make it: describe it in your final report.

| Area | Owns |
|---|---|
| nhentai | `Services/Nhentai/**`, `Views/Nhentai/**`, `Services/Common/AIContentFilter.cs` |
| E-Hentai | `Services/EHentai/**`, `Views/EHentai/**` |
| reader | `Views/Reader/**`, `Services/Reader/**` (except `IReaderSource.cs`), `Services/Imaging/**` |
| settings/shell | `Views/Settings/**`, `Services/Security/**`, `Services/Shell/**`, `App.xaml(.cs)`, `MainWindow.xaml(.cs)` (additive only) |
| library | `Views/Library/**`, `Services/Library/**`, `Services/Downloads/**` |
| core (lead) | everything else: `Services/*.cs`, `Services/Translation/**`, `Views/GalleryPage`, `Views/FavoritesPage`, `Services/Reader/IReaderSource.cs` |

## Shared building blocks (already there, use them)
- `Settings` (Services/Settings.cs): UserDefaults equivalent, iOS key names in `Keys`.
- `SecretStore`: Keychain equivalent (DPAPI). Never log secret values — lengths/status only.
- `LogManager.Shared.Log(category, message)`: use the iOS log categories and texts.
- `ImageCache.Shared`: encoded image bytes by URL (memory + disk), de-duplicated downloads.
- `AppPaths`: data folders under `%LOCALAPPDATA%\CortEX`.
- `Shell`: `SelectTab`, `Navigate(typeof(Page), param)` (pushes inside the current tab's back stack),
  `OpenReader(IReaderSource, startPage, LaunchRoute)`, `ShowToast`, `Alert`, `Confirm`, `OnUi`.
- `IReaderSource` (Services/Reader): what the reader needs from a gallery. Sites implement it.
- `ReadHistoryStore` (Services/ReadHistoryStore.cs): read marks, keys `nh:<id>` / `eh:<gid>`.
- Translation (Services/Translation): done by the lead; the reader drives `PageTranslationEngine`
  through `ITranslationPageSource`.
- History (browsing history, 500 per site) belongs to the library area and isn't written yet: put
  your history calls in one small hooks file in your area (no-op methods with a `// HISTORY:` comment
  saying what to record) so they can be wired later.

## UI conventions
- WinUI 3 Fluent controls, Mica window, light/dark theme resources (no hard-coded white/black
  backgrounds except the reader). English UI strings as written in the specs.
- Everything must scale with the window: gallery grids pick their column count from the available
  width (about 170–220 px per cell, aspect 2:3 covers), detail pages use a two-column layout when wide
  and one column when narrow, nothing assumes a phone screen.
- Mouse/keyboard equivalents: long-press → right-click (context menu or preview flyout), swipe → arrow
  keys / mouse wheel, pull-to-refresh → a Refresh button and F5.
- Load images off the UI thread (bytes from `ImageCache`, decode with `BitmapImage.SetSourceAsync` and
  `DecodePixelWidth` sized to the cell) and virtualize long lists (ItemsRepeater / GridView).

## Commit
Commit your work on your branch with a clear message ending in
`Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`. Never push. Never commit secrets,
cookies, tokens or personal data.

## Hidden test runs (required)
The user must never see the app's windows during automated testing (adult content). ALWAYS start the
app with the environment variable `CORTEX_HIDDEN=1` (PowerShell: `$env:CORTEX_HIDDEN='1'` before
`Start-Process`). The main window then opens off-screen, minimized, outside the taskbar/Alt+Tab.
Any extra window you create (login, WebView windows, dialogs in their own windows) must check
`MainWindow.IsHiddenTestRun` and stay hidden too (`AppWindow.Hide()` / off-screen). Never take
screenshots of the app and never open site pages in a visible browser.
