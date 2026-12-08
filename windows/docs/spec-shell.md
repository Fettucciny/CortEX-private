# Cort:EX for Windows: shell, navigation, settings and cross-cutting services

Porting spec for the C# / WinUI 3 app. It covers what the iOS sources do in `EhViewerApp.swift`, `ContentView.swift`, `Views/SettingsView.swift` and the services listed in section 0. You should be able to port from this document without reading the Swift.

Conventions:
- **Verbatim** means the exact English UI string. The English build shows its strings literally (see section 17), so copy them as they are.
- `UD:key` is a UserDefaults key. On Windows, keep the **same key names** (section 2.4).
- "Skip" means the feature is Apple-only and has no useful Windows equivalent. Leave it out.
- "Quirk" marks behaviour that is odd but real. Port it as is unless a note says otherwise.
- `{Data}` is the Windows data root. Use `ApplicationData.Current.LocalFolder` when packaged, or `%LOCALAPPDATA%\CortEX` when unpackaged. It replaces the iOS `Documents/` folder.

---

## 0. Source files covered

| iOS file | Section |
|---|---|
| EhViewerApp.swift | 1 Launch, 4 privacy screen |
| ContentView.swift | 3 Navigation, 5 Lock screen, 6 Overlays, 14 Character tab |
| Views/SettingsView.swift | 7 Settings, 14 Character Census |
| Services/UserDefaultsKeys.swift | 2 Keys |
| Services/LaunchRoute.swift | 3.6 |
| Services/CortexURLRouter.swift | 3.5 Deep links |
| Services/PINManager.swift, Views/PINInputView.swift, Services/BiometricAuth.swift | 5 Security |
| Services/SafetyMode.swift, EcoMode.swift, AIContentFilter.swift, AIFeatures.swift | 9 |
| Services/NetworkMonitor.swift, DeviceCapability.swift | 10 |
| Services/LogManager.swift, Views/LogViewerView.swift, Views/SyncLogView.swift, Services/Diagnostics.swift, DebugVitals.swift, TapDiagnostic.swift | 11 |
| Services/UpdateChecker.swift, BuildInfo.swift | 12 |
| Services/AppTips.swift, Views/WallpaperView.swift, BenchmarkView.swift, RainbowCornerBadge.swift, PressableButtonStyle.swift, Services/BarcodeScanner.swift | 13 |
| Services/TranslationService.swift, TranslationBridge.swift, Views/TranslatedCommentText.swift, Services/ServerTranslator.swift (+ ServerOCR settings) | 8 |
| Localizable.xcstrings | 17 |

---

## 1. App launch sequence

These steps run in order in `EhViewerApp.init()`, before the first UI appears.

| # | iOS action | Windows port |
|---|---|---|
| 1 | Force the UI language to English: `AppleLanguages = ["en"]`. | Set `ApplicationLanguages.PrimaryLanguageOverride = "en-US"` (packaged), or ship en-US resources only. |
| 2 | One-time migration: if `UD:englishDefaults.v1` is false, set `UD:translationLang = "en"` and then `englishDefaults.v1 = true`. | Same. |
| 3 | Register the background-download task. | Skip (the download spec owns this). |
| 4 | Start `MemoryPressureMonitor`. | Owned by the memory/cache spec. |
| 5 | Migration: if `UD:dlQualityMigrated2` is false and `downloadQualityMode` is missing or 0, set it to 2. Then set `dlQualityMigrated2 = true`. | Same. |
| 6 | Register defaults: `onlineQualityMode=2`, `downloadQualityMode=2`, `noFilterMode=false`, `preloadPlayback=true`, `boomerangMode=true`. These are read-time fallbacks and are not written to storage. | Implement as getter fallbacks in the settings service (section 2.4). |
| 7 | `ImageCache.cleanupOnLaunch()`, `GalleryExporter.cleanupOldExportFiles()`, then delete temp files whose names start with `gallery_webp_`, `CFNetworkDownload_`, `CoordinatedZipFile` or `bg-html-`. If anything was removed, log `App`: `cleanup tmp: N items, X MB`. | Clean `{Data}\tmp` (or `Path.GetTempPath()\CortEX`) of the same prefixes. |
| 8 | `KeychainService.migrateAccessibility()` | Skip. |
| 9 | In the background, cap `animated_cache` at 500 MB with LRU eviction (`WebPToMP4Converter.enforceCacheCap`). | Animation spec. |
| 10 | Log `CoreML`: `modelAvailable: <bool>`. | Log the availability of the Windows upscaler model. |
| 11 | Touch `AIFeatures.shared` (availability check). | Skip (section 9.4). |
| 12 | Request notification permission (alert, sound, badge). Log `Notification`: `auth granted: <bool>` or `auth error: …`. Foreground notifications show as banner + sound. | Call `AppNotificationManager.Default.Register()`. No prompt is needed. |
| 13 | Tips: on first launch (`UD:tipsShownOnce` false) reset the tip datastore, then set `tipsShownOnce = true`. Tips are shown immediately. | Section 13.1. |

These steps run when the window first appears:
- Set the notification delegate, then `LogManager.startFrameMonitor()`. The frame monitor only runs if debug logging is on (section 11.5).
- `ShikigamiEngine` start: a UDP telemetry beacon to a developer machine. It is gated on `UD:cortexProtocolUnlocked` and on a non-empty `UD:shikigamiDestination` ("IP:port"). **Skip** on Windows. You may keep the key for the hidden field (7.2).
- In the background: start `MainStallMonitor` and `MainBlockSampler` (11.5), warm the favourites caches (E-H + nhentai), prefetch cached favourites, and prewarm recent thumbnails.

Scene-phase handling (Windows mapping in section 4):
- active: set `CoreMLImageProcessor.isAppActive = true` and log `App`: `scene active`.
- any phase other than active: call `AnimatedPlaybackCoordinator.stopAll()` to stop all animation playback.

---

## 2. Settings storage

### 2.1 Keys from `UDKey` (exact strings, never rename)

| Key | Type | Default | Owner / UI |
|---|---|---|---|
| `autoSaveOnRead` | bool | false | Settings > Auto-save |
| `readingOrder` | int | 1 | Settings > Display (0=LTR, 1=RTL) |
| `readerDirection` | int | 0 | Settings > Display (0=vertical, 1=horizontal) |
| `onlineQualityMode` | int | 2 (registered) | Settings > Quality |
| `downloadQualityMode` | int | 2 (registered + migration) | Settings > Quality |
| `dlQualityMigrated2` | bool | false | migration flag |
| `hdrEnhancement` | bool | false | Settings > Quality |
| `imageEnhanceFilter` | bool | false | Settings > Quality |
| `aiImageProcessing` | bool | false | Settings > Quality |
| `personEnhancement` | bool | false | Settings > Quality |
| `denoiseEnabled` | bool | false | reader image settings (reader spec) |
| `noFilterMode` | bool | false (registered) | reader "No Enhancement Mode" (reader spec) |
| `useMetalPipeline` | bool | false | Settings > Image Processing Engine |
| `aiGenreClassification` | bool | false | AIFeatures (no UI) |
| `animPlaybackMode` | string | `"webp"` | Settings > Animation Playback (`webp` / `mp4`) |
| `animMaxConcurrentPlay` | int | (animation spec) | animation spec |
| `animationDialogDontAskDefault` | bool | true (AppStorage default in dialog) | animation-mode dialog |
| `webpPerfWarningSuppressed` | bool | false | section 10.2 |
| `preloadPlayback` | bool | true (registered) | Settings > Animation Playback |
| `boomerangMode` | bool | true (registered) | reader image settings |
| `translationMode` | bool | false | Settings > Real-time Translation |
| `translationLang` | string | `"en"` | target language |
| `translationSourceLang` | string | `"auto"` | source language |
| `translationEngine` | string | `"apple"` | `"apple"` or `"server"` |
| `translationServerURL` | string | `http://192.168.50.250:11434` (code default) | server engine |
| `translationServerModel` | string | `cortex-translate` | server engine |
| `translationGlossary` | string (multi-line) | `""` | server engine |
| `translationOCRURL` | string | `http://192.168.50.250:11435` (code default) | server engine |
| `tagTranslation` | bool | false | Settings > Search |
| `cortexProtocolUnlocked` | bool | false | hidden "CORTEX PROTOCOL" |
| `shikigamiDestination` | string | `""` | hidden, debug only |
| `cortex_character_ages` | dict<string,int> | {} | Character tab |
| `cortex_eh_tags_fetched` | bool | false | Character tab |
| `lastMemberID`, `lastPassHash`, `lastIgneous`, `lastNhCookies` | string | – | credential backup (auth spec). **Secrets: never log them.** |
| `biometricLockEnabled` | bool | false | Settings > Security |
| `appTheme` | int | 0 | Settings > Theme (0 System, 1 Dark, 2 Light) |
| `galleryListLayout` | string | `"grid"` | gallery list |
| `nhSortMode` | string | (nh spec) | nhentai browse |
| `excludeAIGenerated` | bool | false | toggles in GalleryList / AdvancedSearch / NhentaiSearch (section 9.3) |
| `libraryListLayout` | string | (library spec) | library |
| `downloadsCompletedSortOrderRaw` | string | (library spec) | library |
| `showAdvancedSettings` | bool | false | Settings |
| `gachaSkipEffect` | bool | false | For You / gacha |
| `tipsShownOnce` | bool | false | launch |
| `grayOutReadGalleries` | bool | true | Settings > Display |
| `readHistory.v1` | – | – | ReadHistoryStore |
| `ecoMode` | bool | false | Settings > ECO |
| `ecoLinkLowPower` | bool | false | Settings > ECO |
| `debugLogEnabled` | bool | false | Settings > Debug |
| `allowCellularDownload` | bool | false | Settings > Network |
| `com.kanayayuutou.cortex.abortAllOnLaunch` | bool | – | download spec |
| `com.kanayayuutou.cortex.autoSaveOnlyMigrated` | bool | – | download spec |
| `phoenixBackupDone` | bool | – | favourites backup |
| `localReaderBookmark_<gid>` | int | – | local reader (dynamic key) |

### 2.2 Keys used outside `UDKey` (same names)

| Key | Type | Default | Used by |
|---|---|---|---|
| `safetyMode` | bool | **true** (written on first read if missing) | SafetyMode |
| `updateCheckDisabled` | bool | false | update checker ("Never check again") |
| `updateSkippedTag` | string | – | update checker |
| `upstreamCheckDisabled` | bool | false | upstream-release toggle |
| `upstreamSkippedTag` | string | – | upstream checker |
| `upstreamLastCheck` | double (unix seconds) | 0 | upstream throttle |
| `nhHideBlacklisted` | bool | **true** (missing = true) | "Hide my blacklisted tags" |
| `nhBlacklistIDs` | int[] | [] | NhBlacklist |
| `nhBlacklistFetchedAt` | double | 0 | NhBlacklist (30-minute refresh) |
| `aiGeneratedTagIDs.nhentai` | int[] | [] (+ built-in 145703) | AIContentFilter |
| `englishDefaults.v1` | bool | false | launch migration |
| `tapDiagEnabled` | bool | false | cortex://debug/tap-diag |

### 2.3 Secrets (Keychain on iOS)

| iOS item | Windows |
|---|---|
| service `ehviewer_pin_code`, account `pin`: the 4-digit PIN in **plain UTF-8, not hashed**, accessible only when unlocked, this device only | `PasswordVault` resource `ehviewer_pin_code`, user `pin`, or a DPAPI-protected file (section 5.1) |
| service `com.kanayayuutou.EhViewer`, keys `ipb_member_id`, `ipb_pass_hash`, `igneous`, `nh_username`, `nh_password`, … | `PasswordVault` resource `com.kanayayuutou.EhViewer`, same user names (auth spec) |

### 2.4 Windows implementation advice
- Use one `SettingsService` with typed properties, a `Get<T>(key, fallback)` helper, and change notification (INotifyPropertyChanged), so views react the way `@AppStorage` does.
- Store the settings as JSON at `{Data}\settings.json`, written atomically. This works packaged or unpackaged and avoids the 8 KB per-value limit of `LocalSettings`, which the glossary and ages dictionary could exceed.
- "Missing" is different from "false" for `safetyMode` and `nhHideBlacklisted`. Keep that distinction (nullable reads).

---

## 3. Navigation structure

### 3.1 Tabs (iOS `TabView`, `selectedTab` index)

| Index | Title (verbatim) | SF Symbol | Segoe Fluent Icons suggestion | Opens |
|---|---|---|---|---|
| 0 | Gallery | `photo.on.rectangle.angled` | `PhotoCollection`/`Pictures` E8B9 | GalleryListView (E-H + nhentai browse; gallery spec) |
| 1 | Favorites | `heart.fill` | `HeartFill` EB52 | FavoritesView (favourites spec) |
| 2 | For You | `sparkles` | no Segoe glyph. Use Fluent System Icons `Sparkle`, or `Lightbulb` EA80 | ForYouView (recommendations + gacha) |
| 3 | Library | `books.vertical.fill` | `Library` E8F1 | DownloadsView. **Badge** = `DownloadManager.activeDownloadCount` (hidden when 0) |
| 4 | History | `clock.arrow.circlepath` | `History` E81C | HistoryView |
| 5 | Favorite Character Management | `person.2.fill` | `People` E716 | CharacterManagementTab (section 14) |
| 6 | Settings | `gearshape.fill` | `Settings` E713 | SettingsView (section 7) |
| 7 | Wishlist | `bookmark.fill` | `Bookmarks` E8A4 | WishlistView (wishlist spec; uses the barcode scanner, 13.6) |

- On iPhone, a TabView with more than 5 tabs shows the first 4 plus a system "More" list. On iPad all 8 are shown. Mac Catalyst uses a custom top bar with tabs 0–6 only (no Wishlist). Each item there is an icon (12 pt) plus a title (13 pt). The selected item has an accent foreground and a 15% accent rounded background (radius 6). The Library badge there is a red capsule with a white 10 pt semibold count.
- **Windows recommendation:** use `NavigationView` with a left pane (`PaneDisplayMode=Auto`). Menu items in the order 0,1,2,3,4,5,7. Put Settings (6) in the footer, either as the built-in settings item or a custom footer item. Keep the integer indices internally, because notifications switch tabs by index (3.3). Show the Library count with an `InfoBadge` (Value = count, collapsed when 0).
- The login sheet (`LoginView`) can be presented from any tab when `authVM.showingLogin` is true. Use a ContentDialog or a modal window (auth spec).

### 3.2 Root layering (back to front)

1. Main content: the tabs. While the lock screen is shown and the lock is active, it is disabled and has opacity 0.
2. The lock screen (section 5.3), with an opacity transition.
3. Overlays (section 6): danger border, green flash, debug HUD (top-right), import toast, ECO pill, Offline pill.
4. Alerts: cellular prompt (10.1) and update prompts (12.3).
5. Full-screen covers for `cortex://` readers (3.5).
6. The privacy screen (section 4), a separate top-most window on iOS.

The color scheme comes from `appTheme` (section 15).

### 3.3 In-app navigation notifications

| Notification | Posted by | Effect |
|---|---|---|
| `Cortex.navigateToSettingsTab` | NhentaiDetailView (needs login/API key), NhentaiReaderView | animate `selectedTab = 6` |
| `Cortex.navigateToDownloadsTab` | GalleryDetailView / NhentaiDetailView when a download starts | `selectedTab = 3` |
| `cortexSearch` (object = query string) | `cortex://search?q=` | gallery list listens and runs the search |

On Windows, use a messenger (for example `WeakReferenceMessenger` from CommunityToolkit.Mvvm) with the same three messages.

### 3.4 Opening files (.cortex / .zip)

- iOS registers `.cortex` (UTI `com.kanayayuutou.cortex.gallery`, conforms to zip; MIME `application/x-cortex-gallery`; "Cort:EX Gallery Archive"; Owner rank) and `public.zip-archive` (Viewer, Alternate rank).
- On open, any URL whose extension is `cortex` or `zip` goes through these steps:
  1. Toast "Importing..." and log `Export`: `onOpenURL: start import url=<filename>`.
  2. Run `GalleryExporter.importFromZip(url)` on a background thread.
  3. On success: toast "Import complete" and animate to tab 3. On failure: toast "Import failed".
  4. Remove the toast after 2 s.
- **Windows:** declare file-type associations `.cortex` (and optionally `.zip`) in `Package.appxmanifest`. Handle `ExtendedActivationKind.File` in `App.OnLaunched` and on redirected activations. Make the app single-instance with `AppInstance.FindOrRegisterForKey("main")` plus `RedirectActivationToAsync`.

### 3.5 Deep links: the `cortex://` scheme (debug/automation)

Registered scheme: `cortex` (URL name `com.kanayayuutou.cortex.debug`). The routing key is `host` when the path is empty, otherwise `host + "/" + path-without-leading-slash`. Query items are parsed into a string dictionary; a missing value becomes `""`. Every call logs `CortexURL`: `received key=<key> params=<dict>`. Unknown keys log `unknown action: <key>` and return false.

| Exact pattern | Params | Behaviour (log category: text) |
|---|---|---|
| `cortex://debug/marker?text=…` | text | log `Marker`: `<text>` |
| `cortex://debug/dump-state` | – | log `State` lines: `--- STATE DUMP ---`, `docs=<path>`, `cache=<bytes>B exists=<bool>` (Documents/EhViewer/cache), `animCache=…` (Documents/animated_cache), `downloads=…` (Documents/EhViewer/downloads) |
| `cortex://debug/set-default?key=K&value=V` | key, value | if V parses as Int, store int; else if `true`/`false`, store bool; else store string. Log `set-default K=V`. Missing key or value logs `set-default: missing key/value` and returns false. |
| `cortex://debug/tap-diag` | – | set `tapDiagEnabled=true` and attach the tap-diagnostic recognizer (11.6). Windows: skip or no-op. |
| `cortex://debug/disk-space` | – | log `DiskSpace`: `SSD free=<GB, 2dp>GB staging=<GB>GB safetyLimit=70%`, then `  staging/<gid> = <MB, 1dp>MB` for each entry in Documents/EhViewer/dl_staging |
| `cortex://action/cache-clear` | – | delete `Documents/EhViewer/cache` and `Documents/animated_cache`. Log `cache cleared (EhViewer/cache + animated_cache)`. |
| `cortex://action/log-rotate` | – | move `ehviewer.log` to `ehviewer.log.old` (old one deleted first). Log `log rotated (.log → .log.old)`. |
| `cortex://action/finalize-staging?gid=X` | gid (int) | `DownloadManager.moveStagingToFinalDest(gid)`. Logs `finalize-staging: triggered gid=X` / `done gid=X`; a bad gid logs `finalize-staging: missing/invalid gid`. |
| `cortex://reader/online?gid=X&token=Y[&page=Z][&host=exhentai\|ehentai]` | gid int (required), token non-empty (required), page default 0, host default `exhentai` | Opens the online reader full screen (see below). Missing values log `online reader: missing gid/token`. |
| `cortex://reader/local?gid=X[&page=Y]` | gid required, page default 0 | Opens the local reader full screen. If the gid is not downloaded, show the text `Local gallery not found for gid=<gid>` and log `local reader meta missing gid=<gid>`. |
| `cortex://reader/play?readerID=R&page=N` | both required | `AnimatedPlaybackCoordinator.toggle(readerID:R, index:N)` |
| `cortex://reader/clear-override?gid=X` | gid | `DownloadManager.setReaderModeOverride(gid, nil)` |
| `cortex://reader/close` | – | close both cortex readers (set the bus values to null) |
| `cortex://search?q=…` | q | post `cortexSearch` with q |
| `cortex://external/list` | – | log `external/list: count=N` and per folder `  id=<uuid> name=<name>[ STALE]` |
| `cortex://external/remove?id=<UUID>` | id | remove the external folder |
| `cortex://external/rescan` | – | `ExternalFolderManager.rescanAll()` |

Reader presentation for `reader/online`:
- `CortexCommandBus.openOnlineReader` is set. A full-screen `GalleryReaderView` opens with a stub `Gallery`: title `(cortex debug)`, pageCount 999, rating 0, no cover or tags. Host is `.exhentai` when `host == "exhentai"`, otherwise `.ehentai`. Also pass initialPage and route `urlSchemeOnline`.
- Log `Diag`: `busOnlineReader id <old>→<new>` on every change.

Windows: register the protocol `cortex` in the manifest (`windows.protocol`) and handle `ExtendedActivationKind.Protocol`. Map the `Documents/...` paths to `{Data}\...`. Present the readers in a full-screen overlay or a separate window bound to an `ICortexCommandBus` with `OpenOnlineReader` / `OpenLocalReader` observable properties.

### 3.6 `LaunchRoute` (reader entry routes)

This enum has **no default value**. Every reader open must pass one. The reader logs (and telemetry sends) `ROUTE <route> gid=… reader=… dir=…`. Values (raw = name):

- Library (local): `libraryCardTile`, `libraryCardRead`, `libraryCardJacket`, `libraryDetailSheet`, `libraryLiveDL`, `libraryPreviewOverlay`
- Online E-H: `onlineList`, `onlineDetail`, `onlineHistory`, `onlineFavorites`, `onlineTagSearch`
- nhentai: `nhList`, `nhDetail`, `nhDetailPreview`, `nhHistory`, `nhFavorites`
- URL scheme: `urlSchemeOnline`, `urlSchemeLocal`

Port it as a C# `enum LaunchRoute` with a required constructor parameter on the reader view-models.

---

## 4. App-switcher privacy screen and lifecycle mapping

iOS behaviour:
- When the app is about to resign active (`willResignActive`, i.e. the app switcher), a separate window is placed above alerts.
- That window contains a full-screen `systemThickMaterialDark` blur, plus a centered vertical stack (spacing 12):
  - SF `eye.slash.fill` at 50×50, gray at alpha 0.6.
  - The label "Cort:EX", 22 pt bold, gray at alpha 0.5.
- On `didBecomeActive` the window is removed.
- Separately, ContentView locks on `background` (section 5.3).

Windows mapping (recommended):

| iOS phase | Windows trigger | Action |
|---|---|---|
| inactive (switcher) | `Window.Activated` with `WindowActivationState.Deactivated` (optional, controlled by a setting such as "Hide content when window loses focus", default off). Always on minimize (`AppWindow.Changed` when `OverlappedPresenter.State == Minimized`). | Show a privacy overlay: a top-most Grid over all content with an `AcrylicBrush` (dark tint, or opaque #1C1C1E as a fallback), glyph `Hide` ED1A at 50 px and gray 60%, and "Cort:EX" at 22 px bold, gray 50%. |
| background | Minimize, session lock (`WTSRegisterSessionNotification` / `SystemEvents.SessionSwitch` SessionLock), or system suspend | `BiometricAuth.Lock()` and show the lock screen |
| active | Window activated / restored | Hide the privacy overlay. If the lock is active and the app is not unlocked, call `Authenticate()`. |

Optional hardening: `SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)` keeps the content out of screenshots and thumbnails.

Orientation locking (portrait while locked or in the wallpaper) is iOS-only. Skip it.

---

## 5. Security: PIN, biometrics, lock screen

### 5.1 PINManager

- Exactly 4 digits. `SetPIN` rejects anything else and returns false.
- Storage: plain text in the Keychain (2.3). **It is not hashed in the original.**
  - Windows: store it with DPAPI (`ProtectedData.Protect`, CurrentUser scope) or `PasswordVault`.
  - Optional improvement (not in the original): store `PBKDF2-SHA256(pin, 16-byte salt, 100k iterations)` and compare in constant time. Behaviour must stay identical.
- `HasPIN` is true when a stored PIN exists.
- `Verify(pin)`:
  1. If locked out, return false.
  2. If no PIN is stored, return false.
  3. On a match, set failedAttempts=0, clear lockoutEnd, and return true.
  4. On a mismatch, increment failedAttempts. When it reaches **3**, set `lockoutEnd = now + 30 s` and reset `failedAttempts = 0`. Return false.
- `IsLockedOut` is `now < lockoutEnd`. `LockoutRemaining` is `max(0, ceil(lockoutEnd - now))` seconds.
- The lockout state is **in memory only**. Restarting the app clears it. Quirk: keep it.
- `VerifyCurrentPIN(pin)` is a plain comparison with no attempt counting. Used by Change PIN.
- `RemovePIN()` deletes the PIN and resets the counters. No confirmation and no current-PIN check (quirk).

### 5.2 BiometricAuth: Windows Hello mapping

- Published state:
  - `isUnlocked` (starts false)
  - `authFailed`
  - `showPINInput`
  - `faceIDFailCount`
  - `unavailableReason` (string?)
  - a private `isAuthenticating`, `retryAfterCancel`, and `maxFaceIDAttempts = 2`
- `IsEnabled` reads and writes `UD:biometricLockEnabled`.
- `IsLockActive = IsEnabled || PIN.HasPIN`.

`Authenticate()`:
1. If the lock is not active, set `isUnlocked = true` and return.
2. If `faceIDFailCount >= 2` and a PIN exists, set `showPINInput = true` and return.
3. If biometrics are enabled:
   1. If an authentication is already running, return. This guards against a duplicate call on launch.
   2. If `canEvaluate` fails (Windows: `UserConsentVerifier.CheckAvailabilityAsync() != Available`):
      - Set `unavailableReason`:
        - not available / disabled by policy: "Face ID is off for this app. Turn it on in iOS Settings → Apps → CortEX → Face ID." On Windows say "Windows Hello is turned off or not available on this PC."
        - not enrolled (`NotConfiguredForUser`): "Face ID isn't set up on this iPhone." On Windows say "Windows Hello isn't set up for this account."
        - lockout: "Face ID is locked after too many tries. Unlock your iPhone with its passcode first."
        - otherwise: the system error text.
      - Log `BioAuth`: `canEvaluatePolicy=false code=… …`.
      - If a PIN exists, set `showPINInput = true`.
      - Set `authFailed = true` and return.
   3. Clear `unavailableReason`, set `isAuthenticating = true`, and prompt with the reason **"Unlock app"**. iOS also sets the fallback button title "Unlock with PIN". Windows: `UserConsentVerifier.RequestVerificationAsync("Unlock app")`; pass the window handle via `UserConsentVerifierInterop.RequestVerificationForWindowAsync(hwnd, …)` in WinUI 3.
   4. Result handling (on the UI thread, `isAuthenticating = false`):
      - **Verified**: unlocked, `authFailed = false`, `showPINInput = false`, `faceIDFailCount = 0`.
      - **System or app cancel** (Windows: `Canceled` while the window was not foreground): `authFailed = false`. If `retryAfterCancel < 2`, increment it and retry after 0.5 s if still locked.
      - **User cancel / user fallback** (Windows: `Canceled` while focused): `authFailed = true`. iOS shows the PIN screen only on fallback. Windows has no fallback button, so do not auto-show the PIN screen on cancel; the "Unlock with PIN" button covers it.
      - **Other failure** (Windows: `RetriesExhausted`, `DeviceBusy`, …): `faceIDFailCount++`, `authFailed = true`. If the count is ≥ 2 and a PIN exists, set `showPINInput = true`.
      - Log `BioAuth`: `evaluatePolicy failed code=<n>`.
4. Otherwise (PIN-only lock): set `showPINInput = true`.

Other operations:
- `EnableWithCheck(completion)` is used by the Settings toggle.
  - If biometrics are unavailable, set `IsEnabled = false` and call the completion with false and a message:
    - "Face ID isn't allowed for this app. Turn it on in iOS Settings → Apps → CortEX → Face ID." (Windows: "Windows Hello isn't available on this PC.")
    - "Face ID isn't set up on this iPhone." (Windows: "Windows Hello isn't set up for this account.")
    - else the system text or "Face ID isn't available."
  - Otherwise run one verification with the reason "Unlock app". Set `IsEnabled = success` and call the completion with success and either null or (error text or "Face ID check failed.").
- `RetryFaceID()`: failCount=0, showPINInput=false, authFailed=false, then `Authenticate()`.
- `PinVerified()`: unlocked, authFailed=false, showPINInput=false, failCount=0.
- `Lock()`: only if the lock is active. retryAfterCancel=0, isUnlocked=false, authFailed=false, showPINInput=false, failCount=0.
- Biometry naming: `faceid` → "Face ID", `touchid` → "Touch ID", otherwise "Passcode". Windows: always "Windows Hello" with glyph `Fingerprint` E928 (or `Contact` E77B for a face icon). Without Hello, use `Lock` E72E and "Passcode".

### 5.3 Lock screen (ContentView)

`showLockScreen` starts true. The lock UI renders only when `showLockScreen && IsLockActive`.

Lifecycle:
- **onAppear**: `showLockScreen = !isUnlocked`. If the lock is active and the app is locked, call `Authenticate()`.
- **background**: call `Lock()`, set `showLockScreen = true` and blur = 30.
- **active**: if the lock is active and the app is locked, call `Authenticate()`.
- **On unlock**: animate the blur from 30 to 0 (ease-out 0.3 s). After **1.8 s**, fade the lock screen out (0.2 s) and stop the animation timer. The user sees the sharp cover wall for about 1.8 s.

Background:
- An infinite upward-scrolling wall of cached favourite covers.
- Images: up to 20. Take nhentai favourites first (shuffled, cover in image cache), then fill from E-H favourites (shuffled). With no images there is no wall, only black.
- Grid: 4 columns. `tileW = width/4`, `tileH = tileW*1.4`. `rows = max(12, ceil(height*3/tileH))`. Images repeat in index order (`images[i % count]`).
- Each frame the offset decreases by 0.5 px. A tile that scrolls above `-tileH` moves down by `totalH = maxY-minY+tileH`. Windows: drive this from `CompositionTarget.Rendering`, or better a Composition `ScalarKeyFrameAnimation` on a vertical offset.
- Then: Gaussian blur radius 30 (Windows: Win2D `GaussianBlurEffect` or a `CompositionEffectBrush`; animate BlurAmount), then black at 30% over the whole screen.

Biometric screen (`showPINInput == false`), a VStack with spacing 24, centered:
1. Biometry icon at 60 pt, white 70%.
2. "Cort:EX": title, bold, white.
3. The greeting: caption, white 50%, chosen randomly when the screen appears (table below).
4. If `unavailableReason` is set, show it as an orange caption, centered, with 32 px horizontal padding. Otherwise, if `authFailed`, show "Authentication failed" as a red caption.
5. Buttons (VStack, spacing 12, max width 240, corner radius 12):
   - If `authFailed && HasPIN`: "Unlock with PIN" (icon `lock.fill`, headline, padding, blue background, white text). Sets `showPINInput = true`.
   - Always: label = `authFailed ? "Retry with <biometryName>" : "Unlock"` with the biometry icon, subheadline, vertical padding 10. Background is gray 15% with primary text when failed, otherwise blue with white text. Calls `Authenticate()`.

Greeting table (English build; the hour picks the row, then a random entry):

| Hours | Messages |
|---|---|
| 5–8 | "Good morning", "Early bird!", "Morning read?" |
| 9–11 | "Good morning", "What shall we read?" |
| 12–13 | "Lunch break?", "A quick read?" |
| 14–16 | "Good afternoon", "Maybe something good" |
| 17–20 | "Welcome back", "Evening read?" |
| 21–23, 0 | "Still up?", "How about a pick?", "Night owl?" |
| 1–4 | "It's late...", "Time to sleep?", "Take care" |

The source also contains ja/zh/ko/fr/de/es tables, but they are unused because the language is hard-coded to "en".

PIN screen (`showPINInput == true`), a VStack with spacing 16:
- If locked out, show the lockout view:
  - `lock.trianglebadge.exclamationmark` at 50 pt, red (Windows `Warning` E7BA in red).
  - "PIN Locked": title3, semibold.
  - "Retry in N seconds": caption, secondary.
  - Quirk: on iOS the countdown only re-renders by accident. On Windows, tick it every 1 s and switch back to the keypad when it expires.
- Otherwise:
  - `PINInputView(title: "Enter PIN")`. On complete: if `Verify` succeeds, call `PinVerified()`. Otherwise recreate the input (clear the dots).
  - If `failedAttempts > 0`, show "Wrong PIN (N attempts left)" with `N = 3 - failedAttempts` as a red caption.
- If `unavailableReason` is set, show it as an orange caption.
- If biometrics are enabled, show a button "Retry with <biometryName>" (gray 15%, primary) that calls `RetryFaceID()`.

### 5.4 PINInputView (reusable control)

- VStack, spacing 32. Title: title3, semibold.
- 4 dots: 16×16 circles with a 2 px stroke in `dotColor` (primary), filled when `index < pin.Length`. Spacing 16.
- Keypad: rows 1-2-3, 4-5-6, 7-8-9, then [empty 72×72, "0", delete key]. Row spacing 12, column spacing 20.
  - Each digit is a 72×72 circle with a gray 15% fill and "title" font, medium weight.
  - The delete key uses `delete.left` (Windows `Back` E72B) at title2 size.
  - Haptic tick on press. Skip on Windows.
- When the 4th digit is entered, call `onComplete(pin)` after 0.1 s.
- Defined but never called in the current flow: `showError()`. It turns the dots red, shakes them by -10 px ×4 and clears after 0.5 s. You may wire it to wrong-PIN feedback on Windows (optional).
- **Windows addition:** accept keyboard digits 0–9 and numpad digits, Backspace, and focus on show.

### 5.5 PINSetupView (sheet)

- Title "Change PIN" when changing, otherwise "Set PIN". Toolbar button "Cancel". A red caption error area sits at the top.
- Phases:
  1. `enterCurrent` (change only): "Enter current PIN". Wrong → "Wrong PIN".
  2. `enterNew`: "Enter new PIN" (change) or "Set PIN" (new).
  3. `confirm`: "Re-enter to confirm".
     - Mismatch → "PINs don't match", back to `enterNew`.
     - Save failure → "Failed to save", back to `enterNew`.
     - Success → `onDone()`, then dismiss.
- When setting a new PIN (not a change), start at `enterNew`.

---

## 6. Global overlays (ContentView)

| Overlay | Condition | Look / behaviour | Windows |
|---|---|---|---|
| Danger border | `!SafetyMode.IsEnabled` | Rounded rect stroke, **red**, 2.5 pt, around the whole screen. Corner radius = display corner radius (iPhone ≈55, iPad 20, other 10). Opacity pulses 0.5↔1.0, ease-in-out 1.5 s, autoreverse, forever. Not hit-testable. | `Border` over the root with `BorderThickness=2.5`, CornerRadius 8 (Win11 window corner), `IsHitTestVisible=false`. Animate opacity with a Storyboard (AutoReverse, RepeatBehavior Forever). |
| Green "safe again" flash | Safety goes from OFF to ON | Same rect, **green** 2.5 pt. Timeline: t0 fade in 0.4 s (ease-in), t0.4 fade out 0.4 s (ease-out), t0.9 fade in 0.4, t1.3 fade out 0.4, t1.7 removed. | Storyboard with key frames |
| Debug vitals HUD | `debugLogEnabled` | Top-right, padding top 48 / right 8, not hit-testable (11.4) | same |
| Import toast | while `importToast != null` | Top, padding top 60. Subheadline bold white text, padding 20×12, green 90% capsule. Moves in from the top with a fade, ease-out 0.3 s. | InfoBar-like custom capsule |
| ECO pill | `EcoMode.IsEnabled` | Top center, padding top 55. HStack(4): `leaf.fill` caption2 + "ECO" caption2 bold. Green foreground, green 15% capsule background, padding 10×3. | Fluent System Icons `Leaf`/`LeafOne`, or text only |
| Offline pill | `NetworkMonitor.ShowOfflineBanner` | Top, padding top 75 if ECO is on, otherwise 55. `wifi.slash` + "Offline" (caption2 bold), white on red 85% capsule, padding 12×4. Move from top + fade, 0.3 s. | glyph `NetworkOffline` F384 (verify) or `WifiWarning4` |
| Cellular alert | `NetworkMonitor.ShowCellularPrompt` | Section 10.1 | ContentDialog |

---

## 7. Settings screen

The settings screen is a `Form` in a `NavigationStack` titled **"Settings"**. Sections appear in the order below. Captions are `.caption2` in a secondary color unless stated. On appear, cache sizes are recomputed.

**Windows:** use a `ScrollViewer` with a StackPanel of `SettingsCard`/`SettingsExpander` (CommunityToolkit.WinUI.Controls), or `ToggleSwitch`/`ComboBox`/`RadioButtons` with section headers. Segmented pickers map to `RadioButtons` (horizontal) or a `Segmented` control (CommunityToolkit). Destructive buttons use red text. Confirmation alerts become `ContentDialog`s with the same title, message and button texts. A red ("Delete"/destructive) primary button maps to the PrimaryButton with an accent-red style; "Cancel" maps to CloseButton.

### 7.1 Section "Info"

| Row | Control | Key / state | Behaviour |
|---|---|---|---|
| Version | label + value `AppVersion.displayName` (caption, monospaced) | value red RGB(0.85,0.10,0.15) = `#D91A26` when `cortexProtocolUnlocked`, else secondary | Hidden unlock: each tap increments a counter (ignored once unlocked). At 4–6 taps there is a light haptic; at 7 taps set `cortexProtocolUnlocked = true` with a heavy haptic and show an alert (title "CORTEX PROTOCOL", message `">> HIDDEN SUBSYSTEM UNLOCKED\n>> AGE VERIFICATION: ONLINE\n>> ACCESS LEVEL: ELEVATED\n\n// Age features were added to character management"`, button "ACKNOWLEDGE"). When unlocked, the context menu (Windows: right-click `MenuFlyout`) offers "Disable CORTEX PROTOCOL" (destructive, icon lock). It sets false and resets the counter. |
| (only if unlocked) SHIKIGAMI target | TextField, placeholder "SHIKIGAMI target IP:port", footnote monospaced, no autocaps or autocorrect, antenna icon | `shikigamiDestination` | On submit, restart telemetry. **Windows: skip** (the telemetry is skipped), or keep it as an inert field. |
| Notify about original Cort:EX releases | Toggle | inverse of `upstreamCheckDisabled` (default ON) | 12.2 |
| Check for updates | Button: label + trailing `arrow.triangle.2.circlepath` icon (Windows `Sync` E895), or a spinner while checking; disabled while checking | – | Runs `fetchLatest()` (12.1). No result → message "Check failed. Check your connection.". Newer → "Cort:EX <tag> is available in SideStore (My Apps → Update).\nInstalled: <installed>" with the button "Open SideStore". Otherwise → "Up to date (<installed>)". Alert title "Updates", button "OK" (cancel). |

`AppVersion.displayName` = `"Cort:EX <installed> (based on <releaseTag with "v02a-f" replaced by "ver.02a f">)"`. Example: `Cort:EX 1.0.28 (based on ver.02a f47)`. `releaseTag = "v02a-f47"`. On Windows `installed` comes from `Package.Current.Id.Version` as `Major.Minor.Build`, or from the assembly informational version.

### 7.2 Section (no header): support

- Button "Support Development (Patreon)": `heart.fill` in pink, primary text, trailing `arrow.up.right` caption secondary (Windows `OpenInNewWindow` E8A7).
- Opens `https://www.patreon.com/c/Cielchan` with `Launcher.LaunchUriAsync`. This is the upstream developer's public page, a code constant.

### 7.3 Section "E-Hentai"

- Logged in: green `checkmark.circle.fill` + "Logged in", then the destructive button "Logout" (`authVM.logout()`).
- Not logged in: red `xmark.circle.fill` + "Not logged in", then the button "Login", which shows the login sheet. The auth spec owns the flow.

### 7.4 Section "nhentai"

- Logged in: orange check + "Logged in", then the destructive button "Logout" (clears the nhentai cookies).
- Not logged in: secondary x + "Not logged in", then the button "Log in to nhentai" (NhentaiLoginView sheet; refresh the state on close and on the `nhentaiLoginStateChanged` notification).
- CDN status row:
  - `shield.checkered` green + "CDN Verified" when a `cf_clearance` cookie exists.
  - Otherwise `exclamationmark.shield` orange + "CDN Not Verified".
  - The button "CDN Auth (for image DL)" is secondary when verified, orange otherwise, and opens NhentaiCDNVerifyView (nhentai spec; Windows: WebView2 page).

### 7.5 Section "nhentai API key" (header), with footer

- If a key is saved:
  - `key.fill` green + "API key saved", with a spinner while checking.
  - "Test API key" (disabled while checking) gives the status "Works", "Couldn't reach nhentai" or "nhentai rejected the key (HTTP <code>)".
  - "Remove API key" (destructive) saves "" and clears the status.
- Password field, placeholder "Replace with a new API key" if one is saved, otherwise "Paste your API key". No autocaps.
- "Save API key" is disabled when the trimmed input is empty or a check is running. It calls `checkAPIKey`: `GET https://nhentai.net/api/v2/user` with the header `Authorization: Key <key>` through the nhentai bridge, then maps the status:
  - 200: save the key (Keychain / PasswordVault), clear the input, status "Works: key saved", force a blacklist refresh.
  - 401/403: "nhentai rejected this key (HTTP <code>). It was not saved."
  - 0 (no response): "Couldn't reach nhentai. Try again."
  - other: "nhentai returned HTTP <code>. The key was not saved."
  - The status text is green if it starts with "Works", orange otherwise (caption).
- Link "Create an API key on nhentai.net" → `https://nhentai.net/user/settings#apikeys`.
- Toggle "Hide my blacklisted tags" → `nhHideBlacklisted` (default true). See 9.3.
- Footer (verbatim): "Used for favorites sync, the favorite button and nhentai's higher rate limits; the website login stays as a fallback. The key is stored in the iPhone Keychain and never shown in logs. The blacklist is the one set on your nhentai account." On Windows replace "iPhone Keychain" with "Windows Credential Locker".
- **Never log the key.**

### 7.6 Section "nhentai login info" (header), with footer

- TextField "Username or email" and a password field "Password", with an eye / eye.slash button that toggles plain or secure entry (Windows: `PasswordBox` with `PasswordRevealMode`).
- Button "Save" (prominent) saves Keychain `nh_username` + `nh_password`, then shows "Saved ✓" for 2 s.
- Button "Clear" (destructive) deletes both entries and empties the fields.
- Both buttons are disabled when both fields are empty.
- "Copy Username" (`doc.on.doc`) and "Copy Password" (`key`) appear when the respective field is non-empty and copy it to the clipboard.
- Footer: "When saved, fields are auto-filled when the login screen opens. Cloudflare bypass and pressing the login button are manual."

### 7.7 Section "Theme"

- Segmented picker "Theme" → `appTheme`: "System"=0, "Dark"=1, "Light"=2 (section 15).

### 7.8 Section "Display"

| Row | Control | Key | Values / default | Effect |
|---|---|---|---|---|
| Reading Direction | segmented | `readerDirection` | "Vertical Scroll"=0 (default), "Horizontal Paging"=1 | reader layout |
| Binding (only if direction = 1) | segmented | `readingOrder` | "Left to Right"=0, "Right to Left"=1 (default) | page order |
| "Reset Animated Gallery Mode Choices" | button, orange | – | caption "Clears the saved horizontal/vertical choice for every gallery containing animated WebP." | Confirm alert (title = button text, message "All saved horizontal/vertical choices for galleries containing animated WebP will be deleted. The dialog will appear again the next time you open the reader.", buttons "Reset" destructive, "Cancel"). Then `DownloadManager.resetAllReaderModeOverrides()` and `animationDialogDontAskDefault = true`. |
| Gray out read works | toggle | `grayOutReadGalleries` | default **true** | caption "Shows titles of works you've opened in the reader in gray. Turning this off doesn't delete the read history." |
| "Clear read history" | button, red | – | caption "Deletes the read history of every work opened in the reader and shows them all as unread." | Alert "Clear read history", message "Deletes <ReadHistoryStore.count> read records and marks everything unread. This can't be undone.", buttons "Clear all" destructive, "Cancel". Then `ReadHistoryStore.clearAll()`. |

### 7.9 Section "Favorites"

- Row "Cache count", value "<n> items" (E-H favourites cache count).
- Button "Reload all favorites", caption "Fetches all pages from server. Takes time and may cause BAN."
  - Alert "Reload all favorites", message "Fetch all pages from server. May cause BAN. Continue?", buttons "Execute" / "Cancel".
  - Runs `FavoritesViewModel.fullRefreshFromServer()`.
  - While loading, a centered overlay shows a progress view "Fetching favorites... <totalLoaded>" on ultra-thin material, radius 12.

### 7.10 Section "Quality Settings"

| Row | Control | Key | Values (tag=label) | Default |
|---|---|---|---|---|
| Online Quality | menu picker | `onlineQualityMode` | 0 "Low Quality", 1 "Low + Super Resolution", 2 "Standard", 3 "Standard + Filter" | 2 |
| Downloaded Quality | menu picker | `downloadQualityMode` | 0 "Standard", 1 "Standard + Filter", 2 "Ultimate" | 2 |
| Image Enhancement Filter | toggle | `imageEnhanceFilter` | | false |
| HDR-style Enhancement | toggle | `hdrEnhancement` | | false |
| AI Super Resolution | toggle | `aiImageProcessing` | | false |
| Person enhancement (Neural Engine) | toggle | `personEnhancement` | caption "Brightens people in every page using the Neural Engine. Makes page loading slower; off by default." | false |
| (conditional) | caption | – | "AI Super-Resolution: Model not found" when the upscaler model is missing | – |

The image-pipeline spec owns what these do. On Windows, label the person toggle "Person enhancement (NPU/GPU)" if the backend differs.

### 7.11 Section "Animation Playback"

- Picker "Playback Method" → `animPlaybackMode`: "WebP Original (recommended)"=`webp` (default), "MP4 Conversion (legacy)"=`mp4`.
- Caption: "WebP: decoded frame by frame with CGImageSource, no conversion. Supports Boomerang and saves storage.\nMP4: converted to HEVC MP4 ahead of time for stable looping in AVPlayer. HDR is applied to the whole video with AVVideoComposition." On Windows, reword the API names (e.g. "WebP: decoded frame by frame…", "MP4: converted ahead of time for stable looping").
- Toggle "Preload Playback" → `preloadPlayback` (default true). Caption: "After tapping ▶, all frames are decoded in parallel before playback starts. Smooth playback from frame 1 with no initial chase. Progress display + cancellation available during preload. When OFF, playback starts immediately (~5s initial chase)."
- Caption: "Loop playback (Boomerang) moved to the reader's image settings. NPU video enhancement is always applied when the reader's 'No Enhancement Mode' is off."

### 7.12 Section "Real-time Translation"

| Row | Control | Key | Values | Default |
|---|---|---|---|---|
| Translation Mode | toggle | `translationMode` | | false |
| Target Language | picker | `translationLang` | "Japanese"=`ja`, "English"=`en`, "Chinese (Simplified)"=`zh`, "Chinese (Traditional)"=`zh-Hant`, "Korean"=`ko` | `en` |
| Source Language | picker | `translationSourceLang` | "Auto"=`auto`, "English"=`en`, "Chinese (Simplified)"=`zh-Hans`, "Chinese (Traditional)"=`zh-Hant`, "Japanese"=`ja`, "Korean"=`ko` | `auto` |
| Language Pack | label + value | – | `"<src> → <tgt>"`. Source names: auto→"Auto", en→"English", zh-Hans→"Chinese (Simplified)", zh-Hant→"Chinese (Traditional)", ja→"Japanese", ko→"한국어", else the raw code. Target names: en, zh→"Chinese (Simplified)", zh-Hant, ja, ko→"한국어", else raw. | – |
| Reset Translation Cache | destructive button | – | clears the in-memory OCR/translation cache (8.1) | – |

Note the asymmetry: the target uses `zh` for Simplified while the source uses `zh-Hans`. Keep it.

### 7.13 Section "Translation Engine" (header), with footer

- Picker "Engine" → `translationEngine`: "Apple (on-device)"=`apple` (default), "Home server (Sakura)"=`server`. On Windows, label `apple` as "On-device" (8.4).
- Only when the engine is `server`:
  - "Server URL": right-aligned TextField, placeholder = default URL, URL keyboard → `translationServerURL`.
  - "Model": TextField, placeholder `cortex-translate` → `translationServerModel`.
  - "OCR URL": TextField, placeholder = OCR default URL → `translationOCRURL`.
  - Glossary: caption label "Glossary (one per line, 原文->译文 #备注)", a monospaced footnote TextEditor (min height 90) → `translationGlossary`, and caption2 "Example: ゆい->结衣   or   先輩->学姐 #女性".
  - Button "Test Server" with a trailing spinner, disabled while testing; the result text is selectable caption (8.3).
- Footer (server only): "The server reads Japanese pages (manga OCR) and translates them to Chinese (Traditional is converted on the phone). Other language pairs, and pages when the server can't be reached, use the phone's own OCR and Apple's translator. Away from home, the server is reached through your VPN." Reword it for Windows (8.4).

### 7.14 Section "Security"

- Toggle "Biometric Lock":
  - On show, the state = `BiometricAuth.IsEnabled`.
  - Turning it ON calls `EnableWithCheck`, which shows the system prompt. The toggle reflects the result and any message shows as an orange caption2.
  - Turning it OFF sets `IsEnabled = false` and clears the message. No verification.
  - Windows label: "Windows Hello Lock".
- If a PIN is set: green check + "PIN set", "Change PIN" (opens PINSetupView, change mode), and "Delete PIN" (destructive, immediate).
- Otherwise: "Set PIN" (PINSetupView, new mode) with caption "Fallback authentication when Face ID fails" (Windows: "…when Windows Hello fails").

### 7.15 Section ECO

- Header: when ECO is on, a `leaf.fill` label "ECO MODE" in green; otherwise the text "ECO".
- Toggle labeled "ECO Mode" with a leaf icon, green tint → `EcoMode.IsEnabled` (`ecoMode`).
- When on: row `leaf.fill` + "ECO MODE ENABLED" (caption bold, green).
- Toggle "Sync with iOS Low Power Mode" (subheadline, green) → `ecoLinkLowPower`. Windows: "Sync with Windows Energy Saver" (9.2).

### 7.16 Section "How to Use"

- Button "Show Tips Again" (`lightbulb.fill`): reset all tips. Then show caption2 green "Tips will appear next time you open each screen" for 1.5 s.
- Caption "Re-display reader controls and favorites sync tips."

### 7.17 Toggle "Show Advanced Settings"

- `showAdvancedSettings` (default false). Animates in/out with ease-in-out 0.3 s.
- Everything below is visible only when it is on.

### 7.18 (Advanced) Section "PHOENIX MODE"

Header: `flame.fill` label "PHOENIX MODE" in orange.

- "Create Backup" (`arrow.down.doc`): `FavoritesBackup.export()` writes `favorites_backup_<date>.json` into a `CortEX` folder.
  - Then the button "Export" (share; Windows: `FileSavePicker` or "Open folder") appears with the file name in green caption2.
- "Restore from Backup" (`arrow.up.doc`): opens a `.json` file picker, then `FavoritesBackup.importBackup(url)`, then shows "<n> entries restored" in green.
- Caption: "Save E-H: <ehCount> / nhentai: <nhCount> index entries as JSON. Data is preserved locally even if banned."
- The favourites spec owns the JSON format.

### 7.19 (Advanced) Section "Auto-save"

- Toggle "Auto-save while reading" (blue) → `autoSaveOnRead` (default false).
- Caption: "Automatically saves viewed images locally. Registered as saved when the reader is closed."
- When on: orange caption2 label with `externaldrive.fill`: "Please mind storage capacity".

### 7.20 (Advanced) Section "Image Processing Engine"

- Segmented "Engine" → `useMetalPipeline`: "CIFilter (Standard)"=false, "Metal (Direct GPU)"=true.
- Row "Current": "Metal Compute Shader" or "CIFilter Chain".
- **Windows:** skip the section, or map it to "Win2D (Standard)" / "Direct3D compute" only if two pipelines are actually built. Keep the key either way.

### 7.21 (Advanced) Section "Search"

- Toggle "Auto Tag Translation" (blue) → `tagTranslation` (default false).
- Caption: "Searching in Japanese converts terms to E-Hentai tags automatically (e.g. 巨乳 → female:big breasts)".

### 7.22 (Advanced) Section "Network"

- Toggle "Allow download on mobile data" (blue) → `allowCellularDownload` (default false).
- Caption: "When OFF, a confirmation dialog appears when switching from WiFi to cellular." On Windows the wording is "metered/cellular" (10.1).

### 7.23 (Advanced) Section "Debug"

- Toggle "Debug Log" → `debugLogEnabled` (default false).
- Button "View Logs" opens the Log Viewer sheet (11.2).
- Destructive button **"ログをクリア"**: a Japanese literal left in the English build, meaning "Clear logs". Windows: use "Clear logs". It runs `LogManager.Clear()`, which empties only the in-memory list.
- Caption **"%d件のログ"** (Japanese: "N log entries", N = in-memory count). Windows: "<N> log entries".

### 7.24 (Advanced) Section "Cache Management"

| Row | Content |
|---|---|
| Reader cache | "<readerMB>MB / <maxMB>MB". maxMB = 8 GB / 1 MiB = 8192. Red if over the limit, else secondary. |
| Thumbnail cache | "<thumbsMB>MB" |
| Video Cache | "<animatedMB>MB" |
| (if over the limit) | red `exclamationmark.triangle.fill` + "Reader cache exceeds limit" (caption red) |
| Delete reader cache | destructive. Alert "Delete reader cache", message "Delete reader cache (<MB>MB)? Thumbnail cache will remain.", buttons "Delete" / "Cancel". Then `ImageCache.clearReaderCache()` and recompute the sizes. |
| Delete thumbnail cache too | destructive, **no confirmation**: `clearThumbsCache()` and recompute |
| Delete Video Cache | Alert "Delete Video Cache", message "Delete the converted MP4 cache (<MB>MB)? It will be reconverted on next reader open.", buttons "Delete" / "Cancel". Then `WebPToMP4Converter.clearAnimatedCache()`. |
| Saved galleries | "<n> items" (downloads count) |
| Delete all downloads | Alert "Delete download data", message "Delete all downloaded galleries and metadata?", buttons "Delete all" / "Cancel". Then `deleteDownload(gid)` for every download. |
| Reset All Data (Factory State) | Alert "Reset All Data", message "All Keychain (login cookies), downloads, caches, favorites, and settings will be deleted. This operation cannot be undone.", buttons "Delete All" / "Cancel". Caption: "Erase Keychain (login cookies) / all downloads / cache / favorites / settings. Run before transferring to a new Mac or another user." |

Full reset procedure, in order:
1. Log `Security`: `Full reset initiated by user.`
2. Delete the Keychain service `com.kanayayuutou.EhViewer` (E-H cookies and nh credentials) and all nhentai credentials.
3. Delete all HTTP cookies and the nhentai cookies (Windows: WebView2 `CookieManager.DeleteAllCookies()` plus the HttpClient cookie containers).
4. Delete every download.
5. Clear the reader, thumbnail and animated caches.
6. Remove every UserDefaults value (Windows: delete settings.json).
7. Call `authVM.logout()`.
8. Log `Full reset completed. App should be restarted.` and recompute the sizes.

Quirk: the PIN lives in a different Keychain service and **survives** the reset, so the lock stays active through the PIN. To mirror this, do not delete `ehviewer_pin_code`. A Windows port may choose to delete it; document whichever you choose.

### 7.25 (Advanced, Mac only) "Download folder (Mac)" and "External folders (Mac)"

These are compiled only for Mac Catalyst. **Windows should include them**, because it is a desktop like the Mac.

"Download folder (Mac)" (Windows: "Download folder"):
- Shows `tray.and.arrow.down.fill` + the display path (caption, monospaced, 2 lines max).
- If the bookmark is stale: orange triangle + "NAS not connected, using the default".
- If no folder is set: "Default (~/Documents/EhViewer/downloads)". Windows: "Default ({Data}\EhViewer\downloads)".
- Button "Change..." (`folder.badge.gearshape`) opens a folder picker (Windows: `FolderPicker`). Then `setDLSaveDestination(url)` and an alert "Change download folder" with "Restart the app to apply the change (Cmd+Q, then reopen)." (Windows: "Restart the app to apply the change.") and "OK".
- If set: "Reset to default" (destructive) clears it and shows the same alert.
- Caption: "Only new downloads go to the new path. Existing downloads stay where they are (not moved). Restart the app to apply."

"External folders (Mac)" (Windows: "External folders"):
- If empty: "None added".
- Otherwise each folder shows `externaldrive.fill`, the display name (subheadline), the added date (caption2) and a trash button (red) that removes it. Swipe-to-delete "Delete" also works; on Windows use the trash button plus a context menu.
- Button "Add folder..." (`plus.circle`) opens the folder picker, then `ExternalFolderManager.add(url)`.
- Caption: "Adds external folders such as a NAS to the library by reference. Files aren't copied, so no Cort:EX storage is used."
- Errors show the alert "External folder" with "Failed to add folder: <error>" or "Selection failed: <error>", button "OK".
- Windows: persist access through `StorageApplicationPermissions.FutureAccessList` (packaged), or plain paths (unpackaged).

### 7.26 (Advanced) Section "Benchmark"

- Button "Run Benchmark" opens BenchmarkView full screen (13.4).
- Caption: "Measures CIFilter vs Metal processing speed."
- Windows: skip (hide the section).

### 7.27 (Advanced) Section "Safety Mode" (last)

- Header: when OFF, a red label with `exclamationmark.triangle.fill` "Safety Mode"; else the text "Safety Mode".
- Toggle "Safety Mode" (green tint) → `SafetyMode.IsEnabled`.
  - Turning ON applies immediately.
  - Turning OFF first shows the alert "Turn off Safety Mode?" with this message (verbatim): "Turning Safety Mode off disables the anti-ban delays and rate limits. If your E-Hentai account gets banned, the service is unavailable for 1 hour (5 hours for a second ban the same day).\n\nImage downloads themselves aren't affected, but thumbnails, URL resolving and favorites fetching become much more likely to trigger a ban. Proceed at your own risk."
  - Buttons: "Turn OFF (at your own risk)" (destructive, sets false) and "Keep ON" (cancel).
- Status row:
  - OFF: red triangle + "Safety Mode OFF — BAN risk" (caption bold red).
  - ON: green `checkmark.shield.fill` (Windows `Shield` EA18) + "Safety Mode ON — BAN prevention enabled" (caption bold green).
- Caption (verbatim, multi-line):
  ```
  With Safety Mode ON:
  • Parallel thumbnail connections: 6 (OFF: 20)
  • Thumbnail prefetch: up to 50 (OFF: 100)
  • Download URL resolving: 60s cooldown every 50 screens
  • Ban detection in fetchThumbData
  • 2s delay on all network requests

  Image downloads themselves (via H@H) keep normal speed in either mode.
  ```

### 7.28 Other sheets attached to Settings

PINSetupView (5.5), Benchmark (13.4), LogViewerView (11.2), NhentaiLoginView, NhentaiCDNVerifyView, the favourites backup file importer (`.json`), and the folder picker (7.25).

---

## 8. Translation (settings, services, server contract)

### 8.1 TranslationService (on-device OCR + cache)

- Cache: an in-memory dictionary with key `"<gid>_<page>"` → `PageTranslation { blocks, isTranslating }`. `ClearCache()` is used by "Reset Translation Cache".
- `recognizeText(image, gid, page)`:
  1. Return the cached result if present and not translating.
  2. Otherwise run OCR: Vision `VNRecognizeTextRequest`, level accurate, languages `["ja","en","zh-Hans","zh-Hant","ko"]`, language correction on, automatic language detection.
  3. For each observation, take the top candidate and trim it. **Skip** strings shorter than 2 characters.
  4. A block is `{ originalText, translatedText:"", boundingBox (normalized 0–1, Vision coordinates with a bottom-left origin), confidence }`.
  5. Cache only non-empty results.
- `saveTranslated(gid,page,blocks)` stores the translated blocks.
- `detectLanguage(text)` uses NSLinguisticTagger's dominant language, or `"und"`.
- **Windows:** use `Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(new Language(code))` for each installed language. OCR works per language, so pick the source language, or for `auto` try ja, then zh, ko, en and keep the result with the most characters. WinRT OCR returns words and lines in pixel coordinates with a **top-left** origin; normalize them and flip if you share code with the Vision path. For `detectLanguage`, use a script heuristic: any kana → `ja`, Hangul → `ko`, CJK-only → `zh`, Latin → `en`, else `und`.

### 8.2 TranslationBridge and TranslatedCommentText

- `TranslationBridge.fallback(blocks)` sets `translatedText = originalText` for every block (shows the original).
- `TranslatedCommentText(original)`: caption text (8 lines max) plus a "Translate" button (`translate` icon, caption2, blue) that opens the iOS system translation popover. It is hidden on Mac Catalyst.
- **Windows:** there is no OS translation popover. Show the button only when the server engine is on and the text looks Japanese with a zh target. Translate through `ServerTranslator.Translate([text])` and show the result in a `Flyout`/`TeachingTip`. Otherwise hide the button, as Catalyst does.

### 8.3 Home-server translator: HTTP contract (ServerTranslator + ServerOCR)

Settings resolution, `ServerTranslator.Current()`:
- URL = `translationServerURL` (default `http://192.168.50.250:11434`), trimmed, with one trailing `/` removed.
- The scheme must be http or https and the host non-empty, otherwise null ("invalid").
- Model = `translationServerModel`, trimmed; empty → `cortex-translate`.
- Glossary = `translationGlossary` or "".
- `IsEnabled` is `translationEngine == "server"`.
- `Handles(source, target)` is `IsEnabled && source.StartsWith("ja") && target.StartsWith("zh")`.

Endpoints (Ollama serving SakuraLLM, OpenAI-compatible):

| Purpose | Request | Timeout | Success |
|---|---|---|---|
| Reachability | `GET {base}/api/version`, no cache | 3 s | HTTP 200 |
| Translate | `POST {base}/v1/chat/completions`, `Content-Type: application/json` | 45 s | HTTP 200 and `choices[0].message.content` is a string |
| OCR health | `GET {ocrBase}/health`, no cache | 3 s | HTTP 200, JSON `{ "ok": bool, "device": string?, "error": string? }`. `ok` is false while models load. |
| OCR | `POST {ocrBase}/v1/ocr`, `Content-Type: image/jpeg`, body = the page JPEG (quality 0.9) | 20 s | HTTP 200, JSON `{ width:int, height:int, blocks:[{ box:[x0,y0,x1,y1], lines:[[[x,y],…],…], vertical:bool, font_size:number, text:string, confidence:number? }], ms:{string:int}? }` (pixel coordinates of the sent image). Reader spec for the layout use. |

OCR base = `translationOCRURL` (default `http://192.168.50.250:11435`), validated the same way. `ServerOCR.Handles(source)` is `ServerTranslator.IsEnabled && source.StartsWith("ja")`.

Translate request body:
```json
{
  "model": "<model>",
  "stream": false,
  "temperature": 0.3,
  "top_p": 0.8,
  "messages": [
    { "role": "system", "content": "<SYSTEM_PROMPT>" },
    { "role": "user",   "content": "<USER_MESSAGE>" }
  ]
}
```

SYSTEM_PROMPT (verbatim, a single line):
```
你是一个视觉小说翻译模型，可以通顺地使用给定的术语表以指定的风格将日文翻译成简体中文，并联系上下文正确使用人称代词，注意不要混淆使役态和被动态的主语和宾语，不要擅自添加原文中没有的特殊符号，也不要擅自增加或减少换行。
```

USER_MESSAGE construction (verbatim pieces; `\n` = newline):
1. `terms` = glossary lines, each trimmed, keeping only lines that contain `->`, joined with `\n`.
2. If history is non-empty: `历史翻译：<history>\n`
3. Then `参考以下术语表（可为空，格式为src->dst #备注）：\n<terms>\n`
4. Then `根据以上术语表的对应关系和备注，结合历史剧情和上下文，将下面的文本从日文翻译成简体中文：\n`
5. Then the input lines joined with `\n` (no trailing newline).

Reply parsing:
- Remove every `<think>…</think>` span.
- Split on newlines, trim spaces, and drop empty lines.

`Translate(bubbles, history, settings)`:
1. Remove `\r` and `\n` from each bubble. If the input is empty, return [].
2. Attempts: [history (only if non-empty), null]. For each attempt, if the reply line count equals the input count, return it. Otherwise log `Translation`: `server: <got> lines for <n> bubbles (history: <bool>)`.
3. If the input has 1 bubble, throw `lineCount(expected:1, got:0)`.
4. Otherwise translate bubble by bubble without history, joining each reply's lines with "" (no separator).

Errors (`LocalizedError` text):

| Case | Text |
|---|---|
| unreachable | "Server unreachable (<why>)", where why = "timed out" or the system text |
| http | "Server error HTTP <code>[: <first 160 bytes of body>]" |
| badReply | "Unexpected reply from the server" |
| lineCount | "Server returned <got> lines for <expected> bubbles" |

`isNetwork` is true only for unreachable.

Other details:
- Traditional Chinese: `ToTraditional(s)` converts Simplified to Traditional with ICU `Hans-Hant`, character level. Windows: use `LCMapStringEx(LOCALE_NAME "zh-CN", LCMAP_TRADITIONAL_CHINESE)` via P/Invoke, or the OpenCC .NET port.
- Sakura is used only for ja→zh. Other pairs, or an unreachable server, fall back to on-device (8.4).
- **No API key or auth header is sent.**

"Test Server" button:
1. If `Current()` is null, show "Enter a valid URL, e.g. http://192.168.50.250:11434" and stop.
2. Set testing=true and clear the result. Translate the two lines `["おい、待てよ！", "先輩、明日も来てくれますか？"]` (no history).
   - OK → `"Translation OK in %.1f s: " + outputs joined with " / "`.
   - Error → `"Translation failed: <error text>"`.
3. Then check OCR:
   - OCR URL invalid → "OCR URL invalid".
   - Health is null → "OCR server not reachable".
   - `ok` → "OCR OK (<device or ?>)".
   - else "OCR not ready: <error or "models loading">".
4. The final text is `<translation line>\n<ocr line>`. Set testing=false.

### 8.4 Windows engine mapping

- `apple`: Windows OCR (8.1) with **no machine translation** available on-device. The translation result falls back to the original text (`TranslationBridge.fallback`). Label the picker item "On-device (OCR only)". Optional: hide "Translation Mode" target choices other than the server pair.
- `server`: identical to iOS. Make the footer text say "PC" instead of "phone".

---

## 9. Safety Mode, ECO Mode, AI content filter, AI features

### 9.1 SafetyMode

- Storage: `UD:safetyMode`. When missing, it is set to true and written.
- Every change writes the value. If set to false while ECO is on, it is immediately forced back to true, silently.
- `Delay(ns)` sleeps only when enabled and swallows cancellation, so callers must check cancellation after it.
- `IsEnabledSnapshot` is a thread-safe read of the same key (missing = true).

Effects (implemented by other specs, collected here):

| Area | Safety ON | Safety OFF |
|---|---|---|
| E-H thumbnail HttpClient max connections per host (read at client creation) | 6 | 20 |
| Reader concurrent page loads (`ReaderViewModel`) | 5 (ECO: 3) | 20 (ECO: 3) |
| Reader max page distance from current page that may load | 5 | 10 |
| Request delay before page / URL fetches (reader, download manager) | 2 s | 0 |
| Download URL resolving cooldown | 60 s sleep every 50 pages (when ≥10 screens remain) | none |
| Download retry delays (3 s, backoff) | applied | skipped |
| Favourites page fetch delay | 2 s per page | 0 |
| Launch prefetch of cached favourites (`prefetchCachedFavorites`) | first 20 | first 50 |
| CachedImageView thumbnail slot gating | on | off |
| GalleryDetailView full-image URL prefetch into memory cache (skipped for animated/gif titles) | disabled | enabled |
| UI | – | pulsing red border (section 6) |

Turning ON from OFF triggers the green flash.

### 9.2 EcoMode

- `ecoMode` (default false). Setting it true forces `SafetyMode = true`.
- `ecoLinkLowPower` (default false). On the iOS power-state **change** notification, if linked: entering low power sets ECO on and logs `ECO`: `auto-enabled (iOS low power mode ON)`; leaving it sets ECO off and logs `auto-disabled (iOS low power mode OFF)`. It does **not** evaluate at launch.
- Windows: `PowerManager.EnergySaverStatusChanged` with `EnergySaverStatus.On` / `Off`. Log the same messages with "Windows energy saver".
- Effects elsewhere:
  - AI genre classification and recommendations are skipped.
  - Reader image filters and enhancement are bypassed (as with No Enhancement Mode), and the reader filter panel is hidden.
  - Reader concurrency is 3.
  - Downloads pause on cellular without Wi-Fi (`NetworkMonitor.ShouldPauseDownload`).
  - Gacha effects are reduced.
  - The ECO pill overlay is shown.

### 9.3 AIContentFilter ("Exclude AI-generated") and NhBlacklist

- `IsEnabled` = `UD:excludeAIGenerated`. The toggles live in GalleryListView, AdvancedSearchView and NhentaiSearchView, and changing the toggle reloads the list.
- Server-side tokens appended to queries:
  - nhentai: `-tag:"ai generated"`
  - E-H: `-other:"ai generated$"`
- Tag test `IsAITagName(name)`: the lowercased name contains `ai generated`, `ai-generated` or `ai_generated`.
- Title test `TitleLooksAIGenerated(title)`, true if either regex matches (.NET syntax works unchanged):
  1. `(?<![A-Za-z])(AI|ＡＩ)(?![A-Za-z])` (case-sensitive)
  2. `(?<![A-Za-z])ai[ _-]?(generated|gen|art)(?![A-Za-z])` (`RegexOptions.IgnoreCase`)
- nhentai gallery is AI if: any tag name matches; or any `tagIDs` value is in the learned ID set (built-in `{145703}` ∪ `UD:aiGeneratedTagIDs.nhentai`); or the english / japanese / pretty title matches.
- E-H gallery is AI if: any tag matches, or the title matches.
- `Filtered(nh list)` drops blacklisted galleries (always, when the blacklist is enabled and non-empty) and AI galleries (when the filter is on). `Filtered(E-H list)` drops AI galleries when the filter is on.
- `Learn(fullGallery)`: adds the IDs of AI-named tags to the learned set, saves it, and logs `AIFilter`: `learned nhentai ai-generated tag ids: [...]`. Called on every full nhentai gallery fetch.
- NhBlacklist:
  - `nhHideBlacklisted` (default true) and `nhBlacklistIDs`.
  - `RefreshIfNeeded(force)` requires account access (API key or login). It skips if less than 1800 s have passed since `nhBlacklistFetchedAt` (unless forced). It then sets the timestamp and calls `GET https://nhentai.net/api/v2/blacklist/ids` (authenticated) → JSON `int[]`, saved to `nhBlacklistIDs`.
  - Logs `nhFav`: `blacklist: N tag ids` or `blacklist fetch failed: …`.
  - A gallery is blacklisted if any of its `tagIDs` is in the set.
- Port fully. It is platform-neutral.

### 9.4 AIFeatures (Apple Foundation Models)

- iOS 26 on-device LLM: genre classification (vanilla/ntr/femdom/yuri/yaoi/other with a confidence) and "smart recommendations" (3 tag combos). Fallback: the top 10 tags by frequency weighted by count.
- `aiGenreClassification` has no Settings UI. In the current code nothing calls `classifyGallery` or `analyzeRecommendations`; only the availability check at launch runs.
- **Windows: skip.** If ever needed, port only the frequency fallback.
- The prompts, for reference (verbatim):
  - Classification instructions: "Given a list of E-Hentai tags, classify the genre of the work.\nChoose exactly one genre from: vanilla, ntr, femdom, yuri, yaoi, other\nReturn a confidence score between 0.0 and 1.0." Prompt: `Tags: <tags joined by ", ">`.
  - Recommendation instructions: "Analyze the user's E-Hentai browsing history tag frequency data.\nSuggest 3 tag combinations the user might enjoy next.\nEach suggestion should be a comma-separated string of E-Hentai tags (e.g. \"big breasts, maid\")." Prompt: `View frequency:\n- <tag>: <n> times` for the top 20.

---

## 10. Network and device

### 10.1 NetworkMonitor

- State: `IsConnected`, `IsWiFi`, `IsCellular`, `ShowOfflineBanner = !connected`, `ShowCellularPrompt`.
- `AllowCellularDownload` reads and writes `UD:allowCellularDownload`.
- Path update:
  1. Log `Network`: `pathUpdate: status=… connected=… wifi=… cellular=… wasConnected=…`.
  2. Update the state.
  3. If `connected && !wifi && cellular && wasWiFi && !AllowCellularDownload`, set `ShowCellularPrompt = true` and log `WiFi -> Cellular, prompting user`.
  4. Log `connection restored (wifi=… cellular=…)` or `connection lost` on transitions.
- Cellular alert: title "Mobile Data", message "WiFi disconnected. Continue downloading on mobile data?". Buttons:
  - "Continue": sets `AllowCellularDownload = true`.
  - "Stop": does nothing.
  - "Always Allow": sets `AllowCellularDownload = true`.
  - Quirk: Continue persists exactly like Always Allow.
- `ShouldPauseDownload = !connected || (ECO && cellular && !wifi)`.
- **Windows:**
  - Use `NetworkInformation.NetworkStatusChanged` and `GetInternetConnectionProfile()`.
  - connected = `GetNetworkConnectivityLevel() == InternetAccess`.
  - wifi = `IsWlanConnectionProfile`.
  - cellular = `IsWwanConnectionProfile || ConnectionCost.NetworkCostType is Fixed or Variable` (metered).
  - Marshal to the UI thread with `DispatcherQueue`.

### 10.2 DeviceCapability

- iOS only: an iPhone with model generation ≤ 16 (A17 Pro or older) counts as "underpowered for animated WebP". It shows a warning alert "Video playback will be slow on this device" with the message "Frame drops in videos (animated WebP) come from the image enhancement load. Turn on 'No Enhancement Mode' in Settings for smooth playback on this device. Viewing and downloading still images work normally." Buttons "Don't show again" (`webpPerfWarningSuppressed = true`) and "OK".
- **Windows:** `IsAnimatedWebPUnderpowered` always returns false. Keep the alert code path but never trigger it.

---

## 11. Logging and diagnostics

### 11.1 LogManager

- API: `Log(category, message)` is callable from any thread.
  1. Every call first goes to `SyncDiagnostics.Record` (11.3).
  2. On the very first call of the process, also write `[Device] <signature>` and `[Build] <BuildInfo.tag>` to the file (and to memory when debug is on).
  3. **Always append to the file**, even when debug is off. Format: `[HH:mm:ss.SSS] [<category>] <message>`. Writes go through a serial queue.
  4. If `debugLogEnabled`, append a `LogEntry {timestamp, category, message}` to the in-memory list on the UI thread. **Ring buffer: 1000 entries**; drop the oldest.
- File: `Documents/ehviewer.log`. On first access in a session, move the previous file to `ehviewer.prev.log` (replacing it), then create a new empty file. Windows: `{Data}\ehviewer.log` and `{Data}\ehviewer.prev.log`.
- Device signature: iOS `"<hw.machine> <systemName> <systemVersion>"`. Windows: `"<manufacturer> <model> Windows <version>"` via `EasClientDeviceInformation` + `Environment.OSVersion`.
- `Clear()` empties the in-memory list only. `AllText()` = `"[Device] <sig>\n"` + entries as `[HH:mm:ss.SSS] [cat] msg` joined by `\n`.
- **Never log secrets** (cookies, API keys, passwords, PIN).
- Categories seen in this area: App, CoreML, Notification, Security, Export, CortexURL, Marker, State, DiskSpace, Diag, BioAuth, Network, ECO, AIFilter, AI, nhFav, nhBridge, Translation, Perf, MainStall, BlockSample, TapDiag. Other categories come from other specs (Thumb, Metal, Auth, Download, Pipeline, Reader, nhAuth, nhLoad, ForYou, …).
- `PageFilterGate` (in the same file): an async semaphore that limits concurrent reader image processing to **2**. Windows: `SemaphoreSlim(2)`.

### 11.2 Log Viewer ("Debug Log" sheet)

- Title "Debug Log" (inline). Toolbar:
  - "Done" closes.
  - "Clear" runs `LogManager.Clear()`.
  - Share (`square.and.arrow.up`) shares `AllText()`.
  - Copy (`doc.on.doc`) copies `AllText()` with a success haptic.
  - Save (`folder.badge.plus`) writes `Documents/logs/cortex_yyyy-MM-dd_HH-mm-ss.txt` (UTF-8) with a success or error haptic.
- Category filter chips, scrolling horizontally: `All, Thumb, Metal, CoreML, Auth, LiveActivity, Download, Pipeline, Reader, App`. Each is a caption2 capsule; selected = category color at 30% background with category-color text, else gray 10% with secondary text.
- Category colors: Thumb blue, Metal green, CoreML purple, Auth orange, LiveActivity red, Download cyan, Pipeline yellow, Reader mint, App gray, other secondary.
- Search field "Search logs...": a case-insensitive match on message or category.
- Rows: monospaced 10 pt.
  - Time column (75 px, secondary).
  - Category column (65 px, bold, category color).
  - Message (primary).
- Status bar: "<filtered> / <total> entries" with a Copy button.
- **Windows:** `ListView` with virtualization, `ItemsRepeater`-style chips, `AutoSuggestBox`/`TextBox` search, buttons Copy (DataPackage), Save (`FileSavePicker`, or direct to `{Data}\logs\`), Share (`DataTransferManager` via interop). It may be a separate window or a ContentDialog-sized page.

### 11.3 Sync Log (SyncDiagnostics + SyncLogView)

- An always-on ring buffer (independent of debug logging) for the categories `nhFav`, `nhBridge`, `nhAuth`, `BioAuth`, `ForYou`, `nhLoad`, `Translation`.
- **400 lines max.** Line format `HH:mm:ss [<category>] <message>`. Thread-safe (lock).
- `Snapshot()` = `"Build: <BuildInfo.tag>"` + `\n` + the lines.
- Opened from the Favorites tab: the toolbar button `doc.text.magnifyingglass`, and the "Details" button in the sync-error banner.
- Sheet title "Sync log" (inline):
  - "Close" (cancellation).
  - Primary: "Copy" (`doc.on.doc`) copies the text and becomes "Copied" (`checkmark`).
  - Bottom bar: "Refresh" re-snapshots and resets Copied; "Clear" (destructive) clears and re-snapshots.
- Body: monospaced caption2, selectable, 12 px padding, scrollable.
- These categories log only names, lengths, expiry and HTTP statuses, never cookie or token values. Keep that rule.

### 11.4 Debug vitals HUD

- Visible only when `debugLogEnabled`.
- Every 1 s it samples the process footprint (MB) and tracks the peak.
- Row 1: `memorychip` 9 pt + `"<mem>MB (peak <peak>)"` (10 pt semibold, monospaced digits). Color white; orange above 500 MB; red above 800 MB.
- Row 2 (if downloads are active): `arrow.down.circle` + `"<n>DL"` in white.
- Background black 70%, radius 6, padding 6×3.
- Windows: use `Process.GetCurrentProcess().PrivateMemorySize64` (or `WorkingSet64`) / 1 MiB with a `DispatcherQueueTimer` at 1 s. Glyphs: `Memory` EEA0 (verify) and `Download` E896.

### 11.5 Performance monitors

- Frame monitor (iOS CADisplayLink; starts only if debug is on at first appearance):
  - Logs `Perf`: `frameMonitor: started`.
  - Logs `Perf`: `frameDrop: <fps>fps (<ms>ms) drops=<n>` for every frame gap > 25 ms.
  - Logs `frameMonitor: stopped (drops=… good=…)` when stopped.
  - Windows: optional, via `CompositionTarget.Rendering` deltas.
- `MainStallMonitor`: logs `MainStall`: `<ms>ms` for UI frame gaps > 50 ms and < 10 s. Windows: optional; a `DispatcherQueue` heartbeat every 16 ms that measures lateness.
- `MainBlockSampler`: suspends the main thread to sample its stack on freezes > 55 ms. **Skip** (Mach-specific).

### 11.6 TapDiagnostic

- iOS debug only: a window-level gesture recognizer that logs `TapDiag` touches (`began (x,y) hit=<class> size=WxH`, `ended … moved=<n>pt`, `cancelled`). It is attached via `cortex://debug/tap-diag` and retries 10 times at 0.5 s for a key window.
- **Skip on Windows.**

---

## 12. Update checker

### 12.1 Own builds (SideStore source)

- `GET https://raw.githubusercontent.com/Fettucciny/CortEX-builds/main/source.json`, timeout 10 s, ignore the local cache.
- JSON (SideStore/AltStore source format): `{ "apps": [ { "version": "1.0.31", "versions": [ { "version": "1.0.31", "buildVersion": "31", … }, … ], … } ] }`.
- `app = apps[0]`, `latest = app.versions[0]`.
  - version = `latest.version ?? app.version`; if both are missing, the check fails.
  - build = `Int(latest.buildVersion)` ?? `Int(last dot-component of version)` ?? 0.
- **Newer** when `build > installedBuild`. The installed build is the CI run number in `CFBundleVersion`, and the version string is `1.0.<run>`.
- Open action: `sidestore://`; if that cannot open, fall back to `https://github.com/Fettucciny/CortEX-builds`.
- Flags: `updateCheckDisabled` ("Never check again") and `updateSkippedTag` ("Skip this version" stores the tag; that tag is then ignored).
- **Windows:** SideStore does not exist.
  - Option A (closest): publish an equivalent `source-windows.json` with the same shape and compare against the build number in `Package.Current.Id.Version.Build`. Open the releases page instead of `sidestore://`.
  - Option B: use the GitHub Releases API on the Windows builds repo, same as 12.2.
  - Keep the same keys and dialogs, and replace the "SideStore" wording with "the releases page".

### 12.2 Upstream (original app) releases

- `GET https://api.github.com/repos/CielDevApp/CortEX/releases/latest`, header `Accept: application/vnd.github+json`, timeout 10 s, no auth (60 requests per hour per IP).
- Fields: `tag_name` (required), `html_url` (fallback `https://github.com/CielDevApp/CortEX/releases/latest`), `published_at` (ISO-8601), `name` (fallback = tag).
- Throttle: the launch check runs at most once per 3600 s via `upstreamLastCheck`, which is set before the request.
- **Newer** when `parse(tag) > parse(releaseTag)`. `parse` takes the substring after the **last** `f` and keeps the leading digits and dots, as a double: `v02a-f47` → 47, `v02a-f11.1` → 11.1, otherwise 0. Current `releaseTag = "v02a-f47"`.
- Toggle: "Notify about original Cort:EX releases" = `!upstreamCheckDisabled`. "Skip this version" stores `upstreamSkippedTag`.
- A GitHub `User-Agent` header is required by the API. HttpClient does not add one by default, so set a generic value such as `CortEX-Windows`. iOS adds one implicitly.

### 12.3 Launch-time prompts (UpdateCheckModifier on the main content, runs once)

1. Run both checks in parallel: own (unless disabled) and upstream (unless disabled, throttled).
2. If the upstream release is newer and not skipped, remember it.
3. If the own build is newer and not skipped, show alert A. Otherwise, if an upstream release is remembered, show alert B.
4. When alert A closes and an upstream release is remembered, show alert B after 0.5 s.

- Alert A: title "A new version is available", message "Cort:EX <tag> is available in SideStore (My Apps → Update).\nInstalled: <installed>". Buttons "Open SideStore", "Skip this version", "Never check again" (destructive), "Later" (cancel).
- Alert B: title "Original Cort:EX has a new release". Message lines joined by a blank line:
  - `"<tag> was released in the original repo (CielDevApp/CortEX)[ on <date abbreviated>]."`
  - the title (if it differs from the tag)
  - `"Your build is based on <releaseTag>, so its changes aren't in your build yet."`
  - Buttons "View release", "Skip this version", "Later" (cancel).
- Windows: sequential `ContentDialog`s (only one can be open at a time). Show them after the lock screen is dismissed.

### 12.4 BuildInfo

- `BuildInfo.tag` is generated per build as `"<yyyy-MM-dd> <HH:mm:ss> <short git hash> \"<commit subject>\""`.
- Used in log headers and the Sync log.
- Windows: generate it with an MSBuild target that writes `BuildInfo.g.cs` from `git log -1 --format`.

---

## 13. Tips, wallpaper, benchmark, badges, button style, barcode scanner

### 13.1 Tips (TipKit)

- Shown inline (`TipView`) with a close button; each one is dismissed permanently.
- Reset on first launch, and by Settings → "Show Tips Again".
- Display frequency: immediate.

| Tip | Title | Message | Icon | Shown in | Rule |
|---|---|---|---|---|---|
| ReaderControlsTip | Show Controls | Long press to toggle controls | hand.tap | all readers (bottom) | – |
| ReaderSwipeDismissTip | Close Reader | Swipe up or down to close the reader | arrow.up.and.down | readers | – |
| RTLSliderTip | Right-to-Left Mode | Slider direction is also reversed in RTL mode | arrow.right.to.line | readers | only when parameter `isRTLMode` is true |
| GachaSwipeTip | Close Result | Swipe left or right to close | hand.draw | GachaView | – |
| AutoSaveTip | Auto-save | Viewed works are automatically saved locally | arrow.down.circle | GalleryReader | only when parameter `autoSaveEnabled` is true |
| HorizontalReaderTip | Tap Edges to Turn Pages | Tap left/right edges to turn pages. Tap center to show controls | hand.point.left.fill | readers | – |
| SpreadModeTip | iPad Spread Mode | Rotate iPad to landscape for 2-page spread. Double tap to zoom | book.pages | readers | – |
| NhentaiSearchTip | nhentai Search | Titles auto-wrap in quotes for phrase search. Use group:name for tag search | magnifyingglass | GalleryListView | – |
| FavoritesSyncTip | Sync Favorites | Tap ↻ to sync nhentai favorites. Cached for instant display next time | heart.circle | FavoritesView | – |
| RemovedGalleryTip | Recover Removed Gallery | Auto-search across nhentai, nyahentai, hitomi.la. Copy title for manual search | arrow.counterclockwise | GalleryDetailView | – |

Windows:
- Use an inline `InfoBar` (closest to TipView) or a `TeachingTip`.
- Persist dismissal in `tips.<TipName>.dismissed` (bool). "Show Tips Again" clears all of them.
- Retitle SpreadModeTip as "Spread Mode" with "Widen the window for a 2-page spread. Double-click to zoom". Change touch wording to clicks: "Right-click or long-press…", "Press Esc to close the reader".

### 13.2 Wallpaper (screensaver-like cover wall)

- Opened full screen from the Favorites toolbar button `rectangle.grid.3x2.fill`. On iOS it forces portrait.
- Pool: nhentai favourite covers first, then E-H favourite covers, de-duplicated by URL.
- Load: in the background, shuffle, take up to **120**, and keep only images already in the image cache. Resize each so its longest side is **120 px**. Record the last 5 URLs as `lastBatchTail`. If nothing loads, dismiss immediately. Log `App`: `wallpaper: N unique images from M pool`.
- Layout: 4 columns, `tileW = width/4`, `tileH = tileW*1.4`, `rows = max(24, ceil(height*8/tileH))`. Fill the tiles from shuffled copies of the images with no immediate repeats within a pass.
- Each frame:
  - The offset decreases by `speeds[level]`, with speeds `[0.5, 2, 4, 6, 8, 16, 32]` and labels `["×1","×4","×8","×12","×16","×32","×64"]`.
  - A tile above `-tileH` moves down by `rows*tileH` and takes the next ready image.
  - When fewer than 4 ready images remain, refill in the background: exclude the last 5, shuffle, take up to 120 that are already in the **memory** cache, resize them, drop the consumed images and append the new ones.
- UI:
  - Black background, status bar and home indicator hidden.
  - "Loading..." spinner until ready.
  - Top-right `xmark.circle.fill` (white 60%) closes.
  - Bottom-right speed capsule (caption bold, monospaced digits, ultra-thin material 50%, white 70%) cycles the speed level with a light haptic.
- On close, stop the timer and free the images.
- **Windows:** a full-screen `AppWindow` (FullScreenPresenter), or a maximized overlay with a `Canvas` of `Image`s driven by `CompositionTarget.Rendering` (or Win2D `CanvasAnimatedControl` for efficiency). Use the actual window width and height. Esc also closes.

### 13.3 RainbowCornerBadge, FullColorTag, CoverTrimmer

FullColorTag:
- nhentai is full color if any tag name matches or `tagIDs` contains **20905**.
- E-H is full color if any tag matches.
- A name matches if, lowercased, it contains `full color`, `full colour`, `colorized`, `colourised` or `colorised`.

Badge:
- A top-right triangular wedge with points (minX,minY), (maxX,minY), (maxX,maxY).
- Filled with a linear gradient from bottom-left to top-right: red, orange, yellow, green, blue, indigo, purple.
- A white 85% diagonal stroke from top-left to bottom-right, width `max(1, size/22)`.
- Default size 24, about 3.5× the cover corner radius. Place it under the cover's clip so the rounded corner trims it.
- Accessibility label "Full color".
- Windows: `Polygon` + `LinearGradientBrush` (StartPoint 0,1 → EndPoint 1,0) + `Line`, inside the clipped cover `Grid`.

CoverTrimmer (iOS): removes uniform borders from covers.
1. Downscale to width 96 (height proportional, min 8).
2. Luminance = `(3R+6G+B)/10`.
3. A strip (row or column) is uniform if at most `count/14` of its pixels differ from the strip median by more than 36.
4. Peel uniform strips from each side, at most 8% of the dimension per side.
5. If any were found, scale back to full size and add 1 analysed pixel of padding per trimmed side.
6. Crop only if the result keeps more than 50% of the width and the height.

Port it with `SoftwareBitmap`/`BitmapDecoder` pixel access, or Win2D `GetPixelBytes`.

### 13.4 Benchmark

- Compares a CIFilter enhancement chain with a Metal compute pipeline over 5 runs each.
- Test images: the first cached E-H favourite cover (small) and page 0 of the first download (large).
- Dark UI: result cards showing ms, the winner and the speedup; before/after images; device model, RAM and OS; "Retry".
- **Windows: skip** (no CIFilter or Metal). Hide the Settings section.

### 13.5 PressableButtonStyle

- While pressed: scale **0.97** (variants 0.96 for small elements and 0.98 for large cards) and opacity **0.88**, animated ease-out 0.12 s, starting on pointer-down.
- With Reduce Motion, keep only the opacity change.
- Windows: a reusable behavior or attached property that, on `PointerPressed`/`PointerReleased`/`PointerCanceled`/`PointerCaptureLost`, animates a Composition `Scale` (CenterPoint = center) and `Opacity` with a 120 ms cubic ease-out. Check `new UISettings().AnimationsEnabled` for reduced motion.

### 13.6 BarcodeScanner (Wishlist)

- Used by WishlistView to add books by camera.
- Camera at 1280×720, back camera (triple, then dual-wide, then wide), continuous autofocus with a near range, tap-to-focus. Frames are processed on a queue; late frames are dropped.
- Each frame:
  - Detect EAN-13 barcodes. Accept 13-digit payloads starting with `978` or `979` that have not been seen before, then call `onISBN(isbn)`.
  - Every ~0.7 s, run text OCR (accurate, languages ja and en, language correction). Keep top candidates with confidence > 0.4 and trimmed length ≥ 4, then call `onText(lines)`. This covers doujinshi, which have no ISBN.
- `ClearSeen()` allows the same book to be detected again.
- **Windows:** optional; most PCs have only a front webcam.
  - If implemented: `MediaCapture` + `MediaFrameReader`, ZXing.Net (`BarcodeFormat.EAN_13`) and `Windows.Media.Ocr` (ja, en) throttled to 0.7 s.
  - Otherwise skip, and offer a manual ISBN entry field in the wishlist.

---

## 14. Favorite Character Management tab (CharacterManagementTab + CharacterCensusView)

Analysis runs on first appear when stats are empty (`isAnalyzing` guard):
1. Load the E-H favourites cache.
   - If `cortex_eh_tags_fetched` is false, every favourite needs an API tag fetch.
   - If it is true, only favourites with empty tags need one; cached tags are used for the rest.
2. Count `character:<name>` tags (prefix removed). `ehWith` = galleries with at least one character tag.
3. For those that need it: `EhClient.fetchGalleryTags(galleries)` → map gid→tags. Write the tags into the cache, save, set `cortex_eh_tags_fetched = true`, and count.
4. nhentai favourites: tags with `type == "character"`, counted by name. `nhWith` is counted the same way.
5. Drop these names (case-insensitive): `sensei, teitoku, gudao, producer, shikikan, admiral, master, commander, protagonist`.
6. Sort by count, descending.
7. Ages (`cortex_character_ages`) are saved on every change.

UI: `NavigationStack` titled "CHARACTER CENSUS" (inline), with the search field "Character Search" (case-insensitive contains).

Header section:
- Left: the count in large title, monospaced, bold, cyan, with "CHARACTERS" (caption2, monospaced, secondary).
- Right, only when `cortexProtocolUnlocked`:
  - The average of ages > 0, `%.1f`, green, with "AVG AGE (<entered>/<total>)".
  - Or "---" with "AVG AGE".
- While analysing: a cyan spinner + "Fetching tags from E-Hentai API...".
- "E-H: <ehWith> char-tagged / nh: <nhWith> char-tagged".

Section "RANKING" (caption, monospaced). Each row contains:
- `"<i+1>."`: caption, monospaced, secondary, width 24, right-aligned.
- The cover: 32×45, radius 3. Use the first E-H favourite whose character tag contains the name. The cache is rebuilt when the stat count changes. The host is exhentai if an `igneous` cookie exists.
- The name: a button that opens the CharacterWorksView sheet.
- `"x<count>"`: caption, monospaced, cyan.
- When unlocked:
  - The age badge (green, 20% background, radius 4). Tapping it removes the age.
  - A search button (`magnifyingglass` in a cyan circle) that opens an in-app browser at `https://www.google.com/search?q=<urlencoded "<name> Animecharacter Age">`.
  - If there is no age yet: a 70 px "Age" field with numeric input, plus a green check button (disabled unless the value parses as an int). Submitting a value > 0 saves it.

Toolbar (when unlocked):
- Export (only if ages exist): writes `cortex_character_ages.json` (pretty-printed, sorted keys, `{name:int}`), then shares it.
- Import: a `.json` picker that merges with new values winning.
- "Reset" (red, only if ages exist): alert "Reset Age Data", message "Delete all registered age data (<n> entries)?", buttons "Delete All" / "Cancel".

CharacterWorksView sheet (title = name, "Close"):
- Section "E-Hentai (<n>)": favourites with a `character:` tag containing the name. Rows show a 45×64 cover, the title (2 lines) and "GID: <gid>". Tapping opens GalleryDetailView in a sheet with "Close".
- Section "nhentai (<n>)": favourites with a character tag whose name contains the name. Rows show the cover, display title and "ID: <id>". Tapping opens NhentaiDetailView full screen.
- If both are empty: "Gallery not found".

Windows:
- Same layout with a `ListView`.
- The in-app browser is a WebView2 dialog or window.
- Share = `FileSavePicker`.

---

## 15. Theming

- Theme: `appTheme` 0 = follow OS, 1 = Dark, 2 = Light. Windows: set `RequestedTheme` (`ElementTheme.Default/Dark/Light`) on the root content and update the title-bar button colors (`AppWindow.TitleBar`) when the theme changes.
- Accent: the asset `AccentColor` is empty, so the system default iOS blue is used. Windows: for exact parity, override `SystemAccentColor` resources with iOS blue (#007AFF light / #0A84FF dark), or accept the Windows accent.
- iOS semantic colors used across the shell (use these hex values; light / dark):

| Name | Light | Dark | Used for |
|---|---|---|---|
| red | #FF3B30 | #FF453A | danger border, destructive, offline pill, errors |
| green | #34C759 | #30D158 | ECO, safety ON, success, import toast |
| orange | #FF9500 | #FF9F0A | warnings, PHOENIX, "Reset animated" button, unavailable reasons |
| blue | #007AFF | #0A84FF | primary buttons, toggles tint "blue" |
| pink | #FF2D55 | #FF375F | Patreon heart |
| cyan | #32ADE6 | #64D2FF | character census accents, Download log color |
| mint | #00C7BE | #63E6E2 | Reader log color |
| purple | #AF52DE | #BF5AF2 | CoreML log color, benchmark gradient |
| yellow | #FFCC00 | #FFD60A | Pipeline log color |
| indigo | #5856D6 | #5E5CE6 | rainbow badge |
| gray | #8E8E93 | #8E8E93 | App log color, neutral fills (at 10–15% alpha) |
| custom red | #D91A26 | #D91A26 | version text when CORTEX PROTOCOL is unlocked |

- `.secondary` text → `TextFillColorSecondaryBrush`. Material backgrounds (`.ultraThinMaterial`, `.bar`) → `AcrylicInAppFillColorDefaultBrush` / `LayerFillColorDefaultBrush`.
- Fonts: SF Pro → **Segoe UI Variable**; monospaced (`.monospaced`, `design: .monospaced`) → **Cascadia Mono** (fallback Consolas). Text styles:

| iOS | pt | WinUI suggestion |
|---|---|---|
| title | 28 | 28 (TitleTextBlockStyle) |
| title2 | 22 | 24 |
| title3 | 20 | 20 (SubtitleTextBlockStyle) |
| headline | 17 semibold | 14 SemiBold (BodyStrongTextBlockStyle) |
| body | 17 | 14 (BodyTextBlockStyle) |
| subheadline | 15 | 14 |
| footnote | 13 | 12 |
| caption | 12 | 12 (CaptionTextBlockStyle) |
| caption2 | 11 | 11 |

- Toggle tints: green for ECO and Safety, blue for Auto-save, Search and Network, default elsewhere. On Windows, a per-toggle tint needs a `ToggleSwitch` style override (`ToggleSwitchFillOn`); optional.
- Corner radii: buttons and dialogs 12, chips use capsules, HUD 6, covers 3–4.

---

## 16. iOS-only parts and Windows equivalents (summary)

| iOS feature | Windows equivalent | Decision |
|---|---|---|
| TabView / Catalyst tab bar | NavigationView (left pane) + InfoBadge | Port |
| `onOpenURL` cortex:// | Protocol activation + single instance | Port |
| `.cortex`/`.zip` document types | File type association | Port |
| UIWindow privacy blur | Overlay Grid with Acrylic on minimize (optionally on deactivate); optional `WDA_EXCLUDEFROMCAPTURE` | Port |
| scenePhase background lock | Minimize / session lock / suspend → lock | Port |
| LocalAuthentication Face/Touch ID | `UserConsentVerifier` (Windows Hello) | Port |
| Keychain | PasswordVault or DPAPI | Port |
| UserDefaults / @AppStorage | `settings.json` + observable SettingsService | Port |
| UNUserNotificationCenter | `AppNotificationManager` | Port |
| TipKit | InfoBar / TeachingTip + dismissed flags | Port |
| Haptics | none | Skip |
| Orientation lock | none | Skip |
| NWPathMonitor | `NetworkInformation` | Port |
| Low Power Mode | `PowerManager.EnergySaverStatus` | Port |
| Vision OCR | `Windows.Media.Ocr` | Port |
| Apple Translation (on-device, `.translationPresentation`) | none; server engine only | Partial |
| ICU Hans→Hant | `LCMapStringEx` / OpenCC | Port |
| Foundation Models (AIFeatures) | none needed (unused) | Skip |
| Metal / CIFilter engine picker, Benchmark | n/a | Skip |
| CADisplayLink animations (lock wall, wallpaper) | `CompositionTarget.Rendering` / Composition animations | Port |
| MainBlockSampler, TapDiagnostic | n/a | Skip |
| MainStallMonitor, frame monitor | DispatcherQueue heartbeat | Optional |
| ShikigamiEngine UDP telemetry | n/a | Skip |
| SideStore update source | Own JSON source or GitHub Releases | Adapt |
| DeviceCapability WebP warning | always false | Stub |
| AVFoundation + Vision barcode scanner | MediaCapture + ZXing.Net + OCR, or manual ISBN entry | Optional |
| ShareLink | `DataTransferManager` (interop) or FileSavePicker | Port |
| UIPasteboard | `Clipboard.SetContent(DataPackage)` | Port |
| `UIApplication.open` | `Launcher.LaunchUriAsync` | Port |
| File importer `.json` / `.folder` | FileOpenPicker / FolderPicker (with `InitializeWithWindow`) | Port |
| Mac-only download folder / external folders | Show on Windows | Port |
| iOS background download tasks | download spec | – |

---

## 17. Localization (Localizable.xcstrings)

- Format: Xcode String Catalog v1.1, **source language `ja`**, **561** keys.
- Localizations present (keys with a value):

| Language | Keys |
|---|---|
| en | 497 |
| ko | 482 |
| zh-Hans | 482 |
| zh-Hant | 448 |
| de | 447 |
| es | 447 |
| fr | 447 |
| ja | 28 |

- States: 3252 translated, 26 new. Extraction state: 353 none, 157 manual, 51 stale. 54 keys have no localizations.
- **Key naming:** a key is the source string itself, as Xcode auto-extracts it. Most keys (486) are Japanese UI text. 64 are ASCII (e.g. `ACKNOWLEDGE`, `CORTEX PROTOCOL`, `Debug Log`, `Search logs...`, `%lld / %lld entries`, `%lldMB (peak %lld)`, `%lldMB / %lldMB`, `Run Benchmark`, `No test images available`, `CHARACTER CENSUS`, `AVG AGE (%lld/%lld)`, `Local gallery not found for gid=%lld`). Format specifiers are Swift's `%lld` (integer) and `%@` (string); 72 keys contain them.
- **What the English build really shows:**
  - `EhViewerApp` forces `AppleLanguages = ["en"]`.
  - The current Swift code uses English literals. Almost none of the shell and settings strings exist as catalog keys (e.g. "Settings", "Gallery", "Safety Mode", "Biometric Lock" are missing), so SwiftUI shows the literal English.
  - The catalog is therefore legacy (from the Japanese original) and does not drive this UI. Exceptions are the Japanese literals "ログをクリア" and "%lld件のログ" (7.23).
- **Windows recommendation:**
  - Ship en-US only, in `Strings/en-US/Resources.resw`, with dotted keys per screen, e.g. `Settings.Security.BiometricLock`, `Lock.Unlock`, `Update.NewVersion.Title`.
  - Values are the verbatim strings in this document. Use `{0}` placeholders where Swift interpolates.
  - Do not import the xcstrings catalog.

### 17.1 Shell and settings UI strings (verbatim checklist)

Strings not already given verbatim in sections 3–14:

- Tabs: Gallery, Favorites, For You, Library, History, Favorite Character Management, Settings, Wishlist.
- Lock: Cort:EX, Authentication failed, Unlock, Unlock with PIN, Retry with {biometry}, Enter PIN, Wrong PIN ({n} attempts left), PIN Locked, Retry in {n} seconds, Face ID / Touch ID / Passcode.
- PIN setup: Set PIN, Change PIN, Enter current PIN, Enter new PIN, Re-enter to confirm, Wrong PIN, PINs don't match, Failed to save, Cancel.
- Overlays: Importing..., Import complete, Import failed, ECO, Offline.
- Cellular: Mobile Data, WiFi disconnected. Continue downloading on mobile data?, Continue, Stop, Always Allow.
- Section headers: Info, E-Hentai, nhentai, nhentai API key, nhentai login info, Theme, Display, Favorites, Quality Settings, Animation Playback, Real-time Translation, Translation Engine, Security, ECO / ECO MODE, How to Use, PHOENIX MODE, Auto-save, Image Processing Engine, Search, Network, Debug, Cache Management, Download folder (Mac), External folders (Mac), Benchmark, Safety Mode.
- Common buttons: OK, Cancel, Delete, Delete all, Delete All, Execute, Reset, Clear all, Close, Done, Clear, Copy, Copied, Refresh, Later.
- Log viewer: Debug Log, Search logs..., {filtered} / {total} entries.
- Sync log: Sync log.
- Wallpaper: Loading...
- Benchmark (if ported): Benchmark, Run Benchmark, Benchmarking..., CIFilter vs Metal × 5 runs, No test images available, Small / Large {w}×{h}, Original, Metal, Retry.
