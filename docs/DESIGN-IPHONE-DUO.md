# CortEX for iPhone: design rules for the iPhone Duo

The iPhone Duo is a foldable: a 5.4" outer screen and a 7.6" inner screen, and the app moves between them when the
phone folds or unfolds. Follow these rules in every change to the iOS app (`EhViewer/`). Adopted 2026-12-16 from the
same rules in another app of the owner's, adapted to a reader.

## The screens

| Screen | Size (points) | Layout |
|---|---|---|
| Flat iPhones | at most 440 on the short side (Pro Max 440 × 956) | the normal iPhone layout |
| Duo, folded: **outer screen** | 466 × 678 | **exactly like a flat iPhone**: tab bar at the bottom, toolbars at the top |
| Duo, unfolded: **inner screen** | about 669 × 951 | the same app; **held sideways**, the system moves the tabs and every toolbar item into the **bar on the right edge, below the camera**; **held upright**, it keeps the tab bar at the bottom |

- Tell the inner screen by the window's size: `ScreenKind` in `EhViewer/Views/ScreenLayout.swift` (short side
  ≥ 560 pt on a phone). Never by the model, the orientation or `userInterfaceIdiom` alone: the Duo reports the phone
  idiom on both screens. Views read the window's size from `@Environment(\.windowSize)` (set once in `ContentView`);
  code outside the view tree uses `ScreenKind.currentWindowSize` / `ScreenKind.isLargeScreen`.
- Don't hard-code the inner screen's size, the bar's width or the camera's position. Use safe areas.

## Rule 1: every menu item goes to the bar

On the inner screen held sideways the system (iOS 27.1 SDK and later) moves a standard `TabView`'s tabs and every toolbar item of a
`NavigationStack` into the bar on the right. Let it:

- Tabs are `Tab` items in the one `TabView` in `ContentView`; actions are `ToolbarItem` / `ToolbarItemGroup` / `Menu`
  in a `.toolbar`. **Never draw a tab bar or a row of action buttons by hand** for a page's menu: the system doesn't
  move those.
- **Five tabs at most.** A flat iPhone folds extra tabs into the system's "More" tab, but the inner screen showed all
  eight in one squeezed bar at the bottom when held sideways (seen on the phone, 1.0.55). Less used pages (History,
  Characters, Settings, Wishlist) are in CortEX's own More tab (`MoreTab.swift`); each of those pages puts
  `.moreBackButton()` on its root view.
- **Every toolbar button is a `Label` with a title and an SF Symbol**: `Label("Search", systemImage: "magnifyingglass")`,
  also Close (`xmark`), Cancel (`xmark`), Done / OK / Apply (`checkmark`). Text-only buttons (`Button("Close")`) stay
  horizontal and never reach the bar; image-only ones (`Image(systemName:)`) have no name for the overflow menu or
  VoiceOver. A toolbar shows only the icon anyway.
- **Never hold the inner screen to portrait** (`AppDelegate.orientationLock` doesn't apply there): an app kept upright
  while the phone is sideways gets the bottom tab bar. After changing which orientations are allowed, tell iOS
  (`AppDelegate.orientationsChanged()`).
- Never opt out (`.toolbarVerticalBehavior(.disabled)`), and don't put actions in `.principal`.
- If the bar gets crowded, rank items with `.visibilityPriority` rather than removing them.
- Buttons inside a page's content (the reader's own controls, "Download" on a gallery page) aren't menu items and stay
  where they are.

## Rule 2: the outer screen is a flat iPhone

Nothing Duo-specific happens on the outer screen. Pushed pages go back with the system's swipe from the left edge:
don't hide the back button of a pushed page.

**Exception: the readers** (`GalleryReaderView`, `NhentaiReaderView`, `LocalReaderView`). They are full-screen content
like Photos: their controls are an overlay that hides with a tap, the tab bar is hidden while they are open, and they
close with their own swipe. Horizontal paging owns the left edge there.

## Rule 3: keep content clear of the bar, the camera and the fold

- Interactive content respects the safe area. Only backgrounds and the page images use `.ignoresSafeArea()`.
- Overlays you add yourself (reader controls, toasts, the ECO and Offline badges) are placed inside the safe area,
  never at a fixed distance from the screen edge.
- Text and controls avoid the fold on a half-open phone.

## Rule 4: use the room, keep the place

- Grids keep the iPhone's cell size and show **more columns** on the inner screen
  (`GalleryGridColumns.phoneColumnCount`: 3 on iPhones, 5 upright and 7 sideways on the inner screen). Type sizes
  stay the iPhone's.
- Two-page spreads (`PagedReaderView.isSpreadMode`) are on for an iPad **and the inner screen** held sideways.
- The view tree stays the same on every screen (one `TabView`; only column counts change), so folding and unfolding
  keep each tab's state, scroll position and open pages.

## Rule 5: the unfold animation

- When the phone is unfolded while CortEX is open (`unfoldEffect` in `ScreenLayout.swift`): the page opens out from the
  middle (scale 0.94 → 1, spring 0.55 s, bounce 0.16) and a soft white light runs from the crease to both edges and
  fades (0.8 s). Folding needs no effect.
- Reduce Motion: no scale, no light. Not at launch: only a real change from the outer to the inner screen counts.

## Checking

- The app compiles only in the `Build unsigned IPA` workflow (no Mac); it must use Xcode 27.1 or later (runner
  `xcode-27`).
- Check a change at 393 pt wide (a regular iPhone) and at 466 × 678 pt (the outer screen).
- The API details behind Rule 1 come from third-party write-ups (github.com/artemnovichkov/iPhone-Duo-by-Examples,
  heynavid.com/duo/developers), not Apple's pages. They say the bar is vertical on the inner screen held sideways and
  horizontal held upright, and name no API that forces it vertical upright. They also say the outer screen has a
  vertical bar, which differs from the table above: check on the phone and correct this file.
