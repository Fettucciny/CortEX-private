# Porting spec: E-Hentai / ExHentai (CortEX iOS → C# WinUI 3)

Source of truth: `EhViewer/` Swift sources (state as of 2026-11-30). This document is meant to be sufficient to re-implement the E-Hentai/ExHentai part **without reading the Swift**. Regexes are copied verbatim (Swift raw strings `#"…"#` shown without the `#` delimiters). All regexes are compiled with **dot-matches-newline** (`NSRegularExpression.dotMatchesLineSeparators` → .NET `RegexOptions.Singleline`), case-sensitive, and cached per pattern.

Out of scope here (covered by other specs, only the EH-facing contract is listed): reader UI/page pipeline (`GalleryReaderView`, `ReaderViewModel*`), download manager, nhentai, history, wallpaper, CORTEX PROTOCOL internals.

---

## 1. Hosts, constants, enums

### 1.1 GalleryHost
| case | rawValue | baseURL |
|---|---|---|
| `ehentai` | `e-hentai.org` | `https://e-hentai.org` |
| `exhentai` | `exhentai.org` | `https://exhentai.org` |

**Host selection rule (UI):** `isLoggedIn ? exhentai : ehentai`, where `isLoggedIn` = `ipb_member_id` AND `ipb_pass_hash` are both stored (igneous NOT required). Exceptions:
- `FavoritesViewModel.host` is hard-coded `exhentai`.
- All cover/thumbnail fetches from list cards / prefetch use `host: .exhentai` (cookie set incl. igneous + `yay`), regardless of login.
- Settings' "character search" screen uses `igneous != nil ? exhentai : ehentai`.
- Image-page HTML: host derived from the page URL: `pageURL.host contains "exhentai"` → exhentai else ehentai.

### 1.2 GalleryCategory
| case | rawValue (display + parse) | catBit (`f_cats`) | color (hex) |
|---|---|---|---|
| doujinshi | `Doujinshi` | 2 | `FC4C4C` |
| manga | `Manga` | 4 | `F09F17` |
| artistCG | `Artist CG` | 8 | `D1A918` |
| gameCG | `Game CG` | 16 | `59A95E` |
| western | `Western` | 512 | `8DB31E` |
| nonH | `Non-H` | 256 | `A5B6C7` |
| imageSet | `Image Set` | 32 | `4B70C2` |
| cosplay | `Cosplay` | 64 | `9E6FC2` |
| asianPorn | `Asian Porn` | 128 | `E396C2` |
| misc | `Misc` | 1 | `777777` |

Enumeration order (`allCases`) is exactly the table order (matters for category extraction, §4.2).
`excludeAllExcept(cats) = 1023 - OR(cat.catBit)` (E-H `f_cats` is an *exclusion* bitmask).

### 1.3 User-Agent (all EhClient requests)
```
Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1
```
Other UAs in this area:
- Web-login WebView (non-Catalyst): `Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1`
- Download manager image GETs: same iOS 18 UA + `Referer: https://exhentai.org/` or `https://e-hentai.org/`.
- `api.e-hentai.org/api.php` gdata call: **no UA, no cookies set** (uses `URLSession.shared`).
- igneous refresh session: the iOS 17 UA.

Recommendation: keep the exact same UA strings on Windows for server-behaviour parity.

---

## 2. Data models

### 2.1 `Gallery` (Codable, Hashable, id = gid)
| field | type | notes |
|---|---|---|
| gid | Int | immutable |
| token | String | immutable, hex |
| title | String | HTML-entity-decoded |
| category | GalleryCategory? | encoded as rawValue string |
| coverURL | URL? | encoded as absolute string |
| rating | Double | 0…5 |
| pageCount | Int | 0 = unknown |
| postedDate | String | `yyyy-MM-dd HH:mm` as shown by site, may be "" |
| uploader | String? | |
| tags | [String] | `namespace:tag` strings (list page `title=` attr or gdata API) |

`galleryURL(host) = "{baseURL}/g/{gid}/{token}/"` (trailing slash).

JSON (Swift `JSONEncoder` defaults, used in `favorites_cache.json` and list caches): keys exactly the field names above; `nil` optionals **omitted**; URL → string. Example shape: `{"gid":1,"token":"abc","title":"…","category":"Manga","coverURL":"https://…","rating":4.5,"pageCount":20,"postedDate":"2024-01-01 12:00","tags":["female:x"]}`. Keep this shape for import/migration compatibility.

### 2.2 `GalleryDetail`
| field | type |
|---|---|
| gallery | Gallery (updated copy) |
| jpnTitle | String? |
| language | String? |
| fileSize | String? (e.g. "35.2 MiB") |
| favoritedCount | Int? |
| isFavorited | Bool |
| previewURLs | [URL] (always `[]`) |
| thumbnailPageURLs | [URL] (`/s/` links from first gdt block; unused by UI) |
| normalizedTags | [String: [String]] namespace → tag names |
| comments | [GalleryComment] |

### 2.3 `GalleryComment`
`author: String`, `date: String` (e.g. "01 January 2024, 12:34"), `score: String?` (e.g. "+12", "-3"), `content: String`.

### 2.4 `PageNumber`
`current: Int`, `maximum: Int`, `nextURL: String?`; `hasNext = nextURL != nil || current < maximum`.

### 2.5 `ThumbnailInfo` (id = index)
`index: Int`, `spriteURL: URL`, `offsetX: CGFloat` (negative px, e.g. -200), `width`, `height` (px). `width == 0 && height == 0` means "individual image, not a sprite" (large-thumb mode). Placeholders use `spriteURL = about:blank`, all zero. Offline placeholders use `local://{i}` with 200×300.

### 2.6 Navigation value types
| type | fields | `query` | `displayTitle` |
|---|---|---|---|
| `TagSearch` | namespace, tag | `{namespace}:"{tag}$"` | `{namespace}:{tag}` |
| `UploaderSearch` | uploader | `uploader:{uploader}` | `{uploader}` |
| `CategoryFilter` | category | `language:japanese` | `{category.rawValue} (Japanese)` |

All three push `TagSearchResultView(searchQuery: query, host: currentHost, title: displayTitle)`.

### 2.7 `EhError` (user-visible messages verbatim)
| case | errorDescription |
|---|---|
| invalidURL | `Invalid URL` |
| notLoggedIn | `Login required (ExHentai needs the igneous cookie)` |
| banned(remaining) | `Access restricted ({remaining} remaining)` or `Access restricted` |
| parseFailed | `Failed to parse the page` |
| galleryRemoved | `This gallery has been removed` |

### 2.8 `FavoritesSort`
| case | rawValue (menu label) |
|---|---|
| dateDesc | `Date added (newest)` |
| dateAsc | `Date added (oldest)` |
| title | `Title` |

---

## 3. HTTP layer (`EhClient`)

### 3.1 Sessions
| session | config | Windows equivalent |
|---|---|---|
| main `session` | cookies never accepted/sent automatically (`httpCookieAcceptPolicy=.never`, `httpShouldSetCookies=false`, no storage), timeout 30 s, no URL cache, `reloadIgnoringLocalCacheData`; redirects followed (default) | `HttpClient(new SocketsHttpHandler{UseCookies=false, AllowAutoRedirect=true})`, Timeout 30 s |
| `thumbSession` | same cookie settings, timeout **10 s**, `httpMaximumConnectionsPerHost` = **6** if Safety Mode on else **20** (read once at init), cache policy `returnCacheDataElseLoad` | separate HttpClient, `MaxConnectionsPerServer` 6/20, Timeout 10 s |
| `URLSession.shared` | only for gdata API | any client, no cookies |
| refresh session | ephemeral, **accepts and sends cookies** | HttpClient with its own `CookieContainer` |

Cookies are always added manually as one `Cookie:` header.

### 3.2 Cookie header (`buildCookieHeader(host, forImageFetch=false)`)
Parts in this exact order, joined by `"; "`:
1. `ipb_member_id={v}` if stored
2. `ipb_pass_hash={v}` if stored
3. if host == exhentai: `igneous={v}` if stored and non-empty, then always `yay=lousy`
4. always `nw=1` (skip content-warning interstitial)
5. if NOT forImageFetch: `uh=1280` then `iir=3`

Reason for `forImageFetch`: with `uh/iir` present E-H serves resampled images and flattens animated WebP to 1 static frame. Image-page HTML fetch (`fetchImageURL`) and image bytes (`fetchImageData`) use `forImageFetch=true`; everything else (lists, detail, thumbs/sprites via `fetchThumbData`, favorites POST, mirror fetch) uses `false`. This is the only "original image" handling — the site's "Download original" (`fullimg`) link, `showkey`, and `api.php showpage` are **not used**.

### 3.3 Request catalogue
All GETs send `User-Agent` + `Cookie` unless noted.

| # | function | method + URL | extra | parse |
|---|---|---|---|---|
| 1 | fetchGalleryList | GET `{base}/` + `?` + query items joined `&` (omitted if none) | items in order: `f_search={enc(query)}` (if non-empty), `f_cats={int}` (if set), `f_sr=on` & `f_srdd={2..5}` (if minRating in 2…5) | list (§4.1) + pageNumber (§4.6); exhentai fallback (§3.5) |
| 2 | fetchByURL | GET `{nextURL}` exactly as parsed from page | — | same as 1, same fallback |
| 3 | fetchFavorites | GET `{base}/favorites.php?favcat=all` (category <0) or `?favcat={n}`; `&page={p}` if p>0 | no fallback | list + pageNumber |
| 4 | fetchGalleryDetail | GET `{base}/g/{gid}/{token}/?hc=1` (`hc=1` = show all comments) | — | §4.3 |
| 5 | fetchImagePageURLs | GET `{base}/g/{gid}/{token}/` (+`?p={page}` if page>0; 0-based) | — | §4.4 |
| 6 | fetchThumbnailInfos | same URL as 5 | — | §4.5 |
| 7 | fetchImageURL | GET `{imagePageURL}` with cookie `forImageFetch=true`, **no ban/sad-panda logic**: status ≠ 200 → parseFailed; empty/undecodable UTF-8 → parseFailed | — | full image URL (§4.7); none → parseFailed |
| 8 | fetchImageURLWithMirror | GET page via `fetchHTMLViaBGOrFallback`; if `nl` token found: GET `{pageURL}{pageURL has query ? "&" : "?"}nl={token}`, parse image URL; else/if fails parse the first HTML | — | §4.7, §4.8 |
| 9 | fetchImageData | GET `{imageURL}` cookie `forImageFetch=true`; optional progress callback (throttled: report only when fraction ≥1.0 or advanced ≥0.02) | — | status ≠ 200 → parseFailed; empty → parseFailed |
| 10 | fetchThumbData (thumbSession) | GET `{url}` normal cookie | ban detection (§3.6) | raw bytes |
| 11 | addFavorite | POST `{base}/gallerypopups.php?gid={gid}&t={token}&act=addfav` | `Content-Type: application/x-www-form-urlencoded`; body `favcat={category}&favnote=&apply=Add+to+Favorites&update=1` (category default **0**, never changed by UI) | response ignored (status logged only) |
| 12 | removeFavorite | POST same URL | body `favcat=favdel&favnote=&apply=Apply+Changes&update=1` | ignored |
| 13 | fetchGalleryTags | POST `https://api.e-hentai.org/api.php`, `Content-Type: application/json` | body `{"method":"gdata","gidlist":[[gid,"token"],…],"namespace":1}`; ≤25 per request; gids de-duplicated; sleep **500 ms** after each chunk | §3.8 |
| 14 | getHomePage | GET `{base}/home.php` | no error handling; returns text or null | used only for quota logging by downloads |
| 15 | fetchBanRemaining | GET `{base}/` timeout 5 s | — | ban remaining text |

`f_search` encoding: Swift `addingPercentEncoding(.urlQueryAllowed)`. Allowed (unencoded) set = ASCII alphanumerics + `!$&'()*+,-./:;=?@_~`. Everything else is UTF-8 percent-encoded (space → `%20`, `"` → `%22`, CJK → `%E5…`). Note `&`, `+`, `$` stay raw (an `&` in user text breaks the query — replicate or fix deliberately). Implement a custom encoder in C# (do NOT use `Uri.EscapeDataString`, which encodes `$:'()` etc.).

The `page` parameter of `fetchGalleryList` is unused for URL building; list pagination is purely cursor-based (`nextURL`).

### 3.4 `fetchHTML` (core HTML GET) and igneous auto-refresh
`fetchHTML(url, host)`:
1. `fetchHTMLOnce`. If it throws `notLoggedIn` **and** host == exhentai → run igneous refresh (single-flight, §3.4.1). If refresh fails → throw `notLoggedIn`; if OK → `fetchHTMLOnce` once more (no further refresh).

`fetchHTMLOnce(url, host)` checks in this exact order:
1. Invalid URL → `invalidURL`.
2. Send GET (UA + cookie).
3. exhentai only: `Content-Type` starts with `image/` → `notLoggedIn` (sad panda image). Status 302 or 403 → `notLoggedIn`.
4. Status 503 or 429 → `banned(remaining)`; remaining = `extractBanRemaining(body)` or, if nil, `fetchBanRemaining(host)` (errors swallowed → nil).
5. Decode body: UTF-8, else Shift-JIS, else ASCII; all fail → `parseFailed`.
6. exhentai only: body trimmed (whitespace+newlines) empty → `notLoggedIn` (sad panda / stale igneous returns 200 + 0 bytes).
7. Body contains `The ban expires in` or `temporarily banned` → `banned(extractBanRemaining)`.
8. Body contains `This gallery has been removed` or `Gallery not found` → `galleryRemoved`.
9. Status not 2xx → `parseFailed`.
10. Return HTML.

#### 3.4.1 igneous refresh (`IgneousRefresher`, single flight)
- If last success < **30 s** ago → return true immediately.
- If a refresh is in flight → await it.
- Else run `performIgneousRefresh`:
  1. Need stored non-empty `ipb_member_id` and `ipb_pass_hash`, else false.
  2. New cookie-accepting ephemeral session; seed cookies `ipb_member_id` and `ipb_pass_hash` (path `/`, secure) for domains `.e-hentai.org` and `.exhentai.org`.
  3. GET `https://e-hentai.org/` then GET `https://exhentai.org/` (UA only; errors ignored).
  4. Read cookie `igneous` for `https://exhentai.org/`; must be non-empty and `!= "mystery"` (placeholder). Save to credential store key `igneous` → true. Else false.

### 3.5 Search fallback exhentai → e-hentai (`fetchListWithExhentaiFallback`, used by #1 and #2)
- host ≠ exhentai: plain `fetchHTML` + parse.
- host == exhentai: try `fetchHTML(.exhentai)`; if galleries non-empty return them. If 0 galleries OR any error other than cancellation → replace `exhentai.org` with `e-hentai.org` in the URL string (plain substring replace) and `fetchHTML(.ehentai)`; return its parse (errors propagate). Cancellation (task cancel / URL cancelled) is rethrown, never falls back.

### 3.6 Ban detection in `fetchThumbData`
- Status not in 200…299: take first 2000 bytes as UTF-8; contains `The ban expires in` or `temporarily banned` → `banned(remaining)`; else `parseFailed`.
- Status 2xx but `Content-Type` (lowercased) starts with `text/html`: same text check → `banned`; else `parseFailed`.
- Empty body → `parseFailed`.

### 3.7 `extractBanRemaining(body)`
Regex `The ban expires in (.+?)(?:\.|<|$)` (first match, whole match taken), then remove `The ban expires in `, all `.`, all `<`, trim → e.g. `2 minutes and 23 seconds`; empty → nil.

### 3.8 gdata API response
`{"gmetadata":[{gid, tags:[…], …} | {error:…}]}`. Skip entries with `error`; gid may be number; tags = string array. Result map `gid → [String]` (tags are `namespace:tag`, because `namespace:1`). Failed chunk → skipped silently. Used only by the "character census" in Settings to back-fill `FavoritesCache` tags (sets UD `cortex_eh_tags_fetched=true`).

### 3.9 `fetchHTMLViaBGOrFallback` (used by mirror fetch & downloads)
Loop: if app is backgrounded (iOS) → try background-session fetch; on failure wait for foreground up to 300 s per cycle, max 5 cycles. Foreground: `fetchHTML`; `banned`, `galleryRemoved`, `invalidURL` rethrown immediately; other errors retried up to **3** times with backoff `500 ms × 2^n` (500, 1000, 2000). After exhausting → throw last error.
Windows: no background suspension; implement only the foreground retry loop.

### 3.10 Rate limiting / concurrency summary
| where | rule |
|---|---|
| Safety Mode (UD `safetyMode`, default **true**) | `SafetyMode.delay(ns)` sleeps only when ON; ECO mode forces it ON |
| thumbSession | 6 (ON) / 20 (OFF) connections per host |
| Cover loading (`CachedImageView`) | when Safety ON, acquire a 20-slot async semaphore before network |
| gdata | 25 gids/request, 500 ms between requests |
| favorites full refresh | `SafetyMode.delay(2 s)` before each next page |
| detail thumbnails | page 0 immediately; pages 1…min(5,total)-1 queued 150 ms apart; rest on demand |
| sprite preload | max 6 parallel (2 if any download active) |
| favorites cover prefetch | batches of 6 (ON) / 15 (OFF); launch prefetch limited to first 20 (ON) / 50 (OFF) cached favorites |
| reader (FYI) | `requestDelay = 2 s` via SafetyMode for pages not within ±2 of current |
| downloads (FYI) | retries with `fetchImageURLWithMirror` after first failure / SSL error (-1200); backoff `attempt×3 s` |

### 3.11 Download-side EH error signals (FYI, implemented in download manager)
- HTTP **509** on image → halt the whole gallery (not retriable).
- Image URL path ends with `/509.gif` or `/509s.gif`, or file < 5 KB with GIF magic `GIF8` → 509 bandwidth warning image → delete + retriable.
- Image request returns `text/html` with status 200/302 → quota redirect → halt; other statuses with HTML → retriable via mirror.
- File < 500 B containing `temporarily banned` or `ban expires` → ban.
- `home.php` snippet keywords logged: `IP-based limits`, `restriction in effect`, `Image Limits`, `Image Restrictions`, `Hath Perks`.

---

## 4. HTML parsing (`HTMLParser`)

Helper semantics: `firstMatch(s, p)` → array of groups (index 0 = whole match; unmatched group → ""). `matchAll(s, p)` → list of **whole-match strings** (callers re-run `firstMatch` on each to get groups).

### 4.1 Gallery list (`parseGalleryList`)
1. Rows: `matchAll(html, <tr[^>]*>[\s\S]*?</tr>)`; each row → `parseGalleryRow`; rows without a gallery link are skipped.
2. If zero galleries: thumbnail-mode blocks `matchAll(html, <div class="gl1t"[\s\S]*?(?=<div class="gl1t"|$))` → `parseGalleryThumb`.

`parseGalleryRow(row)`:
| field | rule |
|---|---|
| gid, token | `href="https?://[^/]+/g/(\d+)/([a-f0-9]+)/` groups 1,2 (required) |
| title | `class="glink"[^>]*>([^<]+)<` group 1 trimmed; fallback same pattern untrimmed; else `"Unknown"`; then `decodeHTMLEntities` |
| coverURL | §4.9 `extractCoverURL` |
| category | §4.9 `extractCategory` |
| rating | §4.9 `extractRating` |
| pageCount | `(\d+)\s*page` group 1, else 0 |
| postedDate | `(\d{4}-\d{2}-\d{2}\s*\d{2}:\d{2})` group 1, else "" |
| uploader | `href="[^"]*uploader[^"]*"[^>]*>([^<]+)<` group 1 (not entity-decoded), else nil |
| tags | `matchAll(title="([^"]+)"[^>]*class="gt[l]?")` concatenated with `matchAll(class="gt[l]?"[^>]*title="([^"]+)")`; for each match take `title="([^"]+)"` group 1 (duplicates possible, not decoded) |

`parseGalleryThumb(block)`: gid/token same regex (required); title `class="glink"…` trimmed else "Unknown" (decoded); cover; category; rating 0, pageCount 0, postedDate "", uploader nil, tags [].

### 4.2 Category / rating / cover helpers (§4.9 detail)
See 4.9.

### 4.3 Gallery detail (`parseGalleryDetail(html, gallery)`)
| field | regex / rule | fallback |
|---|---|---|
| enTitle | `<h1 id="gn">([^<]+)</h1>` decoded | gallery.title |
| jpnTitle | `<h1 id="gj">([^<]+)</h1>` decoded | nil |
| coverURL | `id="gd1"[\s\S]*?url\(([^)]+)\)` → URL | gallery.coverURL |
| category | `<div id="gdc"[\s\S]*?>[\s\S]*?<[^>]+>([^<]+)<` trimmed → `GalleryCategory(rawValue:)` | gallery.category |
| uploader | `<div id="gdn"[\s\S]*?<a[^>]*>([^<]+)</a>` decoded | gallery.uploader |
| language | infoValue("Language") → first whitespace-separated non-empty token (drops "TR"/"RW" flags) | nil |
| fileSize | infoValue("File Size") | nil |
| pageCount | infoValue("Length") → first `(\d+)` | gallery.pageCount |
| favoritedCount | infoValue("Favorited") → first `(\d+)` ("Never"/"Once" → nil) | nil |
| rating | `id="rating_label"[^>]*>([^<]+)<`, remove `Average: `, trim, parse Double | gallery.rating |
| postedDate | infoValue("Posted") | gallery.postedDate |
| isFavorited | `id="favoritelink"[^>]*>([^<]+)<` present → `!text.contains("Add to Favorites")`; absent → false | |
| tags | see below | |
| thumbnailPageURLs | for each `matchAll(<div id="gdt"[\s\S]*?</div>\s*</div>)` block: `matchAll(<a href="([^"]+))` → `href="([^"]+)"` group 1 → URL | |
| comments | §4.3.1 | |

`infoValue(label)`: pattern `class="gdt1"[^>]*>{label}:?</td>\s*<td[^>]*class="gdt2"[^>]*>([\s\S]*?)</td>` (label inserted literally), then strip tags (`<[^>]+>` → ""), decode entities, trim.

Tags: `matchAll(id="td_([^:]+):([^"]+)"[^>]*class="gt[^"]*"[^>]*>[\s\S]*?</div>)`; per block: ns = `id="td_([^:]+):([^"]+)"` group 1; tag name = `<a[^>]*>([^<]+)</a>` group 1, else group 2 with `_`→space and `+`→space. Append to `normalizedTags[ns]` (insertion order kept per ns). Tags without a namespace colon are ignored. Not entity-decoded.

Updated gallery copy: title, category, coverURL, rating, pageCount, postedDate, uploader replaced as above; gid/token/tags unchanged.

#### 4.3.1 Comments (`parseComments`)
1. `id="cdiv"[^>]*>([\s\S]*)` group 1 (greedy to end of document); none → [].
2. Blocks: `matchAll(cdiv, <div class="c1"[\s\S]*?(?=<div class="c1"|<div class="c7"|$))`.
3. Per block:
   - c3: `<div class="c3">([\s\S]*?)</div>` group 1 (required) → strip tags. If contains ` by:` → author = text after ` by:` trimmed; in the part before, if contains `Posted on ` → date = text after it, trimmed.
   - score: `<div class="c5[^"]*"[^>]*>[\s\S]*?<span[^>]*>([^<]+)</span>` group 1, else nil.
   - content: `<div class="c6"[^>]*>([\s\S]*?)</div>` group 1 → replace `<br[^>]*>` with `\n` → strip tags → trim → decode entities. (Lazy `</div>` = nested divs truncate content; replicate.)
   - Skip if author or content empty.

### 4.4 Image page URLs (`parseImagePageURLs`)
- gdt block: `id="gdt"[\s\S]*?>([\s\S]*?)(?:<div class="c"|<table class="ptt")` group 1; if no match use the whole HTML.
- `matchAll(block, href="(https?://[^"]+/s/[^"]+)")` → `href="([^"]+)"` group 1 → URL. Typical: `https://e-hentai.org/s/{pageToken}/{gid}-{n}`.
- Assumed **20 per gallery page** everywhere (`urlsPerPage = 20`, `thumbsPerPage = 20`); index = page×20 + i.

### 4.5 Thumbnails / sprites (`parseThumbnailInfos`)
- gdt block: `id="gdt"[\s\S]*?>([\s\S]*?)(?:</div>\s*<div class="|</div>\s*<table)` group 1; no match → [].
- Entries `matchAll(block, <a[^>]*>[\s\S]*?</a>)`, enumerate with index i:
  - sprite: `url\(([^)]+)\)\s+(-?\d+)px` → spriteURL = group 1, offsetX = Int(group 2) (e.g. `-200`). Skip entry if missing.
  - width: `width:\s*(\d+)px` else 200; height: `height:\s*(\d+)px` else 200.
  - Markup example: `<a href="…/s/xxx/123-1"><div title="Page 1: …" style="width:200px;height:200px;background:transparent url(SPRITE) -0px 0 no-repeat"></div></a>`.
- If none found (large-thumb "gdtl" mode): `matchAll(block, <a[^>]*>[\s\S]*?<img[^>]*src="([^"]+)"[\s\S]*?</a>)` → `src="([^"]+)"` → ThumbnailInfo(index i, url, 0, 0, 0).
- Indices are page-local; callers re-index to `page*20 + i`.

**Sprite crop** (detail grid & preview cells): x = |offsetX|; clampedX = min(x, spriteW−1); clampedW = min(width, spriteW − clampedX); clampedH = min(height, spriteH); crop rect (clampedX, **top** 0, clampedW, clampedH) (the iOS CIImage path flips y: `y = extent.height − clampedH`, i.e. still the top strip). Then scale down so max(w,h) ≤ **360 px** (never upscale). Note: width==0 entries (individual images) produce an empty crop in the Swift code (no image shown) — on Windows, use the whole image when width==0.

### 4.6 Pagination (`parsePageNumber`)
- current: `<td class="ptds"[^>]*><a[^>]*>(\d+)</a>` else `<td class="ptds"[^>]*>(\d+)</td>` else 0.
- maximum: join all `matchAll(class="ptt"[\s\S]*?</table>)` blocks; collect every `>(\d+)</a>` → Int; max, else `current`.
- nextURL: `id="unext"[^>]*href="([^"]+)"` else `id="next"[^>]*href="([^"]+)"`, entity-decoded (so `&amp;` → `&`); else nil. (On list/favorites pages the disabled "Next" is a `<span id="unext">` without href → nil.)

### 4.7 Full image URL (`parseFullImageURL`)
`id="img"[^>]*src="([^"]+)"` else `<img[^>]*id="img"[^>]*src="([^"]+)"`; not entity-decoded.

### 4.8 nl token (`parseNLToken`)
`nl\(['\"]([^'\"]+)['\"]\)` (i.e. matches `nl('123-456')` or `nl("…")`) group 1. Mirror request appends `nl={token}` (see §3.3 #8).

### 4.9 Helpers
- `extractCoverURL`: first of `<img[^>]*data-src="([^"]+)`, `<img[^>]*src="(https?://[^"]*(?:hentai|ehgt)[^"]*)`, `url\((https?://[^)]+)\)`.
- `extractCategory`: for cat in allCases order: html contains `>{rawValue}<` or `>{rawValue lowercased}<` → cat. Else `class="c[st][^"]*"[^>]*>([^<]+)<` group 1 trimmed → rawValue lookup. Else nil.
- `extractRating`: `class="ir[^"]*"[^>]*style="background-position:\s*(-?\d+)px\s+(-?\d+)px` → x map {0→5, -16→4, -32→3, -48→2, -64→1, -80→0, other→0}; if y == -21 subtract 0.5; clamp ≥0. (e.g. `-16px -21px` → 3.5)
- `stripHTML`: replace `<[^>]+>` with "".
- `decodeHTMLEntities` (replicate exactly, do NOT use WebUtility.HtmlDecode): sequential literal replacements in this order: `&amp;`→`&`, `&lt;`→`<`, `&gt;`→`>`, `&quot;`→`"`, `&#39;`→`'`, `&apos;`→`'`, `&#x27;`→`'`, `&#x2F;`→`/`, `&nbsp;`→space, `&ndash;`→`–`, `&mdash;`→`—`, `&laquo;`→`«`, `&raquo;`→`»`, `&copy;`→`©`, `&reg;`→`®`, `&trade;`→`™`, `&hellip;`→`…`, `&times;`→`×`; then `&#x([0-9a-fA-F]+);` → code point; then `&#(\d+);` → code point (invalid scalars left as-is). (Because `&amp;` goes first, `&amp;lt;` becomes `<` — double decode; keep.)

### 4.10 Parser regression tests (port as unit tests)
| input | expectation |
|---|---|
| `<tr><td><a href="https://exhentai.org/g/12345/abc123def/">\n<div class="glink">Test Gallery Title</div>\n</a></td></tr>` | 1 gallery, gid 12345, token `abc123def`, title `Test Gallery Title` |
| `""` | empty list |
| `<table class="ptt"><tr><td class="ptds"><a>3</a></td><td><a href="?page=4">4</a></td><td><a href="?page=5">5</a></td></tr></table>` | current 3, maximum ≥5 |
| `<a id="unext" href="https://exhentai.org/favorites.php?next=12345">Next</a>` | nextURL non-nil, hasNext |
| `<div>no pagination</div>` | nextURL nil |
| gdt with two `/s/` links + `<table class="ptt"></table>` | 2 URLs |
| `<img id="img" src="https://hath.network/h/abc123.jpg" />` | URL containing `abc123` |
| `<div>no image</div>` | nil |
| `Hello &amp; World &lt;test&gt;` | `Hello & World <test>` |
| `&#65;&#66;&#67;` / `&#x41;&#x42;` | `ABC` / `AB` |
| `<div class="ir" style="background-position:-16px -21px"></div>` | 3.5 |

---

## 5. Login / credentials

### 5.1 Cookies (names only)
| name | required for | source |
|---|---|---|
| `ipb_member_id` | logged-in state, both hosts | user input / web login |
| `ipb_pass_hash` | logged-in state | user input / web login (32 hex chars) |
| `igneous` | exhentai content (optional for state) | user input / web login / auto-refresh |
| `yay=lousy`, `nw=1`, `uh=1280`, `iir=3` | constants added by client (§3.2) | — |
| `mystery` | placeholder igneous *value* that must be treated as invalid | — |

### 5.2 Storage
- iOS Keychain generic password, service `com.kanayayuutou.EhViewer`, account = cookie name (`ipb_member_id`, `ipb_pass_hash`, `igneous`), accessibility AfterFirstUnlockThisDeviceOnly. Mac Catalyst fallback: plaintext files `Documents/EhViewer/creds/{key}.dat`.
- One-time migration flag UD `keychain.accessibility.migrated.v1` (iOS-only; skip on Windows).
- **Windows:** `Windows.Security.Credentials.PasswordVault` (resource `com.kanayayuutou.EhViewer`, userName = key) or DPAPI-protected file under LocalAppData. Never log values (Swift logs only lengths / 4-char member prefix).
- `CookieManager.saveCredentials`: saves member + hash always; igneous only if non-empty (an empty igneous does NOT delete an old one). `loadCredentials` = nil unless member AND hash exist. `clearCredentials` = delete the three keys (+ whole service).
- Logged-in state: `CookieManager.isLoggedIn() = loadCredentials() != nil`.

### 5.3 AuthViewModel
State: `memberID`, `passHash`, `igneous` (form strings), `isLoggedIn`, `errorMessage`, `showingLogin`.
- init: `isLoggedIn` from store; prefill form from store, else from UD backups `lastMemberID`, `lastPassHash`, `lastIgneous`.
- `login()`: trim member & hash; either empty → `errorMessage = "Please enter your ID and pass hash"`, return. If hash length == 64 and first 32 == last 32 → use first 32 (double paste). igneous: empty → nil else trimmed. Save; `isLoggedIn=true`; clear error; `showingLogin=false`. (No server validation.)
- `logout()`: copy current creds to UD `lastMemberID`/`lastPassHash`/`lastIgneous` (plaintext! On Windows consider storing these in the vault too), clear store, `isLoggedIn=false`, form keeps values.
- Effects of `isLoggedIn` change: gallery list switches host, clears lists and refreshes (§7.1); favorites list cleared on logout (§7.6).

### 5.4 LoginView (sheet, title `Login`, inline)
Presented from: gallery list toolbar person icon (E-H source, not logged in), Settings "E-Hentai" section `Login` button. Form sections:
1. Bold `Log in with your E-Hentai account.` + caption `You can browse E-Hentai without logging in.\nLog in to use EXhentai (all galleries).`
2. `How to obtain cookies:` + `1. Log in to e-hentai.org in Safari\n2. Check the cookies in the developer tools\n3. Copy ipb_member_id and ipb_pass_hash\n4. igneous is for EXhentai (optional)`
3. Section `Credentials`: TextFields with placeholders `ipb_member_id`, `ipb_pass_hash` (input truncated to 32 chars on change), `igneous`; no autocap/autocorrect; caption `Required for EXhentai. E-Hentai works without it`.
4. Error text (red) if any.
5. Buttons: `Login` (bold, full width) → login(); `Use Without Login` (secondary) → dismiss; `Login via browser` (globe icon, orange) → web login sheet; destructive `Clear EH cookies in the browser` (trash, caption) → deletes WebView cookies whose domain contains `e-hentai.org` or `exhentai.org`, label becomes `Cleared ({n})` for 2.5 s.
Toolbar: `Cancel` (dismiss), info icon → `LoginHelpView`.

`LoginHelpView` (title `How to Login`, `OK` dismiss), 4 group boxes:
- `How to Get Cookies` (list.number): steps `Go to e-hentai.org in Safari and log in`, `Go to exhentai.org (OK if no Sad Panda)`, `Get cookies via browser dev tools or Shortcuts app`, `Copy and enter the following values:`; items `ipb_member_id — number (user ID)`, `ipb_pass_hash — long alphanumeric string`, `igneous — Required for EXhentai. E-Hentai works without it`.
- `Easy Method` (star, orange): `If already logged in to exhentai in Safari:` + `1. Create a new shortcut in the Shortcuts app\n2. Add the 'Run JavaScript on Web Page' action\n3. Script: document.cookie\n4. Run the shortcut with exhentai open in Safari\n5. Copy the values from the cookies shown` (Windows: rewrite for browser devtools).
- `Difference between E-Hentai and EXhentai` (blue): bullets `E-Hentai: no login needed. Some tags are hidden`, `EXhentai: login required. All content available`, `Other adult content is available on both`.
- `Notes` (red): `igneous is only for EXhentai. Not needed if you only use E-Hentai`, `Cookies may be invalidated periodically`, `When using VPN, use the same country IP as when you logged in`.

### 5.5 Browser login (`EhExHentaiLoginView`, title `Browser Login`)
Layout: phase banner (icon + bold title + 2-line status, spinner when bouncing) / divider / WebView (+ failure overlay). Toolbar: `xmark` close, back/forward chevrons (enabled from WebView state), `…` menu → destructive `Clear e-hentai / exhentai cookies` (deletes those cookies, phase→login, status `Cookies cleared. Please log in again.`, reload start URL).

WebView: shared default data store (cookies persist across sheets), UA = iOS 18 string, start URL `https://e-hentai.org/bounce_login.php`. Initial status `Please log in at e-hentai.org`.

Phases:
| phase | icon | color | title |
|---|---|---|---|
| login | person.crop.circle | orange | `Re-authenticating...` if relaunched else `Logging in to e-hentai.org` |
| relaunching | arrow.triangle.2.circlepath | orange | `Closing and restarting...` |
| bouncing | arrow.triangle.swap | orange | `Accessing exhentai.org (igneous issuance)` |
| igneousFailed | arrow.clockwise.circle | red | `igneous Acquisition Failed` |
| done | checkmark.circle.fill | green | `Cookies Captured` |
| sadPanda | exclamationmark.triangle.fill | red | `No EXhentai access permission` |

Flow (on each navigation *finished*):
1. If URL host contains `e-hentai.org` and path contains neither `bounce_login` nor `login` (e.g. redirect to forums.e-hentai.org) → read all WebView cookies with domain containing `e-hentai.org`/`exhentai.org`; take `ipb_member_id`, `ipb_pass_hash` (both required, else wait). Immediately write them into the form (clear error).
   - First sheet (`isRelaunched=false`): ask parent to close the sheet; parent reopens it 0.5 s later with `isRelaunched=true` (fresh WebView, same cookie store; this is a WKWebView workaround so the new session gets igneous). If the user closes manually, next open is "first" again.
   - Relaunched sheet: once only → phase `bouncing`, status `Navigating to exhentai.org...`, after 0.6 s load `https://exhentai.org/`.
2. If URL host contains `exhentai.org` and phase == bouncing → evaluate JS `document.title + '|' + (document.body ? document.body.innerText.slice(0, 200) : '')`. If result lowercased contains `sad panda`, or result empty, or contains `forbidden` → phase `sadPanda`, status `No EXhentai access.\nCheck that your E-Hentai account has ExHentai access.` Else extraction:
   - wait 3.0 s (first attempt) / 1.5 s (retries), read cookies; if `igneous` present, non-empty and ≠ `mystery` → capture.
   - else if retries < 3 → retry++ , status `Retrying igneous... ({n}/3)`, reload `https://exhentai.org/`.
   - else phase `igneousFailed`, status `igneous was not issued. Please try again.`; overlay: icon, `igneous Acquisition Failed`, `Retried automatically, but no igneous cookie was issued.\nPlease try again (your cookies are kept).`, button `Fetch again` → reset retries, phase bouncing, status `Re-accessing exhentai.org (issuing igneous)`, load exhentai.org.
3. Capture → fill form (member, hash, igneous), phase `done`, status `Filled in the login fields.\nCheck the values and tap 'Log in'.`, dismiss after 1.8 s. **The user must still tap `Login`** in LoginView to persist.

Windows: WebView2; `CoreWebView2.Settings.UserAgent`; cookies via `CoreWebView2.CookieManager.GetCookiesAsync("https://e-hentai.org")` and `("https://exhentai.org")`; JS via `ExecuteScriptAsync` (returns JSON-encoded string). The close/reopen trick can be emulated by disposing and recreating the WebView2 control with the same user-data folder.

---

## 6. Search & query building

### 6.1 GalleryListViewModel query
`buildQueryWithTagTranslation()` (used for requests) = space-join of non-empty parts in order:
1. `baseQuery` (language tokens / `tag:tankoubon`)
2. `TagTranslator.translate(searchText)` (if searchText non-empty)
3. `-other:"ai generated$"` if Exclude-AI is on (UD `excludeAIGenerated`)
→ nil if no parts. `categoryFilter` → `f_cats`; `minRating` → `f_sr/f_srdd`.

`buildQuery()` (cache key only) = same but untranslated searchText.

### 6.2 AI filter (`AIContentFilter`, shared with nhentai)
- Server token (E-H): `-other:"ai generated$"`.
- Client drop (when enabled) after every list fetch and cache load: gallery is AI if any tag lowercased contains `ai generated` / `ai-generated` / `ai_generated`, OR title matches `(?<![A-Za-z])(AI|ＡＩ)(?![A-Za-z])` (case-sensitive) OR `(?<![A-Za-z])ai[ _-]?(generated|gen|art)(?![A-Za-z])` (case-insensitive).
- Toggling the setting reloads nhentai always and E-H only if its list is non-empty.

### 6.3 TagTranslator (Japanese word → E-H tag; local dictionary, no network)
- Enabled by UD `tagTranslation` (default false; Settings › Search › `Auto Tag Translation`, caption `Searching in Japanese converts terms to E-Hentai tags automatically (e.g. 巨乳 → female:big breasts)`).
- Algorithm: split on spaces/tabs (not newlines), drop empties; each word: exact key → value; else first dictionary key that is a prefix of the word → value (Swift dictionary order is undefined → nondeterministic when several keys match; **use longest-prefix on Windows**); else word unchanged. Join with single space. (Multiple spaces collapse.)
- No external data source, no cache. Dictionary (key → value, values verbatim incl. quotes and `$`):

| JA | query | JA | query | JA | query |
|---|---|---|---|---|---|
| 巨乳 | `female:"big breasts$"` | 貧乳 | `female:"small breasts$"` | 爆乳 | `female:"huge breasts$"` |
| 金髪 | `female:"blonde hair$"` | 黒髪 | `female:"black hair$"` | 茶髪 | `female:"brown hair$"` |
| 赤髪 | `female:"red hair$"` | 銀髪 | `female:"silver hair$"` | 白髪 | `female:"white hair$"` |
| ピンク髪 | `female:"pink hair$"` | 青髪 | `female:"blue hair$"` | 緑髪 | `female:"green hair$"` |
| ツインテール | `female:twintails$` | ポニーテール | `female:ponytail$` | ショートヘア | `female:"short hair$"` |
| ロングヘア | `female:"long hair$"` | ロリ | `female:lolicon$` | 熟女 | `female:milf$` |
| 人妻 | `female:milf$` | 筋肉 | `female:muscle$` | 褐色 | `female:"dark skin$"` |
| 黒人 | `male:"dark-skinned male$"` | エルフ | `female:elf$` | 獣耳 | `female:"animal ears$"` |
| 猫耳 | `female:"cat ears$"` | 狐耳 | `female:"fox ears$"` | 角 | `female:horns$` |
| 尻尾 | `female:tail$` | 眼鏡 | `female:glasses$` | メガネ | `female:glasses$` |
| そばかす | `female:freckles$` | 妊婦 | `female:pregnant$` | 妊娠 | `female:pregnant$` |
| ふたなり | `female:futanari$` | メイド | `female:maid$` | ナース | `female:nurse$` |
| 学生服 | `female:"school uniform$"` | 制服 | `female:"school uniform$"` | セーラー服 | `female:"sailor uniform$"` |
| ブレザー | `female:blazer$` | 体操着 | `female:"gym uniform$"` | ブルマ | `female:bloomers$` |
| スク水 | `female:"school swimsuit$"` | 水着 | `female:swimsuit$` | 水泳服 | `female:swimsuit$` |
| ビキニ | `female:bikini$` | レオタード | `female:leotard$` | チャイナドレス | `female:"china dress$"` |
| 着物 | `female:kimono$` | 浴衣 | `female:yukata$` | バニーガール | `female:"bunny girl$"` |
| コスプレ | `female:cosplaying$` | ストッキング | `female:stockings$` | ニーソ | `female:"thigh high boots$"` |
| パンスト | `female:pantyhose$` | エプロン | `female:apron$` | 中出し | `female:nakadashi$` |
| パイズリ | `female:paizuri$` | フェラ | `female:blowjob$` | アナル | `female:anal$` |
| オナニー | `female:masturbation$` | 手コキ | `female:handjob$` | 足コキ | `female:footjob$` |
| 顔射 | `female:"facial cumshot$"` | 口内射精 | `female:"cum in mouth$"` | 飲精 | `female:"cum swallow$"` |
| 母乳 | `female:lactation$` | 潮吹き | `female:squirting$` | 触手 | `female:tentacles$` |
| 拘束 | `female:bondage$` | 調教 | `female:"slave training$"` | 輪姦 | `female:"group sex$"` |
| 乱交 | `female:"group sex$"` | 逆レイプ | `female:"reverse rape$"` | 和姦 | `female:vanilla$` |
| レイプ | `female:rape$` | 催眠 | `female:hypnosis$` | 薬 | `female:drugs$` |
| 寝取り | `female:netorare$` | 寝取られ | `female:netorare$` | NTR | `female:netorare$` |
| 百合 | `female:yuri$` | ヤンデレ | `female:yandere$` | 痴漢 | `female:chikan$` |
| 女性優位 | `female:femdom$` | 女性上位 | `female:femdom$` | 男の娘 | `male:"males only$"` |
| ショタ | `male:shotacon$` | おねショタ | `female:"age progression$"` | ハーレム | `female:harem$` |
| 姉妹 | `female:sisters$` | 母娘 | `female:"mother daughter$"` | 近親 | `female:incest$` |
| 異世界 | `parody:"original work$"` | ファンタジー | `female:elf$` | 学園 | `female:"school uniform$"` |
| 教師 | `female:teacher$` | 先生 | `female:teacher$` | 幼馴染 | `female:childhood$` |
| お姫様 | `female:princess$` | 魔法少女 | `female:"magical girl$"` | 吸血鬼 | `female:vampire$` |
| サキュバス | `female:succubus$` | 天使 | `female:angel$` | 悪魔 | `female:demon$` |
| ロボット | `female:robot$` | アイドル | `female:idol$` | フルカラー | `misc:"full color$"` |
| モノクロ | `misc:"monochrome$"` | 無修正 | `misc:uncensored$` | 日本語 | `language:japanese$` |
| 英語 | `language:english$` | 中国語 | `language:chinese$` | 韓国語 | `language:korean$` |
| ウクライナ語 | `language:ukrainian$` | 翻訳 | `language:translated$` | 東方 | `parody:"touhou project$"` |
| 艦これ | `parody:"kantai collection$"` | Fate | `parody:"fate grand order$"` | フェイト | `parody:"fate grand order$"` |
| アイマス | `parody:"the idolmaster$"` | ラブライブ | `parody:"love live$"` | プリコネ | `parody:"princess connect$"` |
| ブルアカ | `parody:"blue archive$"` | 原神 | `parody:"genshin impact$"` | ウマ娘 | `parody:"umamusume$"` |
| ワンピース | `parody:"one piece$"` | ドラゴンボール | `parody:"dragon ball$"` | ドラゴン | `parody:"dragon ball$"` |
| エヴァ | `parody:"neon genesis evangelion$"` | 進撃の巨人 | `parody:"attack on titan$"` | 鬼滅 | `parody:"kimetsu no yaiba$"` |
| 呪術廻戦 | `parody:"jujutsu kaisen$"` | チェンソーマン | `parody:"chainsaw man$"` | スパイファミリー | `parody:"spy x family$"` |
| リゼロ | `parody:"re zero$"` | このすば | `parody:konosuba$` | 転スラ | `parody:"tensei shitara slime$"` |
| SAO | `parody:"sword art online$"` | ホロライブ | `parody:hololive$` | にじさんじ | `parody:nijisanji$` |
| 断面図 | `misc:"x-ray$"` | | | | |

(There is no EhTagTranslation-style tag-name display translation in this app; tags are shown in English as scraped.)

### 6.4 AdvancedSearchView (E-H mode)
Presented as an **overlay** over the gallery list (not a sheet): full-screen `ultraThinMaterial` blur backdrop (tap → close), centered window max width 720, corner radius 28 (iOS 26 Liquid Glass, else plain rounded clip), shadow black 32% r26 y10, padding h18 v50; spring animation (response 0.32, damping 0.85), scale 0.94 + fade. Windows: `ContentDialog`-like overlay with Acrylic.

NavigationStack title `Search` (inline); toolbar `Cancel` (close) / `Search` (bold, apply).
Form sections in order:
1. Header `Search keyword`: TextField placeholder `Search ExHentai` (host exhentai) / `Search E-Hentai`; no autocap/autocorrect; Enter → apply.
2. Header `Minimum rating`: 5 stars (title2, yellow, filled if i ≤ minRating); tap star i → minRating = (minRating == i ? 0 : i); trailing caption `★{n} and up only` if ≥2 else `Any`.
3. Toggle `Exclude AI-generated` (cpu icon) bound to UD `excludeAIGenerated`; footer `Hides works tagged "ai generated" or with "AI" in the title. Applies to browsing and search on both sites.`
4. Header `Categories (empty = all)`: adaptive grid (min 110, spacing 8) of capsule chips: text = rawValue UPPERCASED, caption bold, 1 line (min scale 0.7), padding h12 v8, full width; selected → bg category color, white text; unselected → gray 18% bg, primary text, gray 30% 1-px stroke. Buttons `Select All` / `Clear` (bordered, small).
5. Header `Language (empty = all)`: toggles for (code,label): japanese/Japanese, english/English, chinese/Chinese, korean/Korean, french/French, german/German, italian/Italian, portuguese/Portuguese, russian/Russian, ukrainian/Ukrainian, spanish/Spanish; `Clear` button if any selected; footer `Single non-Japanese selection uses strict \`language:X$\` match. Japanese alone or multiple selections exclude other languages instead (E-Hentai doesn't support OR).`
6. Header `Recent searches` (only if history for this host): rows = `displayLabel` (body, 2 lines) + relative time (caption2); tap → restore text/categories/languages and apply immediately; destructive `Clear all history` (trash).

Initial state on every open: text "", categories ∅, languages = last applied languages (kept by parent), minRating 0.

Apply (E-H):
- record history (§6.5);
- `categoryFilter` = nil if none or all 10 selected, else `excludeAllExcept(selected)`;
- `baseQuery` = nil if no language; else if selection contains `japanese` OR count ≥ 2 → `"-language:{code}"` for every defined code NOT selected, **sorted** ascending, joined by space; else (single non-Japanese) `language:{code}$`;
- parent sets VM: `searchText=text`, `categoryFilter`, `baseQuery`, `minRating = r ≥ 2 ? r : nil`; `isSearchActive = text≠"" || categoryFilter≠nil || baseQuery≠nil || r ≥ 2`; refresh; close overlay.

### 6.5 Search history (`SearchHistoryStore`)
- UD key `advancedSearchHistory.v1`: JSON array of `{id: UUID string, hostKey, text, categories:[rawValue], languages:[code], savedAt: Date}` (Swift default Date encoding = **Double seconds since 2001-01-01T00:00:00Z**).
- hostKey: `exhentai` / `ehentai` / `nhentai`.
- record: skip if text, categories, languages all empty; remove identical (host+text+cats+langs); insert at front; keep max **20 per host**.
- `displayLabel`: parts `"{text}"` (quoted), `cats joined "/"`, `langs joined "/"` joined by ` · `; all empty → `(Empty)`.

### 6.6 Tag search result filter sheet (TagSearchResultView)
Toolbar filter icon (`line.3.horizontal.decrease.circle`, filled when minRating ≥ 2 or languages selected) → sheet `Filter`: `Minimum rating` stars (same as 6.4); section header `Languages to show` with checkmark rows of the 11 languages; footer `Show only the selected languages (none selected = all languages). E-H's minimum is ★2.`; toolbar `Apply` (applies + closes) / `Close`. Apply: `minRating` (≥2 else nil), `baseQuery` with the same language logic as 6.4, clear galleries, search again.

---

## 7. Screens

Common card visuals (`CardDesign`): card corner 12 (continuous), cover corner 8, card background = secondary grouped background, list background = grouped background; card chrome = padding 10, background rounded rect + shadow black 6% r8 y2.
- `TintedBadge`: text, 1 line (min scale 0.7), color text, padding h7 v2, capsule bg same color 16% opacity; default font caption2 semibold.
- `StarRatingBar(rating, size)`: 5 `star` outlines (secondary 35%) under 5 `star.fill` yellow masked to width × rating/5 (continuous fill), spacing 1.
- `CoverPagesBadge(pages, fontSize=9)`: text `{n}P`, medium monospaced digits, padding h5 v2, ultra-thin-material capsule, outer padding 4, bottom-trailing of cover.
- Full-color corner: if any tag contains `full color`/`full colour`/`colorized`/`colourised`/`colorised` (case-insensitive) → rainbow wedge (red→purple gradient, bottom-leading→top-trailing, white 85% diagonal edge) in cover top-right, size 20 (list) / 22 (grid).
- Read dimming: if UD `grayOutReadGalleries` (default **true**) and `ReadHistoryStore.isRead(eh, gid)` → title in secondary color.
- `ShimmerPlaceholder` / skeleton: gray 16% shapes with diagonal light sweep (1.6 s cycle, sweep in first 70% with smoothstep, 18° band 1.6× width, white 0→8%→45%→8%→0); static if Reduce Motion.

### 7.1 Gallery tab (`GalleryListView`), title `Cort:EX`
- Top: segmented source picker [`nhentai`, `EXhentai` (logged in) / `E-Hentai`]; default **nhentai**. On iOS the two sources are pages of a horizontal swipe pager (both kept alive, scroll positions preserved). Changing source clears the search text.
- Toolbar: person icon (only when E-H source and not logged in → LoginView); layout toggle (`list.bullet` when grid / `square.grid.2x2` when list; flips UD `galleryListLayout` "grid"/"list", default "grid"); magnifying glass → AdvancedSearch overlay (E-H) or nhentai search.
- E-H page:
  - When `isSearchActive`: left-aligned material capsule chip: magnifier icon + current `searchText` (1 line) + `xmark.circle.fill` → clearSearch (resets searchText, categoryFilter, baseQuery, minRating, re-applies tab defaults, isSearchActive=false, refresh).
  - Body: grid or list (below). Center overlay `Loading...` spinner when loading and list empty.
  - On first appearance: host = logged in ? exhentai : ehentai; `loadGalleries()` once.
  - On login state change: set host, clear galleries, isSearchActive=false, refresh.
  - (Mac only, not needed: All/Doujinshi/Tankoubon tabs; iOS uses only the "All" VM: categoryFilter nil, baseQuery nil.)
- Navigation: tap card → reset navigation stack and push `GalleryDetailView(gallery, currentHost)` (zoom transition from card). Uploader link in a card → `UploaderSearch`.

#### 7.1.1 Grid mode (iPhone 3 cols, iPad 4 cols, flexible, spacing 10; Mac adaptive min 180 spacing 8; Windows: adaptive ~180 px min)
- Grid padding 8, row spacing 10. Items: real cells for each gallery + **80 skeleton cards** appended while `hasMore || isLoading` (each skeleton appearing triggers `loadNextPage`).
- Cell (`GalleryGridCellView`): 2:3 cover box (gray 15%) with image aspect-fill clipped, full-color corner 22, pages badge font 8; below padding 8, spacing 4: title caption2 medium, exactly 2 lines reserved, tail truncation; row: category badge (font 8 semibold; `Doujinshi` shown as `Doujin`) + star bar size 7 if rating > 0. Card background, corner 12, shadow black 8% r6 y2.
- Cell appear: if index ≥ count−4 and hasMore and not loading → loadNextPage; prefetch covers for index+1…index+4 (skip if cached/in flight) via `fetchThumbData(host: exhentai)`.
- Footer when `!hasMore && count>0`: caption secondary `{n} total` (no search text) / `Found {n}`.
- Empty (not loading): ContentUnavailable: title `No galleries` (logged in, icon photo.on.rectangle.angled) / `Not logged in` (icon person.crop.circle.badge.exclamationmark); description = errorMessage, else `Please log in` (not logged in), else `Pull to refresh`; top padding 100.
- Pull-to-refresh → `refresh()`. After any successful reset load except the very first, scroll to top (new first gid).
- Long press (0.4 s, ≤15 pt movement, medium haptic) → preview overlay (§7.5).

#### 7.1.2 List mode
- Vertical stack; each row = card chrome around `GalleryCardView`, padding h16 v4; same tap/long-press; prefetch next 4 covers on appear.
- If `hasMore`: centered spinner row whose appearance triggers `loadNextPage`.
- Same footer and empty state.
- `GalleryCardView`: HStack(top, spacing 12): cover 80×110 (gray 15% bg, corner 8, full-color corner 20, pages badge if pageCount>0) | VStack(spacing 6, height 110): title callout semibold 2 lines (dim if read); row(spacing 6): category TintedBadge + uploader link (caption2 blue, 1 line); spacer(min 4); row: StarRatingBar size 10 + `%.1f` caption2 monospaced secondary (only if rating>0), spacer, postedDate caption2 secondary (if non-empty). Vertical padding 4.

#### 7.1.3 GalleryListViewModel behaviour
State: `galleries`, `isLoading`, `errorMessage`, `searchText`, `hasMore`, `scrollResetToken`, `host` (default exhentai), `categoryFilter: Int?`, `baseQuery: String?`, `minRating: Int?`, private `nextPageURL`, `currentPage`, `cacheKey`, `searchTask`.
`loadGalleries(reset=true)`:
1. reset → currentPage=0, nextPageURL=nil.
2. If reset and list empty: cacheKey = `"list_{categoryFilter or 'all'}_{buildQuery() ?? ''}"` with spaces → `_`; show disk cache (AI-filtered) if present, else show **favorites cache** as placeholder (AI-filtered).
3. isLoading=true only if list still empty (spinner hidden while placeholder shown); always cleared at end (incl. cancellation).
4. errorMessage=nil. If !reset and nextPageURL → `fetchByURL(nextPageURL)`; else `fetchGalleryList(host, query=buildQueryWithTagTranslation(), categoryFilter, minRating)`.
5. If task cancelled → return without applying.
6. AI-filter results. reset → replace list, `scrollResetToken += 1`, save **unfiltered** results to list cache under `cacheKey` (note: cacheKey only updates when the list was empty — replicate or fix). Append → append de-duplicated by gid.
7. nextPageURL = pageNumber.nextURL; hasMore = pageNumber.hasNext.
8. Errors (non-cancel) → errorMessage = localized description (list keeps old content).
`loadNextPage`: guard hasMore && !isLoading; currentPage += 1; loadGalleries(reset:false).
`search()`: cancel previous search task, run loadGalleries(reset:true) in a new task and await it.
`refresh()`: run loadGalleries(reset:true) in an independent task (survives pull-to-refresh cancellation) and await.

### 7.2 Gallery detail (`GalleryDetailView(gallery, host)`), title = gallery.title (inline)
On appear: mark read (`eh:{gid}` in UD `readHistory.v1`), then `fetchGalleryDetail`. Results:
- success with pageCount == 0 → "removed" state; `galleryRemoved` error → removed state; other error → ContentUnavailable `Error` (exclamationmark.triangle) + message; loading → centered `Loading...` (min height 300).
Toolbar (when loaded): heart (`heart.fill` red if favorited / `heart`) → toggle favorite (§7.7).

Loaded content (ScrollView, VStack spacing 16, padding 16):
1. Header HStack(top, 16): cover 140×200 corner 10 (play.circle.fill white overlay bottom-right if any tag in any namespace contains `animated`, case-insensitive) | VStack(6): title headline ≤4 lines (context menu `Copy title`, plus `Copy Japanese title` if present); jpnTitle subheadline secondary ≤3 lines (context menu `Copy`); spacer; category TintedBadge (caption semibold); StarRatingBar size 12 + `%.1f` caption.
2. GroupBox `Info` (card style: padding 14, corner 12, shadow 5% r6 y2, title subheadline semibold), rows (caption label secondary left, caption value right): `Uploader` (blue link → UploaderSearch), `Language`, `Pages`, `File Size`, `Posted`, `Favorites` (each only if present; Pages always).
3. GroupBox `Tags` (if any): namespaces sorted ascending; per namespace caption semibold secondary label, then flow-wrapped chips (caption2, padding h8 v3, blue 12% capsule, blue text) → push `TagSearch(namespace, tag)`. (Hidden CORTEX PROTOCOL extras on `character` tags when UD `cortexProtocolUnlocked`: age badge from UD `cortex_character_ages` and a Google search `https://www.google.com/search?q={tag} Animecharacter Age` in an in-app browser — optional.)
4. Button `Read from start` (book.fill, full width, blue gradient, corner 14, white bold) → reader at page 0.
5. Download area: `Downloaded` (green 15% bg) / `Downloading {cur}/{total}` + `Cancel` (red) + progress bar / button `Download` (arrow.down.circle.fill, orange gradient). Download: screens = ceil(pageCount/20); if ≥ 70 → alert `Large Download Confirmation` with message `This gallery has {pageCount} pages (about {screens} screens). Over 100 screens may trigger a temporary E-Hentai ban (about 4 minutes).\n\nWith Safety Mode on, a 60-second cooldown is added every 50 screens (estimated time: about {minutes} min).\n\nTurning Safety Mode off skips the cooldown but raises the ban risk. Continue?` where `cooldowns = max(0,(screens−1)/50)`, `minutes = (screens*2 + cooldowns*60)/60`; buttons `Continue` / `Cancel`. Start → navigate to Downloads tab.
6. GroupBox `Comments ({n})` (if any): first comment always; if >1 and collapsed: second comment clipped to 60 pt with top-to-bottom fade mask + centered capsule button `Read more ({n-1} items)`; expanded: comments 2…min(visible,n) with dividers (visible starts 10), `Load more ({remaining} remaining)` (+20) and `Collapse`. Comment row: author caption bold blue, score right (caption2, red if starts with `-`, else green), date caption2 secondary, content caption ≤8 lines + `Translate` button (iOS system translation popover; Windows: optional/omit).
7. GroupBox `Pages ({pageCount})`: 3-column grid (spacing 4) of `ThumbnailCellView`, initially 50 cells, +50 when a cell within last 10 appears; tap → reader at that page.

Thumbnail loading:
- page 0 infos via `fetchThumbnailInfos(page 0)`, then pages 1…4 queued (150 ms apart), others when a cell index ≥ loaded count appears (`page = index/20`, each page fetched once).
- Sprites preloaded (unique URLs, max 6 parallel / 2 when downloading) via `fetchImageData`, decoded, cached; then each cell cropped (§4.5).
- If page-0 fetch fails: offline fallback = downloaded pages as `local://i` infos, thumbnails made by downscaling local images to ≤360 px wide.
- Safety Mode OFF only: background prefetch of all full images (skipped if title lowercased contains `animated`/`gif` or title contains 🎥): fetch all image-page URL pages (stop at pageCount or >200 pages), resolve each image URL and store in image cache.

`ThumbnailCellView`: 5:7 box (gray 10%), image aspect-fill clipped, corner 6; while loading: for index 0 show cached cover if available, else shimmer; bottom-right badge `{index+1}` (caption2 semibold, white on black 60%, corner 3, padding h4 v1, outer 3). Load order: downloaded local page → cropped cache (memory/disk) → sprite (memory/disk/network `fetchThumbData`; if another task is fetching it, poll every 200 ms up to 20×) → crop+resize (§4.5) → cache.

Removed state (centered VStack 16): trash.circle.fill 50pt red; headline `This gallery has been removed from E-Hentai`; title caption (selectable) + copy button (doc.on.doc → green checkmark for 1.5 s); tip `Recover Removed Gallery` / `Auto-search across nhentai, nyahentai, hitomi.la. Copy title for manual search`; then:
- nhentai search: query = title with `\[[^\]]*\]` and `\([^)]*\)` removed, cut at first `|`, trimmed. Button `Search on nhentai` (orange) → nhentai search API (see nhentai spec), show `Searching nhentai...`, then `Found on nhentai` + up to 5 results (cover 50×70, title, `{n} pages`, book icon); tap → fetch full nhentai gallery, open nhentai reader.
- `Search on nyahentai.one` (purple) → open `https://nyahentai.one/?s={enc(query)}` in system browser.
- `Search on hitomi.la` (pink) → open `https://hitomi.la/search.html?{enc(query)}` (no `s=`).

### 7.3 Tag search results (`TagSearchResultView(searchQuery, host, title)`)
- Own GalleryListViewModel (host passed in). On first appear only (if list empty): `searchText = searchQuery`, `search()` (tag translation and AI token still apply).
- List: `GalleryCardView` rows (padding h16 v4, divider with leading inset; **no card chrome**), tap → push detail, long press → preview overlay; infinite-scroll spinner row; empty → `No results` (magnifyingglass); loading overlay `Searching...`; pull-to-refresh. Toolbar filter (§6.6). Title inline.

### 7.4 Navigation from cards/detail
`TagSearch`, `UploaderSearch`, `CategoryFilter`, `Gallery` destinations exist on Gallery tab, Favorites tab and inside detail. Windows: `Frame.Navigate` with parameter records.

### 7.5 Long-press preview overlay (`GalleryPreviewOverlay(gallery, host)`)
- Backdrop black 50% (tap → dismiss). Window max 600×600, regular material, corner 16, shadow r20, padding 16.
- Header: title caption bold 2 lines + `xmark.circle.fill` close; divider.
- Body: loading spinner; error → orange triangle + message; empty → icon, `Failed to fetch thumbnail info`, `May be an outdated gallery`, button `Read from page 1` (opens reader page 0 with no thumbnails); else adaptive grid (min 80, max 120, spacing 6) of ThumbnailCellView (cellHeight 120), count = min(visible, max(pageCount, thumbs.count)); visible starts 20, +20 when cell ≥ visible−6 (ceiling = pageCount, or thumbs+20 when unknown); when a cell index ≥ thumbs.count−3 appears, load thumb page `thumbs.count/20` (page>0, once).
- Tap a page → open reader (full screen) at that page with loaded thumbnails; record history; close overlay.

### 7.6 Favorites tab (E-H part, `FavoritesView` + `FavoritesViewModel`)
- Segmented picker [`nhentai`, `E-Hentai`] (default nhentai); search bar `Search favorites...` (filters E-H favorites by title, case-insensitive contains); switching source clears search.
- Status bar (E-H): when list non-empty or from cache: `{n} items`, orange `(Cache)` if from cache, `Updated: {relative time}` (`Not fetched` if never); spacer; small spinner + `Loading...` while loading; `Sort` menu (3 FavoritesSort options with checkmark); refresh icon (`arrow.clockwise`, disabled while loading) → `refreshFromServer`.
- List: card-chrome `GalleryCardView` rows, clear row background, no separators; tap → push detail with host `isLoggedIn ? exhentai : ehentai`; long press → preview overlay; pull-to-refresh → `refreshFromServer`.
- Empty (not loading): title `No favorites` (heart.slash) or `No results` (magnifyingglass, when searching); description: error, else `Please log in`, else `Tap ↻ to fetch from server` (totalLoaded == 0), else `No favorites matching "{text}"`.
- Overlay `Loading from server...` when loading and empty.
- On appear → `loadFromCacheOnly()` (no automatic network). Re-load from cache whenever `FavoritesCache.version` changes. On logout → clear galleries, allGalleries, totalLoaded, error.
- Toolbar wallpaper button (other spec).

ViewModel:
- `displayGalleries` = allGalleries filtered by search (lowercased contains) then sorted: dateDesc = as stored, dateAsc = reversed, title = case-insensitive localized ascending.
- `loadFromCacheOnly`: if cache non-empty → allGalleries = cache, isFromCache = true; update lastUpdated text.
- `refreshFromServer` (incremental): if allGalleries empty → `fullRefreshFromServer`. Else fetch favorites page 0 (`favcat=all`); `newItems` = server items not in cache (server order) → insert at front; if serverFirst.count > 0 and merged.count > serverFirst.count: for each index i in merged, if i < firstPageSize + newItems.count keep only if (server has gid) OR (i ≥ firstPageSize) OR (gid locally added < 5 min ago); items beyond are kept. Then re-read the cache file and prepend any gids present only in the file (lost-update guard). Save, isFromCache=false, prefetch covers in background.
- `fullRefreshFromServer` (Settings `Reload all favorites`, confirmation `Reload all favorites` / `Fetch all pages from server. May cause BAN. Continue?` / `Execute`, progress overlay `Fetching favorites... {n}`): page 0, then follow `nextURL` with `SafetyMode.delay(2 s)` between pages, stop when no next or a page returns 0; de-dupe gids across pages; publish progressively; save at the end; prefetch covers.
- Local change bus: `FavoritesCache.addToCache/removeFromCache` post an event (`action` add/remove, gid, gallery) → VM inserts at front / removes, records add time for the 5-min protection.
- There is **no favorite-category (favcat 0–9) UI**: list always `favcat=all`, adds always `favcat=0`.

### 7.7 Favorite toggle (detail toolbar & reader)
Remove: `removeFavorite` then detail.isFavorited=false, `FavoritesCache.removeFromCache(gid)`. Add: `addFavorite(category 0)` then true, `FavoritesCache.addToCache(gallery)`. Errors only logged (no UI). (The POST response is not inspected, so "success" = no network error.)

### 7.8 Settings items in this area
- Section `E-Hentai`: `Logged in` (green check) + destructive `Logout` / `Not logged in` (red x) + `Login`.
- Favorites cache: `Cache count` `{n} items`, `Reload all favorites`, caption `Fetches all pages from server. Takes time and may cause BAN.`
- Search: `Auto Tag Translation` toggle (§6.3).
- Safety Mode toggle (default ON; turning OFF asks `Turn off Safety Mode?` with `Turn OFF (at your own risk)` / `Keep ON` and message `Turning Safety Mode off disables the anti-ban delays and rate limits. If your E-Hentai account gets banned, the service is unavailable for 1 hour (5 hours for a second ban the same day).\n\nImage downloads themselves aren't affected, but thumbnails, URL resolving and favorites fetching become much more likely to trigger a ban. Proceed at your own risk.`); status lines `Safety Mode OFF — BAN risk` / `Safety Mode ON — BAN prevention enabled`.
- Favorites backup export/import (§8.3).

---

## 8. Persistence

### 8.1 UserDefaults keys used by this area
| key | type | default | meaning |
|---|---|---|---|
| `galleryListLayout` | String | `"grid"` | `"grid"` / `"list"` |
| `excludeAIGenerated` | Bool | false | AI filter |
| `tagTranslation` | Bool | false | JA→tag translation |
| `grayOutReadGalleries` | Bool | true | dim read titles |
| `readHistory.v1` | [String] | [] | read keys `eh:{gid}` (E-H and ExH share) / `nh:{id}` |
| `advancedSearchHistory.v1` | Data (JSON) | — | §6.5 |
| `safetyMode` | Bool | true (written on first launch) | Safety Mode |
| `lastMemberID`, `lastPassHash`, `lastIgneous` | String | — | logout backup for form prefill |
| `keychain.accessibility.migrated.v1` | Bool | — | iOS only |
| `cortex_eh_tags_fetched` | Bool | false | favorites tags back-filled via gdata |
| `cortexProtocolUnlocked`, `cortex_character_ages` | Bool, [String:Int] | — | hidden feature |
| `phoenixBackupDone` | Bool | — | backup exported once |

Windows: `ApplicationData.Current.LocalSettings` (packaged) or a JSON settings file in `%LOCALAPPDATA%\CortEX\`.

### 8.2 Files (iOS `Documents/` → Windows `LocalFolder`/`%LOCALAPPDATA%\CortEX\`)
| path | content |
|---|---|
| `EhViewer/favorites_cache.json` | JSON `[Gallery]` (§2.1) — the E-H favorites list (server order, newest first) |
| `EhViewer/favorites_timestamp.txt` | ISO-8601 time of last save |
| `EhViewer/listcache/{key}.json` | JSON `[Gallery]` per list query; key `list_{cat|all}_{query}` spaces→`_` (**sanitize for Windows**: `"`, `:`, `?`, `*`, `<`, `>`, `|`, `/`, `\` are invalid in file names, and `-other:"ai generated$"` is common → hash or escape) |
| `EhViewer/urlcache/{gid}.json` | reader: JSON array of image-page URL strings |
| `EhViewer/urlcache/{gid}_resolved.json` | reader: JSON object `{"pageIndex": "imageURL"}` |
| `EhViewer/cache/thumbs/{h}.dat` | cover/thumbnail cache, JPEG q0.9 (never evicted) |
| `EhViewer/cache/reader/{h}.dat` | full image cache JPEG q0.9; evicted if mtime > 30 days or total > 8 GB (oldest first, at launch and ≤1/min); mtime touched on read |
| `EhViewer/cache/sprites/{h}.jpg` | sprite sheets JPEG q0.85 |
| `EhViewer/cache/cropped/{h}.jpg` | cropped thumbs JPEG q0.85, key `{spriteURL}_{Int(offsetX)}` |
| `EhViewer/creds/{key}.dat` | Mac Catalyst plaintext creds (do not replicate) |
| `CortEX/favorites_backup_{yyyy-MM-dd}.json` | favorites backup export |

`{h}` = djb2 over UTF-8 bytes of the URL/key string: `h = 5381 (UInt64); for each byte c: h = h*33 + c (wrapping)`, printed as unsigned decimal. Use the same hash to stay compatible with copied caches.

Memory caches: image cache (count 500, cost 100–300 MB = clamp(freeMem/8)); sprites count 30; cropped count 200.

### 8.3 Favorites backup JSON (export/import, pretty-printed, sorted keys)
`{"count": n, "entries": [{"category","coverURL","galleryURL":"https://exhentai.org/g/{gid}/{token}/","gid","pageCount","rating","source":"ehentai","title","token","uploader"}], "exportDate":"yyyy-MM-dd", "nhentaiEntries":[…]?}`. Import appends galleries whose gid isn't cached (postedDate "", tags []).

### 8.4 Startup tasks (EH-related)
Build disk index + evict reader cache; keychain migration (iOS); warm favorites cache in background; prefetch covers of the first 20 (Safety ON) / 50 cached favorites; load first 25 favorites' covers from disk into memory.

---

## 9. iOS-only constructs → Windows equivalents
| iOS | used for | WinUI 3 / .NET suggestion |
|---|---|---|
| URLSession (manual cookies) | all HTTP | `HttpClient` + `SocketsHttpHandler{UseCookies=false}`; separate thumb client |
| URLSession KVO progress | page download % | read `Content-Length`, stream with `ReadAsync`, report every ≥2 % |
| Background URLSession / `UIApplication.applicationState` | BG fetch & wait-for-foreground | not needed; keep FG retry loop |
| Keychain | creds | `PasswordVault` / DPAPI |
| UserDefaults / `@AppStorage` | settings | LocalSettings or JSON settings + `INotifyPropertyChanged` |
| NSRegularExpression (ICU) | parsing | `System.Text.RegularExpressions.Regex` with `Singleline`; cache instances; patterns above are .NET-compatible (lookbehind supported) |
| NSCache | memory caches | `Microsoft.Extensions.Caching.Memory` with size limits or a custom LRU |
| CIImage/CIContext GPU decode & crop | sprites, thumbs | `BitmapDecoder` + `BitmapTransform{Bounds, ScaledWidth/Height}` or Win2D/SkiaSharp |
| WKWebView + WKHTTPCookieStore | browser login | WebView2 + `CoreWebView2.CookieManager` |
| `UIApplication.open` | external sites | `Launcher.LaunchUriAsync` |
| UIPasteboard | copy title | `Clipboard.SetContent(DataPackage)` |
| SwiftUI NavigationStack + NavigationPath | push detail/tag search | `Frame` navigation (clear back stack when opening from list to mimic path reset) |
| `.refreshable` | pull to refresh | `RefreshContainer` (+ refresh button for mouse users) |
| LazyVGrid / LazyVStack | lists | `ItemsView`/`GridView` with `UniformGridLayout`/`ItemsRepeater` (virtualized); incremental loading via `ISupportIncrementalLoading` or scroll-near-end check |
| `.searchable` | favorites search | `AutoSuggestBox` |
| Segmented Picker | source switch | `SelectorBar` or `Segmented` (CommunityToolkit) |
| TabView `.page` swipe | swipe between nhentai/E-H | `FlipView` or simple content swap |
| Long-press gesture + haptic | preview | `Holding` (touch/pen) + `RightTapped`/context menu for mouse |
| `.contextMenu` | copy title | `MenuFlyout` |
| `.sheet` / `.fullScreenCover` / overlay | login, filters, reader | `ContentDialog`, full-window page, overlay `Grid` with Acrylic |
| `ContentUnavailableView` | empty states | custom StackPanel (icon + title + description) |
| TipKit `TipView` | hints | `TeachingTip` |
| `.translationPresentation` | translate comment | omit or route to own translation service |
| Materials / Liquid Glass | backgrounds | `AcrylicBrush` / Mica |
| SF Symbols | icons | Segoe Fluent Icons equivalents |
| NotificationCenter (`ehFavoritesCacheDidChange`) | cache→VM sync | `WeakReferenceMessenger` (CommunityToolkit.Mvvm) |
| RelativeDateTimeFormatter | "Updated: 5 min ago" | Humanizer or custom |
| Swift `JSONEncoder` Date | search-history `savedAt` | Double seconds since 2001-01-01 (only needed for data migration) |

---

## 10. UI strings: English (shown, as in code) ↔ Japanese (from `Localizable.xcstrings`, source language ja)
Code literals are English; the catalog maps the original Japanese keys to them. Use English as default and Japanese as the `ja` resource.

| English | 日本語 |
|---|---|
| Cort:EX | CortEX |
| Source / Category / Sort | ソース / カテゴリ / 並替 |
| Loading... | 取得中... |
| No galleries | ギャラリーがありません |
| Not logged in | 未ログイン |
| Please log in | ログインしてください |
| Pull to refresh | プルダウンして再読み込み |
| Failed to fetch thumbnail info | サムネイル情報を取得できませんでした |
| May be an outdated gallery | 古いギャラリーの場合があります |
| Read from page 1 | 1ページ目から読む |
| {n}P | %lldP |
| Search ExHentai / Search E-Hentai | ExHentai を検索 / E-Hentai を検索 |
| Search keyword | 検索ワード |
| Select All / Clear | 全選択 / クリア |
| Language (empty = all) | 言語 (空 = 全言語) |
| Categories (empty = all) | カテゴリ (空 = 全部) |
| Single non-Japanese selection uses strict `language:X$` match. … | 単一選択 (日本語以外) は `language:X$` で厳密一致。日本語単独や複数選択は他言語を除外する仕様 (E-Hentai は OR 不可)。 |
| Recent searches / Clear all history | 過去の検索 / 履歴をすべて消去 |
| Search / Cancel | 検索 / キャンセル |
| (Empty) | (空検索) |
| Japanese, English, Chinese, Korean, French, German, Italian, Portuguese, Russian, Spanish | 日本語, 英語, 中国語, 韓国語, フランス語, ドイツ語, イタリア語, ポルトガル語, ロシア語, スペイン語 |
| This gallery has been removed from E-Hentai | この作品はE-Hentaiから削除されました |
| Searching nhentai... / Found on nhentai | nhentaiを検索中... / nhentaiで見つかりました |
| {n} pages | %lld ページ |
| Search on nhentai / nyahentai.one / hitomi.la | nhentaiで探す / nyahentai.oneで探す / hitomi.laで探す |
| Error | エラー |
| Copy title / Copy Japanese title / Copy | タイトルをコピー / 日本語タイトルをコピー / コピー |
| Info / Uploader / Language / Pages / File Size / Posted / Favorites / Tags | 情報 / 投稿者 / 言語 / ページ数 / ファイルサイズ / 投稿日 / お気に入り / タグ |
| Comments ({n}) | コメント（%lld） |
| Load more ({n} remaining) | さらに読み込む（残り %lld 件） |
| Collapse | 折りたたむ |
| Read more ({n} items) | 続きを読む（%lld 件） |
| Read from start | 最初から読む |
| Downloaded / Downloading {a}/{b} / Download | ダウンロード済み / ダウンロード中 %lld/%lld / ダウンロード |
| Large Download Confirmation / Continue | 大規模 DL の確認 / 続行 |
| Pages ({n}) | ページ一覧（%lldページ） |
| Close | 閉じる |
| Log in with your E-Hentai account. | E-Hentaiアカウントでログインします。 |
| How to obtain cookies: | Cookieの取得方法: |
| Credentials | 認証情報 |
| Required for EXhentai. E-Hentai works without it | EXhentaiに必要。なくてもE-Hentaiは使えます |
| Login / Use Without Login / Login via browser | ログイン / ログインせずに使う / ブラウザでログイン |
| How to Get Cookies / How to Login | Cookie取得手順 / ログイン方法 |
| Go to e-hentai.org in Safari and log in | Safariで e-hentai.org にアクセスしてログイン |
| Go to exhentai.org (OK if no Sad Panda) | exhentai.org にアクセス（Sad Pandaが出なければOK） |
| Get cookies via browser dev tools or Shortcuts app | ブラウザの開発者ツールまたはショートカットAppでCookieを取得 |
| Copy and enter the following values: | 以下の値をコピーして入力: |
| number (user ID) / long alphanumeric string | 数字（ユーザーID） / 英数字の長い文字列 |
| Easy Method | 簡単な取得方法 |
| If already logged in to exhentai in Safari: | iPhoneのSafariでexhentaiにログイン済みの場合: |
| Difference between E-Hentai and EXhentai / Notes | E-Hentai と EXhentai の違い / 注意事項 |
| Cookies may be invalidated periodically | Cookieは定期的に無効化される場合があります |
| When using VPN, use the same country IP as when you logged in | VPN使用時はログイン時と同じ国のIPを使用してください |
| Please enter your ID and pass hash | IDとパスハッシュを入力してください |
| Please log in at e-hentai.org | e-hentai.org にログインしてください |
| Browser Login | ブラウザログイン |
| Clear e-hentai / exhentai cookies | e-hentai / exhentai cookie をクリア |
| Re-authenticating... / Logging in to e-hentai.org | 再認証中... / e-hentai.org にログイン中 |
| Closing and restarting... | 閉じて再起動中... |
| Accessing exhentai.org (igneous issuance) | exhentai.org にアクセス中 (igneous 発行) |
| igneous Acquisition Failed / Cookies Captured | igneous 取得失敗 / cookie 取得完了 |
| No EXhentai access permission | EXhentai アクセス権限がありません |
| Cookies cleared. Please log in again. | cookie クリア完了。再度ログインしてください |
| Navigating to exhentai.org... | exhentai.org に遷移しています... |
| igneous was not issued. Please try again. | igneous が発行されませんでした。もう一度試してください |
| {n} items / (Cache) / Updated: {t} | %lld件 / (キャッシュ) / 更新: %@ |
| No favorites / No results | お気に入りがありません / 検索結果なし |
| Tap ↻ to fetch from server | ↻ ボタンでサーバーから取得 |
| Search favorites... / Loading from server... | お気に入り内を検索... / サーバーから取得中... |
| Not fetched | 未取得 |
| Filter / Searching... | フィルタ / 検索中... |
| Failed to load page {n} / Retry / Page {n} | ページ %lld の読み込みに失敗 / 再試行 / ページ %lld |
| Logged in / Logout | ログイン済み / ログアウト |
| Reload all favorites | お気に入り全件再取得 |
| Fetches all pages from server. Takes time and may cause BAN. | 全ページをサーバーから取得します。時間がかかり、BANされる可能性があります。 |
| Fetch all pages from server. May cause BAN. Continue? / Execute | サーバーから全ページ取得します。BANされる可能性があります。続行しますか？ / 実行 |
| Fetching favorites... {n} | お気に入り取得中... %lld件 |
| Auto Tag Translation | タグ自動翻訳 |
| Safety Mode / Turn off Safety Mode? | セーフティモード / セーフティモードを OFF にしますか？ |
| Safety Mode OFF — BAN risk / Safety Mode ON — BAN prevention enabled | セーフティモード OFF — BAN リスクあり / セーフティモード ON — BAN 予防機能が有効 |
| Turn OFF (at your own risk) / Keep ON | OFF にする (自己責任) / ON のまま維持 |

Strings with no catalog entry (English only): `Exclude AI-generated`, its footer, `Minimum rating`, `★{n} and up only`, `Any`, `Languages to show`, filter footer, `Apply`, `Date added (newest)`, `Date added (oldest)`, `Title`, `Clear EH cookies in the browser`, `Cleared ({n})`, `Retrying igneous... ({n}/3)`, `Re-accessing exhentai.org (issuing igneous)`, `Fetch again`, igneous-failed overlay body, sad-panda status, capture status, `{n} total`, `Found {n}`, `Translate`, all `EhError` messages, the large-download message.

---

## 11. Known quirks to decide on (replicate vs fix)
1. TagTranslator prefix match order is undefined → use longest prefix.
2. List cache key not refreshed when the list is non-empty → results of a new search can overwrite the previous key's cache.
3. List cache file names contain characters illegal on Windows.
4. `f_search` leaves `&` and `+` unencoded.
5. Large-thumb (`width == 0`) entries never render in crop paths.
6. Comment `c6` lazy `</div>` truncates comments containing nested divs.
7. `Favorited: Once` parses to nil.
8. Favorites POST success is assumed on any HTTP response.
9. Thumbnail-per-page assumed 20 (E-H "large/normal rows" settings could change it).
10. `fetchImageURL` (image page) bypasses ban/sad-panda detection (status ≠ 200 → parseFailed only).
11. Redirects are auto-followed, so the exhentai `302` sad-panda check rarely fires; the empty-body and image Content-Type checks do the real work.
