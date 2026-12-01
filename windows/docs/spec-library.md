# CortEX for Windows: Library, Downloads, History and Discovery Extras (porting spec)

Source of truth: the iOS/Mac Catalyst SwiftUI app under `EhViewer/` (state as of 2026-11-30).
This document covers the download engine, the local library (Library tab), the external folder / `.cortex` system, export/import, browsing history, read marks, local read progress, wishlist, search history, favorites backup ("PHOENIX MODE"), the For You recommender, Gacha, and the Live Activity widget.
It does not cover the HTTP layer (E-Hentai/nhentai request formats, HTML parsing), the generic reader (paging, zoom, filters, animated WebP playback) or the gallery detail screens; those are in other specs and are referenced here by function name.

Conventions in this document:
- `gid` = gallery id. **E-Hentai: positive gid. nhentai: stored as the NEGATIVE nhentai id** (`gid = -nhId`). External galleries: `Int64.MaxValue - hash` (see 6.3).
- "page index" is always 0-based. Display numbers are index+1.
- `Documents/EhViewer/...` paths map to Windows `<AppData>\EhViewer\...` where `<AppData>` = `ApplicationData.Current.LocalFolder` (packaged) or `%LOCALAPPDATA%\CortEX` (unpackaged). Keep the same relative layout.
- `UserDefaults` = a persistent key/value store. On Windows use `ApplicationData.Current.LocalSettings` or a JSON settings file; key names are listed in section 17 and should be kept verbatim.
- Strings in quotes are the exact English UI strings in the app (the app ships English source strings with localizations; reuse them as resource keys).

---

## 1. Persistent data model: `DownloadedGallery` (`metadata.json`)

One record per saved gallery. Stored as `metadata.json` inside the gallery folder, also embedded in exported `.cortex` archives.

### 1.1 Fields

| JSON key | Type | Required | Meaning |
|---|---|---|---|
| `gid` | int64 | yes | E-H gid (>0), `-nhId` for nhentai (<0), external hash gid |
| `token` | string | yes | E-H gallery token. nhentai: `"nh_<media_id>"`. External folder: `"external"`. External zip without metadata: `"external_zip"` |
| `title` | string | yes | Display title |
| `coverFileName` | string | optional | Always `"cover.jpg"` for downloads; first image file name for synthesized external folders; null for external zip without metadata |
| `pageCount` | int | yes | Total pages. For E-H it is overwritten by the number of resolved page URLs once resolution finishes |
| `downloadDate` | number | yes | Date (see 1.2). Set on creation and **reset to "now" at every download finish** |
| `isComplete` | bool | yes | See completion rules 3.11 |
| `downloadedPages` | int[] | yes | 0-based indices present on disk. Not necessarily sorted (sorted only after reconcile) |
| `source` | string | optional | absent/null = E-Hentai (legacy), `"ehentai"`, `"nhentai"`, `"external"` (synthesized external subfolder), `"external_zip"` (external `.cortex`) |
| `isCancelled` | bool | optional | true = user stopped it; skipped by auto-resume |
| `autoSaveOnly` | bool | optional | true = created only by "auto-save while reading" (no download intent) |
| `hasAnimatedWebp` | bool | optional | null = not scanned yet; result of animated-WebP scan of the folder |
| `readerModeOverride` | string | optional | `"horizontal"` or `"vertical"`; per-gallery reader direction chosen in the animated-gallery dialog |
| `tags` | string[] | optional | E-H tags (`"namespace:tag"`) snapshotted at download start (E-H only) |
| `originalGid` | int64 | optional | Only for external `.cortex` entries: gid stored inside the archive (the real server gid) |

Optional keys are **omitted** when null (Swift synthesized Codable uses encodeIfPresent). Unknown keys must be ignored on read.

Derived properties:
- `isNhentai = source == "nhentai" || token.StartsWith("nh")`.
- `nhentaiId = isNhentai ? (gid < 0 ? -gid : gid) : null` (positive gid = legacy nhentai data).
- `hasAnimatedTag = tags?.Any(t => t.ToLowerInvariant().Contains("animated"))`.
- `isAnimatedGallery`: if `hasAnimatedWebp == true` -> true; `== false` -> false; else `hasAnimatedTag` or title contains `"Animated"`, `"GIF"`, `"gif"` or `"🎥"`.

### 1.2 Encoding rules (must match for `.cortex` interchange with the iOS app)

- JSON produced by Swift `JSONEncoder()` with default strategies:
  - **Dates are a JSON number = seconds since 2001-01-01T00:00:00Z** (Apple reference date, fractional). Convert: `DateTimeOffset unix = 978307200 + value` seconds. Write the same way.
  - `/` may be escaped as `\/` (Swift default). Readers must accept both.
  - Not pretty printed, key order not guaranteed.
- Decoding failure of `metadata.json` = the gallery is ignored (no partial decode).

Example:
```json
{"gid":3012345,"token":"a1b2c3d4e5","title":"[Artist] Title","coverFileName":"cover.jpg","pageCount":24,"downloadDate":786000000.123,"isComplete":true,"downloadedPages":[0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23],"hasAnimatedWebp":false,"tags":["female:glasses","other:full color"]}
```

### 1.3 `GalleryReaderMode`
String enum `horizontal` | `vertical`. Reader mode resolution itself is in the reader spec.

---

## 2. Disk layout

```
<AppData>\EhViewer\
  downloads\                 (download base directory; Mac can override, see 3.15)
    <gid>\                   folder name = gid as decimal (negative for nhentai, e.g. "-123456")
      metadata.json
      cover.jpg              cover (any real format, always named .jpg)
      page_0000.jpg          page index 0  (format "page_%04d.jpg", index 0-based)
      page_0001.jpg          ...
  dl_staging\<gid>\          only when a custom (NAS) download destination is active (3.15)
  external_cache\<gid>\      LRU cache of pages extracted from external .cortex (6.4)
      page_0000.<ext>        ext = extension of the zip entry ("bin" if none)
      cover.<ext>
  external_meta_cache\<folderUUID>\<subfolderName>.json   synthesized metadata for external subfolders (6.2)
  history.json               E-H/ExH browsing history (8)
  history_nh.json            nhentai browsing history (8)
  wishlist.json              wishlist (11)
<Documents>\CortEX\favorites_backup_YYYY-MM-DD.json      favorites backup (13)
<Temp>\<safeTitle>.cortex    export output (deleted after sharing / next export / app start)
<Temp>\import_<UUID>\        import extraction scratch
```

Rules:
- **Every page file is named `.jpg` regardless of the actual bytes** (JPEG, PNG, GIF, WebP, animated WebP all occur). Always sniff content by magic bytes; never trust the extension.
- Page numbering on disk is 0-based (`page_0000` = page 1). Do not "fix" this; `.cortex` interchange depends on it.
- `metadata.json` writes are serialized on one background queue; the in-memory dictionary is updated synchronously first, disk write follows (last write wins, order preserved).
- Folder enumeration on startup: every subfolder of `downloads` whose name parses as an integer and contains a decodable `metadata.json` is loaded.

Image validity check `IsValidImageFile(path)` (used everywhere): read first 16 bytes, need >= 4:
- JPEG `FF D8 FF`; PNG `89 50 4E 47`; GIF `47 49 46 38`; WebP `52 49 46 46 ?? ?? ?? ?? 57 45 42 50` (needs 12 bytes). Anything else = invalid.

Animated WebP check (`WebPAnimationDetector.isAnimatedWebP`): read 32 bytes; if `RIFF....WEBP` and bytes 12..15 = `VP8X` and `byte[20] & 0x02` -> animated. Otherwise fall back to "image decoder reports > 1 frame". `directoryContainsAnimated(dir)`: true if any file (recursive, skip hidden) is animated.

---

## 3. Download engine

Singletons in Swift: `DownloadManager` (orchestration, main thread) and `BackgroundDownloadManager` (HTTP transfers). On Windows implement as one `DownloadService` with a dispatcher-bound observable state plus a transfer layer on `HttpClient`.

### 3.1 Observable state

| Name | Type | Meaning |
|---|---|---|
| `downloads` | `Dictionary<int64, DownloadedGallery>` | all saved/partial galleries (local) |
| `activeDownloads` | `Dictionary<int64, DownloadProgress>` | galleries with a running download task |
| `activeDownloadCount` | int | **count of `downloads` with `!isComplete`** (includes cancelled, incomplete and auto-saved partials, not only running ones). Used as the Library tab badge and for keep-screen-awake |
| `lastImportedGid` | int64? | triggers the "NEW" highlight after import |
| `currentTransfer` | `{gid, title, totalBytes, doneBytes}`? | staging-to-NAS transfer progress (3.15) |
| `storageAlertMessage` | string? | storage alert text (3.13) |

`DownloadProgress { int current; int total; bool isCancelled; Phase phase = Preparing; DateTime? coolingUntil; double fraction => total>0 ? current/total : 0 }`

`Phase`: `Preparing` (URL resolution, shows "Resolving URL"), `Cooling` (anti-ban pause during URL resolution), `Active` (first pass), `Retrying` (second pass, mirror retry).

`updateProgress(gid, current, total)` preserves `isCancelled`, `phase`, `coolingUntil`, replaces the dictionary (to raise change notifications) and pushes progress to the system progress surface (Live Activity on iOS; taskbar/toast on Windows, see 16). `updatePhase(gid, phase, coolingUntil)` changes only phase.

### 3.2 Startup sequence (DownloadManager init)

1. Load all metadata (section 2).
2. `repairBrokenDownloads`: any meta with `isComplete && downloadedPages.Count == 0` -> set `isComplete=false`, save.
3. `cleanupTrashDownloads`: any `!isComplete` meta with `pageCount == 0` or empty `token` -> `deleteDownload`.
4. `cleanupOrphanNasSubdirs` (only when custom download destination active, 3.15).
5. Async: end any stale progress surfaces (iOS: end all Live Activities as failed, immediately), then `resumeIncompleteDownloads`.

`resumeIncompleteDownloads`:
1. If setting `com.kanayayuutou.cortex.abortAllOnLaunch` is true: `deleteDownload` every incomplete gallery, remove the key, stop (no resume). One-shot rescue switch.
2. One-time migration (key `com.kanayayuutou.cortex.autoSaveOnlyMigrated` false): every meta with `!isComplete && autoSaveOnly == null && isCancelled != true` gets `autoSaveOnly = true`. Then set the key true.
3. Candidates: `!isComplete && token != "" && isCancelled != true && autoSaveOnly != true`. (Mac with custom dest: also drop candidates whose `title.Replace("/","_")[..50]` matches an existing `<name>.cortex` in the destination folder, and remove them from `downloads`.)
4. `reconcileGallery(gid)` for each candidate, then recompute candidates with the same filter.
5. For each candidate not already active: `activeDownloads[gid] = (current = downloadedPages.Count, total = max(pageCount,1))`, start progress surface, then on a background task: wait 3 s **only if Safety Mode is on** (`SafetyMode.delay`), then
   - nhentai: `NhentaiClient.fetchGallery(id: nhentaiId)`; success -> nhentai download (3.5); failure -> remove from active, end surface as failed.
   - E-H: `performDownload(gid, token, title, coverURL: null, pageCount, galleryURL = "https://exhentai.org/g/<gid>/<token>/", host = ExHentai)`.

### 3.3 Starting a download (entry points)

`startDownload(gallery, host)` (E-H, called from gallery detail and from "Download remaining"):
1. If already in `activeDownloads` -> no-op.
2. Storage guard (3.13); on failure return.
3. Remove gid from `recentlyDeletedGids`.
4. If meta exists: if `isCancelled == true || autoSaveOnly == true` -> clear both (`isCancelled=false`, `autoSaveOnly=null`) and save. Else create meta `{gid, token, title, coverFileName:"cover.jpg", pageCount, downloadDate: now, isComplete:false, downloadedPages:[], tags: gallery.tags}` and save.
5. `activeDownloads[gid] = (0, max(pageCount,1))`, start progress surface.
6. Run `performDownload` (3.4) at high priority with `coverURL = gallery.coverURL`, `galleryURL = gallery.galleryURL(host)` (`https://<e-hentai.org|exhentai.org>/g/<gid>/<token>/`).

`startNhentaiDownload(nhGallery)`:
1. `gid = -nhGallery.id`. Return if active. Return if meta exists and `isComplete`.
2. Storage guard with `num_pages`.
3. Existing meta: clear `isCancelled`/`autoSaveOnly` as above. Else create `{gid, token:"nh_<media_id>", title: displayTitle, coverFileName:"cover.jpg", pageCount:num_pages, downloadDate:now, isComplete:false, downloadedPages:[], source:"nhentai"}`. (`displayTitle` = japanese ?? english ?? pretty ?? id.)
4. `activeDownloads[gid] = (0, num_pages)`, start surface, run 3.5.

There is **no global queue limit**: every started gallery runs concurrently. Serialization points:
- `urlResolveSemaphore` (FIFO, limit 1, process-wide): only one E-H gallery at a time may be in the gallery-HTML URL resolution phase (3.4 step 4). Released as soon as page URLs are resolved (not held through the transfer).
- Per gallery: image-URL resolution concurrency 5.
- HTTP: max 4 connections per host on the foreground transfer client.

### 3.4 E-Hentai download algorithm (`performDownload`)

Inputs: gid, token, title, coverURL?, pageCount, galleryURL, host.

1. (Custom dest active) add gid to staging set (3.15).
2. Clear the rate-limit flag for gid (`clearRateLimit`). Fire-and-forget: `client.getHomePage(host)` for logging only (optional on Windows).
3. `initializeBytesCounter(gid)`: sum sizes of all files in the gallery dir except `meta.json` and `cover.jpg` -> `downloadedBytes[gid]` and `initialOnDiskBytes[gid]`; reset session byte counters.
4. Ensure gallery dir. `meta = downloads[gid] ?? new(...)`.
5. Cover: if `coverURL != null` and `cover.jpg` missing: `client.fetchImageData(url: coverURL, host)` -> write `cover.jpg`. On `EhError.banned` trip rate limit; other errors ignored.
6. Guard: token non-empty (else remove from active and return).
7. `await urlResolveSemaphore.Wait()` (released via finally if not released earlier).
8. If cancelled while waiting: remove from active, end surface (failed), return.

**URL resolution (gallery pages, 20 thumbnails per HTML page `?p=N`)**:
- `urlFetchPageSize = 20`, `placeholder = "about:blank"`.
- Pre-scan: `diskDoneCount` = number of indices `0..pageCount-1` whose page file exists and is a valid image.
- Prefix skip: for N = 0,1,2..., if every index in `[N*20, min(N*20+20, pageCount))` is on disk and valid, append that many placeholders and continue; stop at first incomplete block. Start HTML page = number of skipped blocks.
- If `max(allPageURLs.Count, diskDoneCount) > 0` -> `updateProgress(that, pageCount)`.
- Loop (`consecutiveFail = 0`):
  1. If cancelled -> break.
  2. Block skip: if `pageCount>0` and the whole block of this HTML page is on disk, append placeholders, `page++`, update progress (`current = max(urls.Count, diskDone, meta.downloadedPages.Count)`), break if `urls.Count >= pageCount`, continue.
  3. Fetch `galleryURL` (page 0) or `galleryURL + "?p=" + page` via `client.fetchHTMLViaBGOrFallback(urlString, host)`; parse with `HTMLParser.parseImagePageURLs(html)` (returns the `/s/<hash>/<gid>-<n>` image page URLs).
  4. Empty result -> break. Else append, `page++`, `consecutiveFail = 0`, update progress as above (`total = pageCount>0 ? pageCount : urls.Count`).
  5. Break if `pageCount>0 && urls.Count >= pageCount`; break if `page > 200` (safety limit).
  6. Anti-ban cooldown: `expectedScreens = ceil(pageCount/20)`, `remaining = max(expected - page, 0)`. If Safety Mode on and `page>0 && page % 50 == 0 && remaining >= 10`: `phase = Cooling, coolingUntil = now+60s`; sleep 120 x 500 ms checking cancel each tick; then `phase = Preparing`. Else `SafetyMode.delay(2 s)` (no delay when Safety off).
  7. On error: if `EhError.banned` -> trip rate limit, break. Else `consecutiveFail++`; if >= 10 -> break; if cancelled -> break; sleep 3 s and retry the same page.
- After loop: if cancelled -> remove from active, end surface failed, return.
- **ExHentai -> E-Hentai fallback**: if no URLs and host is ExHentai: replace `exhentai.org` with `e-hentai.org` in galleryURL and repeat a simplified loop with `client.fetchHTML(urlString, host: .ehentai)` (no skip, break on empty, on `>= pageCount`, on `page > 200`, on any error (banned -> trip), `SafetyMode.delay(2 s)` between pages, cancel check each iteration). If it yields URLs, `usedHost = ehentai` (note: subsequent headers still use the original host value).
- If still no URLs: log "ABORT", remove from active, end surface failed, return. **Never delete data here** (files on disk may be ahead of meta).
- Release `urlResolveSemaphore`.

**Prepare transfer**:
- `totalPages = allPageURLs.Count`; `meta.pageCount = totalPages`; save meta.
- Shared state `{downloadedSet = Set(meta.downloadedPages), allPageURLs, totalPages, failedPages = []}`.
- `updateProgress(downloadedSet.Count, totalPages)`.
- **Pincer (bidirectional) mode**: if Safety Mode OFF and Eco Mode OFF, start `performBackwardDownload` concurrently (3.4.1).
- `phase = Active`.
- `pendingIndices` = indices not in `downloadedSet`; any whose page file already exists is added to `downloadedSet` instead (existence only, no validation here). Update progress.

**First pass (batch enqueue)**:
- Request headers for images: `Referer: https://exhentai.org/` (or `https://e-hentai.org/` when host is E-Hentai), `User-Agent: Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1` (Windows: use the same UA string the rest of the app uses for E-H), plus `Cookie` (3.6).
- A completion stream is created for gid (3.6).
- Background producer, iterating `pendingIndices` in ascending order: stop if cancelled or rate-limited; else start a task gated by a 5-slot semaphore:
  - Re-check rate limit.
  - Resolve image URL: up to 3 attempts of `client.fetchImageURL(pageURL)`. `EhError.banned` -> trip rate limit and return without enqueue. Other error: if attempt < 3 sleep `attempt * 0.5 s` (0.5 s, 1.0 s).
  - Success -> (rate-limit re-check) enqueue the image URL for `page_%04d.jpg`.
  - All 3 failed -> enqueue the **image page URL itself** as a dummy (it returns HTML, so it fails and lands in the second pass).
- Consumer loop over the completion stream:
  - Stall watchdog (separate task, every 1 s): if bytes received for gid increased, reset the timer. If elapsed since last progress > threshold -> force-finish the stream. Threshold: **5 s in foreground**, 300 s when in background mode (3.14). Any completion also resets the timer.
  - If cancelled: cancel all transfer tasks for gid, break.
  - success -> add to `downloadedSet`, `addDownloadedBytes` (file size), update progress. Failure -> add `(index, pageURL)` to `failedPages`.
  - `pending--`; break at 0.
- After: stop watchdog, cancel all remaining transfer tasks for gid (ghost-completion guard). Every pending index not downloaded and not already in `failedPages` is appended to `failedPages`.

**Second pass ("2thpass", only one retry pass, `maxRetryPasses = 2`)**:
- Skip if rate-limited or cancelled.
- Add to `failedPages` every index not in `downloadedSet` (covers reconcile gaps). `allFailed` = failed entries not downloaded. Empty -> skip.
- `phase = Retrying`.
- Run with concurrency 5 (task group, refill as each completes), for each entry: skip if downloaded; if the page file exists and is valid -> mark downloaded, add bytes, update progress, skip; else `downloadSinglePage(gid, index, pageURL, filePath, host, maxRetries: 1, forceMirror: true)` followed by `SafetyMode.delay(2 s)`. OK -> mark downloaded, add bytes, update progress. Stop scheduling new tasks once cancelled.
- After the pass, if no page is missing, done.

`downloadSinglePage(... maxRetries, forceMirror)` (also used by the backward worker):
- `usedMirror = forceMirror`. For attempt 1..maxRetries:
  - Return false if cancelled.
  - Image URL: if `usedMirror || attempt > 1` -> `client.fetchImageURLWithMirror(pageURL)` (E-H `?nl=` mirror request), set `usedMirror = true`; else `client.fetchImageURL(pageURL)`.
  - `SafetyMode.delay(2 s)`; cancel check.
  - Download to file (single-task API, 3.6) with the image headers above. Cancel check.
  - If not OK or not a valid image -> delete file; if attempt < max -> `SafetyMode.delay(3 s)`; continue.
  - Return true.
  - Errors: TLS error (NSURLError -1200, Windows: `HttpRequestException` with SSL inner error) -> `usedMirror = true`, backoff `SafetyMode.delay(attempt * 3 s)`. `EhError.banned` -> trip rate limit, return false. Other -> backoff `SafetyMode.delay(attempt * 3 s)`.
- Return false.

**Finish**:
- Reconcile: every index not in `downloadedSet` whose file exists and is valid is added (+bytes); update progress if any.
- `meta.downloadedPages = downloadedSet`.
- `wasCancelled = activeDownloads[gid].isCancelled || downloads[gid].isCancelled || recentlyDeletedGids.Contains(gid)`.
- `allPagesDone = totalPages > 0 && downloadedSet.Count >= totalPages`.
- `retryExhaustedPartial = totalPages > 0 && downloadedSet.Count > 0 && !wasCancelled`.
- **`meta.isComplete = allPagesDone || retryExhaustedPartial`** (E-H galleries with permanently missing pages are still filed as complete; the reader offers "Reload" for missing pages).
- `meta.downloadDate = now`. If complete: `meta.hasAnimatedWebp = scanHasAnimatedWebp(gid)` (staging dir first, then base dir).
- On UI thread: if `downloads` still has gid (not deleted meanwhile) save meta; remove gid from `activeDownloads` and the shared state; end progress surface with success = isComplete.
- Staging finalize (3.15) if any page downloaded, gid is staging, and not cancelled.
- Fire-and-forget home page log (optional).
- If complete: success haptic (none on Windows) + local notification: title **"Download complete"**, body **"<title> has been saved"**, default sound.

Porting note (intent vs. current code): the Swift code saves `finalMeta` from a copy taken at the start of `performDownload`, so a cancel during the transfer phase is overwritten with `isCancelled=false` and the gallery auto-resumes on next launch. Intended behaviour (per comments): a cancelled gallery stays cancelled. On Windows, merge the current `isCancelled`/`autoSaveOnly` values into the final save.

#### 3.4.1 Pincer / backward worker (`performBackwardDownload`)

Active only when Safety Mode is OFF and Eco Mode is OFF (E-H only). Runs concurrently with the first pass on the same shared state.
- For index = totalPages-1 down to 0: stop if `backwardCancelled` or gallery cancelled; skip if in `downloadedSet`; if file exists add to set and skip; else `downloadSinglePage(..., maxRetries: 3, forceMirror: false)`; success -> add, add bytes, update progress; failure -> append to `failedPages`. `SafetyMode.delay(2 s)` (no-op since Safety is off). Break when `downloadedSet.Count >= totalPages`.
- The forward side is the batch producer (ascending order); both sides skip pages the other already has, so they meet in the middle. The backward worker is not awaited by the main flow; it ends on its own.
- `performNhBackward` exists for nhentai but is never called (dead code); nhentai has no pincer.

Windows: keep the shared `HashSet<int>` thread-safe (lock or dispatcher). The Swift version mutates it from the main actor only.

### 3.5 nhentai download algorithm (`performNhentaiDownload`)

1. (Custom dest) staging. `initializeBytesCounter`. Ensure dir. `meta = downloads[gid] ?? new(...)`.
2. Cover: if `nhGallery.images.cover` present and `cover.jpg` missing: `NhentaiClient.fetchCoverImage(galleryId, mediaId, ext: cover.ext)` -> write `cover.jpg`.
3. `allPageURLs[i] = NhentaiClient.imageURL(mediaId, page: i+1, ext: pages[i].ext)` (pages beyond `images.pages.Count` default to type `"j"` = jpg). **Bounds-check `pages` (num_pages can exceed pages.Count).**
4. Shared state as in 3.4 with nh fields; update progress.
5. For each index not downloaded: if file exists -> add; else `candidates[i] = await NhentaiClient.candidateImageURLs(galleryId, mediaId, page: i+1, ext)` (ordered CDN candidate list; ext defaults `"jpg"`). Update progress.
6. Enqueue the first candidate URL of every pending page (header `Referer: https://nhentai.net/` + Cookie). Dictionary order, effectively unordered.
7. Consume completions: cancel -> cancel tasks, break. Success -> add, bytes, progress, `pending--`. Failure -> if more candidates remain enqueue the next candidate (no delay); else record failure, `pending--`. Break at 0.
   - No stall watchdog, no second pass, no Safety cooldown for nhentai.
   - The phase is never set to `Active` (stays `Preparing`), so the row text shows "Resolving URL c/t" during the whole nhentai download. Windows should set `Active` after enqueue (UI fix).
8. Finish: `meta.downloadedPages`, **`isComplete = totalPages > 0 && downloaded >= totalPages` (no partial-complete rule for nhentai)**, `downloadDate = now`, animated scan if complete, save unless deleted, remove from active, end surface, notification if complete, staging finalize if staging and any page and not cancelled.

### 3.6 Transfer layer (`BackgroundDownloadManager`)

iOS keeps two session families: foreground (`URLSessionConfiguration.default`, request timeout 30 s, resource 120 s, 4 connections/host, shared cookie store) and background (`background(identifier)`, request 60 s, resource 600 s, no cookie storage) plus an HTML-fetch background session (30 s/120 s). Windows: use one `HttpClient` per site (`SocketsHttpHandler { MaxConnectionsPerServer = 4, PooledConnectionLifetime ... }`), request timeout 30 s, overall 120 s. Background sessions are not needed (3.14).

Session identifiers (iOS only, keep for reference): `com.kanayayuutou.CortEX.nhdl`, `.ehdl`, `.nhdl.bg`, `.ehdl.bg`, `.htmlfetch`, BG processing task `com.kanayayuutou.CortEX.bgdl.processing`.

**Cookie injection**: every request (batch and single) gets an explicit `Cookie: name=value; name2=value2` header built from the shared cookie store for the request URL, unless a Cookie header is already set.

**Batch API**:
- `MakeStream(gid)` -> async stream of `PageCompletion { int pageIndex; bool success; bool retriable }`; one stream per gid (new stream replaces the old).
- `Enqueue(url, gid, pageIndex, finalPath, headers)` starts the transfer immediately (concurrency limited by connection pool) and registers `(gid, pageIndex, finalPath)` for the task.
- `FinishStream(gid)` completes the stream (watchdog / 509).
- `CancelAllTasks(gid)` cancels every registered task of that gid across fg/bg variants of the channel (E-H or nhentai) and unregisters them. Download manager cancels E-H, nhentai and HTML channels on cancel/delete.

**Batch completion classification** (in this order):
1. Response has header `cf-mitigated: challenge` (any status) -> delete temp, emit `(fail, retriable)`.
2. Status not 2xx:
   - `retriable = status is 503 or 429`.
   - **509** -> add gid to rate-limited set, emit `(fail, not retriable)`, cancel all tasks of gid, finish stream. (Halts the gallery.)
   - Content-Type starts with `text/html`: if status 200 or 302 -> quota redirect: rate-limit, emit fail, cancel all, finish stream. Otherwise -> retriable.
   - Emit `(fail, retriable)`.
3. Status 2xx: move temp file to `finalPath` (replace, create parent). Then:
   - valid image: if **509 warning GIF** (URL path ends `/509.gif` or `/509s.gif`, OR file < 5 KB and starts with `GIF8`) -> delete, `(fail, retriable)`. Else `(success)`.
   - invalid: if file < 500 bytes and its UTF-8 text contains `"temporarily banned"` or `"ban expires"` -> delete, rate-limit, emit fail, cancel all, finish stream. Else delete, `(fail, retriable)`.
   - move failure -> `(fail, not retriable)`.
4. No response (network error / cancel) -> `(fail, retriable)`.

`IsRateLimited(gid)`, `ClearRateLimit(gid)`, `TripRateLimit(gid)` manage a thread-safe set. A rate-limited gid gets no new enqueues (producer and second pass check it).

Every completion (and every dropped completion) calls `onGidProgressHint(gid)`: a per-gid 1-second trailing debounce that counts `page_*` files in the gallery dir and, if the count exceeds `activeDownloads[gid].current` and phase is Active/Retrying, updates progress. Only useful when completions can be lost (iOS suspension); harmless on Windows, optional.

**Single-task API** `DownloadToFile(url, finalPath, headers, gid?) -> bool`: status 0 or 2xx -> move to finalPath (replace) -> true; non-2xx or error -> false. Bytes are attributed to gid for speed display. `FetchHTMLViaBG` = download to `<temp>/bg-html-<UUID>.tmp`, decode UTF-8 (fallback Shift-JIS, ASCII), delete temp. (On Windows `fetchHTMLViaBGOrFallback` is just a normal HTML GET, see HTTP spec.)

**Byte accounting** (thread-safe, per gid):
- On each progress callback (bytes written): `bytesAccumulator[gid] += n` and `cumulativeBytesReceived[gid] += n`. On Windows, count while copying the response stream.
- `TotalBytesReceivedThisSession(gid)` = cumulative.
- `SampleBytesPerSecond(gid)` = accumulator / (now - lastSampleTime), then reset accumulator and sample time. (Called by the UI every 0.5 s per row; the call is destructive, so only one consumer per gid.)
- `ResetCumulativeBytes(gid)` at download start.

**SpeedTracker** (per transfer task, evaluated every 0.5 s): cancel the task if:
- no byte progress for > 5 s (foreground) / > 90 s (background tasks), or
- foreground only: samples span >= 30 s and average speed < 100 B/s.
Cancellation surfaces as `(fail, retriable)` -> second pass.

### 3.7 Retry and backoff summary

| Stage | Attempts | Backoff | On BAN |
|---|---|---|---|
| Gallery HTML page (URL resolution) | until 10 consecutive failures, same page | 3 s fixed | stop resolution |
| Between gallery HTML pages | - | 2 s (Safety on), +60 s cooldown every 50 pages | - |
| ExH->E-H fallback HTML | 1 | 2 s between pages | stop |
| Image URL resolve, first pass | 3 | 0.5 s, 1.0 s | trip, skip page |
| Image transfer, first pass | 1 (nhentai: one per CDN candidate) | none | 509/HTML/ban body halts gallery |
| Second pass (E-H) | 1 per page, mirror (`?nl=`), concurrency 5 | 2 s after each page (Safety on) | trip, stop |
| Backward worker (E-H, Safety off) | 3, mirror from attempt 2 | 3 s x attempt (skipped when Safety off) | trip |
| `downloadNhPage` (unused) | 3 rounds over all CDN candidates | 3 s x attempt | - |
| Live speed kill | - | 5 s no-progress / <100 B/s over 30 s | - |

`SafetyMode.delay(t)` sleeps only when Safety Mode is ON (key `safetyMode`, default ON). Eco Mode ON forces Safety ON.

### 3.8 Cancel / stop / resume / delete (there is no "pause")

`cancelDownload(gid)` ("Stop Download", the red x on a row):
- `activeDownloads[gid].isCancelled = true`; meta `isCancelled = true` saved; add to `recentlyDeletedGids` (blocks auto-save resurrection); cancel all transfer tasks (E-H, nhentai, HTML channels); delete `dl_staging/<gid>` and remove from staging set.
- Every loop checks `isCancelled` at its head and between awaits; the running task then cleans itself up (removes from `activeDownloads`).
- Files already downloaded stay. The gallery appears in "Incomplete".

Resume:
- Per row (Incomplete section, blue `arrow.clockwise.circle.fill`): calls `startDownload(Gallery(gid, token, title, pageCount, ...), host: ExHentai)`. Note: this is also used for nhentai rows in Swift, which cannot work (token `nh_...`); Windows must route nhentai metas to the nhentai path (fetch gallery by `nhentaiId`, then 3.3 nhentai).
- "Resume All" (Incomplete header): `resumeAllIncomplete()`: cleanup trash; reconcile all incomplete; for each incomplete with token and not active: clear `isCancelled`; nhentai -> fetch gallery then 3.5 (needs `nhentaiId`, skipped otherwise); E-H -> `startDownload(..., host: ExHentai)`. Note: this also resumes auto-saved partials (it does not filter `autoSaveOnly`, but `startDownload` clears that flag, promoting them).
- Reader "Reload" on a missing page: `retryMissingPages(gid)`: if missing > 0 and not active: `isComplete=false, isCancelled=false`, save, set active, start surface, run nhentai path or E-H `performDownload` with host `source == "ehentai" ? E-Hentai : ExHentai`.

`deleteDownload(gid)` ("Delete"):
- Mark active entry cancelled (do not remove it; the task cleans up), cancel all transfer tasks, end surface (failed), add to `recentlyDeletedGids`, delete `galleryDirectory(gid)`, `dl_staging/<gid>`, `downloads/<gid>` (base), remove from staging set, remove from `downloads`, evict cover cache, delete `downloads/<gid>/metadata.json` (belt and braces).
- `clearRecentlyDeleted(gid)` re-enables auto-save (called on explicit start).

`markAsCompleteIgnoringMissing(gid)` ("Force Complete (ignore missing pages)"): `isComplete = true`, `downloadDate = now`, save; if active: mark cancelled and remove from active; end surface as success.

### 3.9 Reconcile (`reconcileGallery`)

For every index `0..pageCount-1` not in `downloadedPages` whose file exists and is a valid image: add. If anything was added: `downloadedPages = sorted`, `isComplete = pageCount > 0 && count >= pageCount`, save. Called on startup resume, Resume All, and foreground return.

### 3.10 Progress reporting and formatting

Values per active row:
- `current/total` from `DownloadProgress`.
- `liveDownloadedBytes(gid) = initialOnDiskBytes[gid] + TotalBytesReceivedThisSession(gid)`.
- `estimatedTotalBytes = (downloadedBytes[gid] / current) * total` (null if current == 0 or bytes == 0). `downloadedBytes` = initial on-disk bytes + file size of each page completed this session.
- `estimatedRemainingBytes = (downloadedBytes / current) * (total - current)` (null unless `0 < current < total`).
- Speed `bps = SampleBytesPerSecond(gid)` every 0.5 s.
- ETA seconds = `remaining / bps`.

Formatting:
- `formatByteSize`: >= 1073741824 -> `"%.2f GB"` (/1073741824); >= 1048576 -> `"%.1f MB"`; >= 1024 -> `"%.0f KB"`; else `"<n> B"`.
- `formatSpeed` (decimal): >= 1,000,000 -> `"%.1f MB/s"` (/1e6); >= 1,000 -> `"%.0f KB/s"`; else `"<n> B/s"`.
- `formatETA`: >= 3600 -> `"About {h}h {m}m"`; >= 60 -> `"About {m}m {s}s"`; else `"About {s}s"`.

### 3.11 Completion detection summary

- E-H: complete when all pages present, OR (not cancelled AND at least one page) after the second pass. Zero URLs = abort, stays incomplete.
- nhentai: complete only when all pages present.
- Auto-save: `isComplete = downloadedPages.Count >= pageCount` updated per saved page.
- Reconcile can promote to complete.
- `isDownloaded(gid)` (used by detail screens) = `isComplete && downloadedPages.Count > 0`.
- On completion: animated scan, notification "Download complete" / "<title> has been saved", progress surface ends with success and auto-dismisses after 5 s.

### 3.12 Auto-save while reading and the "download remaining?" prompt

Setting: `autoSaveOnRead` (default false). Settings UI (Advanced > "Auto-save"): toggle "Auto-save while reading", caption "Automatically saves viewed images locally. Registered as saved when the reader is closed.", when ON an orange label "Please mind storage capacity".

`autoSavePage(gid, token, title, pageCount, page, imageData)` (called by the **E-H online reader only** for every page it loads, including cache hits re-encoded as JPEG quality 0.92 and retries):
1. Return if setting off, or gid in `recentlyDeletedGids`, or the page file already exists.
2. Ensure dir. On a background thread write `page_%04d.jpg`; if page == 0 and no `cover.jpg`, write the same bytes as `cover.jpg`.
3. Back on UI thread: if gid was deleted meanwhile delete the written files and stop. Else `meta = downloads[gid] ?? new {..., coverFileName:"cover.jpg", downloadDate: now}`; if newly created set `autoSaveOnly = true`; add page; `isComplete = count >= pageCount`; save.
4. If newly created: enforce limit **5 auto-saved galleries**: if more than 5 metas have `autoSaveOnly == true`, delete the oldest by `downloadDate` (excluding the one being read) until 5 remain.

`autoSaveCover(gid, data)`: same guards, writes `cover.jpg` if missing.

Close prompt (E-H online reader `handleDismiss`): if auto-save is on: `(saved, total) = (downloads[gid]?.downloadedPages.Count ?? 0, reader.totalPages)`.
- `saved >= total && total > 0` -> close.
- `saved > 0` -> alert title **"Register as saved"**, message **"{saved}/{total} pages saved. Download the rest?"**, buttons:
  - **"Download remaining"**: close reader, after 0.5 s `startDownload(gallery, host)` (promotes the auto-saved meta).
  - **"Close as is"**: `deleteDownload(gid)` then close (auto-saved pages are discarded).
  - **"Cancel"** (cancel role): stay in reader.
- `saved == 0` -> close.

`promoteAutoSavedToDownload(gid)` ("Register as download"): `autoSaveOnly = null`, save. Incomplete promoted galleries move to "Incomplete" and become auto-resume candidates.

### 3.13 Storage guard

Before starting (E-H and nhentai): `estimated = max(pageCount,1) * 5,000,000` bytes. If `estimated >= freeBytes(documents volume) * 0.7` -> block and set `storageAlertMessage = "Not enough storage ({freeMB} MB free / about {estimatedMB} MB needed). Free up space and try again."` (MB = bytes/1048576). If free space cannot be read, allow. Shown in Library as alert **"Not enough storage"** with "OK".

### 3.14 Background behaviour

iOS behaviour (for reference):
- Foreground: fast default sessions. On entering background a 30 s timer arms; if still in background it switches new enqueues to background URLSessions (`preferBGSession = true`, stall thresholds 300 s / 90 s) and schedules a `BGProcessingTask` that re-fires progress hints and reschedules itself (60 s windows).
- Returning to foreground: cancel the timer, cancel all background-session tasks, then `resumeActiveDownloadsOnForeground`: reconcile every active gid; galleries in `Active` phase are cancelled (tasks of both channels) and, after 2 s, removed from `activeDownloads` and re-started through `resumeIncompleteDownloads` (URL resolution re-run, disk pages skipped). Galleries in `Preparing`/`Cooling`/`Retrying` continue as is.
- `beginBackgroundTask` keeps the process alive briefly; Library keeps the screen awake (`isIdleTimerDisabled`) while `activeDownloadCount > 0` and the Library tab is visible.

Windows equivalents:
- Downloads keep running while the window is minimized; no session migration, no foreground-resume restart, always use the 5 s stall threshold. Keep reconcile on startup.
- Prevent system sleep while any download is actually running: `PowerManager`/`SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED)`; release when none active. (Swift ties this to the Library tab being visible and to `activeDownloadCount`; the Windows port may simply tie it to `activeDownloads.Count > 0`.)
- On app close with active downloads: optional confirm dialog; metadata is already persisted, and auto-resume on next launch continues (except cancelled / auto-save-only).
- Notifications: toast via `AppNotificationManager` (Windows App SDK) for completion.

### 3.15 Custom download destination and NAS staging (Mac Catalyst only)

Mac only: Settings "Download folder (Mac)" lets the user pick a folder (security-scoped bookmark in `com.kanayayuutou.cortex.dlSaveDestination`, path override string `com.kanayayuutou.cortex.dlSaveDestinationPathOverride`). When active:
- `baseDirectory` = that folder (new downloads only; app restart required: alert "Change download folder" / "Restart the app to apply the change (Cmd+Q, then reopen).").
- During download the gallery writes to `dl_staging/<gid>` (local SSD). On finish (complete or partial with >= 1 page, not cancelled) `moveStagingToFinalDest`: stream-zip the staging dir directly to `<dest>/<safeName>.cortex` (`safeName = title.Replace("/", "_")` first 50 chars; an existing file is replaced) with `exportAsZipStreaming(destOverride)`, showing `currentTransfer` progress (`doneBytes = stagingSize * filesDone / filesTotal`). On failure delete the partial file and stop. On success delete the staging dir, remove the gid from `downloads` (the gallery is now an external `.cortex`), delete any old `<dest>/<gid>` subfolder, `rescanAll` external folders.
- Saved section is hidden (empty) while a destination is active, because the items show up under External.
- `cleanupOrphanNasSubdirs` on startup: in the destination, delete numeric subfolders whose `metadata.json` title maps to an existing `<safeName>.cortex`.

Windows: support a configurable download folder (any local/UNC path, plain path string, no bookmarks). Recommended: write directly to the chosen folder in the normal `<gid>\` layout (no staging, no zip). If parity with Mac is wanted, implement staging + `.cortex` finalize exactly as above, and show the transfer UI (4.8).

### 3.16 Animated WebP metadata

- `scanHasAnimatedWebp(gid)` = `directoryContainsAnimated(staging dir)` || `directoryContainsAnimated(base dir)`.
- `ensureAnimatedWebpScanned(gid)`: if meta exists and `hasAnimatedWebp == null`, scan on a background thread, then (if still present) save the flag. Called from Library row `onAppear` when `hasAnimatedWebp == null && !hasAnimatedTag`, and before opening the reader.
- `setReaderModeOverride(gid, mode)` saves `readerModeOverride`; `resetAllReaderModeOverrides()` clears all (Settings "Reset Animated Gallery Mode Choices").

---

## 4. Library screen (`DownloadsView`, tab "Library")

Tab: title "Library", icon `books.vertical.fill`, badge = `activeDownloadCount` (hidden at 0). Navigation title "Library" (inline). Search box prompt **"Search by title"**.

### 4.1 Data sets

Search filter: `q = text.Trim()`; non-empty -> keep items whose title contains q, case-insensitive (culture-aware). Applied to every section (counts reflect the filter). The Downloading section is not filtered.

| Section | Source | Filter | Sort |
|---|---|---|---|
| Downloading | `activeDownloads` | - | gid ascending |
| Saved | `downloads` | `isComplete && autoSaveOnly != true`, title-dedupe, search. Empty when custom download dest active (Mac) | by `downloadsCompletedSortOrderRaw` |
| External (Mac in Swift; Windows: always when folders configured) | `externalGalleries` | not in `hiddenExternalGids`, title-dedupe, search | by `externalSortOrder` |
| Incomplete | `downloads` | `!isComplete && not active && autoSaveOnly != true`, search | `downloadDate` desc |
| Auto-saved | `downloads` | `autoSaveOnly == true && not active`, search | `downloadDate` desc |

Title dedupe: key = `title.Trim().ToLowerInvariant()`; keep the item with the newest `downloadDate`.

Sort orders (enum raw values, shared by both menus): `dateAdded` (downloadDate desc, default), `nameAsc`, `nameDesc` (culture-aware case-insensitive compare). Menu labels: "Date added", "Name (A–Z)", "Name (Z–A)"; picker title "Sort"; header button icon `arrow.up.arrow.down.circle` (icon only).

Grouping is only by these sections; there is no grouping by date/artist.

### 4.2 Layout modes

Toolbar items (right): [transfer mini-indicator when hidden, 4.8], layout toggle (icon `list.bullet` when grid is active, `square.grid.2x2` when list), import button (`square.and.arrow.down`). Setting `libraryListLayout` = `"list"` (default) | `"grid"`.

**List mode** (inset grouped list):
1. Section "Downloading": downloading rows (4.3).
2. Section header `"Saved ({n})"` + sort menu: library cards (4.4).
3. (External) Optional warning row when folders are disconnected: orange `exclamationmark.triangle.fill` + caption "NAS not connected: {n} folder(s) unavailable". Section header `"External ({n})"` + sort menu; while covers warm up a row with small spinner + `"Loading... {cur} / {total}"`; rows = library cards with EXT badge (4.5).
4. Section header "Incomplete" + trailing button "Resume All" (`arrow.clockwise`, caption font): incomplete rows (4.6).
5. Section header `"Auto-saved ({n})"`, footer "Works whose read pages were saved automatically. To keep one in the library, long-press it and choose 'Register as download'.": completed auto-saved -> card, incomplete -> incomplete row.
6. Empty state when `downloads` and `activeDownloads` are both empty: icon `arrow.down.circle`, title **"No saved galleries"**, description **"Download from gallery detail page"**.

**Grid mode** (overlays the list; scroll view, padding 12, vertical spacing 16):
- "Downloading ({n})" block: same downloading rows (with the same tap and context menu).
- Grid sections with headers (subheadline semibold, secondary): `"Saved ({n})"`, `"External ({n})"`, `"Incomplete ({n})"`, `"Auto-saved ({n})"`.
- Columns: iPhone 3, iPad 4 flexible (spacing 10), Mac adaptive min 180 (spacing 8). Windows: adaptive, min item width 180, spacing 8-10. Row spacing 10.
- Empty state (all five empty): same "No saved galleries" view, top padding 60.
- Grid cell: card (background = secondary grouped background, corner 12 continuous, shadow black 8% r6 y2), cover area aspect 2:3 gray 15% with the cover image fill/clip (placeholder `photo` icon), top-right black 65% circle with white `play.fill` 10 pt if `isAnimatedGallery`, bottom-right page-count badge (`CoverPagesBadge`, 8 pt) when pageCount > 0; below, title caption2 medium, 2 lines (space reserved), padding 8. Press effect scale 0.98.
- Grid cell tap: open reader via pre-cache (4.9) at page 0 (count 3 for `external_zip`). Applies to every section, including incomplete and auto-saved.
- Grid context menu (all sections): "Register as download" (only if `autoSaveOnly`), "Show Preview", "View page details for this gallery", "Export" (disabled while an export runs), "Delete" (destructive -> `deleteDownload`).
- Scrub preview (finger drag over a cell shows its pages) exists on iOS via `ScrubPreviewController`; out of scope; Windows may implement as hover-scrub or skip.

Other screen behaviour:
- Pull-to-refresh: `ExternalFolderManager.rescanAll()` (Windows: Refresh button / F5).
- Tab bar hides on scroll down (>8 px) and shows on scroll up (<-5 px) on iOS; ignore on Windows.
- Keep-awake while `activeDownloadCount > 0` and the tab is visible (3.14).
- Alerts: "Import" (message = import status, "OK"); "Export Failed" (error text, "OK"); "Not enough storage" (3.13); "External folder" (generic).

### 4.3 Downloading row

Layout: HStack(spacing 10): cover thumbnail 50x70 (corner 4; placeholder gray 20% with `photo`) | VStack: title (subheadline, 2 lines) + small spinner (scale 0.7) | status lines | Spacer | cancel button (red `xmark.circle.fill`, hidden during NAS transfer). Below: progress bar. Vertical padding 4.

Status by state:
- NAS transfer for this gid running: orange bold caption "Transferring to NAS…" and `"{done} / {total} ({pct}%)"`; orange bar = doneBytes/totalBytes.
- `Preparing`, total > 0: "Resolving URL {current}/{total}" (caption, secondary) and "Please keep the app active" (caption2). Gray bar.
- `Preparing`, total == 0: "Preparing download…", no bar.
- `Cooling`: the two Preparing lines + orange `shield.lefthalf.filled` + "Avoiding BAN — {remaining} seconds left. Force resume by turning Safety OFF in settings." (remaining = `coolingUntil - now`, ticking every 1 s, 2 lines). Orange bar.
- `Active`: `"{current} / {total} pages"` (secondary) + orange `"{remaining} remaining"` when > 0; second line refreshed every 0.5 s: if `estimatedTotal > live`: `"~{formatByteSize(est-live)} remaining"` (primary), green ETA when bps > 0; blue speed when bps > 0. Blue bar.
- `Retrying`: pages line as Active; byte line uses `estimatedRemainingBytes` instead of est-live; plus orange `info.circle.fill` + "Retrying via alternate mirror…". Orange bar.
- Title fallback when meta missing: "Downloading...".

Tap: opens the live reader (`LocalReaderView(meta, isLiveDownload: true)`, full screen). Context menu: "Stop Download" (`stop.circle`) -> cancel; "Delete" (destructive) -> cancel + delete.

### 4.4 Library card (Saved section, list mode)

Card container: background secondary grouped, corner 12 continuous, shadow black 8% r6 y2; list row insets 6/12/6/12, no separators.

1. Header row (padding 12, HStack spacing 12):
   - Jacket: cover thumbnail (50x70, corner 12). Bottom-right small `play.fill` 9 pt in black 65% circle if animated. Tapping the jacket opens "page details" (detail sheet, 4.10) when allowed.
   - Text column: title (subheadline semibold, 2 lines); meta line caption secondary single-line (min scale 0.85): `"{pageCount} pages"` · `downloadDate` (date style) + orange "NH" badge if nhentai + purple "EXT" badge for external.
   - Spacer(min 8), **"Read"** button: subheadline bold, padding 18x6, capsule fill blue 15%, blue text, hit area >= 44x44. -> open reader at page 0 (resume prompt possible).
2. Tile grid (if pageCount > 0): `tileCount = min(pageCount, 12)` tiles, 3 columns (spacing 6), tile height 108, gray 15% placeholder, image fill + clip, corner 6, page number badge bottom-right (9 pt bold white on black 55%, corner 3). Thumbnails decoded at max 240 px from `page_%04d` file, loaded when visible, cancelled/released when off-screen, fade-in 150 ms (instant if reduced motion). Tap tile -> reader at that page (explicit page, no resume prompt).
3. If `pageCount > tileCount`: divider (top 10) + full-width blue button "Show more" + `chevron.right` -> local preview overlay (4.7). Else 12 px spacer.

"NEW" highlight: when the gid equals the last imported gid: top-right green capsule "NEW" (caption2 bold white) and row background green 12% for 3 s (fade in 0.4 s, fade out 0.6 s), then `lastImportedGid = null`.

Context menu (Saved, list): "Show Preview" (`rectangle.grid.3x2`), "View page details for this gallery" (`doc.text.magnifyingglass`), "Export" (`square.and.arrow.up`, disabled while exporting), "Delete" (destructive, `trash`). Swipe/secondary action: "Delete".

On appear: if `hasAnimatedWebp == null && !hasAnimatedTag` -> `ensureAnimatedWebpScanned`.

### 4.5 External card

Same card with EXT badge. Jacket tap opens detail only if `originalGid != null`. "Read" -> pre-cache with count 3. Tiles -> pre-cache with that page. "Show more" -> preview.
Context menu: "Show Preview"; "View page details for this gallery" (if `originalGid`) or disabled "View page details (not supported for old .cortex)"; destructive "Remove from list (keep on NAS)" (`eye.slash`) -> `hideExternal(gid)`. Swipe: "Remove from list".

### 4.6 Incomplete row

HStack(spacing 10): cover 50x70 | title (subheadline, 2 lines) + orange caption `"{downloadedPages.Count} / {pageCount} pages"` | Spacer | blue `arrow.clockwise.circle.fill` resume button (see 3.8). Padding vertical 4.
Context menu: "Force Complete (ignore missing pages)" (`checkmark.circle`), "Delete" (destructive). Swipe: "Delete". Tapping the row itself does nothing in list mode.

Auto-saved rows: context menu "Register as download" (`arrow.down.circle`) and "Delete"; swipe "Delete".

### 4.7 Local preview overlay (`LocalPreviewOverlay`)

Full-screen dim black 50% (tap = dismiss). Centered panel max 600x600, material background, corner 16, shadow 20. Header (padding): title caption bold 2 lines + close `xmark.circle.fill`. Divider. Scrollable grid: adaptive columns 80..120 px, spacing 6, padding; one cell per page `0..pageCount-1`:
- Cell height 140, fill + center crop, corner 6; placeholder gray 20% + `photo`.
- Thumbnail decoded at max 240 px from the page file (background).
- If the page is an animated WebP: purple 2 px stroke and a centered white `play.circle.fill`.
- Top-right page number (caption2 bold, white on black 60%, corner 4).
- Tap -> close overlay, open reader at that page via pre-cache (explicit page).

### 4.8 Overlays (export, pre-cache, transfer)

- Export progress: dim black 40%; card (material, corner 16, padding 24, shadow 12): "Exporting…" + 240 px bar + `"{done} / {total} pages ({pct}%)"` (note: done/total count files including `metadata.json` and `cover.jpg`). After 100%: spinner + "Preparing share sheet…".
- Reader pre-cache: dim black 50%; card black 75%, corner 12: 280 px bar, `"Loading... {current} / {total} pages"`, `"{MB done} / {MB total}"` (`formatMB`: < 1024 MB -> `"%.0f MB"`, else `"%.2f GB"`), title (2 lines), "Cancel" button.
- NAS transfer: dim black 40%; card: "Transferring to NAS…", title (1 line, middle truncation, max 280), bar 240, `"{done} / {total} ({pct}%)"`, orange prominent button "Run in background" (hides overlay for that gid). While hidden, the toolbar shows a capsule mini indicator (circular progress + `"Transferring {pct}%"`, orange 12% background); tap re-shows the overlay. A new transfer (different gid) re-shows it.

### 4.9 Opening the reader from the library (pre-cache flow)

`startPreCacheAndOpenReader(launch)`:
- Budget `= min(32 GiB, max(8 GiB, freeBytes - 4 GiB))`.
- `external_zip`: target = number of leading pages whose cumulative compressed size fits the budget (min 1); total bytes = that sum. Sequentially materialize each page (6.4), updating `current` and bytes; stop on Cancel.
- Others: `ensureAnimatedWebpScanned(gid)`, then current = 1.
- If not cancelled: open `LocalReaderView(meta, initialPage, explicitPageLaunch)` full screen.

Practical Windows simplification: for internal downloads just await the animated scan with the same overlay; for external zips pre-extract the first N pages that fit the budget (or lazily extract on demand with a spinner).

### 4.10 Page-details sheet

"View page details for this gallery" / jacket tap: modal with a navigation stack and a "Close" button.
- nhentai meta -> `NhentaiDetailView` with a stub `NhGallery { id = abs(originalGid ?? gid), media_id = "", title = {japanese: meta.title}, num_pages = pageCount }` (detail view re-fetches).
- Otherwise -> `GalleryDetailView` (host ExHentai) with stub `Gallery { gid = originalGid ?? gid, token, title, pageCount, tags = meta.tags ?? [], rating 0 }`.
- Inside, tag/uploader/category taps push search results; gallery taps push detail.

### 4.11 Import

Toolbar import button opens a file picker (types zip/archive/any data, single). Shows alert "Import" with "Importing..." then "Import complete" or "Import failed". Algorithm in 7.3. After success the gallery appears in Saved with the NEW highlight.

### 4.12 Export

Context "Export" -> `exportAsZipStreaming(gid)` on a background thread with progress (7.2) -> share sheet with the `.cortex` file; temp file deleted when the share sheet closes (any outcome). Windows: show a `FileSavePicker` (suggested name `<safeName>.cortex`, also offer `.zip`) and stream directly to the chosen file; or use the Share UI (`DataTransferManager`) with a temp file deleted afterwards.

---

## 5. Local reader: library-specific behaviour (`LocalReaderView`)

Generic paging/zoom/filters/animated playback are in the reader spec. Library-specific parts:

- Pages come from `imageFilePath(gid, page)` (`page_%04d.jpg`, or the external cache, 6.4). Images are processed off the UI thread into an `enhancedImages[index]` cache; cache keeps only `currentIndex ± 30` entries; cells further than 10 pages from current release their image on disappear. On close, release everything.
- Page cell states: image ready -> image (tap opens zoom when vertical size class regular); live download and page not yet present -> spinner, "Downloading page {n}...", `"{current} / {total}"`; file exists (or external gallery) but not processed -> placeholder 2:3, min height 300, start processing; otherwise -> `photo` icon, **"Page {n} not found"** and a capsule button **"Reload"** (`arrow.clockwise`) -> `retryMissingPages(gid)`; disabled when `activeDownloadCount > 0` and this gallery is in `downloads` and incomplete.
- **Local bookmark**: key `localReaderBookmark_<gid>` (int, 0-based page). Written whenever `currentIndex` changes while not sliding (in the Swift code only the vertical reader's handler writes it; the Windows port should write it in both modes).
- **Resume prompt**: on appear, if `initialPage == 0 && !explicitPageLaunch && !isLiveDownload` and `0 < saved < pageCount`: confirmation dialog **"Continue where you left off?"** with **"Resume from page {saved+1}"** and **"Start from the beginning"** (cancel). Resume jumps (large jumps use jump pre-cache).
- **Live download mode** (opened from a Downloading row): scan which pages exist at open, then every 1 s check for newly existing page files; stop the timer when all exist. Bottom bar right shows orange spinner + `"{current}/{total}"` from `activeDownloads`; otherwise green **"Offline"**.
- **Jump pre-cache**: for jumps of >= 10 pages (slider release, page-jump dialog, resume): load pages `[target-1, target+2)` (internal) or `[target-1, target+3)` (external zip) in parallel in the background, overlay (black 60%, card black 70%): 240 px bar, `"Preparing jump... {done} / {total}"`, "Tap to cancel" (tap anywhere cancels the scroll, loading continues). Then scroll without animation. Smaller jumps scroll animated.
- Page jump dialog: "Jump to Page", field "Page number", buttons "Jump" / "Cancel", message `"Enter page number (1-{pageCount})"`.
- Seek preview (local only): while dragging the slider, a strip of 5 thumbnails (pages v-2..v+2, max 240 px; center 86x128 with white 2 px border, sides 54x82; out-of-range at 20% opacity; mirrored for right-to-left horizontal reading) stays on screen after release; center tap closes, side tap / horizontal swipe (>= 24 px) moves one page; tap outside closes. Hint: "Center = select / Left & right = move / Outside = close". Large page number bubble (72 pt in 140 px circle) while sliding.
- Top bar: close `xmark.circle.fill`, title (1 line), quality panel button `slider.horizontal.3` (hidden in Eco Mode). Quality panel strings: "Quality Settings", "No Filter Mode", "Quality Mode" (segments "Standard", "Filter", "Ultimate Quality"), "Image Enhancement Filter", "HDR-style Enhancement (Recommended for Color Works)" (+ orange "(HDR integrated)" when the enhancement filter is on), "Denoise", "AI Super Resolution", "Loop playback (Boomerang)".
- Keyboard: Up/Down in vertical mode, Left/Right in horizontal mode.
- Left-edge swipe (24 px zone, > 120 px) closes in vertical mode.

---

## 6. External folders

### 6.1 Manager (`ExternalFolderManager`)

State: `folders: List<ExternalFolder>`, `externalGalleries: List<DownloadedGallery>`, `lastScanAt`, `disconnectedFolderIDs: Set<Guid>`, `isWarmingCovers`, `warmCoverCurrent/Total`, `hiddenExternalGids: Set<int64>`, `externalSortOrder`, DL destination state (3.15).

`ExternalFolder` JSON (array stored as JSON bytes under key `com.kanayayuutou.cortex.externalFolders`): `{"id":"<UUID>","displayName":"...","bookmarkData":"<base64>","addedAt":<refdate seconds>}`. Windows: replace `bookmarkData` with a plain `path` string (and optionally a `StorageApplicationPermissions.FutureAccessList` token when packaged).

Other keys: `com.kanayayuutou.cortex.hiddenExternalGids` (int array), `com.kanayayuutou.cortex.externalSortOrder` (raw string, default `dateAdded`), `com.kanayayuutou.cortex.externalFolderPathsOverride` (string array; if non-empty, these paths are scanned instead of the bookmarked folders; plain-path mode, used for CLI rescue).

Operations:
- `add(url, displayName?)`: create bookmark, append `{id: new, displayName ?? folder name, addedAt: now}`, save, rescan.
- `remove(id)`: remove, save, rescan (files untouched).
- `hideExternal(gid)` / `unhideExternal(gid)`: persist set. Hidden items are filtered from the Library only.
- `rescanAll()` (also at startup, in background): clear zip registrations; if the path override is set, scan those paths; else for each folder resolve the bookmark (refresh stale ones and persist), start access, `ExternalGalleryScanner.scan(root, folderId, bookmarkData)`, stop access; failures add the folder id to `disconnectedFolderIDs`. Publish `externalGalleries` (concatenated), `lastScanAt = now`. Then warm covers: for every `external_zip` gallery sequentially materialize page 0, publishing `warmCoverCurrent/Total`.

Settings UI ("External folders (Mac)", Windows: "External folders"): list of folders (`externaldrive.fill` icon, displayName, added date, red trash button + swipe "Delete"), "None added" when empty, button "Add folder..." (`plus.circle`) -> folder picker, caption "Adds external folders such as a NAS to the library by reference. Files aren't copied, so no Cort:EX storage is used." Errors: alert "External folder" with "Failed to add folder: {error}" / "Selection failed: {error}".

### 6.2 Scanner (`ExternalGalleryScanner.scan(root, folderId, bookmarkData)`)

- `isManaged` = root contains a file named `.cortex_managed`.
- Enumerate direct children (skip hidden):
  - Directory -> `scanGalleryFolder`:
    1. `metadata.json` in the folder decodes -> use it as is (gid/source from the file).
    2. Else cached synthesized metadata at `external_meta_cache/<folderId>/<folderName>.json` if it decodes and its mtime >= the folder's mtime.
    3. Else synthesize: images = files with extension jpg/jpeg/png/webp/gif/heic (case-insensitive, skip hidden), sorted by file name ordinal; none -> skip folder. `{gid: gidFromPath(folderPath), token:"external", title: folderName, coverFileName: first image name, pageCount: n, downloadDate: folder creation date ?? now, isComplete: true, downloadedPages: 0..n-1, source:"external"}`. Write it to `<folder>/metadata.json` if `isManaged`, else to the cache path (atomic).
  - File with extension `.cortex` (case-insensitive) -> `scanCortexZip` (6.3).
- Known limitation: synthesized/subfolder galleries are listed, but the page resolver (`imageFilePath`) only knows internal downloads and registered zips, so subfolder pages resolve to `downloads/<gid>/page_%04d.jpg` and show "not found". Windows should resolve `source == "external"` pages to the folder's sorted image list (page i -> i-th image) to make them readable.

### 6.3 `.cortex` zip registration and gid hashing

`scanCortexZip(zipPath)`:
1. Read the central directory (6.4). Failure -> skip.
2. If an entry named exactly `metadata.json` exists and decodes: build meta `{gid: gidFromPath(zipPath), token, title, coverFileName, pageCount, downloadDate (from file), isComplete: true, downloadedPages, source: "external_zip", hasAnimatedWebp, tags, originalGid: <gid from file>}` (isCancelled/readerModeOverride dropped).
3. Else: image entries = names whose last path component lower-cased starts with `page_`, sorted ordinal; none -> skip. `{gid: gidFromPath(zipPath), token: "external_zip", title: file name without extension, coverFileName: null, pageCount: n, downloadDate: zip creation date ?? modification date ?? now, isComplete: true, downloadedPages: 0..n-1, source:"external_zip"}`.
4. Register `(gid -> bookmarkData, zipPath, toc)` in the zip reader.

`gidFromPath(path)`: `h = SHA256(UTF8(path))`; take the first 8 bytes as a big-endian UInt64; `positive = (long)(h & 0x7FFF_FFFF_FFFF_FFFF)`; `gid = long.MaxValue - positive`. Stable per absolute path (the Windows path string differs from the Mac one, so gids differ across platforms; this only affects hidden-gid lists and local bookmarks).

### 6.4 Zip reader (`ExternalCortexZipReader`) and page cache

Registration: `register(gid, bookmark, zipPath, toc)` classifies entry names (sorted ordinal): last component lower-case starts with `page_` -> `imageNames` (in sorted order); starts with `cover.` -> `coverName`. Page index i = `imageNames[i]`.

Central directory reader (`readTOC`), little-endian:
- Read the last `min(65557, fileSize)` bytes; scan backwards from `len-22` for EOCD signature `50 4B 05 06`.
- `totalEntries = u16 @+10`, `cdSize = u32 @+12`, `cdOffset = u32 @+16`.
- If any is saturated (`0xFFFFFFFF` / `0xFFFF`): the ZIP64 locator must be at EOCD-20 (`50 4B 06 07`); `z64EocdOffset = u64 @locator+8`; read 56 bytes there (`50 4B 06 06`); `totalEntries = u64 @32`, `cdSize = u64 @40`, `cdOffset = u64 @48`.
- Read `cdSize` bytes at `cdOffset`. For each entry (`50 4B 01 02`): `method = u16 @10`, `compSize = u32 @20`, `uncompSize = u32 @24`, `nameLen = u16 @28`, `extraLen = u16 @30`, `commentLen = u16 @32`, `localHeaderOffset = u32 @42`, name = UTF-8 at 46. If a size/offset is `0xFFFFFFFF`, walk the extra field for tag `0x0001` and read, in order and only for saturated fields: uncompressed u64, compressed u64, local header offset u64. Next entry at `46 + nameLen + extraLen + commentLen`.
- `ZipEntry { method, compressedSize, uncompressedSize, localHeaderOffset }`.

`extractEntry`: read 30-byte local header at `localHeaderOffset` (`50 4B 03 04`), `dataOffset = offset + 30 + u16@26 + u16@28`, read `compressedSize` bytes; method 0 -> raw; method 8 -> raw DEFLATE inflate (`DeflateStream`); other -> fail.

Page cache (`external_cache/<gid>/page_%04d.<ext>` and `cover.<ext>`, ext from entry name, `bin` if none):
- `cachedImageURL(gid, page)` -> path if the file exists.
- `materializedImageURL(gid, page)`: hit -> touch mtime (LRU) and return; miss -> extract (with folder access) -> write atomically -> schedule eviction -> return path.
- `cachedOrTriggerBackground(gid, page)`: hit -> path; miss -> start a de-duplicated background materialize (key `"gid:page"`), post notification `externalCortexImageReady {gid, page}` when done, and return the expected (not yet existing) path. The library and reader listen for this notification to redraw.
- `imageFilePath(gid, page)` and `coverFilePath(gid)` (page 0 for external) consult this first.
- Eviction: at most once per 5 s, background: enumerate cache files; if total > budget delete oldest-mtime first until <= budget. Budget = `min(32 GiB, max(8 GiB, free - 4 GiB))`, 8 GiB if free space unknown.
- `maxPagesWithinBudget(gid, budget)`: leading pages while cumulative compressed size <= budget.

Windows: `System.IO.Compression.ZipArchive` can read these files (ZIP64 supported) and is acceptable instead of the hand-written TOC parser, as long as entry naming/sorting and the cache behave as above.

---

## 7. Export / import formats

### 7.1 `.cortex` archive layout (the only export format)

A `.cortex` file is a standard ZIP (ZIP64 always), all entries **stored (method 0, no compression)**, entry names relative to the gallery folder, `/` separators, no directory entries, UTF-8 names (flag bit 11 not set), DOS time/date 0:

```
metadata.json        DownloadedGallery JSON (section 1)
cover.jpg            optional
page_0000.jpg        page 1 (0-based index, any image format despite .jpg)
page_0001.jpg
...
```
Entry order = file system enumeration order of the gallery folder (not sorted). Any other files present in the folder are included too. Output file name: `<title with "/" replaced by "_", first 50 chars>.cortex` (no other sanitization in Swift; on Windows also replace `\ : * ? " < > |` with `_`).

There is **no CBZ or PDF exporter** in the app. A `.cortex` opens in CBZ readers if renamed (images at root, stored), apart from the extra `metadata.json`. If the Windows port adds CBZ/PDF, they are new features, not parity.

### 7.2 Writer byte layout (`ZipStreamWriter`, `exportAsZipStreaming`)

Pre-step: `cleanupOldExportFiles()` (also at app start): delete every `*.cortex` and every `import_*` entry in the temp directory.

For each file: pre-scan to compute CRC-32 (zlib polynomial) and size, then write:
- Local file header: `50 4B 03 04`, version 45 (u16), flags 0, method 0, time 0, date 0, crc32 (u32), comp size `0xFFFFFFFF`, uncomp size `0xFFFFFFFF`, name length, extra length **20**, name bytes, extra: tag `0x0001`, size 16, uncompressed u64, compressed u64.
- File data copied in 256 KiB chunks.

Finish:
- Central directory header per entry: `50 4B 01 02`, version made by 45, version needed 45, flags 0, method 0, time 0, date 0, crc32, comp `0xFFFFFFFF`, uncomp `0xFFFFFFFF`, name length, extra length **28**, comment 0, disk 0, internal attrs 0, external attrs 0 (u32), local header offset `0xFFFFFFFF`, name, extra: tag `0x0001`, size 24, uncompressed u64, compressed u64, local header offset u64.
- ZIP64 EOCD record: `50 4B 06 06`, size 44 (u64), version made 45, needed 45, disk 0 (u32), cd disk 0 (u32), entries on disk (u64), total entries (u64), cd size (u64), cd offset (u64).
- ZIP64 EOCD locator: `50 4B 06 07`, disk 0 (u32), ZIP64 EOCD offset (u64), total disks 1 (u32).
- EOCD: `50 4B 05 06`, disk 0, cd disk 0, entries `0xFFFF`, total `0xFFFF`, cd size `0xFFFFFFFF`, cd offset `0xFFFFFFFF`, comment length 0.

Progress callback `(filesDone, filesTotal)` after each file. Errors: "Gallery folder not found (gid={gid})", "Failed to list the gallery folder", "The gallery has no files".

Windows: `ZipArchive` with `CompressionLevel.NoCompression` produces compatible archives (it may write data descriptors / non-ZIP64 for small files; both the Swift reader and importer handle normal ZIPs). Byte-identical output is not required, but entry names, stored method and ZIP64 support for > 4 GiB are.

### 7.3 Import (`importFromZip`)

1. Extract the whole archive (streaming, ZIP64, methods 0 and 8; skip names ending in `/`) into `<temp>/import_<UUID>/`. Fail if nothing was extracted.
2. Find `metadata.json` at the root, else in the first first-level subfolder that contains one.
3. Decode it; failure -> delete temp, fail.
4. Destination = `galleryDirectory(meta.gid)`; delete it if present (overwrite), copy the source folder there.
5. `downloads[meta.gid] = meta` (metadata as stored, gid from the file, not re-saved), `lastImportedGid = gid`. Delete temp. Return gid.
Any `.zip`/`.cbz` without `metadata.json` fails to import ("Import failed").

---

## 8. Browsing history (`HistoryManager`)

Files: `<AppData>\EhViewer\history.json` (E-H/ExH) and `history_nh.json` (nhentai). Each is a JSON array; writes happen on a background task with a snapshot after every change.

`HistoryEntry`:
| key | type |
|---|---|
| `gid` | int |
| `token` | string |
| `title` | string |
| `coverURL` | string (URL), optional |
| `category` | string (GalleryCategory raw value), optional |
| `rating` | double |
| `pageCount` | int |
| `lastReadPage` | int (0-based) |
| `viewedDate` | refdate seconds |

`NhHistoryEntry`: `{ "gallery": <NhGallery JSON as encoded by the app: id, media_id, title{english,japanese,pretty}, images?, num_pages, tags?, thumbnailPath?, tagIDs?>, "lastReadPage": int, "viewedDate": refdate }`. id = `gallery.id`.

Limits and rules:
- Max **500 entries per file**; trimmed to the newest 500 after each insert.
- `record(gallery, page = 0)` / `recordNhentai(gallery, page = 0)`: if present: `viewedDate = now`, `lastReadPage = max(old, page)`, refresh title+coverURL (E-H) or the whole gallery (nh), move to front; else insert at front.
- `updateLastPage(gid, page)` / `updateLastPageNh(id, page)`: only advances (`page > lastReadPage`), saves only on change. Called by the online readers on page change.
- `record*` is called when an online reader is opened (from detail, list preview, favorites, history preview, tag search) with the start page; nhentai detail also records page 0 when opening the detail's reader.
- `clearAll()` empties both and saves.
- Merged view: both lists combined, sorted by `viewedDate` desc. Item id `"eh_<gid>"` / `"nh_<id>"`.

History screen (tab "History", icon `clock.arrow.circlepath`, title "History", plain list on grouped background):
- Empty: icon `clock.arrow.circlepath`, **"No Browsing History"**, "Galleries you read will be recorded here".
- Toolbar (only when non-empty): destructive trash button -> alert **"Delete All History"**, message "Delete all browsing history. This action cannot be undone.", buttons "Delete" (destructive) / "Cancel".
- Row (card chrome, no separators, padding vertical 4): HStack spacing 12: cover 80x110 (corner 8; E-H cached thumbnail, nh cover with full-color corner mark) | VStack(spacing 4): title (callout semibold, 2 lines), spacer, E-H category badge (tinted category color) or orange "NH" badge, progress label: if `lastReadPage > 0` orange `bookmark.fill` `"{lastReadPage+1}/{pageCount}P"`, else if pageCount > 0 secondary `doc` `"{pageCount}P"`; relative time `"<relative> ago"` (caption2 secondary).
- Tap: push gallery detail (E-H ExHentai host / nhentai detail). Long press 0.4 s: thumbnail preview overlay (`GalleryPreviewOverlay` / `NhentaiPreviewOverlay`); tapping a page there opens the online reader at that page and records history.
- Navigation destinations: gallery detail, nh detail, category/tag/uploader searches.

## 9. Read marks (`ReadHistoryStore`)

Separate from history. A set of strings `"eh:<gid>"` / `"nh:<id>"` (ExH shares `eh:`), stored as a string array in key **`readHistory.v1`**, saved immediately on each insert.
- `markAsRead(site, gid)`: called when an E-H/nh detail screen or online reader opens.
- `isRead(site, gid)`: used by lists (and Gacha) to gray out titles when `grayOutReadGalleries` (default **true**) is on. Recording continues while gray-out is off.
- Settings: toggle "Gray out read works"; "Clear read history" alert: message "Deletes {count} read records and marks everything unread. This can't be undone.", buttons "Clear all" (destructive) / "Cancel".

## 10. Read progress summary

| Where | Storage | Scope |
|---|---|---|
| Local (library) reader | `localReaderBookmark_<gid>` int | per downloaded gallery, last page index |
| Online E-H / nh readers | `lastReadPage` in history entries | forward-only max page |
| Library download progress | `downloadedPages` | pages on disk |

---

## 11. Wishlist (`WishlistStore`, `WishlistView`)

File `<AppData>\EhViewer\wishlist.json`: array of `{ "id": "<UUID>", "title": string, "author": string?, "isbn": string?, "source": "isbn"|"manual"|"ocr", "addedDate": refdate }`, newest first.
- `add(title, author?, isbn?, source)`: trim title, ignore empty; skip if an item with the same ISBN (when given) or the exact same title exists; insert at index 0; save in background.
- `remove(at:)` by indices; save.

Screen (iOS tab "Wishlist", icon `bookmark.fill`; not present in the Mac tab bar): title "Wishlist".
- Empty: "Your wishlist is empty", icon `bookmark`, "Scan a barcode with + at the top right, or add one manually".
- Rows: title (headline), author (subheadline secondary, if non-empty), source badge (raw value upper-case, caption2, quaternary background, corner 4) and added date (caption tertiary). Tap -> copy title to clipboard and show a bottom capsule toast `"Copy '{title}'"` for 1.3 s. Swipe to delete.
- Toolbar "+" menu: "Scan barcode" (`barcode.viewfinder`) -> scanner sheet; "Add manually" (`plus`) -> alert "Add manually" with field "Title", buttons "Add" / "Cancel".

Scanner sheet (title "Scan", "Close"): camera permission -> states:
- requesting: "Preparing camera…"; denied: `video.slash`, "Camera access isn't allowed", "Allow it in Settings > Cort:EX > Camera".
- scanning: 300x210 camera preview (tap to focus), "Fit the barcode (ISBN) in the frame / tap to focus", "Doujinshi often have no ISBN → tap a recognized title below", then OCR candidates: header "Recognized text (tap a title to add it)", up to 10 unique recognized lines as bordered buttons (icon `barcode` if the line is an ISBN, else `textformat`); tapping an ISBN line fetches book info, a title line adds it as `ocr` and closes.
- Barcode detection or an OCR line that is an ISBN (digits only: 13 digits starting 978/979, or 10 digits) triggers lookup automatically.
- fetching: "Fetching book info…"; found: green check, title, author, "Add to wishlist" (adds as `isbn` source with author, closes), "Scan again"; failed: "No book info found", "Scan again".
- Manual ISBN field (scanning/failed): "Enter ISBN manually (978…)" + "Search" (enabled when >= 10 digits).
- Book info lookup (`BookInfoFetcher`): 1) `GET https://api.openbd.jp/v1/get?isbn=<isbn>` -> `[0].summary.title` (non-empty) and `.author`; 2) fallback `GET https://www.googleapis.com/books/v1/volumes?q=isbn:<isbn>` -> `items[0].volumeInfo.title`, `authors` joined with ", ".

Windows: camera via `MediaCapture` + a barcode library (ZXing.Net) and `Windows.Media.Ocr`; or ship only manual add + ISBN lookup.

## 12. Search history (`SearchHistoryStore`)

Key **`advancedSearchHistory.v1`**: JSON array (bytes) of `{ "id": UUID, "hostKey": "ehentai"|"exhentai"|"nhentai", "text": string, "categories": [string], "languages": [string], "savedAt": refdate }`, newest first.
- `record(hostKey, text, categories, languages)`: ignore if all empty; remove existing entries with identical host+text+categories+languages; insert at front; keep at most **20 per host** (older ones dropped); persist.
- `entries(forHostKey)`, `remove(entry)`, `clear(hostKey)`.
- `displayLabel`: parts `"\"{text}\""` (if text), `categories.Join("/")`, `languages.Join("/")`, joined with `" · "`; empty -> "(Empty)".
- UI: in the E-H advanced search and the nhentai search sheet, section "Recent searches" lists labels (body, 2 lines); tap applies the entry (text, categories, languages) ; footer button "Clear all history" (E-H) / "Clear history" (nh) with `trash`. nhentai records `text = query` with empty categories/languages.

## 13. Favorites backup ("PHOENIX MODE", `FavoritesBackup`)

Settings > Show Advanced Settings > section header "PHOENIX MODE" (orange `flame.fill`):
- "Create Backup" (`arrow.down.doc`) -> `export()`; then a share "Export" link and the file name in green caption.
- "Restore from Backup" (`arrow.up.doc`) -> JSON file picker -> `importBackup` -> green `"{n} entries restored"`.
- Caption: "Save E-H: {ehCount} / nhentai: {nhCount} index entries as JSON. Data is preserved locally even if banned."

File `<Documents>\CortEX\favorites_backup_<yyyy-MM-dd>.json`, pretty printed, sorted keys:
```json
{
  "count": 2,
  "entries": [ { "category": "Doujinshi", "coverURL": "https://...", "galleryURL": "https://exhentai.org/g/<gid>/<token>/", "gid": 1, "pageCount": 20, "rating": 4.5, "source": "ehentai", "title": "...", "token": "...", "uploader": "..." } ],
  "exportDate": "2026-11-30",
  "nhentaiEntries": [ { "id": 123, "mediaId": "456", "numPages": 30, "tags": ["tag name"], "titleEnglish": "...", "titleJapanese": "...", "titlePretty": "..." } ]
}
```
- Sources: E-H favorites cache (`FavoritesCache`) and nhentai favorites cache (`NhentaiFavoritesCache`). `nhentaiEntries` omitted when empty. Nothing to export -> no file (returns null). Sets key `phoenixBackupDone = true`.
- Import: decode (failure -> 0). E-H: append entries whose gid is not cached (as `Gallery` with category, coverURL, rating, pageCount, uploader, empty tags), save if any. nh: append missing ids as `NhGallery {id, media_id, title, images {pages: [], cover: null, thumbnail: null}, num_pages, tags: null}`. Returns total added. (Server favorites are not modified.)

## 14. For You (`ForYouRecommender`, `ForYouView`)

nhentai-only recommendations, 6 items.

### 14.1 Profile
1. Favorites = `NhentaiFavoritesCache.load()`; `favoriteIDs` = their ids.
2. Tag cache: key `nhTagInfoCache.v1`, dictionary `{ "<tagId>": [type, name] }`.
3. For each favorite: if it has `tags` -> for each tag: cache it, `add(type, name, 1)`. Else for each id in `tagIDs`: cached -> `add`, else collect as unresolved.
4. Resolve unresolved ids: chunks of 100, at most 300 ids per run: `GET https://nhentai.net/api/v2/tags/ids?ids=1,2,3` via `NhentaiWebBridge.fetch` -> array of `NhTag {id, type, name}`; stop at first error. Then add weight 1 for every favorite (without tags) whose ids were newly resolved. Save the cache.
5. `add(type, name, w)`: `n = name.ToLower()`; type `"tag"` -> `tagWeights[n] += w`; type `"language"` -> `languageWeights[n] += w` unless n is in ignored languages {`translated`, `rewrite`, `speechless`, `text cleaned`}; other types ignored.
6. Search history: first 30 entries of host `nhentai` (newest first), index i: `w = 3.0 / (1.0 + i * 0.15)`. Tokens parsed by regex `(-?)(tag|language|artist|group|parody|character|category):(?:"([^"]+)"|(\S+))` (case-insensitive); value lower-cased, trimmed, `$` stripped from both ends, and if it contains no space, `-` replaced by space. `tag` -> `tagWeights[v] += w`; `language` (not ignored) -> `languageWeights[v] += w`; `-tag` -> add to `excludedTags` (unique). Also every entry language (lower-cased, not ignored) -> `languageWeights += w`.
7. Remove excluded tags from `tagWeights`. If the AI filter (`excludeAIGenerated`) is on, remove `"ai generated"`.
- `preferredLanguage` = language with the max weight (null if none). `topTags(n)` = tags by weight desc.

### 14.2 Recommend(recentlyShown)
1. `NhBlacklist.refreshIfNeeded()`; build profile.
2. `pool = topTags(25)`; `seeds` = weighted random sample **without replacement** of 3 (weights = tag weight; items with weight <= 0 dropped; draw `r ∈ [0,total)`, subtract weights in pool order, pick first where r < 0).
3. Query builder `q(tags)`: `tag:<v>` per tag, `language:<lang>` if preferred, `-tag:<v>` for the first 3 excluded tags, and `-tag:"ai generated"` if the AI filter is on; values containing a space are wrapped in quotes; joined by spaces.
4. Queries:
   - seeds >= 2: `(q(seeds[0..1]), random of [popular-week, popular-month, popular], maxPage 3)`
   - seeds >= 1: `(q([seeds.last]), random of [popular-week, popular], maxPage 5)`
   - seeds >= 3: `(q([seeds[0]]), popular-month, maxPage 4)`
   - none: `(q([]) or "\"\"" if empty, popular-week, maxPage 3)`
5. For each query in order: `page = random 1..maxPage`; `NhentaiClient.search(query, page, sort).result`; if empty and page > 1 retry page 1. `fresh` = AI-filtered results minus favorites; `unseen` = fresh minus recentlyShown; bucket = shuffled(`unseen.Count >= 3 ? unseen : fresh`). Stop early after the 2nd query if total bucket items >= 12.
6. Round-robin over buckets by index, skipping duplicate ids, until 6 picks. Return `{galleries, seedTags: seeds, language}`.

### 14.3 View model and screen
- `recentHistory`: ids of the last 4 refreshes (drop oldest beyond 4); passed as `recentlyShown`.
- `loadIfNeeded` on first appear when empty. `refresh` runs in its own task (re-entrant calls await the running one). Errors: cancelled -> silent; other -> `"Couldn't load recommendations: {error}"`; empty result -> "Nothing matched this time. Pull down to try other tags."
- Screen (tab "For You", icon `sparkles`, large title "For You"): toolbar spinner while loading, else refresh button (`arrow.clockwise`, a11y "Refresh"); pull-to-refresh.
- Header when seeds or language exist: caption "Based on your favorites and searches" + horizontal chips (accent 14% capsule, caption medium): language capitalized with `globe`, each seed tag with `tag`.
- While loading and nhentai rate limit waiting: `hourglass` "Waiting for nhentai's request limit (about {n}s)…".
- Grid 3 columns (spacing 10, row 14): 6 placeholder tiles while loading with no items; empty -> `sparkles` "No recommendations yet" + error message or "Favorite some works or search by tag on nhentai, then pull down to refresh."; tiles: cover aspect 0.7, corner 10, full-color corner mark, bottom-right `"{num_pages}P"` capsule, title (english title, caption2, 2 lines). Tap -> nhentai detail. Error message shown under the grid when items exist.

## 15. Gacha (`GachaView`)

Note: `GachaView` exists but is **not reachable** in the current tab layout (no reference in `ContentView`). Port it only if the Windows app wants it (e.g. as an extra page).

Rules:
- Pool = E-H favorites from `FavoritesCache.load()` (loaded on appear). nhentai favorites are not used.
- "Spin Gacha" (single): winner = uniform random element. "10x Gacha": results = first `min(10, count)` of a shuffled copy (no duplicates).
- Setting `gachaSkipEffect` (default false) toggled by "Skip animation" checkbox: skip -> show result immediately (scale spring response 0.4 / damping 0.8; title fade 0.3 s after 0.2 s; buttons after 0.4 s).
- If no favorite cover is in the image memory/disk cache -> show result immediately the same way.
- Animation: UI fades out 0.3 s; then black full screen (tab bar/nav hidden); tiles fill the screen:
  - `tileSize 65`, `tileH 91`; `cols = ceil(w / 55.25) + 1`, `rows = ceil(h / 77.35) + 1`.
  - Image list = concatenated shuffled copies of the cached covers until `cols*rows`.
  - Each tile: size random 55..75 (frame `size x size*1.4`, corner 4, aspect fill); target = cell center + jitter ±8 px both axes; start = off-screen from a random edge (top/bottom/left/right) with extra 50..300 px; speed random 0.03..0.08; opacity 0, scale 0.3. Tiles shuffled.
  - Per frame (120 Hz, 30 Hz in Eco Mode): move `current += (target-current) * speed` until distance <= 2 (snap, arrived); opacity += 0.06 (max 1); scale += 0.04 (max 1). Light haptic every 15 frames. Stop the frame loop when all arrived.
  - After 3.0 s: black overlay fades to 1 in 0.5 s; after 0.6 s more: remove tiles, show result (scale spring; title fade 0.3 s after 0.3 s; buttons after 0.5 s).
- Idle screen: card 280x260 (material, corner 16) with `questionmark.square.dashed` (80 pt) and "？？？"; button "Spin Gacha" (`dice.fill`, purple->pink gradient, max width 280, corner 16); button "10x Gacha" (`sparkles`, orange->yellow); caption `"{count} favorites to draw from"`; checkbox "Skip animation" (`checkmark.square.fill` purple / `square`). Empty pool: `dice.fill` 60 pt + "Add some favorites first,\nthen try again". Navigation title "Gacha" (hidden in full screen).
- Single result: cover 200x280 corner 12 with purple shadow; title (subheadline medium, 3 lines, gray if read & gray-out on, else white); 5 stars when rating > 0 (full / half / empty by `rating - i`, orange 12 pt); `"{pageCount} pages"`; buttons "Read / Details" (`book.fill`, blue, pushes gallery detail), "Again" (`arrow.clockwise`, white 15%), "Back to top" (`house`, gray).
- 10x result: scrollable "10x Gacha Results" (title2 bold white, top 60); if favorites < 10 orange `"Not enough works, showing {n}"`; 2-column grid of covers (height 200, corner 8, purple shadow) + title (caption2, 2 lines, white), each pushes detail; "Again (10x)" (orange->yellow) and "Back to top".
- Left edge 30 px drag on results: drag > 60 px or predicted > 150 px -> back to top (else spring back). "Back to top" resets to idle.

## 16. Widgets / Live Activity and Windows equivalents

The widget extension contains only the **download Live Activity** (no home-screen widgets). Attributes: `galleryTitle`, `totalPages`, `gid`; state: `currentPage`, `progress` (0..1), `isComplete`, `isFailed`.
- Lock screen: icon (`checkmark.circle.fill` green when complete, else `arrow.down.circle.fill` blue), title (1 line), progress bar, `"{currentPage}/{totalPages} pages"` and right-aligned "Done" (green) / "Failed" (red) / `"{pct}%"`.
- Dynamic Island: compact leading icon, compact trailing `"{current}/{total}"`; expanded: icon, `"{current}/{total}"`, title, bar + Done/Failed/pct.
- Lifecycle: start on every download start/resume (`initialPage` = pages already present); update on progress, throttled to 1/s; end on finish (success flag, dismiss after 5 s) or delete/cancel/abort (failed). Stale activities are ended at app start.

Windows mapping:
| iOS | Windows |
|---|---|
| Live Activity per download | Taskbar progress (`ITaskbarList3.SetProgressValue` on the main window: aggregate `sum(current)/sum(total)` of active downloads; `TBPF_PAUSED` (yellow) during Cooling/Retrying, `TBPF_ERROR` on rate-limit halt) plus optionally an updatable toast with a progress bar (`AppNotificationProgressData`, tag = gid) throttled to 1/s |
| Completion local notification | Toast "Download complete" / "{title} has been saved" |
| Background URLSession / BGProcessingTask / beginBackgroundTask | Not needed; downloads run in-process while the app is open; auto-resume at next start |
| Foreground resume restart | Not needed |
| `isIdleTimerDisabled` | `SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED)` while downloads run |
| Security-scoped bookmarks | Plain paths (+ `FutureAccessList` when packaged) |
| Share sheet (ActivityView) | `FileSavePicker` or `DataTransferManager` share |
| fileImporter | `FileOpenPicker` (.cortex/.zip) / `FolderPicker` |
| Haptics | none |
| Badge on Library tab | `InfoBadge` on the NavigationView item |
| Camera barcode/OCR | `MediaCapture` + ZXing.Net + `Windows.Media.Ocr` (optional) |

## 17. Settings keys used by this area

| Key | Type | Default | Used by |
|---|---|---|---|
| `autoSaveOnRead` | bool | false | auto-save while reading (3.12) |
| `safetyMode` | bool | true (absent = true) | delays, cooldown, disables pincer |
| `ecoMode` | bool | false | disables pincer, forces Safety on, 30 Hz gacha |
| `downloadsCompletedSortOrderRaw` | string | `dateAdded` | Saved section sort |
| `libraryListLayout` | string | `list` | list/grid |
| `com.kanayayuutou.cortex.externalSortOrder` | string | `dateAdded` | External sort |
| `com.kanayayuutou.cortex.externalFolders` | data (JSON) | none | external folders |
| `com.kanayayuutou.cortex.hiddenExternalGids` | int[] | [] | hidden external items |
| `com.kanayayuutou.cortex.externalFolderPathsOverride` | string[] | none | plain-path scan override |
| `com.kanayayuutou.cortex.dlSaveDestination` | data (bookmark) | none | custom download folder (Mac) |
| `com.kanayayuutou.cortex.dlSaveDestinationPathOverride` | string | none | custom download folder as path |
| `com.kanayayuutou.cortex.abortAllOnLaunch` | bool | false | one-shot: delete all incomplete at start |
| `com.kanayayuutou.cortex.autoSaveOnlyMigrated` | bool | false | one-time migration flag |
| `localReaderBookmark_<gid>` | int | 0 | local reader resume |
| `readHistory.v1` | string[] | [] | read marks |
| `grayOutReadGalleries` | bool | true | gray-out read titles |
| `advancedSearchHistory.v1` | data (JSON) | [] | search history |
| `nhTagInfoCache.v1` | dict<string,[string,string]> | {} | For You tag id cache |
| `gachaSkipEffect` | bool | false | Gacha |
| `phoenixBackupDone` | bool | false | backup made at least once |
| `excludeAIGenerated` | bool | false | AI filter used by For You |
| `readerDirection`, `readingOrder`, `animPlaybackMode`, `downloadQualityMode`, `imageEnhanceFilter`, `hdrEnhancement`, `aiImageProcessing`, `denoiseEnabled`, `noFilterMode`, `boomerangMode`, `personEnhancement`, `webpPerfWarningSuppressed` | various | see reader spec | local reader |
| `zoomTransitionDisabled`, `tapDiagEnabled` | bool | false | iOS diagnostics only (skip) |

## 18. Related settings UI (Settings screen, this area only)

- "Cache Management": row "Saved galleries" `"{n} items"`; "Delete all downloads" (destructive) -> alert "Delete download data", "Delete all downloaded galleries and metadata?", "Delete all" (destructive, `deleteDownload` for every gid) / "Cancel".
- "Reset Animated Gallery Mode Choices" alert: "All saved horizontal/vertical choices for galleries containing animated WebP will be deleted. The dialog will appear again the next time you open the reader." -> `resetAllReaderModeOverrides()`.
- "Download folder (Mac)": current path (monospaced caption, 2 lines) or "Default (~/Documents/EhViewer/downloads)"; stale: orange "NAS not connected, using the default"; "Change..." (`folder.badge.gearshape`); "Reset to default" (destructive); caption "Only new downloads go to the new path. Existing downloads stay where they are (not moved). Restart the app to apply." Display placeholders while resolving: "(Resolving NAS...)", "(NAS not connected)", "(Bookmark could not be resolved)".
- Safety Mode toggle and its confirmation are in the settings spec; this area only reads the flag.

## 19. Behaviour notes / known quirks (decide per item: keep or fix)

1. Final metadata save after a cancelled transfer resets `isCancelled` (3.4 Finish). Fix on Windows.
2. Incomplete-row resume and "Resume All" use the E-H path even for nhentai rows in one place (3.8). Fix: route by `isNhentai`.
3. nhentai downloads never enter `Active` phase (3.5). Fix: set Active after enqueue.
4. Horizontal local reader does not write `localReaderBookmark_<gid>` (5). Fix: write in both modes.
5. `activeDownloadCount` counts all incomplete metas, so the badge shows cancelled/auto-saved partials too. Keep (badge semantics) or switch to running count; document the choice.
6. Export progress counts files, labelled "pages".
7. External subfolder galleries are listed but not readable (6.2). Fix by resolving pages from the folder.
8. GachaView is unreachable on iOS (15).
9. ExH->E-H fallback marks `usedHost` but later requests still use the original host's Referer.
10. `downloadDate` is reset at each finish, which reorders "Date added" sorting after a resume/reload.
