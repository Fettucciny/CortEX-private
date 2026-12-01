# Porting spec: readers and image pipeline (iOS SwiftUI → WinUI 3 / C#)

Source of truth: `EhViewer/` Swift sources (state as of 2026-11-30). This spec is written so the reader can be re-implemented **without reading the Swift**. All numbers are copied from code. "pt" = iOS points (≈ WinUI DIPs, effective pixels). "px" = physical pixels.

Covered files: `ViewModels/ReaderViewModel*.swift`, `ViewModels/PageImageHolder.swift`, `Views/GalleryReaderView.swift`, `Views/NhentaiReaderView.swift`, `Views/PagedReaderView.swift`, `Views/PageCellView.swift` (cell used by the E-H vertical reader), `Views/ZoomablePageViewer.swift`, `Views/ZoomableImageOverlay.swift`, `Views/ScrubPreview.swift`, `Views/CachedImageView.swift`, `Views/AnimatedImageView.swift`, `Views/AnimatedVideoView.swift`, `Views/AnimationModeDialog.swift`, `Views/TranslationOverlayView.swift` (hosting only), `Services/ImageCache.swift`, `Services/SpriteCache.swift`, `Services/ReaderModeResolver.swift`, `Services/Animated*`, `Services/WebP*`, `Services/HDREnhancer.swift`, `Services/MetalImageProcessor.swift`, `Services/CoreMLImageProcessor.swift`, `Services/ImageUpscaler.swift`, `Services/EcoMode.swift`, `Services/SafetyMode.swift`, `Services/AsyncSemaphore.swift`, `Shikigami/*`.

Out of scope (covered elsewhere): translation internals, network client (`EhClient`, `NhentaiClient`), DownloadManager internals, LocalReaderView (offline library reader), favorites.

---

## 0. Big picture

There are **two online readers** with different architectures:

| | E-Hentai reader (`GalleryReaderView` + `ReaderViewModel`) | nhentai reader (`NhentaiReaderView`) |
|---|---|---|
| State | ViewModel with one `PageImageHolder` per page (observable per page) | View-local dictionaries `images`, `rawImages`, `pageDataCache` |
| Page source | Gallery "image page" URLs (20 per detail page) → resolve each to an image URL → fetch | Direct page URLs from gallery JSON (`gallery.images.pages[i]`: ext, path, thumbPath) |
| Concurrency cap | yes (3 / 5 / 20) | none |
| Disk cache | `ImageCache` (reader dir) + URL caches | none (only download folder if downloaded) |
| Prefetch | ±2/±5 (±5/±15 spread) bounded by distance 5/10 | always ±5 |
| Vertical cell | `PageCellView` (animated WebP ▶, retry button, progress, tap-to-zoom) | simple image/spinner (no zoom tap, no retry UI, no animation playback) |
| Horizontal | `PagedReaderView` (shared) | `PagedReaderView` (shared) |
| Filters | `applyFilterPipeline` (VM) | `applyFiltersAsync` (view, gated to 2 concurrent) |

Shared pieces: `PagedReaderView` (paging + spread), `ZoomableImageOverlay` (zoom), `AnimationModeDialog` + `ReaderModeResolver` (animated-gallery direction resolution), filters (`LanczosUpscaler`, `HDREnhancer`, `CoreMLImageProcessor`), `AnimatedPlaybackCoordinator`.

Recommended Windows structure: one `ReaderPage` (XAML) hosting either `VerticalReaderView` or `PagedReaderView`, driven by a `ReaderViewModel` that has two page-source strategies (`EhPageSource`, `NhPageSource`). Port the E-H VM semantics for both (the nh reader is a simpler subset; behaviour differences are listed so you can decide whether to keep them).

Dead / non-reader code:
- `ZoomablePageViewer` + `PageZoomableScrollView` are **never instantiated** (dead). Spec'd briefly in §5.3 only for completeness.
- `MetalImageProcessor` is used only by `BenchmarkView`; the `useMetalPipeline` setting is never read by the reader. Skip on Windows.
- `ScrubPreview` is used by the **library grid** (DownloadsView), not the reader (§16).
- `ReaderViewModel.scrollStateChanged(isDragging:)` is never called → `isScrolling` is always `false`.
- `PageImageHolder.animatedWebPData` is never set by current loaders (legacy path; only cleared).

---

## 1. Reader lifecycle and direction resolution

### 1.1 Opening
- Callers pass `initialPage` (0-based). Sources: page tapped in a thumbnail grid / preview, URL scheme request, history/favorites preview. The reader itself does not look up the last-read page (see §9).
- E-H init: `ReaderViewModel(gallery, host, initialPage, thumbnails)`: `totalPages = max(gallery.pageCount, 1)`, `currentIndex = initialPage`, load `<gid>_resolved.json` URL cache, and if a thumbnail for `initialPage` is available synchronously, show it as placeholder.
- `isFavorited` initial value read from local favorites cache.
- On appear (`.task`):
  1. `ShikigamiEngine.currentScreen = "R:<route>"` (telemetry, §20).
  2. `ReadHistoryStore.markAsRead(site, gid)` (idempotent "read" flag, greys out titles elsewhere).
  3. `viewModel.reopenForDisplay()` (clears `isClosed`).
  4. Set tip parameters (`RTLSliderTip.isRTLMode = readingOrder==1 && direction==1`, `AutoSaveTip.autoSaveEnabled`).
  5. `await resolveReaderMode()` (§1.2). Until resolved, **nothing but black background is shown** (no page content).
  6. Start `monitorAnimationDetection()` task (§1.3).
  7. `await viewModel.loadImagePages()` (§10.4).
- nh `.task`: markAsRead; `DownloadManager.setReaderActive(gid: -id, true)` (download throttling hint); resolve mode; start monitor; `loadPage(initialPage)` and ±1…±5.
- nh galleries use **negative gid** (`gid = -gallery.id`) everywhere in shared services (download dir, override store, playback readerID).

### 1.2 Direction resolution (`ReaderModeResolver.resolve`)
Settings: `readerDirection` (0 = vertical scroll, 1 = horizontal paging). Horizontal paging cannot play animated WebP, so galleries with animation may be forced/asked.

Input: `gid`, `userDirection`, optional `forcedDirection` (always nil today), optional `localMeta` (local reader only), optional `heuristicHit` (online readers).

Ladder (first match wins):
0. `forcedDirection` set → ensure the download meta's animated-WebP scan; if not animated → that direction. (unused)
1. `userDirection != 1` → **vertical, no dialog** (vertical can play animations).
2. If download metadata exists for gid (or localMeta): run/await `ensureAnimatedWebpScanned(gid)`; `hasAnim = meta.hasAnimatedWebp` (local: nil→false; online: nil = unknown).
   - `hasAnim == false` → horizontal.
   - `hasAnim == true` → if `meta.readerModeOverride` set → that (horizontal→1, vertical→0); else **ask user**.
   - nil → continue.
3. `heuristicHit == true` → **ask user** (no place to persist an override for non-downloaded galleries, so it asks every time).
4. Otherwise → horizontal.

Heuristics:
- E-H: title contains `"Animated"`, `"GIF"`, `"gif"` or `"🎥"`.
- nh: same title test on `displayTitle`, OR any tag name lowercased `== "animated"` or contains `"gif"`.

### 1.3 Runtime animation detection (online fallback)
Only if `userDirection == 1`. Poll every **500 ms, up to 60 times (30 s)**. Stop if: task cancelled, already handled, dialog showing, or meta has an override. E-H: if any of pages `0..<min(5,total)` has `animatedFileURL` or `animatedWebPData` → show dialog once. nh: if any of the first 5 pages' raw `Data` is an animated WebP (`WebPAnimationDetector.isAnimatedWebP(data:)`) → show dialog once. The E-H task handle is stored and cancelled on disappear.

Note: when the dialog appears at runtime the reader is already showing in horizontal mode; choosing "Vertical" switches `resolvedDirection` live.

### 1.4 Animation mode dialog (`AnimationModeDialog`)
Drawn as an **in-place overlay**, not a modal sheet (a sheet caused an infinite re-presentation loop on iOS). Windows: a `ContentDialog` is fine but make sure it is shown once per reader instance (guard flag), or use an overlay Grid.

- Full-screen dim: black 55 % opacity.
- Card: material background, corner radius 20, horizontal margin 24.
- Contents (top→bottom, spacing 20): icon `play.rectangle.on.rectangle.fill` 52 pt orange (top padding 32); title "Gallery Contains Animation" (title2 bold); body "Videos don't play in horizontal page mode.\nSwitch to vertical scrolling?" (secondary, centered, h-padding 20); toggle "Don't ask again" (h-padding 32, top 8); buttons (spacing 12, h-padding 24, bottom 28):
  - "Vertical Scroll" — primary (semibold, full width, 12 pt vertical padding, blue background, white text, radius 12).
  - "Open Horizontally" — secondary (gray 20 % background, radius 12).
- Toggle initial value each time the dialog opens = `animationDialogDontAskDefault` (default **true**). On either button: save toggle state back to `animationDialogDontAskDefault`; call `onChoose(mode, dontAskAgain)`; close.
- Reader's `onChoose`: if dontAskAgain → `DownloadManager.setReaderModeOverride(gid, mode)` (no-op if the gallery has no download metadata); `resolvedDirection = horizontal ? 1 : 0`.
- App settings has "Reset Animated Gallery Mode Choices" (clears all overrides).

### 1.5 Closing / dismiss (E-H `handleDismiss`)
- If `autoSaveOnRead` is OFF → close.
- Else `DownloadManager.checkAutoSaveCompletion(gid, pageCount)` → `(saved, total)`:
  - `saved >= total && total > 0` → close.
  - `saved > 0` → spring the drag offset back to 0 (response 0.3, damping 1.0) and show alert **"Register as saved"**, message `"<saved>/<total> pages saved. Download the rest?"`, buttons: "Download remaining" (close, then after 0.5 s `startDownload(gallery, host)`), "Close as is" (`deleteDownload(gid)` then close), "Cancel".
  - else close.

nh `handleClose`:
- Downloading this gallery → alert **"Downloading"**, message `"Download in progress (<current>/<total>). What would you like to do?"`: "Continue in background" (close), "Cancel and Delete" (destructive: cancel + delete download, close), "Cancel".
- Already downloaded → close.
- `autoSaveOnRead && pageDataCache not empty` → alert **"Register as saved"**, `"<pageDataCache.count>/<total> pages read. Download the rest?"`: "Download Remaining" (write each cached page `Data` to the download folder if missing — page 0 also as cover —, create metadata `DownloadedGallery(gid:-id, token:"nh_<media_id>", source:"nhentai", downloadedPages, isComplete = saved >= total)` if none, start `startNhentaiDownload`, close), "Close as is", "Cancel".
- else close.

### 1.6 On disappear (memory release — important, was a repeated bug on iOS)
E-H:
1. Cancel animation-monitor task and jump-retry task.
2. `AnimatedPlaybackCoordinator.closeReader("cell-<gid>")` → stop all playback of this reader, clear animated source LRU cache, drop all frame caches.
3. `viewModel.releaseAllForClose()`: set `isClosed = true` **first**, cancel every tracked task, `resetAllState()`, drop `pageHolders`, `imagePageURLs`, `resolvedImageURLs`, `thumbnails`, set `hasLoadedImagePages = false`.
4. `ImageCache.purgeMemoryCache()` (memory only; disk kept).

nh: `setReaderActive(false)`, `closeReader("cell-<-id>")`, clear `images`, `rawImages`, `pageDataCache`.

Rule to port: every background task created by the reader must be tracked and cancelled on close, and every continuation that writes back into reader state must check `cancelled || isClosed` after each await; holder lookup after close must return a throwaway holder that is **not** inserted into the dictionary.

---

## 2. Vertical scroll reader

### 2.1 Layout
- Black background, full-bleed (ignores safe area).
- Lazy vertical list, spacing 0, one cell per page `0..<max(totalPages,1)`, each cell full width, image `aspect fit` width-filling. No scroll indicators.
- Windows: `ScrollViewer` + `ItemsRepeater` (`StackLayout`, virtualizing) or `ListView` with no selection/spacing. Item = page index.

### 2.2 Cell (E-H `PageCellView`, vertical branch)
Priority order:
1. `holder.animatedFileURL != nil` →
   - `animPlaybackMode == "mp4"` (legacy): `GalleryAnimatedWebPView(.url)` with `autoPlayIfActive = (index == currentIndex)` (§15.9).
   - else (default `"webp"`): `BoomerangWebPView(sourceURL, readerID "cell-<gid>", pageIndex, staticPlaceholder: holder.image)` (§15.5). Tap → zoom (see 2.4).
2. `holder.animatedWebPData != nil` → same with `.data` (legacy, not populated today).
3. `holder.image != nil` → image (fit, full width) with overlays:
   - DL progress capsule at bottom (bottom padding 14) when `0 < loadProgress < 1`: [small spinner scale 0.6] [linear bar width 130] ["NN%" caption2 monospaced] in a capsule, padding h12/v7, black 60 %.
   - else if `holder.isPlaceholder && qualityMode >= 2`: small spinner at bottom (scale 0.6, padding 6, black 40 % circle, bottom padding 8) = "thumbnail shown, full image loading".
   - if `holder.isTranslating`: top badge "Translating..." (spinner scale 0.5 + caption2, capsule, black 50 %, padding h10/v5, top padding 8).
   - Tap → `onTap(image)` → open zoom overlay — **only when vertical size class is regular** (i.e. not iPhone landscape).
4. `holder.isFailed` → failed view: triangle icon (title), "Failed to load page <n>" (subheadline), reason (caption2 gray), "Retry" button with arrow.clockwise (prominent, blue, padding h20/v10) → `viewModel.retry(index)`. Min height = placeholder height.
5. else loading view: spinner + "Page <n>" (caption, gray). Min height = placeholder height.

Placeholder height (`placeholderMinHeight`): on iOS (not Mac) `screenWidth × estimatedAspect`; otherwise 300 pt. `estimatedAspect = viewModel.estimatedPageAspect` (h/w), initial **1.42**, updated from every loaded image/thumbnail if `0.3 < aspect < 3.0` and it changed by > 0.01. Purpose: stop the lazy list's estimated layout from jumping when images arrive (it broke long jumps).
→ **Windows**: `placeholderHeight = viewportWidth × estimatedAspect` (recompute on viewport resize). Do the same for the nh reader (iOS nh uses fixed min 300).

### 2.3 Cell (nh vertical)
- If image (translated version when translation mode on and ready, else `images[i]`) → fit, full width.
- Else spinner + "`<i+1> / <total>`" (caption gray), min height 300.
- Progress capsule identical to E-H, bottom padding 14, from `progressStore.map[i]`.
- No tap action, no retry UI (a failed page keeps spinning; it is retried when the cell appears again because `loadingPages` is cleared).

### 2.4 Current page, prefetch and scroll-to
- E-H: each cell's `onAppear` → `viewModel.onAppear(index)` (sets `currentIndex = index`, runs eviction sweep, loads, prefetches — §10.2). `onDisappear` → `viewModel.onDisappear(index)` (distance-based eviction).
- nh: cell `onAppear` → `currentIndex = index`, `loadPage(index)`, and unless Eco: `loadPage(index±1…±5)`.
- iOS semantics: "current page" = **most recently appeared cell** (bottom cell while scrolling down, top cell while scrolling up). **Windows recommendation**: derive current index from the item intersecting a fixed probe line (e.g. 1/3 of viewport height from top) on `ViewChanged`; call `onAppear` for items realized by the repeater (`ElementPrepared`) for loading purposes.
- `scrollTarget` (E-H) → `scrollWithRetry(target)`:
  - Cancel previous retry task. Optional initial delay (200 ms on first appear if `initialPage > 0`; 100 ms when `totalPages` grows past `initialPage`).
  - Up to **5 attempts**: scroll target to **top** (first attempt animated when it came from `scrollTarget`, others instant), wait **300 ms**, `distance = |currentIndex - target|`; `≤ 3` → done; if distance grew vs. previous attempt → user is scrolling, abort.
  - Windows: `repeater.GetOrCreateElement(i).StartBringIntoView(new BringIntoViewOptions{ VerticalAlignmentRatio = 0, AnimationDesired = first })` with the same retry loop.
- nh: `sliderJumpTarget` → single `scrollTo(target, top)`; on appear scroll to `initialPage` once (no retry).
- Keyboard (iOS, hardware keyboard): ↑ → `scrollTarget = current-1`, ↓ → `current+1` (E-H via scrollTarget; nh via `jumpTo`).

### 2.5 Controls toggle & dismiss gestures (vertical)
- Long press anywhere: E-H **0.5 s**, nh **0.3 s** → toggle controls (animated 0.2 s easeInOut).
- Left-edge swipe-to-close (vertical mode only, not while zoomed): a 24 pt invisible strip on the leading edge. Dragging right moves the whole reader by `dx` (only positive) and fades it: `opacity = max(0, 1 - dx/400)`.
  - E-H release: close if `predictedEndTranslation.x > 220` OR `translation.x > 120`; else spring back (response 0.3, damping 1.0).
  - nh release: if `translation.x > 120` → animate back (0.2 s) then `handleClose()`; else animate back.

---

## 3. Horizontal paging reader (`PagedReaderView`, shared)

Implemented with `UIPageViewController(.scroll, horizontal, interPageSpacing 0)`, black background. Each "page view controller" (`ReaderPageVC`) shows either one page or a **spread** (two pages composed into one image). Windows: custom presenter (recommended) or `FlipView`; see §3.7.

### 3.1 Inputs
`totalPages`, binding `currentPage`, binding `showControls`, `readingOrder` (0 = left-to-right binding, 1 = right-to-left (manga), **default 1**), `imageForPage(i) -> image?`, `onPageAppear(i)`, `onDismiss`, `onZoomImage(image)`.

### 3.2 Spread mode condition
`isSpreadMode = device is iPad AND window width > window height` (first window scene bounds). iPhone never spreads. Re-evaluated on device orientation change: after **0.3 s** rebuild the current page VC with the same page index.

**Windows proposal (resizable window):**
- Setting `ReaderSpreadMode` = Auto | Single | Double (new; default Auto).
- Auto: spread when `viewportWidth > viewportHeight` (same rule as iPad) **and** `viewportWidth >= 900 DIP` (avoid spreads in narrow landscape windows). Add hysteresis (e.g. enter at aspect ≥ 1.05, leave at ≤ 0.95) so resizing across the square doesn't flap.
- On `SizeChanged`, debounce **300 ms** (same as iOS rotation delay), recompute spread flag, re-normalize the current page and rebuild the view.

### 3.3 Pairing algorithm (port exactly)
`isWide(i) = image(i) loaded AND image.width > image.height` (unloaded pages count as **not wide** — pairing may shift once images load; that is existing behaviour).

`normalizeIndex(index)` → first page of the group containing `index`:
```
if !spread or index <= 0: return index
if isWide(index): return index
pairStart = 1; i = 1
while i <= index:
    if isWide(i): i += 1; pairStart = i; continue
    if i == index: return pairStart
    next = i + 1
    if next <= index and !isWide(next): i = next + 1; pairStart = i
    else: i += 1; pairStart = i
return index
```
Page 0 (cover) is always alone; wide pages are alone; other pages pair (1,2), (3,4)… with the pairing restarting after a wide page.

`spreadPages(index)` → `(left, right?)`:
```
if !spread: (index, nil)
if index == 0: (0, nil)
if isWide(index): (index, nil)
norm = normalizeIndex(index); r = norm + 1
if r >= totalPages or isWide(r): (norm, nil)
readingOrder == 1 (RTL): (left: r, right: norm)   // higher page on the LEFT
else:                    (left: norm, right: r)
```
`nextSpreadIndex(i)`: `norm = normalize(i)`; `advance = norm + (pair has right ? 2 : 1)`; nil if `>= totalPages`.
`prevSpreadIndex(i)`: `norm = normalize(i)`; nil if `norm <= 0`; `step = pair(norm) has right ? 2 : 1`; return `normalize(max(0, norm - step))`.
(Note: the back step uses the *current* group's size, not the previous group's — keep as is or fix; it re-normalizes so it lands on a valid group start.)

### 3.4 Direction mapping
- Swipe / data source: in RTL, the page **before** (revealed by swiping finger left→right) is `nextSpreadIndex` (advance), the page **after** is `prevSpreadIndex`. In LTR the reverse (standard).
- `goForward` = "right-edge action": RTL → `prevSpreadIndex` (go back), LTR → `nextSpreadIndex`.
- `goBackward` = "left-edge action": RTL → `nextSpreadIndex` (advance), LTR → `prevSpreadIndex`.
- i.e. **in RTL tapping the left edge advances**, in LTR tapping the right edge advances.
- Tap navigation replaces the page **without animation**; then sets `currentPage = newVC.pageIndex` and posts `pageChanged(page)`.
- Swipe completion: `currentPage = vc.pageIndex` + post `pageChanged`.
- External `currentPage` change (slider, keys): if the displayed VC's index ≠ `normalizeIndex(currentPage)` → replace (no animation), direction forward if `currentPage > shown`.

### 3.5 Gestures inside the pager
| Gesture | Zone / condition | Action |
|---|---|---|
| Single tap | `x < width/4` | `goBackward` |
| Single tap | `x > width - width/4` | `goForward` |
| Single tap | middle 50 % | toggle controls (0.2 s) |
| Double tap | anywhere on page | `onZoomImage(currently displayed image)` — for a spread this is the composed 2-page image. (Single tap is not delayed waiting for double tap: a double tap also fires the single-tap action of its zone.) |
| Long press | ≥ 0.3 s | toggle controls (UIKit recognizer). E-H **also** attaches a SwiftUI long-press 0.3 s on the pager → possible double toggle; implement once on Windows. |
| Vertical pan | begins only if `|vy| > 1.5 × |vx|` | translate view by `dy`, `alpha = max(0, 1 - |dy|/300)`; release: `|dy| > 120` → `onDismiss()`, else animate back 0.2 s |
| Horizontal swipe | — | page turn (UIPageViewController scroll) |

Edge zones are **proportional** (25 % / 50 % / 25 %); keep proportional on Windows.

### 3.6 Page content (`ReaderPageVC`)
- Single: image view, aspect fit, black, fills the page.
- Spread: one image view showing a **composed** image (composition is done when the VC appears, not when pre-created):
  - `composeTwoPages(left, right)`: `H = max(left.h, right.h)`; each scaled to height H keeping aspect; canvas `(leftW + rightW) × H`, **white fill**, left drawn at x=0, right at x=leftW. Done on the background image queue; result applied only if both source images are still the current ones (stale-drop). Skip re-composition if left/right identity unchanged (avoids flicker).
  - If right page not loaded yet, show left alone (and invalidate the "last composed" cache).
- Spinner (medium, white, centered) while any needed image is missing.
- **Polling**: while visible, every **0.5 s** re-read `imageForPage` and update (this is how holders' late images reach UIKit). Stop on disappear.
- `onDidAppear` (once): spread → `onPageAppear(left)` then `onPageAppear(right)`; single → `onPageAppear(norm)`. (Prefetched/not-yet-visible VCs do not trigger loads.)
- **Windows**: don't compose bitmaps; lay out two `Image` controls side by side in a Grid with `Height` bound to the row and widths proportional to aspect (equal heights, white background behind). Bind directly to observable holders → no polling needed. For zoom of a spread, zoom the container (or render it with `RenderTargetBitmap` if you keep "zoom overlay takes an image").

### 3.7 Host wiring
E-H (`horizontalReader`):
- `imageForPage = holder(i).image`, `onPageAppear = viewModel.onAppear(i)`, `onDismiss = handleDismiss`, `onZoomImage = set zoomImage`.
- Bottom progress bar (`ReaderHProgressBar`): watches holder(current) and, in spread mode, holder(`min(current+1, total-1)`); shows the first with `0 < progress < 1`; same capsule as §2.2; bottom padding 34; **hit-testing disabled** (must not swallow edge taps).
- `onAppear`: `horizontalPage = initialPage`.
- On `pageChanged(page)` notification (ignored while slider dragging): sync `horizontalPage` and `viewModel.currentIndex`.
- `horizontalPage` change: heal stuck slider; if not sliding, `sliderValue = page`.
- Keyboard: ← → `horizontalPage - 1`, → → `horizontalPage + 1` (clamped), **not** RTL-aware and not spread-aware (normalized by the pager). See §7 for the Windows proposal.
nh: same, with `imageForPage = shownImage(i)` (translated if available), `onPageAppear` → `currentIndex = i; loadPage(i); ±5 unless Eco`; progress from `progressStore`; `horizontalPage` change → `currentIndex = newPage`.

---

## 4. Reader view layering (z-order, bottom → top)

E-H (`GalleryReaderView`):
1. Black background (full-bleed).
2. Reader content (vertical list or pager) — only after direction is resolved.
3. Invisible translation manager (0×0, no hit testing).
4. Controls overlay (top bar + bottom bar) — if `showControls && zoomImage == nil`.
5. Page bubble (while slider dragging).
6. Quality panel + transparent tap-to-close layer — if `showFilterPanel && zoomImage == nil`.
7. Zoom overlay — if `zoomImage != nil`.
Outer modifiers: whole stack offset by `dragOffset` (edge-swipe close) with fade; 24 pt leading strip (vertical mode, no zoom); tips stack overlaid at bottom (padding 120) when controls visible; animation-mode dialog overlay; alerts (jump, standard-quality confirm, register-as-saved).

nh (`NhentaiReaderView`): background → content → translation manager → controls + tips → zoom overlay → quality panel (above the zoom overlay, not hidden by it) → page bubble; same outer modifiers plus "Downloading" / "Register as saved" / "Failed to sync to server" alerts.

---

## 5. Zoom

### 5.1 Zoom overlay (`ZoomableImageOverlay`) — used by both readers
Opened by: vertical cell tap (E-H, regular size class only), pager double tap (both). Shows a **static image** (for animated pages the static placeholder/poster).
- Full-screen black, status bar hidden, on top of everything; controls overlay and quality panel are hidden while it is open (E-H).
- Zoom surface (`UIScrollView`), image view sized to image **pixel/point size**:
  - `minZoom = min(viewW/imgW, viewH/imgH)` (fit), initial zoom = min, centered via content insets.
  - `maxZoom = max(minZoom × 4, 4.0)` (4× fit, but at least 400 % of native size).
  - Bounces zoom; no scroll indicators.
  - Re-configured only when the view size changes.
- "At min zoom" ⇔ `zoom <= minZoom × 1.05`.
- Double tap: if `zoom > minZoom × 1.1` → animate to min, then **close the overlay after 0.3 s**; else zoom to `minZoom × 2.5` centred on the tap point.
- Vertical drag (only while at min zoom): moves overlay by `dy`, `opacity = max(0, 1 - |dy|/300)`; release `|dy| > 120` → close; else animate back 0.2 s.
- Live Text (iOS 16+): OCR text selection enabled on the zoomed image (VisionKit `ImageAnalysisInteraction`, `.textSelection`). Windows: optional via `Windows.Media.Ocr` + selectable overlay; reasonable to skip.
- Closing animation: 0.2 s easeOut fade.
- E-H: if vertical size class becomes compact (iPhone rotated to landscape) the overlay closes. Windows: not applicable.
- **Windows**: `ScrollViewer` with `ZoomMode=Enabled`, `Image Stretch="Uniform"` sized to the viewport → ZoomFactor 1 = fit; `MaxZoomFactor = max(4, 4 / fitScale)` where `fitScale = min(vw/iw, vh/ih)` in px→DIP terms; `MinZoomFactor = 1`; double-click/double-tap → `ChangeView(..., zoomFactor: 2.5)` centred on pointer; Ctrl+wheel / pinch zoom natively; recompute `fitScale` on `SizeChanged` (window resize) and keep the relative zoom.

### 5.2 Animated zoom overlay (`ZoomableAnimatedOverlay`)
Same as 5.1 but hosts an animated source view (§15.6) in the zoom surface; single tap center region (33 %–67 %) at min zoom → close; same vertical drag-to-close. Not reachable from the online readers' current wiring (LocalReader only); port only if needed.

### 5.3 `ZoomablePageViewer` (dead code)
Full-screen paging zoom viewer: tap zones `<33 %` left, `>67 %` right, middle closes; only at min zoom; left = `+1` in RTL / `-1` in LTR, right inverse; light haptic; page label "n / total" (caption, white 60 %) only at min zoom; max zoom 4.0 / `max(min×4,4)`. Not used — do not port unless desired.

---

## 6. Chrome (controls overlay), slider, page label, panels

`showControls` initial = **true**. When hidden: status bar hidden, home indicator hidden, tab bar hidden. Windows: hide the overlay; optionally go full-screen (F11) / hide title bar.

### 6.1 Top bar
HStack with padding (default 16), background = ultra-thin material at 80 % opacity:
- Close (xmark.circle.fill, title2, white) → dismiss flow (§1.5).
- Spacer, title (caption, white, 1 line), Spacer.
- Favorite heart (heart / heart.fill, title2; red when favorited). E-H: server add/remove first, update state+cache only on success (errors logged silently). nh: shown only if account usable; optimistic local toggle, API call in background; add failure → alert "Failed to sync to server" with "Complete in Safari" (open `https://nhentai.net/g/<id>/`), "Re-authenticate in Settings", "Cancel"; remove failure → open the gallery page in the browser.
- Translate (character.book.closed; blue when on): if turning **off** → `TranslationService.clearCache()`; toggle `translationMode`.
- Quality panel (slider.horizontal.3; yellow when panel open): toggle panel (0.2 s).

### 6.2 Bottom bar
VStack spacing 6, bottom padding 8, same material background:
- Slider (only if `totalPages > 1`): range `0 … max(total-1, 1)`, step 1, white tint, h-padding 16. **Layout direction RTL when `readingOrder == 1` AND horizontal mode** (slider fills from the right).
  - Drag start: `isSliding = true`, show the big page bubble (fade in 0.15 s).
  - Value change while sliding: record activity time; light haptic per integer change.
  - Drag end: `target = Int(sliderValue)`; E-H horizontal → `horizontalPage = target`, `currentIndex = target`; E-H vertical → `viewModel.jumpTo(target)`; nh horizontal → `horizontalPage = target`; nh vertical → `sliderJumpTarget = target`. Hide bubble after 0.3 s (fade 0.2 s).
  - While sliding, page changes from scrolling don't overwrite `sliderValue`; when not sliding, `sliderValue` follows the current page.
  - Stuck-slider heal: when a page change arrives and `isSliding` has been true with no slider activity for **> 2 s**, force `isSliding = false` (iPadOS bug workaround; harmless to port).
- Page bubble (while sliding): text `Int(sliderValue)+1`, system 72 pt bold, white, in a 140×140 circle of ultra-thin material, centered on screen. (The online readers intentionally show only the number — no thumbnail preview.)
- Row: page label button (subheadline, white, monospaced digits) → opens Jump dialog; Spacer; nh adds "nhentai" (caption2, orange).

### 6.3 Page label text
- `page = isSliding ? Int(sliderValue) : (horizontal ? horizontalPage : currentIndex)` (nh uses `currentIndex`).
- Vertical → `"<page+1> / <total>"`.
- Horizontal → `spreadPageLabel`: if not spread or page == 0 → `"<page+1> / <total>"`; if page is wide → same; else compute `pairStart` with the normalize loop, `pairEnd = pairStart + 1`; if `pairEnd >= total` or wide → `"<pairStart+1> / <total>"`; else `"<min+1>-<max+1> / <total>"` (e.g. `"5-6 / 100"`).

### 6.4 Jump dialog
Alert "Jump to Page", text field "Page number" (number pad), message `"Enter page number (1-<total>)"`, buttons "Jump" (`jumpTo(Int(text) - 1)`, clamped `0…total-1`) and "Cancel"; text cleared after either. Windows: `ContentDialog` with `NumberBox` (min 1, max total).

`viewModel.jumpTo(page)` (E-H): clamp; if **UserDefaults** `readerDirection == 0` → `scrollTarget = clamped` (note: uses the setting, not the resolved direction — if the setting is horizontal but the resolver forced vertical, jumps don't scroll; fix on Windows by using the effective direction); `currentIndex = clamped`; `requestLoad(clamped)`, `requestLoad(clamped+1)`; background: for `clamped…clamped+2`, if the thumbnail sprite isn't cached, download, decode and cache it (stops on close).
nh `jumpTo`: clamp; horizontal → `horizontalPage`; vertical → `sliderJumpTarget`; if not sliding `sliderValue = clamped`.

### 6.5 Tips (TipKit, shown above bottom bar, bottom padding 120, while controls visible)
| Tip | Condition | Title / message |
|---|---|---|
| ReaderControlsTip | always | "Show Controls" / "Long press to toggle controls" |
| ReaderSwipeDismissTip | horizontal | "Close Reader" / "Swipe up or down to close the reader" |
| HorizontalReaderTip | horizontal | "Tap Edges to Turn Pages" / "Tap left/right edges to turn pages. Tap center to show controls" |
| RTLSliderTip | horizontal && RTL | "Right-to-Left Mode" / "Slider direction is also reversed in RTL mode" |
| SpreadModeTip | iPad && horizontal | "iPad Spread Mode" / "Rotate iPad to landscape for 2-page spread. Double tap to zoom" |
| AutoSaveTip | E-H, autoSaveOnRead | "Auto-save" / "Viewed works are automatically saved locally" |
Windows: `TeachingTip`s shown once each (persist "shown" flags); reword for mouse/keyboard ("Click the edges / press ← →", "Resize the window wider for 2-page spreads").

### 6.6 Quality panel ("reader settings sheet")
E-H: slides up from the bottom (move+opacity), bottom padding 100, h-padding 16, material card radius 16, white text; a transparent full-screen layer behind it closes it on tap. Hidden while zoom overlay is open. If **Eco mode** is on, an Eco panel is shown instead.
nh: slides in from trailing edge, max width 320, h-padding 20, aligned top-trailing with top padding 60; no tap-outside dismissal.

E-H online panel contents (spacing 12):
1. Header: icon + "Quality Settings" (subheadline bold); if `onlineQualityMode <= 1` an orange capsule badge "Low Quality Mode".
2. Toggle "No Filter Mode" (green) → `noFilterMode`; on change `filterSettingsChanged()`.
3. If not noFilterMode:
   - Toggle "Image Enhancement Filter" → `imageEnhanceFilter`
   - Toggle "Denoise" → `denoiseEnabled`
   - Toggle "HDR-style Enhancement (Recommended for Color Works)" → `hdrEnhancement`; when Image Enhancement is on, show orange caption "(HDR integrated)" (HDR is ignored when the enhancement filter is on).
   - Toggle "AI Super Resolution" → `aiImageProcessing`
4. Toggle "Loop playback (Boomerang)" (purple) → `boomerangMode` (independent of no-filter mode).
5. Divider.
6. If low quality (mode ≤ 1):
   - Toggle "Super Resolution Mode" bound to `mode == 1`: on → `switchToUpscaleMode()` (mode 1), off → `switchToLowQualityMode()` (mode 0).
   - Button (orange) "Reload in standard quality" + caption "More data usage - fetches high-res images from server" → confirm alert "Reload in standard quality" / "Fetches high-res images from server. Data usage will increase." [Reload → close panel, `switchToStandardQuality()`] [Cancel].
   Else (standard):
   - Caption "Current: Standard Quality" (green).
   - Button (blue) "Switch to Low Quality" + caption "Reduced data usage, fast display from thumbnails" → close panel, `switchToLowQualityMode()`.
7. Divider. Toggle "Translation Mode" → `translationMode`.
8. If `viewModel.isLoading`: spinner (0.8) + "Loading..." caption.

E-H Eco panel: leaf icon (green) + "ECO Mode"; if low quality → orange "Reload in standard quality" (same confirm) else blue "Switch to Low Quality"; caption "Image processing OFF - Power saving" (green 70 %).

nh panel: same header/filters (no Boomerang toggle), divider, low quality → caption "Current: Low Quality Mode" (orange) + "Reload in standard quality" button that **immediately** sets mode 2 and `nhReloadAll()` (no confirm); standard → "Current: Standard Quality" + "Switch to Low Quality" (close panel, mode 0, `nhReloadAll()`); divider; "Translation Mode" toggle (turning off clears translation cache).

Setting change reactions (E-H): `onlineQualityMode` change (from anywhere) → `qualityModeChanged()` (§10.8); `imageEnhanceFilter`, `hdrEnhancement`, `aiImageProcessing`, `denoiseEnabled`, `noFilterMode` → `filterSettingsChanged()`. (`personEnhancement` changes are not observed.) nh: any of noFilter/enhance/denoise/hdr/ai → `reapplyFilters()` (all `rawImages`).

Errors: `viewModel.errorMessage` is set on URL-list failure ("Couldn't get the page URL" or the error text) but **is not displayed anywhere** in the reader. Windows: show an InfoBar with Retry.

---

## 7. Input mapping (iOS → proposed Windows)

| Function | iOS | Windows mouse/touch | Windows keyboard |
|---|---|---|---|
| Next page (paged) | swipe; edge tap (RTL: left edge, LTR: right edge); → key (+1, not RTL-aware) | click/tap edge zone (25 %); swipe on touch; mouse wheel down / horizontal wheel | RTL: ← = next, → = prev (visual direction); LTR: → next, ← prev. Also PageDown, Space, J = next |
| Previous page (paged) | swipe; opposite edge; ← key | opposite edge zone; wheel up | PageUp, Shift+Space, K = prev |
| First/last page | slider | — | Home / End |
| Scroll (vertical) | finger scroll; ↑/↓ = jump ±1 page | wheel / touch / scrollbar drag | ↑/↓ = ±1 page (keep iOS behaviour), PageUp/PageDown = viewport scroll, Space = viewport down, Home/End |
| Toggle controls | long press (0.3 s paged / 0.5 s E-H vertical / 0.3 s nh vertical); center tap (paged) | single click in center zone (paged); right-click or middle-click anywhere (vertical); touch long-press (Holding) | Enter or Tab or C |
| Zoom open | tap page (vertical E-H), double tap (paged) | double-click page (both modes), Ctrl+wheel on page | Z or Ctrl+= |
| Zoom in overlay | pinch, double tap 2.5× / back to fit+close | Ctrl+wheel, pinch, double-click | +/−, 0 = fit |
| Close zoom | drag vertical > 120 at min zoom; double tap when zoomed | Esc, click outside? (keep double-click-at-fit semantics), touch drag | Esc |
| Close reader | X button; left-edge swipe (vertical); vertical swipe (paged) | X button; mouse Back button (XButton1); touch swipe as iOS | Esc (when no overlay/panel), Backspace, Alt+← |
| Jump to page | tap page label | click page label | Ctrl+G |
| Slider | drag | drag; wheel over slider ±1 | — |
| Quality panel | toolbar button | button | Q |
| Translation | toolbar button | button | T |
| Favorite | toolbar button | button | F |
| Play/stop animated page | tap ▶ / tap playing page | click ▶ / click page | P |
| Full screen | (status bar hides with controls) | — | F11 |

Implementation notes: use `KeyboardAccelerator`s on the ReaderPage; edge zones must be computed from the **current viewport width** at click time.

---

## 8. Screen/device-size dependencies (complete list) and Windows scaling

| # | Where | iOS value | Purpose | Windows proposal (resizable) |
|---|---|---|---|---|
| 1 | `ReaderViewModel.displayWidth` | `UIScreen.width(pt) × scale` = screen **portrait width in px** (e.g. 1170 iPhone, ~1640–2048 iPad); Mac: 1200 | Downsample target for every page bitmap: only if `imgW > target × 1.2`, scale to `target` width | `target = ceil(maxViewportWidthDip × RasterizationScale)` where `max…` is the largest viewport width seen this session (or the monitor work-area width in px). Recompute on resize; when target grows by > 20 % re-process visible ±2 pages from ImageCache (full-res is cached). Never downsample on shrink. In spread mode use `viewportWidth/2` per page if you want to save memory. |
| 2 | `PagedReaderView.isSpreadMode` | iPad && window w > h | 2-page spreads | §3.2: Auto (w > h and w ≥ 900 DIP, hysteresis) / Single / Double setting; recompute on resize (debounce 300 ms). |
| 3 | Prefetch window | spread: ±5 (safety) / ±15; single: ±2 / ±5 | loads around current | Use the **effective** spread flag from #2. Also bound by distance cap (5/10). |
| 4 | `PageCellView.placeholderMinHeight` | `screenWidth × estimatedAspect` (iOS), 300 (Mac) | stable placeholder height | `viewportWidth × estimatedAspect`; update on resize. |
| 5 | Edge tap zones | 25 % / 50 % / 25 % of view width | page turn / controls | proportional to current viewport width. |
| 6 | Vertical size class | compact (iPhone landscape) disables tap-to-zoom and closes zoom overlay | | ignore (always allow zoom). |
| 7 | Zoom min/max | fit; `max(fit×4, 4.0)`; double tap 2.5×fit | | §5.1; recompute fit on resize, preserve relative zoom. |
| 8 | Dismiss thresholds | 120 pt translation, 220 pt predicted, fade /300 and /400, 24 pt edge strip | swipe-to-close | keep DIP values for touch; mouse users use Esc/X. |
| 9 | Spread composition | target height = max(left.h, right.h) px | compose | XAML side-by-side layout scales automatically. |
| 10 | Animated decode size (`computeMaxPixelSize`) | `max(view.bounds w,h)` in **points** (fallback screen max dimension); iPhone/iPad cap by canvas: canvas long side > 2500 → 700, > 2000 → 900, else 1000; Mac: no cap | frame decode resolution | `maxDim = max(viewW, viewH) × RasterizationScale`, cap 2048 (desktop has memory); compute at play start; on resize > 25 % larger, restart decoding on next play. Use the same function for preload (see #11) so caches match. |
| 11 | Animated preload size (`preloadMaxDim`) | `max(screen w,h)` pt with same caps | must match #10 | same function as #10. |
| 12 | Animated source LRU capacity | 2 (iPhone/iPad), 3 (Mac) | | 3. |
| 13 | Rolling prefetch window | 30 ahead (thermal fair 20, serious/critical 15), 5 behind; evict only if frames > 200 (iOS) / always (Mac) unless preload ON | | 30 ahead / 5 behind, no thermal logic; evict when frames > 200. |
| 14 | Preload classification | skipped entirely on Mac | | treat Windows like Mac (skip preload by default) but keep the "choppy → offer preload" prompt. |
| 15 | `PageCellView.horizontalBody` frame | `UIScreen.bounds.size` (iOS), 1200×800 (Mac) | not used by the readers in scope | if ever used: viewport size. |
| 16 | ImageCache memory limit | `clamp(freeMem/8, 100 MB, 300 MB)` (but see §13.1: cost not set) | | fixed byte budget, e.g. 512 MB, or 10 % of physical RAM clamped 256–1024 MB. |
| 17 | Panels | nh panel max width 320; E-H panel full width − 32 | | cap both at ~400 DIP, anchored bottom-center (E-H) / top-right (nh). |
| 18 | Page bubble | 140×140, font 72 | | fixed DIPs. |
| 19 | Progress capsule | bar width 130; bottom padding 14 (cell) / 34 (pager) | | fixed DIPs. |
| 20 | AnimatedVideoView frame | aspect from WebP canvas header | | same. |
| 21 | Scrub preview (library) | decode max 360 px, move tolerance 8 pt | | 360 px × RasterizationScale/1.0 fine. |

---

## 9. Progress saving and resume

- E-H: on `viewModel.currentIndex` change → `HistoryManager.updateLastPage(gid, page)`; nh: `updateLastPageNh(id, page)`.
- `updateLastPage` only updates an **existing** history entry and only if `page > lastReadPage` (high-water mark; never goes backwards). The entry is created by the caller (e.g. detail screen `HistoryManager.record(gallery, page)` when opening the reader).
- **Quirk**: these `onChange` handlers are attached inside the *vertical* reader's view tree, so in **horizontal mode no progress is saved** in either reader. Windows: save in both modes (debounce ~1 s, high-water semantics).
- History UI shows a bookmark badge "`<lastReadPage+1>/<pageCount>P`" when `lastReadPage > 0`. Opening the reader at the saved page is the caller's job (pass `initialPage`).
- No other persistence of reader position (local reader has `localReaderBookmark_<gid>`, out of scope).

---

## 10. E-H page loading pipeline (`ReaderViewModel`)

### 10.1 State
| Field | Meaning |
|---|---|
| `pageHolders: [Int: PageImageHolder]` | per-page observable state (§12) |
| `imagePageURLs: [URL]` | per-page "image page" URLs; holes filled with `about:blank` |
| `resolvedImageURLs: [Int: URL]` | page → actual image URL (persisted) |
| `rawImages: [Int: Image]` | display-size unfiltered bitmap (filter input) |
| `loadingPages`, `completedPages`, `processedPages`, `placeholderPages`, `urlResolvingPages`, `thumbPlaceholderLoading` | sets |
| `thumbnails: [ThumbnailInfo]` | sprite info per page: `spriteURL`, `offsetX`, `width`, `height` (fixed sprite cell, **not** page size), `index` |
| `estimatedPageAspect` | 1.42 default (§2.2) |
| `maxConcurrent` | Eco → 3; else Safety → 5; else 20 |
| `requestDelay` | 2 s (applied only when Safety mode is ON) |
| `isClosed`, `activeTasks` | close handling (§1.6) |
| `qualityMode` | `onlineQualityMode` (§14.1); `isOfflineMode = mode <= 1` |

### 10.2 `onAppear(index)` (called per visible cell / page)
1. Ignore if closed. `currentIndex = index`.
2. If `|index - lastSweepCenter| >= 10` → `lastSweepCenter = index`; `evictDistantHolders(index)` (§10.7).
3. `requestLoad(index)`.
4. If not scrolling (always true) and not Eco: `range = Safety ? (spread ? 5 : 2) : (spread ? 15 : 5)`; for `o in 1…range`: `requestLoad(index+o)`, `requestLoad(index-o)`.
5. `ensureImagePageURLs(around: index)`: if `index >= imagePageURLs.count` or that slot is `about:blank`, fetch URL-list page `index / 20` (dedup by page number), splice into the array (padding with `about:blank`), then `requestLoad(index, index±1)`.

### 10.3 `requestLoad(index)` (dedup + queue)
Return early if: closed; out of range; `|index - currentIndex| > (Safety ? 5 : 10)`; `rawImages[index]` exists; in `completedPages`; in `loadingPages`; or `loadingPages.count >= maxConcurrent` (skips are just dropped; they will be re-requested on later appear events).
Then:
- Thumbnail placeholder if `holder.image == nil`: memory-only lookup (`index == 0` → cover URL in ImageCache memory; else cropped sprite in SpriteCache memory). Hit → `setLoaded(thumb, placeholder: true)`, mark placeholder, update aspect. Miss → `loadThumbnailPlaceholderAsync` (background: cover from ImageCache incl. disk, or crop sprite; apply only if holder still empty).
- `loadingPages.insert`; `isVisible = |index - currentIndex| <= 2`; task priority userInitiated if visible else utility; run `loadSingle(index)`; afterwards remove from loading; if not closed and success → `completedPages.insert(index)`.
- If visible: `prefetchImageURLs(around: index, range: 3)`: for offsets 1…3 both directions, resolve `imagePageURLs[i]` → image URL in background (utility) and store in `resolvedImageURLs` (not persisted here).

### 10.4 `loadImagePages()` (once per open)
- Offline modes (0/1): if no thumbnails, fetch thumbnail infos (detail page 0) and download+decode+cache every sprite sheet (stop if closed). If thumbnails exist: `totalPages = thumbnails.count`, `isLoading = false`, `requestLoad(start)`, `requestLoad(start+1)`; if `initialPage > 0` set `scrollTarget = initialPage` after 0.5 s; if `thumbnails.count >= 20` start `fetchMoreThumbnails()` (detail pages 1…100: 2 s delay before each (Safety), stop on empty/no new indices/error/close; downloads new sprites; appends infos; `totalPages = thumbnails.count`). Return.
- Online: if `imagePageURLs` empty → load `urlcache/<gid>.json` (background). Hit → set array, `totalPages = count`, `isLoading = false`, `requestLoad(center, center±1)` (center = `max(currentIndex, initialPage)`), plus `initialPage` if different. Return.
- Else `isLoading = true`, `fetchAndCacheURLs()`, `isLoading = false`.

`fetchAndCacheURLs()` (20 URLs per detail page):
- Phase 1 (if target page `max(currentIndex, initialPage)` is beyond detail page 0): fetch detail pages `[t, t+1, t-1]` (t = target/20) first, splice with `about:blank` padding, publish, then `requestLoad(target, target±1)`.
- Phase 2: fetch detail pages 0, 1, 2… sequentially (skipping already fetched), dedup URLs, publish after each, stop when a page returns empty, when unique URLs `>= gallery.pageCount`, or after page 200; 2 s delay between pages (Safety).
- Save `urlcache/<gid>.json`; `totalPages = max(totalPages, count)`; `requestLoad(center, center±1)`. Empty → `errorMessage = "Couldn't get the page URL"`. Exceptions → `errorMessage = error`.

### 10.5 `loadSingle(index)` — exact order
Returns `true` = "done" (success **or** terminal failure), `false` = "not ready, try again later".
1. Closed/cancelled → false. `index >= totalPages` → false.
2. **Local animated file**: `localPath = DownloadManager.imageFilePath(gid, page: index)` (note: E-H uses the 0-based index here). If exists and animated (`isAnimatedFile`: `.webp` → header check (§15.1), else frame count > 1): decode first frame as thumbnail max **540 px** (poster), set `holder.animatedFileURL = localPath`, `setLoaded(poster)` → true.
3. **Local still file**: read + decode (to RGBA8 sRGB) + downsample (§10.6) on the image queue → `rawImages[index]`, update aspect, `applyFilterPipeline` → true.
4. **Offline modes** (`mode <= 1` and thumbnail info exists): get cropped sprite thumb.
   - mode 1: show thumb immediately (if holder empty); background: `upscale(thumb, 4.0)` then `enhanceLowQuality` (§14.3) → `rawImages` + pipeline; then a second detached pass `upscaleWithTextEnhance(thumb, 4.0)` + `enhanceLowQuality` replaces `rawImages` + pipeline (skip if closed).
   - mode 0: `rawImages = thumb` + pipeline.
   → true. If thumb is nil fall through.
5. Modes ≥ 2: if `imagePageURLs[index]` is `about:blank` → false; if index beyond the array → false (throttled log).
6. Placeholder: if holder empty → thumb (sprite crop, may hit disk) as placeholder, else nothing.
7. Resolve image URL: `resolvedImageURLs[index]` or `client.fetchImageURL(pageURL)` → store + persist `<gid>_resolved.json`.
8. **ImageCache lookup** (memory then disk, off main). Hit:
   - If `autoSaveOnRead`: JPEG-encode (quality 0.92) off main and `DownloadManager.autoSavePage(gid, token, title, pageCount, page: index, data)`.
   - Restore animated state (first match): (a) download path exists and is animated WebP; (b) `animated_webp/byGid/<gid>_<index>.webp` exists and animated; (c) `animated_webp/<hash(url)>.dat` exists and animated → `holder.animatedFileURL = that`.
   - Downsample → aspect → `rawImages` → pipeline. If mode ≥ 3: background enhance (mode 4 `enhanceUltimate`, mode 3 `sharpenOnly`) of the **cached full image** → replace `rawImages` + pipeline. → true.
9. If not visible (`|index - currentIndex| > 2`): wait `requestDelay` (2 s, Safety only); re-check closed.
10. **Fetch** `client.fetchImageData(url, host, onProgress)`; progress callback sets `holder.loadProgress = frac < 1 ? frac : -1` (on UI thread); after completion set -1.
11. If `autoSaveOnRead` → `autoSavePage(..., original bytes)`.
12. **Animated detection** (off main): write the raw bytes to `animated_webp/<hash(url)>.dat` (+ hard link `byGid/<gid>_<index>.webp`); if `isAnimatedWebP(file)` keep and set `holder.animatedFileURL`; else delete both files.
13. Decode (CIImage → RGBA8 sRGB CGImage) + downsample on the image queue. Decode failure → `holder.setFailed("Image decode failed")` → true.
14. `ImageCache.set(fullImage, url)` (memory + disk JPEG q 0.9 in `reader/`). Aspect, `rawImages = display`, pipeline. Mode ≥ 3 background enhance as in 8.
15. **Error handling**: if the URL came from `resolvedImageURLs` (could be expired) **and** Safety is ON: drop it (persist), fetch a fresh image URL, wait 2 s if not visible, fetch data (no progress), autosave, decode, `ImageCache.set`, animated detection, downsample (on main), raw + pipeline → true. If that also fails, or the condition didn't hold: `holder.setFailed(error.localizedDescription)` → true.
- Failed pages are marked **completed**, so they are not retried automatically; they retry when the user taps Retry (`retry(index)` removes holder/raw/processed/completed/loading and calls `requestLoad`) or after eviction (> 20 pages away clears `completedPages`).
- No exponential backoff. Only the one "fresh URL" retry.

### 10.6 Decode and downsample
- Decode: CoreImage → `CGImage` in **RGBA8, sRGB** (explicit format avoids main-thread conversion). Windows: `BitmapDecoder` → `SoftwareBitmap` BGRA8 premultiplied (or Win2D `CanvasBitmap.LoadAsync`), done on a background thread.
- `downsample(image, targetWidth)`: if `imgW > targetWidth × 1.2` → scale to `targetWidth` (aspect kept); else unchanged. Windows: `BitmapTransform{ScaledWidth, ScaledHeight, InterpolationMode = Fant}` during decode, or Win2D high-quality cubic.
- Single serial **image queue** ("sprite-processing", user-initiated QoS) is used for all decode/crop/downsample/compose work → effectively 1 decode at a time. Windows: a dedicated `SemaphoreSlim(1)` or small (2) worker pool.

### 10.7 Memory eviction
`evictHolder(index, distance)`:
- `distance > 50` → remove holder, raw, processed, completed.
- `distance > 20` → `holder.releaseBitmaps()` (image, original, translated, animatedWebPData, progress -1; keeps `animatedFileURL`), remove raw, processed, completed.
Called from: vertical cell `onDisappear` (distance from current), and the sweep in `onAppear` every ≥ 10 pages of movement (sweeps all holders with distance > 20). Thresholds are outside the max prefetch window (±15) and spread pairing (±1).
nh: on `currentIndex` change remove `rawImages` with distance > 20 and `images` with distance > 40; **never** evict `pageDataCache` (raw `Data`, ~100 KB/page, needed for "save read pages").

### 10.8 Settings changes
- `resetAllState()`: clear raw/loading/completed/processed/placeholder/urlResolving; for each holder `releaseBitmaps()`, `isPlaceholder=false`, `isFailed=false`, `failReason=nil` (holders kept).
- `qualityModeChanged()`: reset; `hasLoadedImagePages=false`; `loadImagePages()`; then `reloadAround()`.
- `filterSettingsChanged()`: clear `processedPages`; for pages `current±5` with raw → `applyFilterPipeline`.
- `switchToUpscaleMode()` (mode 1), `switchToLowQualityMode()` (mode 0): set setting, reset, `reloadAround()`. `switchToStandardQuality()` (mode 2): set, reset, reload URL list, `reloadAround()`. (Setting the value also triggers `qualityModeChanged` via the observer.)
- `reloadAround(range = 3)`: `requestLoad(center)`, ±1…±3.

### 10.9 URL list caching files
- `EhViewer/urlcache/<gid>.json`: JSON array of page-URL strings (may contain `"about:blank"`).
- `EhViewer/urlcache/<gid>_resolved.json`: JSON object `{"<pageIndex>": "<imageURL>"}`.
Both written in the background (utility); read at init/load. No expiry (resolved URLs can expire server-side → §10.5 step 15).

---

## 11. nh page loading (`NhentaiReaderView.loadPage`)

- Guard: in range; not loading; skip if both `images[i]` and `rawImages[i]` exist; page metadata exists. Insert into `loadingPages`. `isLowQuality = onlineQualityMode <= 1`.
- Task:
  1. Fetch thumbnail (`NhentaiClient.fetchThumbImage(galleryId, mediaId, page: i+1, ext, thumbPath)`), decode. Low quality → `rawImages[i] = thumb`, `applyFiltersAsync`. Standard → `images[i] = thumb` if empty (placeholder, no filter).
  2. Low quality → done (remove from loading).
  3. Standard: local downloaded file `imageFilePath(gid: -id, page: i+1)` (**1-based** here, unlike E-H and unlike nh's own "save read pages" which writes with `page: i`) → `pageDataCache[i] = data`, decode → raw → filters. Done.
  4. Network: `fetchPageImage(..., page: i+1, ext, path, onProgress)`; progress → `progressStore.map[i] = frac` (removed at 1.0 / completion / error). `pageDataCache[i] = data`; decode → raw → filters.
  5. Errors: logged; progress cleared; page stays without full image.
- No concurrency limit, no BAN delay, no disk cache, no retry button.
- `nhReloadAll()` (quality switch): clear raw/images/pageData/loading; load current ±5.
- Windows: implement nh through the same VM with a `maxConcurrent` (suggest 6) — behaviour otherwise identical. Decide and unify the download-file page numbering with the download spec.

---

## 12. `PageImageHolder` (per-page observable)

| Property | Notes |
|---|---|
| `image` | what is displayed |
| `isFailed`, `failReason` | |
| `isPlaceholder` | true while a thumbnail stands in |
| `isTranslating` | shows badge |
| `loadProgress` | 0…1 while downloading, -1 = none |
| `animatedFileURL` | animated page file on disk (nil = still) |
| `animatedWebPData` | legacy |
| `originalImage` | last non-placeholder image (pre-translation) |
| `translatedImage`, `translationActive`, `translatedImageEvicted`, `translatedCacheKey` (`"<gid>_<page>"`) | translation |

- `setLoaded(img, placeholder=false)`: clear failure; `isPlaceholder = placeholder`; non-placeholder → `loadProgress=-1`, `originalImage = img`, and display the translated image instead if translation is active and available (restoring from disk if evicted); placeholder → just display.
- `releaseBitmaps()`: image/original/translated/animatedWebPData = nil, progress -1.
- `showTranslated()` / `showOriginal()`: switch display.
- `evictTranslatedImage()`: JPEG q 0.85 → `EhViewer/translated_cache/<gid>_<page>.jpg`, drop from memory. `restoreTranslatedImage()` reloads it.
- Windows: `ObservableObject` (CommunityToolkit.Mvvm) per page; image type = `SoftwareBitmap`/`CanvasBitmap` held in VM, exposed as `ImageSource` (`SoftwareBitmapSource`) created on UI thread.

---

## 13. Caches

### 13.1 `ImageCache` (shared app cache)
- Memory: `NSCache<URL, Image>`, `countLimit = 500`; `totalCostLimit = clamp(freeMemory/8, 100 MB, 300 MB)` recalculated at init / memory events — **but objects are inserted without a cost**, so effectively only the 500-item count limit applies. Windows: implement a true byte-cost LRU (cost = w×h×4) with the budget from §8 #16.
- `softTrim()` (memory pressure warning): cost limit = `max(50 MB, limit/2)`, restored after 20 s. `clearMemory()` (critical): remove all + recalc. iOS memory warning → remove all. Windows: hook `MemoryManager.AppMemoryUsageIncreased`/`AppMemoryUsageLevel` (packaged) or periodic `GC.GetGCMemoryInfo()`/process private bytes; trim on high usage.
- `purgeMemoryCache()` on reader close.
- Disk root `Documents/EhViewer/cache/`:
  - `reader/` — full pages (written by `set`)
  - `thumbs/` — covers/sprites (written by `setThumb`)
  - `animated_webp/` — raw animated WebP bytes + `byGid/<gid>_<page>.webp` hard links
  - (root = legacy files, still read)
- File name = `djb2(url.absoluteString)` + `".dat"` where `h = 5381; for each UTF-8 byte c: h = h*33 + c` (UInt64 wrapping), printed as unsigned decimal. Content = **JPEG quality 0.9 re-encode** of the decoded image (animated info lost → hence the separate raw `animated_webp` dir which stores original bytes).
- Read: memory → disk (`reader`, `thumbs`, legacy in order) guarded by an in-memory **disk index** (set of file names built at launch; if index empty, always try disk); a hit **touches mtime** (LRU) and decodes on CPU.
- Writes: JPEG encode + write on a dedicated utility queue.
- Eviction (reader dir only): at launch and at most once per 60 s after saves: delete files older than **30 days** (by mtime); if remaining total > **8 GB (8,589,934,592 bytes)** delete oldest-mtime first until ≤ 8 GB. `thumbs/` and `animated_webp/` are never auto-evicted.
- In-flight dedupe for thumbnails: `isLoading/setLoading/removeLoading(url)` (locked set). Thumbnail download semaphore: **20** concurrent (`AsyncSemaphore(20)`), used only when Safety is ON.
- Prewarm at launch: covers of first 25 favorites loaded from disk into memory.
- Clear functions: reader cache, thumbs cache, all (also legacy).
- Windows folder: `%LOCALAPPDATA%\CortEX\cache\{reader,thumbs,animated_webp\byGid}`. Hard links: `CreateHardLink` works on NTFS; simpler to just copy or store a small index JSON mapping `gid_page → file`.

### 13.2 `SpriteCache` (E-H thumbnail sprites)
- Memory: sprites `NSCache` count 30; cropped thumbs count 200.
- Disk: `EhViewer/cache/sprites/<djb2(spriteURL)>.jpg` (JPEG 0.85), `EhViewer/cache/cropped/<djb2(croppedKey)>.jpg` (JPEG 0.85). `croppedKey = "<spriteURL>_<Int(offsetX)>"`.
- Crop: `x = |offsetX|` clamped to `spriteW-1`, `w = min(info.width, spriteW - x)`, `y = 0`, `h = min(info.height, spriteH)`.
- Decode always via the shared GPU CIContext to RGBA8 sRGB (`makeDisplayCGImage`).

### 13.3 Other reader-related stores
| Path (under Documents) | Content |
|---|---|
| `EhViewer/urlcache/<gid>.json`, `<gid>_resolved.json` | §10.9 |
| `EhViewer/translated_cache/<gid>_<page>.jpg` | evicted translated pages (JPEG 0.85) |
| `animated_cache/<gid>_<page%04d>.mp4` + `.mp4.ok` | MP4 conversions (legacy path, §15.9), cap 500 MB LRU by access date at launch |
| download folder `<base>/<gid>/page_%04d.jpg`, `cover.jpg` | downloads / auto-save (owned by DownloadManager) |
| tmp `gallery_webp_<gid>_<page>_<uuid>.webp`, `anim_check_<uuid>.webp` | temporary; deleted after use / at launch |

### 13.4 `CachedImageView` (thumbnail/cover image control)
1. If `gid` given and DownloadManager has a local cover → show.
2. ImageCache hit (memory/disk) → show.
3. If another view is loading the same URL: poll every 100 ms up to 30× (3 s) for the cache; then show whatever is cached and return.
4. Mark loading; if Safety ON acquire one of 20 thumbnail slots; re-check cache; fetch `EhClient.fetchThumbData(url, host)` off main; decode (GPU → RGBA8 sRGB; CPU fallback); `setThumb` (memory + `thumbs/` disk); unmark; fade in 0.15 s. Failure → gray `photo` icon. Loading → gray 15 % rectangle. Display: `aspect fill`.
Windows: `CachedImage` UserControl with the same lookup order; key by URL.

### 13.5 `AsyncSemaphore` / `PageFilterGate`
- `AsyncSemaphore(limit)`: FIFO waiters; `wait()` returns immediately if a slot is free; cancellation of a waiting task removes it and resumes it **without** taking a slot (caller's `signal()` then over-releases by one, capped at `limit`). `signal()` hands the slot to the first waiter or increments (≤ limit). Windows: `SemaphoreSlim.WaitAsync(ct)` (cancellation throws, no over-release).
- `PageFilterGate`: actor semaphore, limit **2**, used by the nh filter pipeline only.

---

## 14. Image quality modes and processing

### 14.1 `onlineQualityMode` (registered default **2**)
| Value | Name (Settings label) | Behaviour |
|---|---|---|
| 0 | Low Quality | thumbnails only (sprite crops ~200×300). Offline URL path (no image fetch). Pipeline: if any filter on and AI off → Lanczos 4× first. |
| 1 | Low + Super Resolution | thumbnail → `upscale(4×)` + `enhanceLowQuality`; later replaced by `upscaleWithTextEnhance(4×)` + `enhanceLowQuality`. |
| 2 | Standard | full images; optional person-segmentation (if `personEnhancement`). |
| 3 | Standard + Filter | full image shown, then background `sharpenOnly(full)` replaces raw. |
| 4 | (not in UI) | background `enhanceUltimate(full)`. |
`downloadQualityMode` (default 2) belongs to the download/local reader (labels: 0 Standard, 1 Standard + Filter, 2 Ultimate).

### 14.2 Filter pipeline — E-H `applyFilterPipeline(index, raw)`
Runs as a tracked task; skip if closed or `processedPages` contains index.
1. Eco ON → show raw, mark processed.
2. Read: `enhance = imageEnhanceFilter`, `hdr = hdrEnhancement`, `mode`, `useAI = aiImageProcessing && model available`, `denoise = denoiseEnabled`, `noFilter = noFilterMode`.
3. noFilter → show raw, processed.
4. `usePersonSeg = mode == 2 && personEnhancement && !enhance && !hdr && !useAI && !denoise`.
5. Nothing enabled (`!enhance && !hdr && !useAI && !denoise && !usePersonSeg`) → show raw, processed.
6. Show raw immediately if holder empty.
7. Background (user-initiated):
   a. `useAI` → CoreML 4× (§14.5); nil → keep. Else if `mode == 0` → `upscale(4.0)` (Lanczos + sharpen).
   b. `denoise` → `applyDenoiseStatic` (CINoiseReduction level 0.02, sharpness 0.4).
   c. `enhance` → `enhanceFilter` (§14.3).
   d. `hdr && !enhance` → `HDREnhancer.enhance` (§14.4).
   e. `mode == 2 && personEnhancement` → `applyPersonSegmentation` (static version with background denoise).
   f. Safety: if result has no bitmap → original.
   g. On UI thread (if not closed): `holder.setLoaded(result)`, mark processed.

nh `applyFiltersAsync(index, raw)`: noFilter or Eco → `images[i] = raw`, return. Else show raw if empty; background with `PageFilterGate` (2 concurrent): AI → denoise → (enhance | else hdr) → personSeg if `personEnhancement` (any mode) → `images[i] = result`. No Lanczos for mode 0.

### 14.3 `LanczosUpscaler` operations (exact CoreImage parameters)
| Function | Steps |
|---|---|
| `upscale(img, scale)` | `CILanczosScaleTransform(scale, aspectRatio 1.0)` → `CISharpenLuminance(sharpness 0.4, radius 1.5)` |
| `enhanceLowQuality` | `CINoiseReduction(noiseLevel 0.03, sharpness 0.5)` → `CISharpenLuminance(0.5, r 1.2)` → `CIColorControls(contrast 1.08, saturation 1.05)` |
| `upscaleWithTextEnhance(img, scale)` | Lanczos scale → detect text boxes (Vision `VNRecognizeTextRequest`, fast, languages ja/en) → text layer `CISharpenLuminance(1.0, r 2.0)`, background layer `CISharpenLuminance(0.4, r 1.5)` → blend with a mask (white rectangles = text boxes expanded by 0.02 normalized margin each side) via `CIBlendWithMask`; no text → background layer only |
| `enhanceFilter` (Image Enhancement Filter) | grayscale test (§below) → `CIHighlightShadowAdjust(highlight 0.9, shadow gray ? 0.15 : 0.3)` → color only: `CIVibrance(0.15)` → `CIToneCurve` points color `(0,0)(0.15,0.10)(0.5,0.5)(0.85,0.95)(1,1)`, gray `(0,0)(0.2,0.15)(0.5,0.5)(0.8,0.9)(1,1)` → color only (iOS 17+): `CIToneMapHeadroom(source 1.0, target 1.2)` |
| `sharpenOnly` (mode 3) | `CISharpenLuminance(0.4, r 1.0)` |
| `enhanceUltimate` (mode 4) | `CINoiseReduction(0.02, 0.4)` → `CIColorControls(contrast 1.1, saturation 1.05)` → `CISharpenLuminance(0.8, r 1.5)` → `applyPersonSegmentation` (fallback: previous result) |
| `applyPersonSegmentation` (static) | Vision `VNGeneratePersonSegmentationRequest(quality .fast)` mask scaled to image; person = `CISharpenLuminance(0.6, r 1.5)` + `CIVibrance(0.2)`; background = `CINoiseReduction(0.04, 0.3)`; `CIBlendWithMask(person, background, mask)`; no mask → nil |
| `applyPersonSegmentationCG` (animation frames) | same but background = untouched input; one shared request guarded by a lock (serialized) |
| `denoiseCG` | `CINoiseReduction(0.02, 0.4)` |
| `enhanceFilterCG(cg, isGray)` | same as `enhanceFilter` with precomputed `isGray` |
| `isGrayscaleImage(cg)` | monochrome colorspace → true; else sample a grid with `step = max(1, min(w,h)/16)`, average `max(r,g,b) - min(r,g,b)`; gray if average < 10 |
| `clearContextCaches()` | free CIContext intermediates (memory pressure) |
(`applyHistogramEqualization` exists but is unused.)

### 14.4 `HDREnhancer` ("HDR-style Enhancement")
- Static/still and per-frame CG version: `CIHighlightShadowAdjust(highlight 0.9, shadow 0.3)` → `CIVibrance(0.15)` → `CIToneCurve (0,0)(0.15,0.10)(0.5,0.5)(0.85,0.95)(1,1)`.
- Video composition version (`enhanceCI`, MP4 path): highlight 0.55, shadow 0.25, vibrance 0.10, curve point3 `(0.85, 0.88)`.
- Mutually exclusive with Image Enhancement Filter (filter wins).

### 14.5 `CoreMLImageProcessor` ("AI Super Resolution")
- Model: bundled `ImageEnhance` / `SuperResolution` / `Upscaler` (`.mlmodelc` or `.mlpackage`) — Real-ESRGAN-type ×4, fixed **128×128** input tile. Lazy load, compute units = all. `modelAvailable` = file present (set false if load fails).
- Guards, in order: app not active → nil; free memory < **100 MB** → nil + auto-disable; input long edge ≥ **3000** → `fallbackEnhance`; output long edge (×4) > **4096** → fallback; estimated output bytes (`outW×outH×4`) > **200 MB** → fallback; estimate > 50 % of free memory → fallback + auto-disable; input < 64 px on a side → Lanczos ×4; input ≤ 128×128 → single padded tile (pad to 128, black, top-left), infer, crop `srcW×4 × srcH×4`.
- Tiling: `step = 128 - 2×8 = 112`; `tilesX = ceil(srcW/112)`, `tilesY = ceil(srcH/112)`; if total > **20** → **return nil (no processing at all)**. Edge tiles are shifted inside the image; overlap 8 px input (= 32 px output) trimmed on interior edges; per-tile memory check; one process at a time (semaphore 1). All tiles failed → original + auto-disable.
- `fallbackEnhance`: `CINoiseReduction(0.02, 0.4)` → `CISharpenLuminance(0.5, r 1.5)`.
- Auto-disable = set `aiImageProcessing = false`.
- Practical effect: because of the 20-tile cap (≈ 448×560 input max), AI SR only applies to **thumbnails / low-res pages** (low-quality modes); full pages pass through unchanged.

### 14.6 `MetalImageProcessor`
Compute-shader "imageEnhance" (sharpen 0.4 r1.0, tone curve 0.8, HDR shadow 0.3 highlight 0.9, vibrance 0.15, local tone 0.5, grayscale flag), 16×16 threadgroups. Only used by the benchmark screen; `useMetalPipeline` unused. **Skip on Windows.**

### 14.7 Windows equivalents for filters
| iOS | Windows (Win2D `Microsoft.Graphics.Canvas.Effects` unless noted) |
|---|---|
| CILanczosScaleTransform | `ScaleEffect` with `InterpolationMode = HighQualityCubic`, or WIC `BitmapInterpolationMode.Fant`; true Lanczos via ImageSharp/SkiaSharp (`SKFilterQuality.High`/`SKSamplingOptions` cubic) |
| CISharpenLuminance(s, r) | `SharpenEffect { Amount = s×~10 (tune), Threshold = 0 }` or unsharp mask = `GaussianBlurEffect(r)` + `ArithmeticCompositeEffect(1+s, -s)` on luminance |
| CINoiseReduction(level, sharpness) | no direct equivalent: bilateral/median custom `PixelShaderEffect`, or OpenCvSharp `FastNlMeansDenoisingColored` (h≈3) + sharpen; acceptable to approximate with `GaussianBlurEffect(0.5)` + sharpen |
| CIHighlightShadowAdjust(h, s) | `HighlightsAndShadowsEffect { Highlights = h - 1 (0.9 → -0.1), Shadows = s (0.3) }` |
| CIVibrance(a) | `VibranceEffect { Amount = a }` |
| CIToneCurve (5 points) | `TableTransferEffect` / `DiscreteTransferEffect` with a 256-entry LUT from a monotone cubic spline through the points (same LUT for R,G,B) |
| CIColorControls(contrast, saturation) | `ContrastEffect { Contrast = c - 1 }` + `SaturationEffect { Saturation = s }` (approximate) |
| CIToneMapHeadroom(1.0 → 1.2) | skip (minor) or mild highlight-roll LUT |
| CIBlendWithMask | `BlendEffect`/`CompositeEffect` with `AlphaMaskEffect` |
| Vision person segmentation | skip (setting default OFF) or ONNX (e.g. MediaPipe selfie segmentation / MODNet) via ONNX Runtime + DirectML |
| Vision text recognition (text mask) | `Windows.Media.Ocr.OcrEngine` word rects (needs language packs ja/en), else treat as "no text" |
| CoreML Real-ESRGAN ×4 | ONNX Runtime + **DirectML** EP with `realesrgan-x4plus(-anime)` ONNX, same 128 tile / 8 overlap / 20-tile / memory rules; or hide the toggle when no model is present (Settings shows "AI Super-Resolution: Model not found") |
| Metal shader | skip |
| CIContext GPU decode | `CanvasBitmap.LoadAsync` / WIC (`BitmapDecoder`) on a background thread |

---

## 15. Animated GIF / WebP

### 15.1 Detection
- `WebPAnimationDetector.isAnimatedWebP(url)`: read first 32 bytes; need ≥ 21; header check: bytes 0–3 `RIFF`, 8–11 `WEBP`, 12–15 `VP8X`, and `byte[20] & 0x02` (ANIM flag) → true. Header not VP8X/flag unset → fallback: ImageIO frame count > 1 (some E-H WebP variants lack the VP8X ANIM flag). `isAnimatedWebP(data)`: same header check on first 32 bytes; fallback writes to a temp `anim_check_<uuid>.webp` and checks frame count from the file.
- `WebPFileDetector.isAnimatedWebP`: RIFF/WEBP + search `"ANIM"` within first 256 bytes (used by the MP4 converter).
- `readCanvasSize(url)`: requires VP8X; `w = 1 + LE24(bytes 24..26)`, `h = 1 + LE24(bytes 27..29)`.
- `AnimatedImageDecoder.isAnimatedFile(url)`: `.webp` → `isAnimatedWebP(url)`; others (GIF/APNG) → frame count > 1.
- `directoryContainsAnimated(dir)`: any animated WebP in folder (used by download scan).
Windows: port the byte checks; frame count via SkiaSharp `SKCodec.FrameCount` (or libwebp demux).

### 15.2 Where animated pages come from (E-H reader)
Detected in §10.5 steps 2, 8, 12 → `holder.animatedFileURL` set → cell shows the animated view (vertical mode only; the paged reader shows only the static image, which is why the mode dialog exists). nh online reader never plays animations (only detects them for the dialog).

### 15.3 Playback settings
| Key | Default | Meaning |
|---|---|---|
| `animPlaybackMode` | `"webp"` | `"webp"` = decode frames directly (Boomerang path, recommended); `"mp4"` = legacy convert-to-HEVC + AVPlayer |
| `boomerangMode` | true (registered) | ping-pong looping |
| `preloadPlayback` | true (registered) | decode frames before starting playback for heavy animations |
| `animMaxConcurrentPlay` | 0 → treated as **1** | max simultaneously playing pages |
| enhancement (per-frame) | from still settings | see 15.7 |

### 15.4 `AnimatedPlaybackCoordinator` (singleton)
- Key = `(readerID, pageIndex)`; readers use `readerID = "cell-<gid>"` (nh: `"cell-<-id>"`).
- `playing` = ordered list, newest first. `toggle(key)`: if playing → remove + **enforce stop**; else insert at front; if count > maxConcurrent → remove the oldest + enforce stop (LRU).
- Players register a **stopper closure** when they start; the coordinator calls it directly when removing a key (do not rely on view re-render to stop off-screen players — iOS had zombie players causing OOM).
- `resetForReader(id)`, `closeReader(id)` (= reset + clear source LRU + drop all frame caches), `stopAll()` (app background, critical thermal/memory).

### 15.5 `BoomerangWebPView` (cell-level ▶ player)
- Initial: static placeholder (holder image, aspect fit) or a clear box with aspect = source pixel size → placeholder size → **2:3** fallback. Plus centered ▶ button (`play.circle.fill`, 64 pt, white 85 %, shadow black 50 % r6 y2). Accessibility label "Play".
- ▶ tap → `coordinator.toggle(key)`. While playing, tapping anywhere on the view stops (toggle).
- On becoming playing: wait **200 ms** (debounce); if still playing → `loadSource()`:
  - URL input: check `AnimatedImageSourceCache` (LRU strong cache, key = URL string, capacity 2 iOS / 3 Mac); hit → (preload if needed) → use.
  - Else build `AnimatedImageSource` from the file (memory-mapped) off main; discard if no longer playing; failure → `loadFailed` (stays static). Put in LRU cache. Preload if `preloadPlayback && shouldPreload` (15.8). Set source → `AnimatedImageCellView` (frame player) appears over the placeholder.
- On becoming not playing: `source.dropFrameCache()`, release source (it stays in the LRU cache without frames).
- Preloading overlay (replaces ▶): linear progress (max width 220, white), "Preloading NN%" caption, "Cancel" capsule button (black 50 %) → toggle (stops). Container padding 20, black 55 %, radius 14.
- Choppy suggestion (bottom, padding 12) when the player reports choppy and still playing and not preloading: blue capsule "Smooth playback with preloading" (bolt icon) → `runPreload(full: true, prepayEnhance: true)`; xmark dismiss. Shown at most once per playback.

### 15.6 `AnimatedImageSource` (frame provider) and `AnimatedSourceImageView` (player)
Source:
- Built from bytes; requires ≥ 2 frames. Per-frame delay from GIF/WebP/APNG properties (unclamped delay preferred, else delay; default **0.1 s**); if total ≤ 0 all frames 0.1 s. `pixelSize` = first frame size.
- If WebP and **all frames independent** (full-canvas, offset 0,0, and opaque or `dispose=NONE && blend=NO_BLEND`) → libwebp parallel decoder (§15.10) used for random-access decode; else ImageIO (random access is O(N) for diff-encoded WebP).
- Frame cache dictionary (locked); `parallelFrame(i, maxPixel)` = cache or decode (libwebp scaled decode on iOS; ImageIO thumbnail decode with `maxPixel`; per-thread source pool max 16). `cachedFrame(i)` = cache only. `retainOnly(indices)`. `dropFrameCache()` (also clears pre-enhanced frames). `sequentialPreloadDiff(maxPixel)`: decode in order with libwebp `WebPAnimDecoder` (O(N)) and downscale (aspect, long side ≤ maxPixel). `preEnhanced` frames dictionary.
- Registry of live sources: on memory warning → drop all frame caches + clear LRU + set `systemDowngraded`; on critical thermal → `stopAll()`.

Player (`AnimatedSourceImageView`, aspect fit):
- `setSource(source, active)`: same source → just start/stop. New source → stop, reset counters, clear enhanced cache; `maxDim = computeMaxPixelSize()` (§8 #10); snapshot enhance config; **decode frame 0 synchronously** (avoid black), compute `isGrayscale` once, show enhanced frame 0; start rolling prefetch; start display link if active.
- Display tick: **30 fps** (range 24–30). Frame index from elapsed time: boomerang (if enabled and ≥ 3 frames): `period = 2×totalDuration`, `t = elapsed mod period`, forward if `t < total` else `frameIndex(period - t)`; else `frameIndex(elapsed mod total)` (walk cumulative delays).
- Each tick: if not attached to a window for > 2 s → zombie self-stop (+ telemetry "ZOMBIE"); re-read enhance config (live toggles flush caches); if idx unchanged → nothing; cached frame → if no enhancement show it; if enhanced frame cached show it; else schedule enhancement and **keep the previous frame** (avoid flicker) and count a miss; uncached → miss.
- Choppy detection: after ≥ **90 ticks** (3 s), if `misses×10 >= ticks×3` (≥ 30 %) → fire `onChoppy` once.
- Rolling prefetch (serial queue "anim.rolling"):
  - Initial: decode frames `0..<min(ahead, frameCount)` in parallel (`concurrentPerform`), then eagerly enhance them in parallel if enhancement is on.
  - Every **100 ms**: `playingIdx` from elapsed; keep set = `[max(0, idx-5) … min(idx+ahead, count-1)]` ∪ (boomerang: `[idx-ahead, idx)`) ∪ (near end `idx > count - ahead/2`: `[0, min(ahead/2, count))`); decode missing in parallel; if `preloadPlayback` is OFF: evict outside keep set (Mac always; iOS only when `frameCount > 200`); enhancement: on config change clear; if no enhancement clear enhanced cache; else enhance keep-set frames that have a decoded frame and no enhanced/in-flight entry (parallel), and drop enhanced entries outside the keep set.
  - `ahead = 30` (iPhone: thermal fair 20, serious/critical 15; Mac 30). Behind keep = 5.
- Boomerang effective = setting ON and (Mac or thermal != critical).
- Stop: invalidate display link, stop rolling timer, detach stopper; coordinator stopper also drops the source's frame cache. Removal from window stops; re-attach resumes if active.
- Windows: `Image` bound to a `WriteableBitmap`/`SoftwareBitmapSource` (or Win2D `CanvasAnimatedControl`/`CanvasControl` drawing a `CanvasBitmap` per frame); tick via `CompositionTarget.Rendering` throttled to 30 fps or a `DispatcherQueueTimer` 33 ms; decode on thread pool (`Parallel.For`). Remove thermal logic.

### 15.7 Per-frame enhancement (`AnimEnhanceConfig.fromDefaults`)
- `noFilterMode` ON → all off.
- Else `enhanceFilter = imageEnhanceFilter`, `denoise = denoiseEnabled`, `hdr = hdrEnhancement && !imageEnhanceFilter`, `personSeg = personEnhancement`.
- Chain: denoise (`denoiseCG`) → enhanceFilter (`enhanceFilterCG`, source-level gray flag) or HDR (`enhanceCG`) → personSeg (`applyPersonSegmentationCG`, skipped if no mask). (Eco mode is not consulted here.)

### 15.8 Preload (`runPreload`)
- Classification by canvas long side `L` and frames `F`: `L >= 2000 && F >= 200` → ultraFugen (budget **3.0 s**); `L >= 2000 && F >= 150` → fugen (**1.8 s**); else none (no preload). Mac: always skip (rolling is enough). Normal preload = time-budgeted; `fullPreload` (user accepted the choppy suggestion) = all frames, bounded by wall ceiling **15 s** and free memory floor **800 MB**.
- `maxDim = preloadMaxDim` (same caps as player).
- Diff-encoded WebP (no parallel decoder): sequential libwebp decode in background with cancel/ceiling/memory checks; UI polls progress every 80 ms (`cachedFrameCount / frameCount`); if it decoded > 0 frames → done.
- Otherwise batches of **30** frames decoded in parallel; progress = full ? `batchEnd/F` : `min(elapsed/target, 1)`; stop when budget used, not playing, or cancelled.
- Full + prepayEnhance: if enhancement configured and estimated `F × maxDim² × 4 × 0.7` ≤ `freeMemory/3` → enhance all decoded frames in batches of 30 into `preEnhanced` (player falls back to these).
- Windows: default to Mac behaviour (no automatic preload); keep the choppy-prompt full preload with ceilings (15 s, and a memory floor relative to available RAM, e.g. stop if available < 1 GB).

### 15.9 Legacy MP4 path (`animPlaybackMode == "mp4"`) — summarize only
- `GalleryAnimatedWebPView`: static image + ▶ (72 pt). Auto-promotes to playback only for `.url` sources on the **current page** when an MP4 conversion already exists. ▶ → `.data` writes a temp `.webp` (deleted on disappear); `.url` used directly → `AnimatedVideoView`.
- `AnimatedVideoView`: fixed aspect from WebP canvas header (prevents list reflow); poster = first frame thumbnail max 540 px; if `isFullyConverted` → play, else delete stale and convert automatically; shows "NN%" (36 pt bold rounded) over the poster while converting; failure view "Conversion Failed" + message + Retry; long-press 0.6 s on the player → menu "Toggle Toolbar" / "Reconvert" / "Cancel"; conversion cancelled on disappear.
- `LoopingPlayerView`: AVPlayer muted, loops by seeking to 0 on end (exact tolerance) then play; aspect fit; optional HDR via video composition (`HDREnhancer.enhanceCI`); pauses when removed from window.
- `WebPToMP4Converter`: one conversion at a time; output `Documents/animated_cache/<gid>_<page%04d>.mp4` plus empty marker `<file>.mp4.ok` written on success; valid only if both exist and mp4 ≥ 10,000 bytes; stale files cleaned. Encoding: HEVC hardware VideoToolbox, bitrate by output pixels (> 1.5 MP → 6 Mbps, > 0.8 MP → 4 Mbps, else 2.5 Mbps), max keyframe interval 30, frame reordering on, timescale 1000 (per-frame delays; default 0.04 s in the converter). Default max output long edge 540 unless a size is passed (the views pass "unlimited" → original size; > 1400 = "original" mode with decode buffer 4 instead of 8). libwebp fast path for animated WebP (parallel decode when frames are independent, else sequential); ImageIO path for GIF/APNG. Cache cap **500 MB**, LRU by access date, enforced at launch.
- **Windows: skip the MP4 path entirely** (hide the setting); the direct-decode player covers GIF/WebP. If ever needed: Media Foundation `IMFSinkWriter` H.264.

### 15.10 libwebp wrappers
- `WebPParallelDecoder(data)`: demux; record per-frame chunk bytes + duration; `isFullyIndependent` as above; `decodeFrame` → BGRA premultiplied full canvas (`WebPDecodeBGRAInto`); `decodeFrameScaled(maxPixel)` uses libwebp's built-in scaling (`use_scaling`, target rounded); Mac: full decode unless canvas > 1800 → scaled to 1200.
- `WebPAnimatedDecoder(data)`: `WebPAnimDecoder` with `MODE_bgrA`, `use_threads = 1`; `nextFrame()` returns full-canvas BGRA frame, end timestamp and delay `max(ts - lastTs, 10 ms)`; `reset()`; sequential only.
- Windows: SkiaSharp `SKCodec` (`GetFrameInfo()` → `Duration`, `RequiredFrame`; decode frame `i` with `SKCodecOptions(i, priorFrame)` → handles diff-encoded frames incrementally) — or P/Invoke libwebp (`libwebpdemux`, `WebPAnimDecoder`) to mirror exactly. Both GIF and WebP supported by SkiaSharp.

---

## 16. Scrub preview (library grid, not the reader)
For saved galleries in the Downloads grid: hold a finger on a cell → after **120 ms** (if moved < **8 pt**) the cell starts cycling through sample pages read from disk (no network), one gallery at a time.
- Samples: `n = min(total, 10)`, `step = max(1, total / n)`, pages (1-based) `min(1 + k×step, total)`; galleries with < 2 pages never activate.
- Loop: cover for **1.0 s**, then each loaded sample for **0.6 s** (**0.9 s** if total ≤ 5); unloaded samples skipped; if none loaded, idle 150 ms. Label bottom-right `"p.<page> / <total>"` (9 pt bold, black 60 % rounded 4).
- Frames decoded sequentially after a 200 ms dwell, max **360 px**, via a thumbnail decoder.
- After activation the finger is the cursor: moving onto another cell switches immediately; off any cell resets. Release: if held > **0.35 s** after activation, the following tap is swallowed for 0.35 s; otherwise the release counts as a normal tap.
- Pressed cell scales to **0.96** (spring 0.22/0.7), back to 1.0 (spring 0.32/1.0); none with Reduce Motion. Light haptic on activation. Disabled while a modal (reader/sheet) is presented.
- Windows: mouse **hover** preview is the natural equivalent (activate after 120 ms hover; cursor-over-cell = active; leave = reset; no tap swallowing). Touch: same as iOS via `Holding`/pointer tracking.

---

## 17. Eco mode, Safety mode

| | Eco (`ecoMode`, default false) | Safety (`safetyMode`, default **true**) |
|---|---|---|
| Effect in reader | prefetch disabled (only the visible page and those requested by appear events), `maxConcurrent = 3`, all still-image filters skipped, Eco quality panel shown | `maxConcurrent = 5` (else 20), request distance cap 5 (else 10), prefetch ±2/±5 spread (else ±5/±15), 2 s delay before non-visible fetches and between URL-list / thumbnail pages, fresh-URL retry on error, thumbnail download slots (20) |
| Coupling | turning Eco ON forces Safety ON; Safety cannot be turned OFF while Eco is ON | |
| Auto | `ecoLinkLowPower` (default false): follow iOS Low Power Mode on/off | — |
Windows: Eco link → `PowerManager.EnergySaverStatus` (`EnergySaverStatusChanged`).

---

## 18. Translation hosting (reader side only)
- Toggle: top-bar button and quality-panel toggle → `translationMode` (persisted). Turning off clears the translation cache.
- E-H: an invisible `TranslationManagerView(viewModel, gid, targetLang, sourceLang, isActive, galleryLanguage)` sits in the reader's ZStack. Activation marks every holder `translationActive = true` and shows already-translated images; deactivation shows originals. Changing target/source language while active resets all translations and restarts. Delivery per page: `translatedCacheKey = "<gid>_<page>"`, `translatedImage = image`, show if active; then every page farther than **10** from current with an in-memory translation is evicted to disk (§12).
- nh: `NhTranslationStore` (`translated[page]`, `translating` set) with providers for images/current/count; displayed via `shownImage(i)`; keeps only translations within **±12** of current. Same activation/restart rules.
- Source language "auto" uses the gallery language: E-H first tag `language:xxx` that isn't translated/rewrite; nh language tags (excluding translated/rewrite) or tag IDs `12227` english, `29963` chinese, `6346` japanese.
- Page cells show the "Translating..." badge from `holder.isTranslating`.
- Settings keys: `translationMode` (false), `translationLang` ("en"), `translationSourceLang` ("auto"); engine/server keys belong to the translation spec.

---

## 19. Memory pressure (summary)
- `MemoryPressureMonitor`: warning → `ImageCache.softTrim()`; critical → `ImageCache.clearMemory()`, `systemDowngraded = true`, drop all animation frame caches, clear source LRU, `stopAll()`.
- iOS memory warning → ImageCache cleared, frame caches dropped.
- Reader close → see §1.6.
- Windows: one `MemoryWatchdog` polling process private bytes every ~5 s (or `MemoryManager` events when packaged) with warning (> 70 % of budget) / critical (> 90 %) mapped to the same actions.

---

## 20. Shikigami (what it is)
Developer telemetry ("SHIKIGAMI"): the app sends one-line UDP datagrams to the developer's own machine. Fully dormant unless the hidden debug mode ("CORTEX PROTOCOL") is on **and** a destination `"IP:port"` is set in `shikigamiDestination` (never hard-coded). Messages (newline-terminated, app tag `CORTEX`):
- `POST CORTEX <bundleID> <build> <libraryCount> <deviceName>` at start.
- `MEM CORTEX <availableMB> <usedMB> <currentScreen> <decodeCount> <settings>` every 5 s.
- `KEIHO CORTEX MEMWARN <availableMB> <screen> <libraryCount> <decodeCount> <settings>` on memory warning; `KEIHO CORTEX <custom>` (e.g. `ZOMBIE <tag> <s>s` from the animation player).
- `REPORT CORTEX DECODE <count> <avgMs> <hitRate> <peakMB>` every 60 s (from `ShikigamiDecodeTracker`, fed by the library thumbnail decoder).
Readers set `currentScreen` (`"R:<route>"`, `"Reader-EH"`, `"Reader-NH"`, cleared on disappear).
Windows: optional. Port as a no-op interface, or implement with `UdpClient` under the same gating. Never block or throw.

---

## 21. Settings keys used in this area

| Key | Type | Default | Used for |
|---|---|---|---|
| `readerDirection` | int | 0 (vertical) | reader mode (§1.2) |
| `readingOrder` | int | 1 (RTL) in all `@AppStorage` reads (not registered: raw `integer()` reads would give 0) | binding direction, slider RTL |
| `onlineQualityMode` | int | 2 (registered) | §14.1 |
| `downloadQualityMode` | int | 2 (registered + migration) | local reader |
| `autoSaveOnRead` | bool | false | save pages while reading, close prompts |
| `noFilterMode` | bool | false (registered) | disable all filters |
| `imageEnhanceFilter` | bool | false | §14.3 |
| `hdrEnhancement` | bool | false | §14.4 |
| `aiImageProcessing` | bool | false (auto-set false on AI errors) | §14.5 |
| `denoiseEnabled` | bool | false | denoise |
| `personEnhancement` | bool | false | person segmentation |
| `useMetalPipeline` | bool | false | unused |
| `animPlaybackMode` | string | "webp" | §15.3 |
| `boomerangMode` | bool | true (registered) | ping-pong |
| `preloadPlayback` | bool | true (registered) | §15.8 |
| `animMaxConcurrentPlay` | int | 0 → 1 | coordinator |
| `animationDialogDontAskDefault` | bool | true | dialog toggle default |
| `translationMode` | bool | false | §18 |
| `translationLang` | string | "en" | §18 |
| `translationSourceLang` | string | "auto" | §18 |
| `ecoMode` | bool | false | §17 |
| `ecoLinkLowPower` | bool | false | §17 |
| `safetyMode` | bool | true (written on first launch) | §17 |
| `shikigamiDestination` | string | "" | §20 |
| (per gallery, in download metadata) `readerModeOverride` | "horizontal"/"vertical"/nil | nil | §1.2 |
| (per gallery, download metadata) `hasAnimatedWebp` | bool? | nil = not scanned | §1.2 |
New for Windows (proposed): `readerSpreadMode` (Auto/Single/Double, default Auto), teaching-tip shown flags.

---

## 22. iOS-only pieces → Windows

| iOS | Windows |
|---|---|
| SwiftUI `ScrollView` + `LazyVStack` + `ScrollViewReader` | `ScrollViewer` + `ItemsRepeater` (virtualized `StackLayout`) + `StartBringIntoView` |
| `UIPageViewController` | custom paged presenter (Grid with current page content + slide transition on swipe), or `FlipView` (set `UseTouchAnimationsForAllNavigation=false` for tap paging) |
| `UIScrollView` zoom | `ScrollViewer` `ZoomMode=Enabled` (or WinAppSDK `ScrollView`) |
| CoreImage / CIContext GPU decode & filters | Win2D (`CanvasBitmap`, effects) + WIC `BitmapDecoder` |
| ImageIO animated decode, libwebp | SkiaSharp `SKCodec` (GIF/WebP/APNG) or libwebp P/Invoke |
| `CADisplayLink` | `CompositionTarget.Rendering` (throttle to 30 fps) / `DispatcherQueueTimer` |
| AVFoundation / VideoToolbox MP4 | skip |
| CoreML Real-ESRGAN | ONNX Runtime + DirectML, or skip |
| Vision (person seg, text rects), VisionKit Live Text | skip / ONNX / `Windows.Media.Ocr` |
| Metal shader | skip |
| `NSCache` | custom LRU with byte cost |
| `UserDefaults` / `@AppStorage` | `ApplicationData.Current.LocalSettings` (packaged) or JSON settings service with change notifications |
| `Documents/` | `%LOCALAPPDATA%\CortEX\` |
| memory warnings, `os_proc_available_memory`, thermal state | process memory polling / `MemoryManager`; no thermal |
| Low Power Mode | `PowerManager.EnergySaverStatus` |
| TipKit | `TeachingTip` |
| Haptics | none |
| `.alert` / overlay dialogs | `ContentDialog` (one at a time per XamlRoot!) / overlay Grid |
| Status bar / home indicator hiding | full-screen toggle (`AppWindow.SetPresenter(FullScreen)`) / hide custom title bar |
| Apple Translation framework | per translation spec (server engine) |
| `NotificationCenter` page-changed | C# event on the pager |
| Network.framework UDP (Shikigami) | `UdpClient` |

---

## 23. Known quirks worth deciding on (keep vs. fix)
1. No progress saving in horizontal mode (§9) — fix.
2. `jumpTo` uses the stored setting, not the resolved direction (§6.4) — fix.
3. Arrow keys in paged mode ignore RTL (§3.7) — use visual direction on Windows.
4. Double long-press handlers in E-H paged mode may double-toggle (§3.5) — single handler.
5. Failed pages are "completed" and never auto-retried (§10.5) — keep, plus Retry button.
6. ImageCache cost limit ineffective (§13.1) — implement byte LRU.
7. `errorMessage` never shown (§6.6) — show an InfoBar.
8. nh download-file page numbering differs between read (index+1) and save (index) (§11) — unify with the download spec.
9. Spread pairing depends on load state of images (unloaded = not wide) — keep (matches iOS) but re-normalize when an image loads that changes wideness.
10. `prevSpreadIndex` step uses the current group's size (§3.3) — acceptable, it re-normalizes.
11. AI SR only ever processes small images due to the 20-tile cap (§14.5) — keep rules if ported.
12. nh vertical has no tap-to-zoom and no retry UI — consider unifying with E-H cell.
