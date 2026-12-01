# CortEX for Windows: nhentai porting spec

Source of truth: the iOS app under `EhViewer/` (SwiftUI + WKWebView). This document describes **everything nhentai-specific** so the WinUI 3 + WebView2 port can be written without reading the Swift. Where the exact text matters (URLs, JS, query syntax, UI strings), it is quoted verbatim.

Swift files covered: `Services/NhentaiClient.swift`, `Services/NhentaiWebBridge.swift`, `Services/NhentaiCookieManager.swift`, `Services/NhentaiFavoritesFetcher.swift`, `Services/NhentaiFavoritesCache.swift`, `Services/AIContentFilter.swift` (AI filter + `NhBlacklist`), `Services/ForYouRecommender.swift`, `Services/HistoryManager.swift` (nh part), `Services/DownloadManager.swift` (nh part), `ViewModels/NhentaiListViewModel.swift`, `ViewModels/NhDetailLoader.swift`, `ViewModels/NhPageProgressStore.swift`, `Views/NhentaiSearchView.swift`, `Views/NhentaiListComponents.swift`, `Views/GalleryGridLayout.swift` (`NhentaiGridCellView`), `Views/NhentaiDetailView.swift`, `Views/NhentaiLoginView.swift`, `Views/NhVersionFinder.swift`, `Views/NhentaiReaderView.swift` (nh-specific loading), `Views/FavoritesView.swift` (nh part), `Views/GalleryListView.swift` (nh part), `Views/GalleryDetailView.swift` (removed-gallery recovery), `Views/SettingsView.swift` (nh sections), `Views/ForYouView.swift`, `Views/HistoryView.swift` (nh row), `Views/RainbowCornerBadge.swift` (`FullColorTag`), `Services/FavoritesBackup.swift` (nh entries).

Not nhentai-related (listed in the brief but out of scope): `Services/BookInfoFetcher.swift` is an ISBN lookup (openBD `https://api.openbd.jp/v1/get?isbn=X`, then Google Books `https://www.googleapis.com/books/v1/volumes?q=isbn:X`) used only by `WishlistView`. `Services/CortexURLRouter.swift` has **no nhentai routes** (only `cortex://debug/*`, `action/*`, `reader/online|local|play|close|clear-override`, `search?q=`, `external/*`); its `reader/online` is E-Hentai-only (`gid` + `token`).

---

## 1. Architecture overview

```
UI (lists, detail, favorites, For You, reader, settings)
   |
NhentaiClient (static API: search, gallery, favorites, image URLs, image fetch with CDN fallback)
   |-- JSON API calls ------> NhentaiWebBridge (hidden WebView on https://nhentai.net/, JS fetch() in page)
   |-- CDN image bytes -----> direct HTTP (URLSession; UA + Cookie + Referer headers)
NhentaiCookieManager (Keychain: cookie string, token, API key, auth-cookie backup)
NhentaiFavoritesCache (JSON file cache of favorites)
NhentaiFavoritesFetcher (fallback: scrape /favorites/ HTML / rendered SPA)
```

Why the split:
- **JSON API (`/api/v2/...`) and HTML pages go through the WebView** because Cloudflare protects `nhentai.net`; plain URLSession fails Cloudflare's TLS-fingerprint check. JS `fetch()` inside a page that already passed the challenge inherits `cf_clearance`, the browser TLS fingerprint and the matching User-Agent.
- **Image CDN (`i*.nhentai.net`, `t*.nhentai.net`) is fetched directly** (much faster, parallel, progress reporting). It sends the same UA, the saved cookie string and `Referer: https://nhentai.net/`.
- `cf_clearance` is bound to the User-Agent, so every WebView and direct request must use the **same UA**.

---

## 2. User-Agent

| Context | UA |
|---|---|
| iOS: bridge WebView, login WebView, favorites-render WebView, toggle-favorite WebView, direct CDN requests | `Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1` |
| Mac Catalyst WebViews | **native WKWebView UA** (no override). Comment: Cloudflare Turnstile checks UA / `navigator.platform` / WebKit build consistency; a spoofed UA fails the challenge. |
| Mac Catalyst direct CDN requests | `Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15` |

**Windows recommendation:** do NOT spoof an iPhone/Safari UA inside WebView2 (same reason as Catalyst: Turnstile cross-checks the engine). Use the WebView2 default UA, read it once from `CoreWebView2.Settings.UserAgent`, store it, and send that exact string as `User-Agent` on all direct HttpClient requests.

---

## 3. Data models (JSON)

All decoders accept both API v1 and v2 shapes and the app's own cache encoding. Galleries with `id <= 0` are always discarded.

### 3.1 `NhGallery`

| Field (Swift) | Type | Decoded from | Notes |
|---|---|---|---|
| `id` | Int | `id` (Int **or** numeric String; unparsable string -> 0) | |
| `media_id` | String | `media_id` (required) | used in CDN paths |
| `title` | `NhTitle` | object `title` (v1 / v2 full) **else** flat `english_title`, `japanese_title` (v2 list items) -> `NhTitle(english: en, japanese: jp, pretty: en)` | |
| `images` | `NhImages?` | object `images` (v1 / cache) **else** top-level `pages` [NhPage], `cover` NhPage, `thumbnail` NhPage (v2 full). nil if no pages and no cover | |
| `num_pages` | Int | `num_pages`, default 0 | v2 list items may lack it -> 0 (triggers enrichment) |
| `tags` | `[NhTag]?` | `tags` array of objects | absent in v2 list items |
| `thumbnailPath` | String? | `thumbnail` **when it is a string** (v2 list items, e.g. `galleries/123/thumb.webp`) else `thumbnailPath` (cache) | |
| `tagIDs` | `[Int]?` | `tag_ids` (v2 list) else `tagIDs` (cache) else `tags.map(id)` | used by AI filter, blacklist, full-color, language detection |

Computed: `displayTitle = title.japanese ?? title.english ?? title.pretty ?? "<id>"`; `englishTitle = title.english ?? title.pretty ?? "<id>"`. Equality/hash = `id` only.

Encoding (used by favorites cache, history file): keys `id, media_id, title, images, num_pages, tags, thumbnailPath, tagIDs` (nil fields omitted).

### 3.2 `NhTitle`: `english`, `japanese`, `pretty` (all optional strings).

### 3.3 `NhImages`: `pages: [NhPage]`, `cover: NhPage?`, `thumbnail: NhPage?`.

### 3.4 `NhPage`

| Field | Decoding |
|---|---|
| `path` | `path` (v2, e.g. `galleries/XXXX/1.webp`) |
| `thumbPath` | `thumbnail` string (v2, e.g. `galleries/XXXX/1t.webp`) |
| v2 branch (key `width` present) | `w = width`, `h = height ?? 0`, `t` inferred from `path` suffix: `.webp`->`w`, `.png`->`p`, `.gif`->`g`, else `j` |
| v1 / cache branch | `t` (default `j`), `w`, `h` (default 0) |

Encoding: `t, w, h, path?, thumbPath?`.
`ext`: extension of `path` after the last `.` if path exists; else `t` map: `j`->`jpg`, `p`->`png`, `g`->`gif`, `w`->`webp`, default `jpg`.

Quirk to fix in the port: the decoder reads `thumbPath` only from key `thumbnail`, but the encoder writes key `thumbPath`, so thumb paths are lost after a cache round-trip (the code then falls back to the standard thumb URL). The port should read both `thumbnail` and `thumbPath`.

### 3.5 `NhTag`: `id: Int`, `type: String` (`tag`, `artist`, `group`, `parody`, `character`, `language`, `category`), `name`, `url?`, `count?`, `slug?`.

### 3.6 `NhSearchResult`: `result: [NhGallery]`, `num_pages: Int`, `per_page: Int`, `total: Int?`. Also the shape of `/api/v2/galleries`, `/api/v2/favorites`.

### 3.7 Well-known tag ids (hard-coded)

| id | meaning | used for |
|---|---|---|
| 145703 | `ai generated` | AI filter (plus learned ids) |
| 20905 | `full color` | rainbow corner badge |
| 29963 | language `chinese` | "is Chinese" check, translation source |
| 12227 | language `english` | translation source |
| 6346 | language `japanese` | translation source |

---

## 4. HTTP / API calls (complete list)

Base: `https://nhentai.net`. All `/api/v2/*` and HTML requests go through the bridge (section 5). Headers sent by the bridge JS: `Accept: application/json`, optional `Authorization`, `credentials: 'include'`.

| Purpose | Method + URL | Auth | Caller |
|---|---|---|---|
| Gallery detail | `GET /api/v2/galleries/{id}` | public (auth header if available) | `fetchGallery` |
| Newest list (no query, no sort) | `GET /api/v2/galleries?page={p}` | public | `search` |
| Search | `GET /api/v2/search?query={q}&page={p}[&sort={s}]` | public | `search` |
| Popular w/o query | `GET /api/v2/search?query=%22%22&page={p}&sort={s}` | public | `search` |
| Favorites list | `GET /api/v2/favorites?page={p}` | required | favorites sync |
| Add favorite | `POST /api/v2/galleries/{id}/favorite` | required | favorite button |
| Remove favorite | `DELETE /api/v2/galleries/{id}/favorite` | required | favorite button |
| Blacklist | `GET /api/v2/blacklist/ids` -> JSON `[Int]` | required | `NhBlacklist` |
| Tag lookup | `GET /api/v2/tags/ids?ids=1,2,3` (max 100 ids) -> `[NhTag]` | public | For You |
| API key check / probe | `GET /api/v2/user` | `Key <key>` / `User <token>` | settings, diagnostics |
| Site token refresh | `POST /auth/refresh` (SvelteKit endpoint, refresh_token is an HttpOnly cookie) | cookies | bridge |
| API token refresh (fallback) | `POST /api/v2/auth/refresh` body `{"refresh_token": rt}` -> `{access_token, refresh_token?}` | - | bridge |
| Favorites HTML (fallback) | `GET /favorites/?page={p}` (cookies only, no Authorization) | cookies | favorites fetcher |
| Gallery page (favorite click fallback) | load `https://nhentai.net/g/{id}/` in a WebView | cookies | toggle favorite |
| CDN discovery (legacy, rarely works: SPA) | direct `GET https://nhentai.net/g/{id}/1/` | cookies | image fetch |

Not used by the app (only present in the rate-limit table): `/api/v2/galleries/tagged`, `/api/v2/galleries/popular`, `/api/v2/galleries/random`, `/api/v2/galleries/{id}/related`. **The iOS app has no "related galleries" UI.**

### 4.1 Search URL construction (`NhentaiClient.search(query, page = 1, sort = nil)`)

```
trimmed = query.trim()
if trimmed empty AND sort empty:
    url = "https://nhentai.net/api/v2/galleries?page={page}"
elif trimmed not empty:
    q = trimmed
    if q contains no ":" AND does not start with '"':
        q = '"' + q + '"'                 # phrase search
        clientFilter = trimmed.lower()
    url = "https://nhentai.net/api/v2/search?query={pct(q)}&page={page}"
else:  # empty query + sort
    url = "https://nhentai.net/api/v2/search?query=%22%22&page={page}"
    # /api/v2/galleries ignores sort=popular; `query=` (bare empty) also ignores sort; `query=""` honours it
if sort not empty: url += "&sort={sort}"
```
- `pct()` = Swift `addingPercentEncoding(.urlQueryAllowed)`: keeps `A-Z a-z 0-9 ! $ & ' ( ) * + , - . / : ; = ? @ _ ~`, encodes everything else (space -> `%20`, `"` -> `%22`, non-ASCII as UTF-8). Note `&`, `+`, `=` are NOT encoded (a latent bug for queries containing them). Port may use `Uri.EscapeDataString` (stricter; server accepts it).
- Sort values: `popular-today`, `popular-week`, `popular` (all time), `popular-month` (only used by For You). Recent = no `sort` param.
- After decode: drop galleries with `id <= 0`. If `clientFilter` set: keep only galleries where any of lower-cased `english`, `japanese`, `pretty` titles **contains** the filter; the rebuilt result keeps `num_pages`, `per_page` and sets `total = nil`.
- Decode errors are logged with type/key/path and rethrown.

### 4.2 `fetchGallery(id)`
`GET https://nhentai.net/api/v2/galleries/{id}` via bridge, decode `NhGallery`, throw if `id <= 0`, then `AIContentFilter.learn(from:)` (remember ids of tags whose name says AI).

### 4.3 Rate limits (client-side throttle, per bucket, per 60 s sliding window)

Only URLs whose path starts with `/api/v2/` are throttled. Rule table (anonymous / authenticated per minute), matched in this order:

| Path rule | bucket | anon | authed |
|---|---|---|---|
| prefix `/api/v2/search` | search | 10 | 20 |
| prefix `/api/v2/galleries/tagged` | tagged | 15 | 30 |
| prefix `/api/v2/galleries/popular` | popular | 8 | 8 |
| prefix `/api/v2/galleries/random` | random | 20 | 30 |
| regex `^/api/v2/galleries/\d+/related` | related | 12 | 30 |
| regex `^/api/v2/galleries/\d+/favorite` | favorite | 15 | 15 |
| regex `^/api/v2/galleries/\d+/?$` | gallery | 20 | 45 |
| regex `^/api/v2/galleries/?$` | list | 15 | 30 |
| prefix `/api/v2/tags/ids` | tagids | 15 | 15 |
| prefix `/api/v2/favorites` | favorites | 15 | 15 |
| prefix `/api/v2/blacklist` | blacklist | 45 | 45 |
| prefix `/api/v2/user` | user | 45 | 45 |

Algorithm: `limit = max(1, (authed ? authed : anon) - 1)` (one request headroom). Loop: drop timestamps older than 60 s; if `count < limit` append now and proceed; else `wait = max(0.2, 60 - (now - oldest) + 0.1)` s, publish `NhRateLimitStatus { bucket, waitingUntil = now + wait }` (shown in For You), sleep, clear the status when `waitingUntil <= now + 0.2`, repeat. "authed" = an Authorization header will be sent.

### 4.4 Timeouts / retries / concurrency summary

| Item | Value |
|---|---|
| Bridge init | 30 s timeout waiting for the first non-challenge `didFinish` |
| Public GET (`fetch`) | up to 3 tries: HTTP 429 -> sleep 5 s then 10 s; 401 with auth header -> drop auth for **600 s** and retry anonymously (doesn't consume a try); other non-200 -> throw `URLError(status)` |
| Authenticated GET | per header attempt: on 429 sleep 10, 20, 30 s (3 retries) then throw |
| Direct API/HTML session | timeout 15 s, cookies disabled (Cookie header set manually) |
| CDN session | timeout 15 s, max 6 connections/host, cookies disabled |
| Cover/thumb "light" fetch | shared default session (60 s), same headers |
| CDN fallback pauses | 300 ms between fallback hosts (page images), 500 ms (`fetchImageData`) |
| List enrichment | sequential, 1.5 s between galleries, +3 s after an error |
| Favorites HTML pages | 1 s between pages; legacy per-id resolution 200 ms apart |
| Detail thumb prefetch | batches of 3 in parallel, 300 ms between batches, first 100 pages |
| Reader | current page + ±5 pages preloaded (skipped when Eco mode is on) |
| Bridge concurrency | single WebView on the UI thread; JS calls interleave freely; only the rate limiter paces them |

---

## 5. WebView bridge (`NhentaiWebBridge`, singleton, UI thread)

### 5.1 Lifecycle
- State: `webView` (1x1, off-screen, never in the view tree), `isReady`, `isInitializing`, an init continuation, a list of waiters, a 30 s timeout task.
- Data store: `WKWebsiteDataStore.default()`; **shared with every other nhentai WebView** (login, CDN verify, favorites render, favorite click). Port: one `CoreWebView2Environment` + one user-data folder for all nhentai WebView2 instances so cookies are shared.
- `initialize()`:
  1. If `isReady` return. If `isInitializing`, wait for the running init to finish (success or failure), return.
  2. Create the WebView (`customUserAgent = platformUA` on iOS).
  3. Cookie seeding: read all cookies of the store whose domain contains `nhentai`. If the Keychain cookie string (`nh_cookies`) exists, split by `"; "`, split each on the first `=`; for each name **not already in the store** and **not** `access_token`/`refresh_token`, add cookie `{name, value, domain ".nhentai.net", path "/", secure}`. (Login tokens are never re-injected from this copy: they rotate, a stale copy would be sent instead of the real one and cause 401.)
  4. `ensureAuthCookies()` (5.5).
  5. If the store has an `access_token` cookie (domain contains nhentai), save its value as `nh_api_token`.
  6. Load `https://nhentai.net/`; start the 30 s timeout (on timeout: `isReady = false`, resume everyone; next fetch retries init).
- `didFinish` (only while init is pending): evaluate `document.title`. Challenge if lower-cased title contains `just a moment`, `cloudflare` or `checking` -> keep waiting (next `didFinish` or timeout). Otherwise: log `document.cookie` names (never values), `finishInitialization(ready: true)`, then after **2.5 s** `persistAuthCookies()` (the site script may rotate tokens on load).
- `didFail` / `didFailProvisionalNavigation` during init: `finishInitialization(ready: false)` (offline launch must stay recoverable).
- `finishInitialization(ready)`: cancel timeout, set flags, resume the continuation once (nil it first) and all waiters.
- `reset()`: stop loading, drop the WebView, `finishInitialization(false)`. Called after login is detected and after CDN verification succeeds.
- Every public method calls `initialize()` if not ready and throws `cannotConnectToHost` if still not ready.

### 5.2 Core request JS (`rawRequest`), evaluated with `callAsyncJavaScript` in the page world

Arguments: `targetUrl` (string), `auth` (string, `""` = none), `method` (`GET`/`POST`/`DELETE`).
```js
try {
    const headers = {'Accept': 'application/json'};
    if (auth) headers['Authorization'] = auth;
    const response = await fetch(targetUrl, {method: method, credentials: 'include', headers: headers});
    const text = await response.text();
    return JSON.stringify({status: response.status, body: text});
} catch (e) {
    return JSON.stringify({status: 0, body: String(e && e.message || e)});
}
```
Result is parsed as `{status:Int, body:String}`; a parse failure throws `badServerResponse`. A body is returned as UTF-8 bytes.

**WebView2 equivalent:** `ExecuteScriptAsync` does not await promises. Use `CoreWebView2.CallDevToolsProtocolMethodAsync("Runtime.evaluate", {"expression": "(async (targetUrl, auth, method) => { ...body... })(<json args>)", "awaitPromise": true, "returnByValue": true})` and read `result.value`; or wrap in an async IIFE that posts `{id, result}` via `window.chrome.webview.postMessage` and correlate by id. Inject arguments as JSON literals (`JsonSerializer.Serialize`) to avoid injection.

### 5.3 Authorization header formats
- `Key <api_key>`: user-generated API key (never expires/rotates). Preferred everywhere.
- `User <access_token>`: the website's login JWT (value of the `access_token` cookie, URL-decoded).
- `Bearer` is rejected by the API as malformed (do not use).

### 5.4 Public GET: `fetch(url, cookieOnly = false)`
1. Header = `cookieOnly ? nil : publicAuthHeader()`, where `publicAuthHeader()`: nil if now < `publicAuthOffUntil`; else `Key <apiKey>` if saved; else `User <token>` from `cookieAccessToken()`; else nil.
   `cookieAccessToken()`: store cookies named `access_token`, domain contains `nhentai`, non-empty; sort host-only (domain not starting with `.`) first, then latest expiry first; take the first; percent-decode.
2. Up to 3 attempts: throttle -> rawRequest GET -> log (`GET <last 80 chars>: status size ms [auth]`):
   - 200 -> return body.
   - 401 with header -> `publicAuthOffUntil = now + 600 s`, header = nil, retry.
   - 429 and attempt < 2 -> sleep `(attempt+1)*5` s, retry.
   - else log first 200 chars of body, throw error with the HTTP status code.

### 5.5 Login-cookie persistence (the tokens are session cookies)
`authCookieNames = ["access_token", "refresh_token"]`. WebKit (and WebView2) drop session cookies at process exit, silently logging the bridge out.

`ensureAuthCookies()` for each name:
- If a non-empty store cookie exists: if it has no expiry, re-set a copy with `expires = now + 30 days` (remove discard / max-age). Done.
- Else restore from the Keychain backup record (`nh_auth_cookies`): `value`; domain: if record domain starts with `.` set it, else make a host-only cookie for `https://nhentai.net/`; `path` from record; `HttpOnly` if record `httpOnly == "1"`; secure; expires now + 30 days. Log `restored <name> from backup (len=N)`.
- Else from the legacy cookie string (`nh_cookies`, `name=value` part): host-only for nhentai.net; `refresh_token` gets HttpOnly. Log "old backup".
- Else log `<name> missing and no backup`.

`persistAuthCookies()`: back up current store cookies with those names (`saveAuthCookies`), then `ensureAuthCookies()` again (turns fresh session cookies into persistent ones). Called 2.5 s after ready, after a successful authenticated call, after a successful site refresh.

`pruneDuplicateAuthCookies()`: for each auth name, if a host-only cookie exists, delete every domain cookie (`.nhentai.net`) of the same name (stale app-written copies).

### 5.6 Token candidates (`accessTokenCandidates`)
Ordered, de-duplicated, each percent-decoded: store `access_token` cookies (host-only first, then by expiry desc) -> `access_token=` parts of `document.cookie` -> Keychain `nh_api_token`.

### 5.7 Site refresh JS (`siteRefresh`)
```js
try {
    const r = await fetch('/auth/refresh', {method: 'POST', credentials: 'include'});
    const t = await r.text();
    let shape = 'len=' + t.length;
    try { const j = JSON.parse(t); shape = 'keys=' + Object.keys(j).join(','); if (j.error || j.detail) shape += ' error=' + String(j.error || j.detail).slice(0, 120); } catch (e) {}
    return JSON.stringify({status: r.status, shape: shape});
} catch (e) { return JSON.stringify({status: 0, shape: String(e && e.message || e)}); }
```
Success = 2xx; then `persistAuthCookies()`. The server sets a new `access_token` cookie.

### 5.8 API refresh JS (`refreshAccessToken`, last resort)
refresh_token taken from `document.cookie` (`refresh_token=` part); if absent (HttpOnly), from the store (non-empty, latest expiry). Argument `rt`:
```js
try {
    const resp = await fetch('https://nhentai.net/api/v2/auth/refresh', {
        method: 'POST',
        headers: {'Content-Type': 'application/json'},
        body: JSON.stringify({refresh_token: rt}),
        credentials: 'include'
    });
    const text = await resp.text();
    return JSON.stringify({status: resp.status, body: text});
} catch(e) {
    return JSON.stringify({status: 0, error: e.message});
}
```
On 200 with `access_token` in the JSON body: set host-only secure cookies `refresh_token` (if returned) and `access_token` for `https://nhentai.net/`, path `/`; return the new token.

### 5.9 Authenticated GET: `fetchAuthenticated(url)` (favorites, blacklist)
1. init; `ensureAuthCookies`; `pruneDuplicateAuthCookies`; `logAuthState("before")` (diagnostics: cookie names/domains/httpOnly/len/expiry, page URL + title, `document.cookie` names, each token candidate's length and JWT expiry, Keychain flags; **never values**).
2. `last = AuthFetchError(401, "no access_token cookie - not logged in")`; a `tried` set prevents re-sending the same header.
3. `attempt(header)`: throttle (authed) -> GET; while 429 and retries < 3: sleep 10*(retries+1) s and repeat; 200 -> return data; else record `last`; if still 429 throw.
4. Order: (0) `Key <apiKey>` if saved; (1) every candidate as `User <token>` (on success: save token to Keychain + `persistAuthCookies`); (2) `siteRefresh()` then all candidates again; (3) `refreshAccessToken()` then `User <new>`; (4) diagnostic probe `GET /api/v2/user` with the first candidate (status logged only); throw `last`.

`AuthFetchError.errorDescription` (shown to the user):
| status | text |
|---|---|
| 401, 403 | `nhentai rejected the login (HTTP {s}). Log in to nhentai again in Settings.` |
| 429 | `nhentai rate limit (HTTP 429). Wait a minute and try again.` |
| 0 | `nhentai request failed: {detail}` |
| other | `nhentai returned HTTP {s}` |

JWT expiry helper (logs only): split on `.`; payload base64url-decoded; `exp` -> `JWT valid for N min` / `JWT EXPIRED N min ago` / `not a JWT` / `JWT (unreadable)` / `JWT without exp`.

### 5.10 Authenticated POST/DELETE: `sendAuthenticated(url, method)`
Headers list: `Key <apiKey>` (if any), `User <cookieAccessToken>` (if any). For each: throttle, request; 2xx -> return body; 429 -> throw; else continue. If last status was 401 and `siteRefresh()` succeeds and a cookie token exists -> one more try with `User <token>`. Else throw `last` (default `401 "no API key or login"`).

### 5.11 `checkAPIKey(key)` -> `GET /api/v2/user` with `Key <key>`; returns HTTP status, 0 on error.

### 5.12 Favorite via page click (`toggleFavoriteViaPage(galleryId)`, fallback for "add")
- New WebView 375x812, shared store, iPhone UA. Up to 3 loads of `https://nhentai.net/g/{id}/`, each waiting for a non-challenge `didFinish` (challenge = title contains `just a moment`/`cloudflare`) or 15 s timeout or failure. If `document.title` contains `429`: sleep `attempt*5` s and reload. After 3x 429: return false.
- Poll every 500 ms, up to 24 times (12 s): `return !!document.querySelector('#favorite') || !!document.querySelector('button:has(i.fa-heart)');`
- Click JS:
```js
const btn = document.querySelector('#favorite') || document.querySelector('button:has(i.fa-heart)');
if (!btn) return JSON.stringify({success: false, method: 'none'});

const isDisabled = btn.classList.contains('btn-disabled') || btn.disabled;
const text = btn.textContent?.trim()?.substring(0, 60) || '';

btn.click();
await new Promise(r => setTimeout(r, 2000));

return JSON.stringify({
    success: !isDisabled,
    method: isDisabled ? 'disabled' : 'click',
    buttonText: text
});
```
Returns `success`. Note it is a *toggle* click (only called for "add").

### 5.13 Legacy/unused bridge methods (do not port unless needed)
`post(url, csrfToken)` (`X-Requested-With: XMLHttpRequest`, `X-CSRFToken`, `Authorization: User <latest-expiry token>`) and `fetchHTML(url)` (`fetch(targetUrl, {credentials:'include'})`) have no live callers on iOS (`fetchHTML` is used only by the non-UIKit favorites path).

---

## 6. Cookie / credential storage (`NhentaiCookieManager`)

Keychain generic-password items, **service `com.kanayayuutou.CortEX.nhentai`**, account = key (Mac Catalyst: plain files `Documents/EhViewer/nh_creds/<key>.dat`).

| Key | Content |
|---|---|
| `nh_cookies` | `"name=value; name=value"` string of all cookies whose domain contains `nhentai.net` (written by login / CDN verification). Used as the `Cookie` header on direct requests and to seed the bridge. |
| `nh_api_token` | last known working `access_token` |
| `nh_api_key` | API key (trimmed; saving `""` deletes it) |
| `nh_auth_cookies` | JSON `{ "<name>": {"value","domain","path","secure":"0/1","httpOnly":"0/1","savedAt":"<unix>"} }` for `access_token` / `refresh_token` |

Separate store, service `com.kanayayuutou.EhViewer` (the app's main Keychain): `nh_username`, `nh_password` (user-saved login for autofill).

Functions and semantics:
- `isLoggedIn()` = `nh_cookies` exists and contains substring `sessionid`, `csrftoken` or `access_token`.
- `hasCfClearance()` = `nh_cookies` contains `cf_clearance`.
- `canUseAccount()` = `isLoggedIn() || hasAPIKey()` (gates favorite buttons, blacklist).
- `saveCookies(s)` also deletes legacy UserDefaults `lastNhCookies`, posts `nhentaiLoginStateChanged`.
- `clearCookies()` (Logout): delete `nh_cookies`, `nh_api_token`, `nh_auth_cookies`, UserDefaults `lastNhCookies`; post notification. (API key is kept. WebView cookies are NOT cleared by Logout.)
- `deleteAllCredentials()` (full app reset): delete every item of the nh service (or the fallback folder), `lastNhCookies`, post notification.
- `saveAuthCookies(cookies)`: filter auth names, domain contains nhentai, non-empty value; merge into the JSON record.
- Logs never contain values, only lengths/names.

Windows: use `Windows.Security.Credentials.PasswordVault` (resource = service, userName = key) or DPAPI (`ProtectedData`, CurrentUser) files under `%LOCALAPPDATA%\CortEX\nh_creds\`. PasswordVault has a ~2.5 KB per-credential limit; the cookie string / JSON can exceed it, so prefer DPAPI files.

---

## 7. Image URLs and fetching

CDN hosts: images `i`, `i1`, `i2`, `i3` (`https://{host}.nhentai.net/...`), thumbnails `t`, `t1`, `t2`, `t3` (and `t4`, `t5` in `fetchThumbImage(galleryId:...)`).

`safeCDNURL(host, path)`: `https://{host}.nhentai.net/{path}`; if that is not a valid URL, percent-encode the path (keeping `/`) and retry.

### 7.1 URL builders

| Function | Result |
|---|---|
| `imageURL(mediaId, page, ext, path?)` | path ? `https://i.nhentai.net/{path}` : `https://i.nhentai.net/galleries/{mediaId}/{page}.{ext}` (page is 1-based) |
| `thumbURL(mediaId, page, ext, path?)` | path ? `https://t.nhentai.net/{path}` : `https://t.nhentai.net/galleries/{mediaId}/{page}t.{ext}` |
| `coverURL(mediaId, ext, path?)` | path ? `https://t.nhentai.net/{path}` : `https://t.nhentai.net/galleries/{mediaId}/cover.{ext}` |
| `cardCoverURL(gallery)` (list/favorites covers, also the image-cache key reused by lock screen/wallpaper) | `thumbnailPath` -> `https://t.nhentai.net/` + pct(thumbnailPath, path-allowed); else `images.cover` -> `coverURL(media_id, cover.ext, cover.path)`; else (media_id non-empty) `https://t.nhentai.net/galleries/{media_id}/thumb.webp`; else nil |

### 7.2 HTML/error detection (`isHTMLResponse`)
Valid image if the first 12 bytes match PNG (`89 50 4E 47`), JPEG (`FF D8 FF`), GIF (`47 49 46`) or WebP (`52 49 46 46 .. .. .. .. 57 45 42 50`). Otherwise it's HTML if the first byte is `<`. A fetch "succeeds" only if status 200, non-empty, not HTML.

### 7.3 Request headers for CDN
`User-Agent: <UA>`, `Cookie: <nh_cookies>` (if any), `Referer: https://nhentai.net/`. No automatic cookie handling.

### 7.4 Full page image (`fetchPageImage(galleryId, mediaId, page, ext, path?, onProgress?)`)
1. If `path`: try `i`, `i1`, `i2`, `i3` with that path.
2. CDN discovery: (cache per galleryId) direct GET `https://nhentai.net/g/{id}/1/`; regex `https?://([a-z0-9]+)\.nhentai\.net/galleries/\d+/\d+\.\w+` -> host; thumb host = host with `i`->`t`. Try `https://{host}.nhentai.net/galleries/{mediaId}/{page}.{ext}`. (Usually finds nothing: the site is an SPA.)
3. Fallback loop over `i, i1, i2, i3` with `galleries/{mediaId}/{page}.{ext}`, 300 ms between hosts; on success cache the host for the gallery. On the first host's failure, log status + first 200 bytes.
4. Throw `badServerResponse`.
Progress: KVO on task progress (when Content-Length is known), throttled to ~2 % steps, reported 0..1.

`candidateImageURLs(galleryId, mediaId, page, ext, path?)` (for downloads): `[i,i1,i2,i3 + path]` (if path) + discovered host URL + `[i,i1,i2,i3 + galleries/{mediaId}/{page}.{ext}]`.

### 7.5 Thumbnail (reader, `fetchThumbImage(galleryId, mediaId, page, ext, thumbPath?)`)
1. thumbPath on `t`, then `t1`..`t5`. 2. `t` + `galleries/{mediaId}/{page}t.{ext}`. 3. `t1`..`t5` with the same. Throw.

### 7.6 Thumbnail (detail grid, `fetchThumbImage(mediaId, page, ext, path?)`) and cover (`fetchCoverImage(galleryId, mediaId, ext, path?)`)
- Strip v2 double extension: if path ends with `.webp.webp`, `.jpg.jpg`, `.png.png`, `.gif.gif`, drop the last `.ext`.
- If path: try `t, t1, t2, t3` + path.
- Then extensions `[ext] + [jpg, webp, png minus ext]` on host `t`: thumbs `galleries/{mediaId}/{page}t.{e}`, covers `galleries/{mediaId}/cover.{e}`.
- Uses the "light" fetch (shared session, same headers).

### 7.7 Cover loading in cards (`NhentaiCardView`, `NhentaiGridCellView`, `NhentaiCoverView`)
- URL key = `cardCoverURL`. Memory/disk `ImageCache` hit -> show `CoverTrimmer.trimmed(img)`.
- Else fetch `fetchCoverImage(id, media_id, ext = cover.ext ?? "jpg", path = thumbnailPath ?? cover.path ?? "galleries/{media_id}/thumb.webp")`, decode off-thread, trim, store in `ImageCache` (thumb tier) under the key. Card/grid views retry once after a random 2-4 s delay; `NhentaiCoverView` does not retry.
- `CoverTrimmer`: removes near-uniform border strips (max 8 % per side) analysed on a 96-px-wide copy: luminance `(3R+6G+B)/10`; a row/column is border if at most 1/14 of its pixels differ from the strip median by more than 36; crop +1 analysed pixel; reject if the crop would leave less than half the width/height.

### 7.8 Detail cover
Key = `https://t.nhentai.net/{thumbnailPath}` (not encoded) or `coverURL(...)`; use cache if present; else `fetchCoverImage(..., cover.ext, cover.path)` (no trimming).

### 7.9 Thumb cache key
`nhthumb://{mediaId}/{page1based}` (mediaId host-percent-encoded if needed; fallback `nhthumb://invalid/{page}`). Thumbs decoded and downscaled to max 300 px on a dedicated serial queue.

---

## 8. Browse list (Gallery tab, nhentai source)

### 8.1 Host screen (`GalleryListView`)
- Title `Cort:EX`. Segmented "Source" picker at top: `nhentai` (default, first) | `E-Hentai` (or `EXhentai` when E-H logged in). On iOS the two sources are pages of a swipeable pager bound to the picker (both stay alive; scroll position kept).
- Toolbar: layout toggle (icon `list.bullet` when grid, `square.grid.2x2` when list; persists `galleryListLayout` = `grid`/`list`, default `grid`), search button (`magnifyingglass`) opening `NhentaiSearchView` as an overlay (blurred material backdrop, tapping it closes; window max width 720, corner radius 28, padding 18 h / 50 v, spring animation).
- (Mac only: a search field "Search nhentai..." whose submit sets `searchText`, `isSearchActive = true`, `search()`.)
- When `excludeAIGenerated` changes: nh `refresh()`.

nhentai content (top to bottom):
1. If search active: capsule chip `[magnifyingglass] <searchText> [xmark.circle.fill]`; xmark clears search (resets form, `clearSearch()`).
2. Segmented "Sort" picker with `NhSortMode.shortLabel`: `Recent`, `Today`, `Week`, `All time`. Applies to browsing and to search results. Change -> `switchSort()`.
3. Tip (`NhentaiSearchTip`): title `nhentai Search`, message `Titles auto-wrap in quotes for phrase search. Use group:name for tag search`.
4. Scroll list (8.3).
- Overlay `Loading...` spinner when loading and empty. `onAppear`: if empty and not loading -> `loadGalleries()`.

### 8.2 `NhSortMode` (persisted in UserDefaults `nhSortMode`, default `recent`)
| rawValue | apiSort | shortLabel | label (menus) |
|---|---|---|---|
| `recent` | nil | Recent | Recent |
| `popular-today` | `popular-today` | Today | Popular today |
| `popular-week` | `popular-week` | Week | Popular this week |
| `popular` | `popular` | All time | Popular all time |

### 8.3 `NhentaiListViewModel`
State: `galleries`, `isLoading`, `hasMore = true`, `searchText`, `isSearchActive`, `sortMode`, `errorMessage` (set on failures; **not displayed** by the nh UI on iOS — the port may show it), `scrollResetToken`, `currentPage`.

- `loadGalleries()`: guard not loading; `fetchPage(1)`; `galleries = AIContentFilter.filtered(result)`; `hasMore = num_pages > 1`; page = 1; bump `scrollResetToken` (list scrolls to top; the very first bump after launch is ignored); store page 1 in `firstPageCache[cacheKey(sortMode)]`; background `prefetchSlowSorts()`; then background `enrichGalleries()`.
- `loadNextPage()`: guard not loading and hasMore; page += 1; append filtered results **de-duplicated by id**; `hasMore = page < num_pages`; on error roll page back. Then `enrichGalleries(from: oldCount)`.
- `enrichGalleries(from)`: v2 search items lack `num_pages`; for each gallery with `num_pages == 0`, sequentially `fetchGallery(id)`, re-find it by id (list may have changed), replace it, or remove it if the AI filter is on and the full data shows it is AI. 1.5 s between items, +3 s after an error. Re-check bounds every iteration.
- `search()`: `isSearchActive = true`; `loadGalleries()`.
- `refresh()`: fire `NhBlacklist.refreshIfNeeded()`; run `loadGalleries()` in an independent task (pull-to-refresh cancellation must not abort it); old list stays until replaced.
- `clearSearch()`: `searchText = ""`, `isSearchActive = false`, `refresh()`.
- First-page cache: key `"{sort.rawValue}|{isSearchActive ? searchText : ""}|{aiFilterOn}|{blacklistOn}"`. `switchSort()`: if cached < 300 s old -> show it immediately (reset page, error, scroll to top) and if > 60 s old also `refresh()`; else `refresh()`.
- `prefetchSlowSorts()` (not while searching, not re-entrant): for sorts `[popular-today, popular-week, popular, recent]` except current, skip if cached < 240 s, else fetch page 1 and cache.
- `fetchPage(page, sortOverride?)`: query = `buildQuery(includeAI)`. If the AI filter is on and server-side exclusion is still enabled: try with the AI token; return if page > 1 or results non-empty; otherwise (0 results or error, but rethrow cancellation) retry without the token, and if that returns results set `useServerAIExclusion = false` for the session. If the AI filter is off: plain query.
- `buildQuery(includeAI)`: parts = `[searchText]` (if search active and non-empty) + `[-tag:"ai generated"]` (if includeAI), joined by a space. No E-H tag translation is applied.

### 8.4 List rendering (`NhentaiScrollList`)
Grid mode (`galleryListLayout == "grid"`, the default on iPhone/iPad): columns iPhone 3, iPad 4 (flexible, spacing 10), Mac adaptive min 180 (spacing 8); grid spacing 10, padding 8 h / 8 top.
- Real cells + **80 skeleton cards** appended when `hasMore || isLoading` (each skeleton's appearance triggers `loadNextPage()`); a real cell at index >= count-4 also triggers it.
- Footer when `!hasMore` and non-empty: `Found {n}` (search active) or `{n} total`. Empty and not loading: `No galleries` (icon `photo.on.rectangle.angled`).
- Tap: reset navigation path, then push detail (next frame, so re-tapping the same gallery works). Long press 0.4 s (max 15 px movement) + medium haptic -> preview overlay (8.6).
- Pull-to-refresh -> `refresh()`. Scroll delta > 15 hides the tab bar, < -15 shows it.

List mode: vertical cards (`NhentaiCardView` inside card chrome, padding h 16, v 4), bottom spinner whose appearance calls `loadNextPage()` while `hasMore`, same footer/empty state/tap/long-press.

### 8.5 Cells
`NhentaiCardView` (list): HStack spacing 12: cover 80x110, fill, continuous corner 8, rainbow full-color corner (size 20) if `FullColorTag.isFullColor`, bottom-right pages badge `"{n}P"` (material capsule, 9 pt) when `num_pages > 0`; placeholder grey + `photo` icon. Right column (height 110): title (callout, semibold, 2 lines; secondary color if read and "gray out read" is on), row: orange tinted badge `NH` + language tag names joined by `, ` (caption2, secondary, 1 line).
`NhentaiGridCellView` (grid): card (corner 12, shadow black 8 % r6 y2): cover area aspect 2:3, fill, clipped, rainbow corner 22, pages badge font 8; below (padding 8): title caption2 medium, 2 lines with reserved space, tail truncation, dimmed if read; `NH` badge 8 pt semibold.
Read state: `ReadHistoryStore` key `nh:{id}` (UserDefaults `readHistory.v1` string array); dimming toggle `grayOutReadGalleries` (default true).
`FullColorTag.isFullColor`: any tag name containing `full color`, `full colour`, `colorized`, `colourised`, `colorised` (case-insensitive) OR tagIDs contains 20905.

### 8.6 Long-press preview overlay (`NhentaiPreviewOverlay`)
- Black 50 % backdrop (tap = dismiss). Panel (regular material, corner 16, shadow 20, max 600x600, padded): header = title (caption bold, 2 lines) + `xmark.circle.fill` close; divider; scroll area.
- If the gallery has no pages yet: spinner + `Fetching page info…` while `fetchGallery(id)` runs.
- Else adaptive grid (cells 80-120 wide, spacing 6, padding) of `NhThumbCell` for `0..<num_pages`; tap -> open reader at that page with the loaded gallery (records history `recordNhentai(gallery, page)`, closes preview). Reader route label `nhList` / `nhFavorites` / `nhHistory` / `nhDetailPreview` depending on host screen.

---

## 9. Search screen (`NhentaiSearchView`)

Form state `NhSearchForm` (kept by the parent, reopened with the last values): `keywords`, `includeTags`, `excludeTags`, `artists`, `groups`, `parodies`, `characters` (comma-separated), `category` (slug or ""), `language` (name or ""), `minPages`, `maxPages`.

Layout (navigation title `nhentai search`, inline):
| Section header | Controls |
|---|---|
| `Keywords` | TextField `Search nhentai` (no autocaps/autocorrect, submit = Search); Picker `Sort` with `NhSortMode.label` values |
| `Filters` | Picker `Language`: `Any` / `English` (`english`) / `Japanese` (`japanese`) / `Chinese` (`chinese`); Picker `Category`: `Any` / `Doujinshi` (`doujinshi`) / `Manga` (`manga`) / `Artist CG` (`artistcg`) / `Western` (`western`) / `Non-H` (`non-h`) / `Misc` (`misc`); row `Pages` with numeric fields `Min` – `Max` (70 pt, right aligned) |
| `Tags` | `Include tags` (placeholder `e.g. big breasts, glasses`), `Exclude tags` (`e.g. yaoi, netorare`); footer `Separate multiple tags with commas. All included tags must match.` |
| `Artist & series` | `Artist` (`Artist name`), `Group` (`Circle / group`), `Parody` (`Series, e.g. original`), `Character` (`Character name`) |
| (no header) | Toggle `Exclude AI-generated` (icon `cpu`, UserDefaults `excludeAIGenerated`); footer `Hides works tagged "ai generated" or with "AI" in the title. Applies to browsing and search on both sites.` |
| `Query` (only if query non-empty) | the composed query (footnote monospaced, selectable); destructive button `Reset all fields` |
| `Recent searches` (if any for hostKey `nhentai`) | rows: `displayLabel` (2 lines) + relative time; tap applies; destructive `Clear history` (trash icon) |

Toolbar: `Cancel` (close), `Search` (bold, apply). Submitting any text field applies.

Query composition (`NhSearchForm.query`, parts joined by a space):
1. trimmed keywords (as typed).
2. For each comma field: split on `,`, `、` or newline; trim; lower-case; drop empties; remove `"`; collapse internal whitespace; wrap in quotes if it contains a space. Then prefixes: include -> `tag:`, exclude -> `-tag:`, artists -> `artist:`, groups -> `group:`, parodies -> `parody:`, characters -> `character:`.
3. `category:{slug}`, `language:{name}` if set.
4. `pages:>={n}` / `pages:<={n}` if an integer > 0.
Example: `glasses tag:"big breasts" -tag:yaoi artist:foo language:english pages:>=20`.

Apply: record history (`hostKey "nhentai"`, `text = query`, no categories/languages) -> parent `applyNhentaiSearch(form, sort)` -> close.
Parent: store form; `nhVM.searchText = query`. If query empty: `isSearchActive = false`. Else `true`. Set `sortMode = sort`; if the sort did not change call `refresh()` (empty) / `search()` (non-empty) (a sort change already triggers `switchSort()`).
History tap: text + legacy categories (mapped to `category:{slug}`) + legacy languages (`language:{x}`), joined; re-recorded; applied as keywords-only form with the current sort.

Search history store: UserDefaults key `advancedSearchHistory.v1`, JSON array of `{id: UUID, hostKey, text, categories: [String], languages: [String], savedAt: Date}`; newest first; identical entries (same host/text/categories/languages) collapse to the top; max 20 per host; all-empty entries are not stored. `displayLabel` = `"text"` · categories joined `/` · languages joined `/`, or `(Empty)`.

---

## 10. Gallery detail (`NhentaiDetailView`)

Entry: push with an `NhGallery` (often a list item without pages). On appear: mark read (`nh:{id}`), `NhDetailLoader.load(id)` (only if no gallery yet or `num_pages == 0`: `fetchGallery(id)`; failures only logged, the partial gallery stays), then load cover. Navigation title = `displayTitle` (inline). Background = grouped list background; sections are card-styled group boxes. Initial favorite state = `NhentaiFavoritesCache.contains(id)`.

Layout (scroll, VStack spacing 16, padding 16):
1. **Header**: cover 120x170 (fit, corner 10; placeholder grey + spinner). Right: Japanese title (subheadline bold, 3 lines, selectable) if present; English title (caption, secondary, 2 lines, selectable) if present and different. Bottom: favorite button only if `canUseAccount()`: label `Favorited` + `heart.fill` (red) or `Favorites` + `heart` (secondary), caption, plain style.
2. **Info** group box rows (caption label secondary left, value right): `Language` (language tag names joined `, `, if any), `Pages` (num_pages), `Group`, `Artist`, `Parody`, `Category` (each if any), `ID`.
3. **Tags** group box (if tags): group by `type`, types sorted alphabetically; each: type name (caption semibold secondary) + flow layout (spacing 4) of capsule chips (caption2, padding 8x3, background color 12 % + text color): artist purple, group orange, parody green, character pink, tag blue, language teal, category brown, other gray. Tapping a chip pushes **tag search** (`NhTagSearch(type, name)`, section 11).
   Hidden "CORTEX PROTOCOL" extra (UserDefaults `cortexProtocolUnlocked`): for `character` tags, a green monospaced age badge from UserDefaults dict `cortex_character_ages` (exact name, then case-insensitive equal, then either-contains match) and a cyan magnifier that opens an in-app browser at `https://www.google.com/search?q=<pct(name + " Animecharacter Age")>`.
4. **Action buttons**:
   - `Find Chinese Version` (icon `globe.asia.australia.fill`, teal 18 % background, teal bold text, full width, corner 14) — hidden when the gallery is Chinese. Opens the version sheet (section 13).
   - `Read from start` (`book.fill`, blue gradient, white bold): record history page 0, open reader at page 0 (route `nhDetail`).
   - Download button (gid = `-id`): if downloaded -> `Downloaded` (`checkmark.circle.fill`, green 15 %); if downloading -> `Downloading {cur}/{total}` + red `Cancel` + orange progress bar; else `Download` (`arrow.down.circle.fill`, orange gradient) -> `startNhentaiDownload(gallery)` and switch to the Downloads tab.
5. **Thumbnail grid** group box titled `Pages ({num_pages})`: 3 flexible columns, spacing 4, cells 150 pt tall (`NhThumbCell`): image fill + clip, corner 4; index 0 shows the cover until its thumb loads; failed -> grey + `photo`; loading -> shimmer; bottom-right page number label (10 pt bold white on black 60 %, corner 2). Tap -> record history page index, open reader at that page.
   - Cell load: memory cache -> disk cache -> if prefetch marked it loading, poll every 150 ms up to 40 times -> network `fetchThumbImage(mediaId, page+1, page.ext, page.thumbPath)` -> decode max 300 px -> cache.
   - Prefetch (restarts when the page count changes after detail loads; cancelled when the view goes away): first `min(100, pages)`; mark all loading; 100 ms pause; disk-cache pass; then batches of 3 parallel fetches with 300 ms sleeps.

Favorite button behaviour (same in the reader top bar):
- **Remove**: set unfavorited, remove from favorites cache immediately, then `setFavorite(id, false)` (DELETE); if that fails open `https://nhentai.net/g/{id}/` in the system browser.
- **Add**: set favorited, add to cache (inserted at index 0) immediately, then `toggleFavorite(id)` = `setFavorite(id, true)` (POST; success when response `favorited == true` or the field is absent) else page-click fallback (5.12). On failure keep the UI state and show alert:
  - Title `Failed to sync to server`
  - Message `Added locally. Either complete manually in Safari, or re-authenticate to nhentai from Settings.`
  - Buttons `Complete in Safari` (open `https://nhentai.net/g/{id}/`), `Re-authenticate in Settings` (switch to the Settings tab; reader also dismisses), `Cancel`.

---

## 11. Tag search results (`NhTagSearchResultView`)

- `NhTagSearch.query` = `"{type}:{name with spaces replaced by -}"` (e.g. `tag:big-breasts`, `artist:some-artist`), `displayTitle` = `"{type}: {name}"` (navigation title, inline).
- Effective query = tag query + language query (if any) + ` -tag:"ai generated"` (if AI filter on). No sort param (date order).
- Language filter (toolbar icon `line.3.horizontal.decrease.circle`, `.fill` when active) opens a medium-height sheet `Filter`: section header `Languages to show`, rows `Japanese`, `English`, `Chinese` with checkmarks (toggle), `Clear` button when any selected; footer `Show only the selected languages (none selected = all languages).`; toolbar `Apply` (clears list, reloads) and `Close`.
  - Language query: none selected -> nothing. If `japanese` is selected or 2+ selected -> exclude the unselected ones: `-language:x` for each of {japanese, english, chinese} not selected, sorted, space-joined. Exactly one non-Japanese -> `language:{it}`.
- Rows: `NhentaiCardView` (padding h 16 v 4) + divider; tap pushes detail; long-press preview (reader route `nhDetailPreview`). Paging via bottom spinner (`hasMore && !empty`), results AI/blacklist-filtered and de-duplicated. Empty: `No results` (magnifyingglass). Initial overlay `Searching...`. Errors only logged.

---

## 12. Login / CDN verification (`NhentaiLoginView`, `NhentaiCDNVerifyView`)

### 12.1 Login sheet
- Navigation title `nhentai Login` (or `CDN Verification` while the CDN phase is not idle). Toolbar `Close`; `Done` (bold) appears once login is detected.
- Full-screen visible WebView (shared store, iPhone UA on iOS) loading `https://nhentai.net/login/`. Loading overlay: spinner on thin material while loading and CDN phase idle.
- On every `didFinish` (not in CDN phase):
  1. If URL path contains `/login`: autofill (12.3).
  2. `extractAndSaveCookies`: all store cookies whose domain contains `nhentai.net`; `cookieString = "n=v; n=v"`.
     - If `cf_clearance` present: mark captured, `saveCookies(cookieString)`.
     - Real session = has `sessionid` or `access_token`. If so: `saveToken(access_token value)` (if present), `saveCookies`, `saveAuthCookies`, run storage-token scan (12.4), set `loginDetected = true` (-> `NhentaiWebBridge.reset()`), and after 1 s start CDN verification if not already in it and `cf_clearance` not captured.
     - Else log anonymous cookie names.
- CDN phase overlays: verifying = spinner, `Verifying CDN...` (headline), `Solving Cloudflare challenge` (caption), current status text (`Verifying CDN domains...` / `Verifying {domain}...`); done = green `checkmark.circle.fill` 48 pt, `CDN Verified`, `Image download is now available`, auto-return to idle after 1.5 s. (No UI for the `failed` phase.)

### 12.2 CDN verification (also standalone sheet `NhentaiCDNVerifyView`, title `CDN Verification`, toolbar `Close`, starts immediately, dismisses 2 s after `CDN Verified`)
Domains in order: `i.nhentai.net`, `t.nhentai.net`. For each: load `https://{domain}/`; on `didFinish` check `document.title` (challenge if it contains `just a moment`, `cloudflare`, `checking`):
- challenge: after 3 s extract cookies; if `cf_clearance` captured -> next; else after 5 s more extract -> next.
- no challenge: extract -> next.
- navigation errors: extract -> next.
Next domain after a 1 s pause. Finish: extract once more; if `hasCfClearance()` (from the saved string) -> phase done + `NhentaiWebBridge.reset()`; else phase failed.
Extract: cookies with domain containing `nhentai.net`; if any `cf_clearance` -> `saveCookies(string)` + `saveAuthCookies`; else if `sessionid`/`csrftoken` present -> `saveCookies(string)`.

### 12.3 Credential autofill (never submits)
Reads `nh_username` / `nh_password` (app Keychain). If both empty, skip. Escapes `\` -> `\\` and `'` -> `\'`, then runs (with delays 0.2, 0.8, 1.8, 3.0 s, stopping when the result starts with `up` and does not end with `:0,0`):
```js
(function(){
    var u = document.querySelector('input[name="username_or_email"]') || document.querySelector('input[name="username"]') || document.querySelector('input[type="text"]') || document.querySelector('input[type="email"]');
    var p = document.querySelector('input[name="password"]') || document.querySelector('input[type="password"]');
    if (u) {
        u.focus();
        u.value = '<USERNAME>';
        u.dispatchEvent(new Event('input', { bubbles: true }));
        u.dispatchEvent(new Event('change', { bubbles: true }));
    }
    if (p) {
        p.focus();
        p.value = '<PASSWORD>';
        p.dispatchEvent(new Event('input', { bubbles: true }));
        p.dispatchEvent(new Event('change', { bubbles: true }));
    }
    return (u ? 'u' : '') + (p ? 'p' : '') + ':' + (u ? u.value.length : 0) + ',' + (p ? p.value.length : 0);
})();
```
Port: inject values with `JsonSerializer.Serialize` instead of manual escaping. The user solves Cloudflare and presses the login button themselves.

### 12.4 Storage-token scan (insurance)
```js
(function() {
    var result = {};
    for (var i = 0; i < localStorage.length; i++) {
        var key = localStorage.key(i);
        if (key.toLowerCase().includes('token') || key.toLowerCase().includes('auth') || key.toLowerCase().includes('user')) {
            result['ls_' + key] = localStorage.getItem(key);
        }
    }
    for (var i = 0; i < sessionStorage.length; i++) {
        var key = sessionStorage.key(i);
        if (key.toLowerCase().includes('token') || key.toLowerCase().includes('auth') || key.toLowerCase().includes('user')) {
            result['ss_' + key] = sessionStorage.getItem(key);
        }
    }
    return JSON.stringify(result);
})()
```
The first entry whose key contains `token` with a non-empty value is saved as `nh_api_token`.

### 12.5 Settings > nhentai (three sections)
Section `nhentai`:
- Logged in: orange `checkmark.circle.fill` + `Logged in`; destructive `Logout` (`clearCookies()`).
- Not logged in: `xmark.circle.fill` + `Not logged in`; button `Log in to nhentai` (opens login sheet). State refreshes on `nhentaiLoginStateChanged` and when the sheet closes.
- CDN row: `shield.checkered` green `CDN Verified` / `exclamationmark.shield` orange `CDN Not Verified`; button `CDN Auth (for image DL)` (orange if not verified) opens `NhentaiCDNVerifyView`.

Section header `nhentai API key`:
- If saved: green `key.fill` + `API key saved` (+ spinner while checking), `Test API key`, destructive `Remove API key`.
- SecureField placeholder `Replace with a new API key` / `Paste your API key`; `Save API key` (disabled when empty or checking).
- Save: `checkAPIKey`; 200 -> save, clear input, status `Works: key saved`, force blacklist refresh; 401/403 -> `nhentai rejected this key (HTTP {s}). It was not saved.`; 0 -> `Couldn't reach nhentai. Try again.`; other -> `nhentai returned HTTP {s}. The key was not saved.`
- Test: `Works` / `Couldn't reach nhentai` / `nhentai rejected the key (HTTP {s})`. Status text green if it starts with `Works`, else orange.
- Link `Create an API key on nhentai.net` -> `https://nhentai.net/user/settings#apikeys`.
- Toggle `Hide my blacklisted tags` (UserDefaults `nhHideBlacklisted`, default on).
- Footer: `Used for favorites sync, the favorite button and nhentai's higher rate limits; the website login stays as a fallback. The key is stored in the iPhone Keychain and never shown in logs. The blacklist is the one set on your nhentai account.` (Windows: say "Windows credential store".)

Section header `nhentai login info`: TextField `Username or email`; password SecureField/TextField `Password` with eye toggle; `Save` (prominent; shows `Saved ✓` for 2 s; disabled when both empty) stores `nh_username`/`nh_password`; destructive `Clear`; `Copy Username` / `Copy Password` (clipboard) when non-empty. Footer `When saved, fields are auto-filled when the login screen opens. Cloudflare bypass and pressing the login button are manual.`

---

## 13. "Find Chinese Version" (`NhVersionFinder`, `NhVersionResultsView`)

- Shown on the detail page unless `isChinese(g)`: language tag names (lower-cased) contain `chinese`, or `tagIDs` contains 29963.
- `cleanTitle(raw)`: replace with a space every match of `\[[^\]]*\]`, `\([^)]*\)`, `\{[^}]*\}`, `【[^】]*】`; cut at the first `|`; replace `"` with space; collapse whitespace.
- `titles(g)`: cleaned `pretty`, `english`, `japanese` (in that order), keep those with length >= 3, unique; use the first 2.
- Search: for language in `["chinese", "english"]`: queries per title: (if an artist tag exists, first one) `"{title}" artist:"{artist}" language:{language}`, then `"{title}" language:{language}`. Run each with `search(q, page 1, sort nil)`; hits = results excluding the source id; first non-empty -> return `(language, hits)`. Stop on cancellation. Nothing -> `("", [])`.
- Sheet: navigation title `Translated versions`, toolbar `Close`; while searching `Searching…`; empty: `No translated version found` (icon `globe`) + `Searched nhentai for a Chinese or English version of this work by its title.`; else a list with header `Chinese versions` or `No Chinese version found. English versions:` of `NhentaiCardView` rows pushing detail inside the sheet.

---

## 14. Deleted-gallery recovery (E-Hentai detail page)

Triggered in the E-Hentai gallery detail when the gallery is removed (page count 0 or `EhError.galleryRemoved`). Screen (VStack spacing 16, padding):
- Red `trash.circle.fill` 50 pt; headline `This gallery has been removed from E-Hentai`; E-H title (caption, secondary, 2 lines, centered, selectable) + copy button (`doc.on.doc` -> green `checkmark.circle.fill` for 1.5 s) copying the title.
- Tip `Recover Removed Gallery` / `Auto-search across nhentai, nyahentai, hitomi.la. Copy title for manual search`.
- Divider. nhentai block:
  - Idle: orange button `Search on nhentai` (magnifyingglass, headline, max width 260, corner 12).
  - Searching: `Searching nhentai...`.
  - Results: orange subheadline bold `Found on nhentai`; up to **5** results, each a row: cover 50x70 (corner 4; `coverURL(media_id, cover.ext)` with no path, only if `images.cover` exists), title (caption, 2 lines), `{num_pages} pages` (caption2), orange `book.fill`. Tap -> `Loading...` spinner, `fetchGallery(id)` (on failure use the list item) -> open the nhentai reader full screen (route `nhDetail`).
  - Errors are only logged; with no results (error or empty) the idle `Search on nhentai` button shows again.
- Divider. Purple button `Search on nyahentai.one` (`safari`, max width 280) -> system browser `https://nyahentai.one/?s={pct(query)}`. Pink button `Search on hitomi.la` -> `https://hitomi.la/search.html?{pct(query)}` (query directly after `?`, no key; hitomi decodes `location.search`).
- `query` = `NhentaiClient.buildSearchQuery(E-H title)`: remove `\[[^\]]*\]` and `\([^)]*\)`, cut at the first `|`, trim. Empty query -> do nothing. `pct` = urlQueryAllowed encoding (4.1). The nhentai search uses `search(query)` (so non-namespaced text gets quoted + client title filter).

---

## 15. Favorites (Favorites tab, nhentai source)

### 15.1 Cache (`NhentaiFavoritesCache`)
- Files: `Documents/EhViewer/nh_favorites_cache.json` (JSON array of `NhGallery`, encoding 3.1) and `Documents/EhViewer/nh_favorites_timestamp.txt` (ISO-8601 of last save). Windows: `%LOCALAPPDATA%\CortEX\EhViewer\...`.
- In-memory list + id set under a lock; decoding happens outside the lock; warm-up in background at app launch.
- `save(list)` writes both files, updates memory, increments an observable `version` on the UI thread.
- `addToCache(g)`: insert at index 0 if absent, save. `removeFromCache(id)`: remove, save. `contains(id)`.
- `lastUpdatedText`: `Not fetched` / `Just now` (<60 s) / `{m} min ago` / `{h} h ago` / `{d} d ago`.
- Order = server order (favorite date, newest first).

### 15.2 Favorites screen (nh part)
- Segmented `Source` picker: `nhentai` (default) | `E-Hentai`. Switching clears the search text and reloads nh from cache. Navigation title `Favorites`; toolbar wallpaper button (`rectangle.grid.3x2.fill`). Search field prompt `Search favorites...`.
- Status bar (when list non-empty or cache file exists): `{n} items`, orange `(Cache)` when not loading and cache exists, `Updated: {lastUpdatedText}`, spacer, spinner + `Loading...` when syncing, `Sort` menu (`arrow.up.arrow.down`) with `Date added (newest)` (server order), `Date added (oldest)` (reversed), `Title` (case-insensitive by displayTitle), checkmark on current; refresh button (`arrow.clockwise`, disabled while syncing) -> sync; log button (`doc.text.magnifyingglass`) -> `Sync log` sheet.
- Tip `Sync Favorites` / `Tap ↻ to sync nhentai favorites. Cached for instant display next time` (icon `heart.circle`).
- Error banner when sync failed but a list is shown: orange triangle + message + `Details` (opens sync log).
- States: syncing and empty -> `Syncing nhentai favorites...`; empty + `canUseAccount()` -> `No nhentai favorites` (heart) + error text + buttons `Sync from Server` (prominent) and `Show sync log`; empty + no account -> `nhentai Not Logged In` (`person.crop.circle.badge.exclamationmark`) + `Please log in to nhentai from Settings` + `Show sync log`.
- List (inset grouped, cards): filtered by search (case-insensitive substring of displayTitle, englishTitle or pretty) and sorted; a green `checkmark.circle.fill` overlay top-right for ids confirmed by the last successful sync; tap -> detail; long press -> preview (reader route `nhFavorites`). Pull-to-refresh -> sync. Loads from cache on appear and whenever the cache `version` changes. **No automatic sync**; only manual.

### 15.3 Sync algorithm (`syncNhFavorites`)
1. `isLoading = true`, clear error, snapshot the current cache.
2. Try `fetchAllFavoritesViaAPI()`: page = 1..: `fetchAuthenticated("https://nhentai.net/api/v2/favorites?page={p}")`, decode `NhSearchResult`, drop `id <= 0`, `hasNext = page < num_pages`; append de-duplicated by id; stop when `!hasNext` or page empty (rate limiter paces at 14/min). `ids` = result ids; `listItems[id]` = list item.
3. If the API throws: remember `apiError`; fallback `NhentaiFavoritesFetcher.fetchAllFavoriteIds()` (15.4). If that throws too: rethrow `apiError` (or its error).
4. If `ids` empty and `apiError` exists: error `Couldn't load favorites: {apiError description}`, restore snapshot, clear synced set, stop.
5. If `ids` empty and the snapshot is non-empty: error `Sync failed (keeping cached favorites)`, restore snapshot, clear synced set, stop.
6. Synced set = ids. Build the list in server order: cached gallery if present (keeps full data) -> else API list item -> else `fetchGallery(id)` (skipped on failure). Every 10 items and at the end: publish + save cache. Finally save + publish.
7. Any thrown error: `Sync failed: {description} (keeping cached favorites)`, restore snapshot, clear synced set.
(The non-UIKit path just uses `fetchAllFavorites()` = API page loop with HTML fallback per page.)

### 15.4 HTML / rendered fallback (`NhentaiFavoritesFetcher`)
`fetchAllFavoriteIds()`: page 1..; de-dup across pages; stop when `!hasNext` or no ids; 1 s between pages.
`fetchFavoritePage(p)`:
1. `bridge.fetch("https://nhentai.net/favorites/?page={p}", cookieOnly: true)`; on error -> rendered page.
2. If HTML contains `Abandon all hope` or `name="username"` -> login page -> return `([], false)`.
3. ids = regex `/g/(\d+)/` unique in order. `hasNext` = contains `rel="next"` or `class="next"` or `page={p+1}`.
4. If no ids (SPA renders client-side) -> rendered page.
`fetchRenderedFavoritePage(p, timeout 20 s)`: off-screen WebView 390x844 (shared store, iPhone UA), load `https://nhentai.net/favorites/?page={p}`; every 700 ms run (argument `pg`):
```js
const links = Array.from(document.querySelectorAll('a[href*="/g/"]'));
const ids = [];
for (const a of links) {
    const m = (a.getAttribute('href') || '').match(/\/g\/(\d+)/);
    if (m) { const id = parseInt(m[1]); if (!ids.includes(id)) ids.push(id); }
}
const next = !!document.querySelector('a.next, .next a, a[rel="next"], a[href*="page=' + (pg + 1) + '"]');
const text = document.body ? document.body.innerText : '';
return JSON.stringify({
    ids: ids, hasNext: next, url: location.href, title: document.title,
    login: location.pathname.startsWith('/login') || !!document.querySelector('input[name="password"], input[type="password"]'),
    empty: /no favorites|you have no|haven't favorited|nothing here/i.test(text),
    ready: document.readyState
});
```
Rules: title containing `just a moment` -> keep polling; `login == true` -> throw `AuthFetchError(401, "favorites page asked for login")`; ids non-empty -> return; `empty && ready == "complete"` 3 polls in a row -> return empty; deadline -> return empty.
(The class's navigation-delegate extraction methods `extractIds` / `extractGalleryIds` / `fallbackExtract` are dead code: no delegate is attached. Don't port.)

### 15.5 Sync log
Always-on ring buffer (400 lines, `HH:mm:ss [category] message`) of categories `nhFav, nhBridge, nhAuth, BioAuth, ForYou, nhLoad, Translation`, prefixed with `Build: <tag>`. Sheet `Sync log` with `Close`, `Refresh`, destructive `Clear`, copy. Never contains cookie/token values.

### 15.6 Backup (favorites export/import JSON)
`nhentaiEntries: [{id, mediaId, titleEnglish?, titleJapanese?, titlePretty?, numPages, tags?: [tag names]}]` (optional field of the backup file). Import adds missing ids as `NhGallery(id, media_id, title, images: NhImages(pages: [], cover: nil, thumbnail: nil), num_pages, tags: nil)` appended to the cache.

---

## 16. AI filter and blacklist

### 16.1 `AIContentFilter` (UserDefaults `excludeAIGenerated`, default false)
- Server token for nhentai queries: `-tag:"ai generated"`.
- `isAITagName(n)`: lower-cased contains `ai generated`, `ai-generated` or `ai_generated`.
- `titleLooksAIGenerated(t)`: regex `(?<![A-Za-z])(AI|ＡＩ)(?![A-Za-z])` (case-sensitive) OR `(?<![A-Za-z])ai[ _-]?(generated|gen|art)(?![A-Za-z])` (case-insensitive).
- `isAIGenerated(g)`: any tag name AI; or any `tagIDs` in learned ids (`{145703}` ∪ UserDefaults `aiGeneratedTagIDs.nhentai`); or any title (english/japanese/pretty) matches.
- `learn(from: fullGallery)`: add ids of AI-named tags to `aiGeneratedTagIDs.nhentai`.
- `filtered(list)`: drop blacklisted (if blacklist active) and AI (if enabled).

### 16.2 `NhBlacklist`
UserDefaults: `nhBlacklistIDs` ([Int]), `nhBlacklistFetchedAt` (unix double), `nhHideBlacklisted` (Bool, default true). `activeIDs` = ids if enabled else empty. `isBlacklisted(g)` = any `tagIDs` in ids. `refreshIfNeeded(force)`: requires `canUseAccount()`; skip if < 1800 s since last (unless forced); stamp time first; `fetchAuthenticated(".../api/v2/blacklist/ids")` -> `[Int]` -> store. Called on list refresh, For You refresh, after saving an API key (forced).

---

## 17. For You tab (nhentai only)

`ForYouRecommender.recommend(recentlyShown)` -> 6 galleries.
1. Refresh blacklist if needed. Build profile:
   - Favorites (cache): full tags -> weight 1 each for `tag` names (lower-cased) and `language` names (excluding `translated`, `rewrite`, `speechless`, `text cleaned`); id-only items resolved through the tag cache (UserDefaults `nhTagInfoCache.v1`: `{ "<id>": [type, name] }`) and `GET /api/v2/tags/ids?ids=...` (chunks of 100, max 300 ids per run, stop on first error).
   - Search history (hostKey `nhentai`, newest 30): weight `3 / (1 + i*0.15)`; tokens parsed with `(-?)(tag|language|artist|group|parody|character|category):(?:"([^"]+)"|(\S+))` (case-insensitive): value lower-cased, trimmed, `$` stripped, dashes -> spaces when no space. `tag` -> tag weight, `language` -> language weight, `-tag` -> excluded tags; entry `languages` also add language weight.
   - Remove excluded tags and (if AI filter on) `ai generated`. Preferred language = max weight.
2. Seeds = weighted sample (without replacement) of 3 from the top 25 tags.
3. Query builder: `tag:<t>` for each (quoted if it has a space) + `language:<lang>` + up to 3 `-tag:<excluded>` + AI token; joined by spaces.
4. Queries: if >= 2 seeds: (first 2 seeds, random of `popular-week|popular-month|popular`, maxPage 3); if any seed: (last seed, random `popular-week|popular`, maxPage 5); if 3 seeds: (seed 0, `popular-month`, maxPage 4); if none: (language-only query or `""`, `popular-week`, maxPage 3).
5. For each query: random page 1..maxPage (retry page 1 if empty); filter AI/blacklist and favorites; prefer items not shown in the last 4 refreshes when at least 3 remain; shuffle into a bucket; stop after the 2nd query once >= 12 candidates.
6. Round-robin across buckets until 6 unique picks.

UI: title `For You` (large). Header (if seeds or language): `Based on your favorites and searches` + chips (language capitalized with `globe`, tags with `tag`). While loading and rate-limited: `Waiting for nhentai's request limit (about {n}s)…` (hourglass). Loading + empty: 6 placeholder tiles. Empty: `No recommendations yet` (sparkles) + error or `Favorite some works or search by tag on nhentai, then pull down to refresh.` Grid 3 columns (spacing 10/14): cover aspect 0.7, corner 10, rainbow corner, `{n}P` capsule; `englishTitle` caption2 2 lines; tap -> detail. Toolbar refresh button / spinner. Pull-to-refresh (own task, coalesced). Empty result message `Nothing matched this time. Pull down to try other tags.`; error `Couldn't load recommendations: {desc}`.

---

## 18. History, read state, downloads, reader (nh-specific parts)

### 18.1 History
- File `Documents/EhViewer/history_nh.json`: array of `{gallery: NhGallery, lastReadPage: Int, viewedDate: Date}`, newest first, max 500. `recordNhentai(gallery, page)`: upsert (existing: update date, `lastReadPage = max(old, page)`, replace gallery, move to top). `updateLastPageNh(id, page)` only advances. Saved off-thread.
- Recorded when: opening the reader from detail (page 0 or tapped page), from any preview, reader page changes (`updateLastPageNh`).
- History row (merged with E-H by date): `NhentaiCoverView` 80x110 + rainbow corner, title, `NH` badge, `{lastReadPage+1}/{num_pages}P` (`bookmark.fill`, orange) if lastReadPage > 0 else `{n}P` (`doc`), relative date + ` ago`.

### 18.2 Read state: `ReadHistoryStore.markAsRead(.nh, id)` on detail open and reader open.

### 18.3 Downloads (nh part)
- Local gid = `-id` (negative). Metadata: `token = "nh_{media_id}"`, `title = displayTitle`, `coverFileName = "cover.jpg"`, `pageCount = num_pages`, `source = "nhentai"`. `nhentaiId` = `-gid` (or gid for old positive entries).
- Start: skip if active or complete; disk-space check; clear cancelled/auto-save flags; progress `{0/total}`; then run.
- Run: save cover (`fetchCoverImage(id, media_id, cover.ext)`) if missing; for each page not done and file missing: candidates = `candidateImageURLs(id, media_id, page+1, ext)` (no `path` passed); enqueue the first URL on the background session with header `Referer: https://nhentai.net/`; on failure enqueue the next candidate; after all candidates fail record the page as failed. Files: `page_{index:04d}.jpg` with **0-based index** (regardless of real format), in the gallery directory. Complete when all pages exist; then scan for animated WebP, notify.
- Resume on launch / manual: `fetchGallery(nhentaiId)` then the same run.
- Download sessions: foreground timeout 30 s request / 120 s resource; background 60 / 600.
- Downloads list opens nh items via a stub `NhGallery(id, media_id "", title(japanese: meta.title), images nil, num_pages: pageCount)` so the detail refetches.

### 18.4 Reader (`NhentaiReaderView`, nh-specific loading; generic reader UI belongs to the reader spec)
- Page load (index 0-based, page number = index+1), skipped if loading or already loaded, needs `images.pages`:
  1. Thumbnail first: `fetchThumbImage(galleryId, media_id, page, ext, thumbPath)`. Low-quality mode (`onlineQualityMode <= 1`; values: 0 = low, 2 = standard, default 2): the thumb is the final image (filters applied), stop. Standard: show thumb as a placeholder.
  2. Local download file check, then network `fetchPageImage(id, media_id, page, ext, path)` with per-page progress (shown as a capsule bar `{n}%` when 0 < p < 1; cleared on finish/error).
  3. Raw bytes kept per page for "save on close"; decoded bitmaps evicted beyond ±20 (raw) / ±40 (filtered) pages.
  - **Bug to fix in the port:** the reader looks for the local file at `imageFilePath(gid, page: index + 1)` but downloads are written at `page: index` (0-based), so the reader picks up the *next* page's file. Use the same 0-based index on both sides.
- Initial load: page + ±5 preload; scrolling/paging preloads ±5 (unless Eco mode).
- Translation source language: first language tag except `translated`/`rewrite`, else tag ids 12227 -> english, 29963 -> chinese, 6346 -> japanese.
- Animated detection: title contains `Animated`/`GIF`/`gif`/`🎥` or a tag named `animated`/containing `gif` -> reader-mode resolver; plus runtime check of first 5 pages for animated WebP (dialog).
- Top bar: close, title, favorite heart (same logic as 10, only if `canUseAccount()`), translate toggle, quality panel. Bottom: slider + page label (tap -> `Jump to Page` alert `Enter page number (1-{total})`), orange `nhentai` label.
- Quality panel strings: `Quality Settings`, `Low Quality Mode` badge, toggles `No Filter Mode`, `Image Enhancement Filter`, `Denoise`, `HDR-style Enhancement (Recommended for Color Works)` (+ `(HDR integrated)` when enhancement on), `AI Super Resolution`, `Current: Low Quality Mode` + `Reload in standard quality` / `More data usage - fetches high-res images from server`, or `Current: Standard Quality` + `Switch to Low Quality` / `Reduced data usage, fast display from thumbnails`, toggle `Translation Mode`. Switching quality clears all caches and reloads current ±5.
- Close: downloading -> alert `Downloading` / `Download in progress ({cur}/{total}). What would you like to do?` [`Continue in background`, destructive `Cancel and Delete`, `Cancel`]; downloaded -> close; `autoSaveOnRead` on and pages were read -> alert `Register as saved` / `{read}/{total} pages read. Download the rest?` [`Download Remaining` (write read pages as `page_{index}` files + page 0 as cover, create metadata, start download), `Close as is`, `Cancel`]; else close.

---

## 19. Persistence summary

| Store | Key / path | Content |
|---|---|---|
| Secure (Keychain svc `com.kanayayuutou.CortEX.nhentai`) | `nh_cookies`, `nh_api_token`, `nh_api_key`, `nh_auth_cookies` | section 6 |
| Secure (Keychain svc `com.kanayayuutou.EhViewer`) | `nh_username`, `nh_password` | autofill credentials |
| UserDefaults | `nhSortMode` | NhSortMode rawValue |
| | `excludeAIGenerated` | Bool |
| | `aiGeneratedTagIDs.nhentai` | [Int] |
| | `nhBlacklistIDs`, `nhBlacklistFetchedAt`, `nhHideBlacklisted` | blacklist |
| | `nhTagInfoCache.v1` | tag id -> [type, name] |
| | `advancedSearchHistory.v1` | search history (hostKey `nhentai`) |
| | `readHistory.v1` | read keys `nh:{id}` |
| | `galleryListLayout` (`grid`/`list`), `grayOutReadGalleries`, `onlineQualityMode`, `autoSaveOnRead` | shared UI prefs |
| | `cortexProtocolUnlocked`, `cortex_character_ages` | hidden character-age feature |
| | `lastNhCookies` | legacy plaintext; only ever deleted |
| Files (Documents/EhViewer) | `nh_favorites_cache.json`, `nh_favorites_timestamp.txt`, `history_nh.json` | |
| Memory only | CDN host cache per gallery, first-page-per-sort cache (5 min), rate-limit windows, `publicAuthOffUntil`, image caches (`cardCoverURL` keys, `nhthumb://` keys) | |

Notification `nhentaiLoginStateChanged` (name `Cortex.nhentaiLoginStateChanged`) fires on cookie save/clear, API key change, full reset. Other notifications used: `Cortex.navigateToSettingsTab`, `Cortex.navigateToDownloadsTab`.

---

## 20. iOS-only pieces and Windows equivalents

| iOS | Windows suggestion |
|---|---|
| `WKWebView` + `WKWebsiteDataStore.default()` shared by all nh WebViews | One `CoreWebView2Environment` (single user-data folder) for every nhentai WebView2. Hidden bridge: create a `CoreWebView2Controller` on the main window HWND with `IsVisible = false` (a WinUI `WebView2` control needs to be in the visual tree), or host a 1x1 collapsed-but-loaded control. |
| `callAsyncJavaScript` (awaits promises, typed args, `.page` world) | CDP `Runtime.evaluate` with `awaitPromise: true, returnByValue: true` via `CallDevToolsProtocolMethodAsync`, args serialized as JSON literals; or `postMessage` correlation. `ExecuteScriptAsync` is fine for sync expressions (`document.title`, `document.cookie`). |
| `evaluateJavaScript("document.title")` in `didFinish` | `NavigationCompleted` (check `IsSuccess`) then `ExecuteScriptAsync("document.title")` (result is a JSON string literal, unquote it). |
| `httpCookieStore.allCookies / setCookie / deleteCookie` | `CoreWebView2.CookieManager.GetCookiesAsync("https://nhentai.net")` (includes HttpOnly), `CreateCookie(name, value, domain, path)` + `IsHttpOnly`, `IsSecure`, `Expires` -> `AddOrUpdateCookie`, `DeleteCookie`. Host-only vs domain cookie: domain `nhentai.net` vs `.nhentai.net`. Session cookies also vanish when the WebView2 browser process exits: keep the 30-day persistence + backup logic. |
| `customUserAgent` iPhone UA | Do not spoof; use WebView2's native UA and mirror it in HttpClient (section 2). |
| Keychain | DPAPI-protected files (or PasswordVault for small items). |
| `UserDefaults` | `ApplicationData.Current.LocalSettings` (unpackaged: a JSON settings file). Watch the 8 KB per-value LocalSettings limit for `advancedSearchHistory.v1` / `nhTagInfoCache.v1` (store those as files). |
| `URLSession` (cookies disabled, manual headers) | `HttpClient` with `SocketsHttpHandler { UseCookies = false, MaxConnectionsPerServer = 6, AutomaticDecompression = All }`, `Timeout = 15 s`. Progress: read `Content-Length` and stream with `ResponseHeadersRead`. |
| Background `URLSession` downloads | In-process download queue (app stays running) or `Windows.Networking.BackgroundTransfer.BackgroundDownloader` (packaged app). |
| `UIApplication.shared.open(url)` (Safari, nyahentai, hitomi) | `Windows.System.Launcher.LaunchUriAsync` / `Process.Start(new ProcessStartInfo(url){UseShellExecute=true})`. |
| `UIPasteboard` | `Windows.ApplicationModel.DataTransfer.Clipboard.SetContent`. |
| Long-press preview + haptics | Right-click / press-and-hold (`Holding`, `RightTapped`) or a hover "preview" button; no haptics. |
| Pull-to-refresh | `RefreshContainer` + F5 / refresh button. |
| Segmented pickers | `SelectorBar` / `Segmented` (CommunityToolkit) or RadioButtons. |
| `TipView` | `TeachingTip`. |
| `ContentUnavailableView` | Custom empty-state control (icon + title + description + buttons). |
| Swipe pager between sources | `FlipView` or `SelectorBar` + `Frame` with cached pages. |
| `NavigationStack` path / zoom transitions | `Frame.Navigate` with `ConnectedAnimation`. |
| Sheet / fullScreenCover | `ContentDialog` (small), new page / window for reader. |
| `.searchable` (Mac) / overlay search | `AutoSuggestBox` in the title bar + the search form as a flyout/dialog. |
| `CoreImage`/`CoreML` reader filters | Win2D / ONNX Runtime (reader spec). |
| Mac Catalyst file fallback for credentials | not needed. |

---

## 21. Known quirks / bugs to keep in mind

1. `thumbPath` is lost on cache round-trip (3.4): read both keys in the port.
2. Search query percent-encoding leaves `&`, `+`, `=` unencoded (4.1).
3. Reader local-file lookup is off by one vs the downloader (18.4).
4. `NhentaiListViewModel.errorMessage` is never shown in the nh list UI (consider showing it).
5. Downloads ignore v2 `path` (they build `galleries/{media_id}/{n}.{ext}` URLs) and always name files `.jpg`.
6. The `failed` CDN-verification phase has no UI.
7. The page-click favorite fallback is a toggle (it would remove an already-favorited item).
8. `NhentaiFavoritesFetcher` navigation-delegate extraction code, `bridge.post`, `bridge.fetchHTML`, CDN discovery from `/g/{id}/1/` are effectively dead; keep only if needed.
9. The tag tap query uses dashed slugs (`tag:big-breasts`) while the search form uses quoted names (`tag:"big breasts"`); both are accepted by nhentai.
