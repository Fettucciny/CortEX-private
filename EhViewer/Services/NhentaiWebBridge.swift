import Foundation
import Combine
#if canImport(WebKit)
import WebKit

/// Which nhentai rate limit the app is currently waiting on (shown in For You).
@MainActor
final class NhRateLimitStatus: ObservableObject {
    static let shared = NhRateLimitStatus()
    @Published var waitingUntil: Date?
    @Published var bucket: String?
}

/// WKWebView経由でnhentai APIを叩くブリッジ
/// URLSessionではCloudflareのTLSフィンガープリント検証を通過できないため、
/// WKWebViewのJavaScript fetch()を使ってAPI通信を行う
@MainActor
final class NhentaiWebBridge: NSObject, WKNavigationDelegate {
    static let shared = NhentaiWebBridge()

    private var webView: WKWebView?
    private var isReady = false
    private var isInitializing = false

    private override init() {
        super.init()
    }

    /// ログイン後などにWebViewを再初期化（Cookieを最新化）
    func reset() {
        webView?.stopLoading()
        webView = nil
        // 初期化途中なら continuation / 待機側を解放してから状態クリア
        finishInitialization(ready: false)
        LogManager.shared.log("nhBridge", "reset")
    }

    // MARK: - Setup

    private func ensureWebView() {
        guard webView == nil else { return }
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .default()
        let wv = WKWebView(frame: CGRect(x: 0, y: 0, width: 1, height: 1), configuration: config)
        wv.navigationDelegate = self
        // Catalyst はネイティブ UA 使用 (手動上書きは CF Turnstile を弾く)。iOS は従来通り固定。
        #if !targetEnvironment(macCatalyst)
        wv.customUserAgent = Self.platformUA
        #endif
        webView = wv
        LogManager.shared.log("nhBridge", "WebView created")
    }

    /// iOS 用の固定 UA (cf_clearance は UA に bind されるためアプリ内で統一必要)。
    /// Catalyst ではネイティブ UA を使うためこれは参照しない。
    static let platformUA: String = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1"

    /// WebViewを初期化してCloudflareチャレンジを通過させる
    func initialize() async {
        guard !isReady else { return }
        // 並行初期化 race 対策: 2 本目以降は未初期化のまま即 return せず、
        // 進行中の初期化完了 (成功/失敗問わず) を待ってから戻る
        if isInitializing {
            await withCheckedContinuation { (cont: CheckedContinuation<Void, Never>) in
                initWaiters.append(cont)
            }
            return
        }
        isInitializing = true

        ensureWebView()
        guard let wv = webView else {
            finishInitialization(ready: false)
            return
        }

        // Cookie: .default()ストアに既存Cookieがあればそのまま使う（サーバー設定の属性を保持）
        // 存在しないCookieだけKeychainから補完注入
        let store = wv.configuration.websiteDataStore.httpCookieStore
        let existingCookies = await store.allCookies()
        let nhExisting = existingCookies.filter { $0.domain.contains("nhentai") }
        let existingNames = Set(nhExisting.map(\.name))

        if let cookieString = NhentaiCookieManager.cookieHeader() {
            var injected = 0
            for part in cookieString.components(separatedBy: "; ") {
                let kv = part.split(separator: "=", maxSplits: 1)
                guard kv.count == 2 else { continue }
                let name = String(kv[0])
                // 既にストアにある場合はスキップ（サーバー設定の属性を優先）
                guard !existingNames.contains(name) else { continue }
                // Never re-inject login tokens from the Keychain copy: they are short-lived and
                // rotated by the site, so a stale copy sits next to the real cookie and gets
                // sent instead of it (→ 401 on /api/v2/favorites even right after logging in).
                guard name != "access_token" && name != "refresh_token" else { continue }
                if let cookie = HTTPCookie(properties: [
                    .name: name, .value: String(kv[1]),
                    .domain: ".nhentai.net", .path: "/",
                    .secure: "TRUE"
                ]) {
                    await store.setCookie(cookie)
                    injected += 1
                }
            }
            LogManager.shared.log("nhBridge", "cookies: \(nhExisting.count) existing, \(injected) injected from keychain")
        } else if nhExisting.isEmpty {
            LogManager.shared.log("nhBridge", "no cookies available")
        } else {
            LogManager.shared.log("nhBridge", "using \(nhExisting.count) existing cookies from store")
        }

        // Put back login cookies WebKit dropped at the last app exit (session cookies)
        await ensureAuthCookies()

        // access_token抽出
        let refreshedCookies = await store.allCookies()
        if let accessCookie = refreshedCookies.first(where: { $0.name == "access_token" && $0.domain.contains("nhentai") }) {
            NhentaiCookieManager.saveToken(accessCookie.value)
            LogManager.shared.log("nhBridge", "access_token extracted from WKWebView cookie store")
        }

        LogManager.shared.log("nhBridge", "initializing: loading nhentai.net...")

        await withCheckedContinuation { (cont: CheckedContinuation<Void, Never>) in
            let url = URL(string: "https://nhentai.net/")!
            self._initContinuation = cont
            wv.load(URLRequest(url: url))
            // Cloudflare チャレンジ滞留 / didFinish 不着で continuation が永久サスペンド
            // しないよう 30 秒タイムアウト。タイムアウト時は isReady=false のまま resume し、
            // fetch 側がエラーを返せるようにする (次回 fetch で再初期化を試行)
            self.initTimeoutTask = Task { [weak self] in
                try? await Task.sleep(nanoseconds: 30_000_000_000)
                guard let self, !Task.isCancelled else { return }
                LogManager.shared.log("nhBridge", "initialize timeout (30s), not ready")
                self.finishInitialization(ready: false)
            }
        }
    }

    private var _initContinuation: CheckedContinuation<Void, Never>?
    /// 並行 initialize() の待機側 continuation
    private var initWaiters: [CheckedContinuation<Void, Never>] = []
    /// 初期化タイムアウト監視タスク
    private var initTimeoutTask: Task<Void, Never>?

    /// 初期化完了処理（成功/失敗/タイムアウト共通）。
    /// continuation を nil 化してから resume することで二重 resume を厳密に防止。
    private func finishInitialization(ready: Bool) {
        initTimeoutTask?.cancel()
        initTimeoutTask = nil
        isReady = ready
        isInitializing = false
        if let cont = _initContinuation {
            _initContinuation = nil
            cont.resume()
        }
        let waiters = initWaiters
        initWaiters = []
        for w in waiters { w.resume() }
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        if _initContinuation != nil {
            webView.evaluateJavaScript("document.title") { [weak self] result, _ in
                guard let self else { return }
                let title = (result as? String) ?? ""
                let isChallenge = title.lowercased().contains("just a moment")
                    || title.lowercased().contains("cloudflare")
                    || title.lowercased().contains("checking")

                if isChallenge {
                    // チャレンジ通過後の次の didFinish かタイムアウトを待つ
                    LogManager.shared.log("nhBridge", "Cloudflare challenge detected, waiting...")
                } else {
                    LogManager.shared.log("nhBridge", "ready! title: \(title.prefix(50))")
                    // document.cookieの中身を確認
                    webView.evaluateJavaScript("document.cookie") { cookieResult, _ in
                        let cookies = (cookieResult as? String) ?? ""
                        let hasAccess = cookies.contains("access_token")
                        LogManager.shared.log("nhBridge", "document.cookie: hasAccessToken=\(hasAccess) length=\(cookies.count) names=\(cookies.split(separator: ";").map { $0.split(separator: "=").first.map { String($0).trimmingCharacters(in: .whitespaces) } ?? "" }.joined(separator: ","))")
                    }
                    self.finishInitialization(ready: true)
                    // The site's own script may refresh (rotate) the login cookies on load: back them up
                    Task { @MainActor [weak self] in
                        try? await Task.sleep(nanoseconds: 2_500_000_000)
                        await self?.persistAuthCookies()
                    }
                }
            }
            return
        }
    }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) {
        LogManager.shared.log("nhBridge", "navigation failed: \(error.localizedDescription)")
        // 初期化中のみ処理 (初期化外の navigation 失敗で ready 状態を壊さない)
        guard isInitializing else { return }
        // 失敗を ready 扱いにしない (機内モード起動で回復不能になっていた)。
        // isInitializing も戻し、次回 fetch/initialize で再試行できる状態にする
        finishInitialization(ready: false)
    }

    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
        LogManager.shared.log("nhBridge", "provisional navigation failed: \(error.localizedDescription)")
        // 同上: 失敗は ready 扱いにせず再試行可能な状態へ戻す
        guard isInitializing else { return }
        finishInitialization(ready: false)
    }

    // MARK: - API

    /// GET for public JSON API endpoints (search, galleries, tags...).
    ///
    /// Sends the API key (`Key <key>`) or the site's login (`User <token>`) when available, which puts
    /// requests on nhentai's authenticated rate-limit tier (about 2x). The old `Bearer` header is
    /// rejected by the API as malformed. A 401 falls back to anonymous for a while.
    func fetch(url: String, cookieOnly: Bool = false) async throws -> Data {
        if !isReady { await initialize() }
        // 初期化失敗/タイムアウト時はエラーを返す (永久ハングさせない)
        guard isReady, webView != nil else { throw URLError(.cannotConnectToHost) }

        var header: String? = cookieOnly ? nil : await publicAuthHeader()
        var attempt = 0
        while attempt < 3 {
            await throttle(url, authed: header != nil)
            let t0 = CFAbsoluteTimeGetCurrent()
            let outcome = try await rawRequest(url: url, method: "GET", authorization: header)
            let ms = Int((CFAbsoluteTimeGetCurrent() - t0) * 1000)
            LogManager.shared.log("nhBridge", "GET \(url.suffix(80)): status=\(outcome.status) size=\(outcome.body.count) \(ms) ms\(header == nil ? "" : " [auth]")")
            if outcome.status == 200, let data = outcome.body.data(using: .utf8) {
                return data
            }
            if outcome.status == 401, header != nil {
                // stale login on a public endpoint: go anonymous for 10 minutes
                LogManager.shared.log("nhBridge", "public GET rejected the auth header, continuing anonymously")
                publicAuthOffUntil = Date().addingTimeInterval(600)
                header = nil
                continue
            }
            if outcome.status == 429 && attempt < 2 {
                let wait = (attempt + 1) * 5
                LogManager.shared.log("nhBridge", "429 rate limited, waiting \(wait)s...")
                try? await Task.sleep(nanoseconds: UInt64(wait) * 1_000_000_000)
                attempt += 1
                continue
            }
            LogManager.shared.log("nhBridge", "non-200: \(outcome.body.prefix(200))")
            throw URLError(.init(rawValue: outcome.status))
        }
        throw URLError(.badServerResponse)
    }

    /// Don't send auth on public endpoints until this time (set after a 401)
    private var publicAuthOffUntil = Date.distantPast

    /// Auth header for public endpoints: API key, else the site's login cookie (never the stale Keychain copy)
    private func publicAuthHeader() async -> String? {
        if Date() < publicAuthOffUntil { return nil }
        if let key = NhentaiCookieManager.loadAPIKey() { return "Key \(key)" }
        if let token = await cookieAccessToken() { return "User \(token)" }
        return nil
    }

    /// access_token from the WebView cookie store (site-set host-only cookie first)
    private func cookieAccessToken() async -> String? {
        guard let wv = webView else { return nil }
        let cookies = await wv.configuration.websiteDataStore.httpCookieStore.allCookies()
            .filter { $0.name == "access_token" && $0.domain.contains("nhentai") && !$0.value.isEmpty }
            .sorted { a, b in
                let ah = !a.domain.hasPrefix("."), bh = !b.domain.hasPrefix(".")
                if ah != bh { return ah }
                return (a.expiresDate ?? .distantPast) > (b.expiresDate ?? .distantPast)
            }
        guard let v = cookies.first?.value else { return nil }
        return v.removingPercentEncoding ?? v
    }

    // MARK: - Rate limits (nhentai API docs, per minute: anonymous / authenticated)

    private var recentRequests: [String: [Date]] = [:]

    private static func rateRule(for url: String) -> (bucket: String, anon: Int, authed: Int)? {
        guard let path = URL(string: url)?.path, path.hasPrefix("/api/v2/") else { return nil }
        func matches(_ pattern: String) -> Bool { path.range(of: pattern, options: .regularExpression) != nil }
        if path.hasPrefix("/api/v2/search") { return ("search", 10, 20) }
        if path.hasPrefix("/api/v2/galleries/tagged") { return ("tagged", 15, 30) }
        if path.hasPrefix("/api/v2/galleries/popular") { return ("popular", 8, 8) }
        if path.hasPrefix("/api/v2/galleries/random") { return ("random", 20, 30) }
        if matches(#"^/api/v2/galleries/\d+/related"#) { return ("related", 12, 30) }
        if matches(#"^/api/v2/galleries/\d+/favorite"#) { return ("favorite", 15, 15) }
        if matches(#"^/api/v2/galleries/\d+/?$"#) { return ("gallery", 20, 45) }
        if matches(#"^/api/v2/galleries/?$"#) { return ("list", 15, 30) }
        if path.hasPrefix("/api/v2/tags/ids") { return ("tagids", 15, 15) }
        if path.hasPrefix("/api/v2/favorites") { return ("favorites", 15, 15) }
        if path.hasPrefix("/api/v2/blacklist") { return ("blacklist", 45, 45) }
        if path.hasPrefix("/api/v2/user") { return ("user", 45, 45) }
        return nil
    }

    /// Wait until another request fits in the endpoint's per-minute limit (one request of headroom),
    /// so the app runs at the API's maximum speed without hitting 429.
    private func throttle(_ url: String, authed: Bool) async {
        guard let rule = Self.rateRule(for: url) else { return }
        let limit = max(1, (authed ? rule.authed : rule.anon) - 1)
        while !Task.isCancelled {
            let now = Date()
            var times = (recentRequests[rule.bucket] ?? []).filter { now.timeIntervalSince($0) < 60 }
            if times.count < limit {
                times.append(now)
                recentRequests[rule.bucket] = times
                return
            }
            recentRequests[rule.bucket] = times
            let wait = max(0.2, 60 - now.timeIntervalSince(times[0]) + 0.1)
            LogManager.shared.log("nhBridge", "rate limit \(rule.bucket) \(limit)/min: waiting \(Int(wait.rounded()))s")
            NhRateLimitStatus.shared.bucket = rule.bucket
            NhRateLimitStatus.shared.waitingUntil = Date().addingTimeInterval(wait)
            try? await Task.sleep(nanoseconds: UInt64(wait * 1_000_000_000))
            if let until = NhRateLimitStatus.shared.waitingUntil, until <= Date().addingTimeInterval(0.2) {
                NhRateLimitStatus.shared.waitingUntil = nil
                NhRateLimitStatus.shared.bucket = nil
            }
        }
    }

    // MARK: - Authenticated GET (favorites etc.)

    /// Error from an authenticated API call, with the HTTP status for display / logs.
    nonisolated struct AuthFetchError: LocalizedError, Sendable {
        let status: Int
        let detail: String
        var errorDescription: String? {
            switch status {
            case 401, 403: return "nhentai rejected the login (HTTP \(status)). Log in to nhentai again in Settings."
            case 429: return "nhentai rate limit (HTTP 429). Wait a minute and try again."
            case 0: return "nhentai request failed: \(detail)"
            default: return "nhentai returned HTTP \(status)"
            }
        }
    }

    private static let authKeepAlive: TimeInterval = 30 * 24 * 3600

    /// Same cookie with an expiry date, so WebKit keeps it when the app is closed.
    private static func persistentCopy(of c: HTTPCookie) -> HTTPCookie? {
        var props = c.properties ?? [:]
        props[.expires] = Date().addingTimeInterval(authKeepAlive)
        props.removeValue(forKey: .discard)
        props.removeValue(forKey: .maximumAge)
        return HTTPCookie(properties: props)
    }

    /// nhentai's login cookies (access_token / refresh_token) are session cookies. WebKit drops them
    /// when the app exits, which silently logs the bridge out. Make existing ones persistent and
    /// restore missing ones from the Keychain backup.
    private func ensureAuthCookies() async {
        guard let wv = webView else { return }
        let store = wv.configuration.websiteDataStore.httpCookieStore
        let cookies = await store.allCookies().filter { $0.domain.contains("nhentai") }
        let records = NhentaiCookieManager.loadAuthCookieRecords()
        for name in NhentaiCookieManager.authCookieNames {
            if let c = cookies.first(where: { $0.name == name && !$0.value.isEmpty }) {
                if c.expiresDate == nil, let p = Self.persistentCopy(of: c) {
                    await store.setCookie(p)
                    LogManager.shared.log("nhBridge", "made \(name) persistent (was a session cookie)")
                }
                continue
            }
            var props: [HTTPCookiePropertyKey: Any] = [
                .name: name, .path: "/", .secure: "TRUE",
                .expires: Date().addingTimeInterval(Self.authKeepAlive),
            ]
            var source = ""
            if let rec = records[name], let value = rec["value"], !value.isEmpty {
                props[.value] = value
                let domain = rec["domain"] ?? "nhentai.net"
                if domain.hasPrefix(".") { props[.domain] = domain } else { props[.originURL] = URL(string: "https://nhentai.net/")! }
                if let path = rec["path"], !path.isEmpty { props[.path] = path }
                if rec["httpOnly"] == "1" { props[HTTPCookiePropertyKey("HttpOnly")] = "TRUE" }
                source = "backup"
            } else if let value = NhentaiCookieManager.legacyCookieValue(name) {
                props[.value] = value
                props[.originURL] = URL(string: "https://nhentai.net/")!
                if name == "refresh_token" { props[HTTPCookiePropertyKey("HttpOnly")] = "TRUE" }
                source = "old backup"
            } else {
                LogManager.shared.log("nhBridge", "\(name) missing and no backup")
                continue
            }
            if let cookie = HTTPCookie(properties: props) {
                await store.setCookie(cookie)
                LogManager.shared.log("nhBridge", "restored \(name) from \(source) (len=\((props[.value] as? String)?.count ?? 0))")
            }
        }
    }

    /// Back up the current login cookies (after a successful call or a token refresh, which rotates them).
    private func persistAuthCookies() async {
        guard let wv = webView else { return }
        let cookies = await wv.configuration.websiteDataStore.httpCookieStore.allCookies()
            .filter { $0.domain.contains("nhentai") && NhentaiCookieManager.authCookieNames.contains($0.name) }
        NhentaiCookieManager.saveAuthCookies(cookies)
        await ensureAuthCookies()  // turn freshly set session cookies into persistent ones
    }

    /// Auth cookies the app itself wrote are domain cookies (".nhentai.net": Keychain re-injection
    /// and the old API refresh). The site's own are host-only. When both exist for a name, the
    /// stale app copy gets sent / read first, so drop it.
    private func pruneDuplicateAuthCookies() async {
        guard let wv = webView else { return }
        let store = wv.configuration.websiteDataStore.httpCookieStore
        let cookies = await store.allCookies()
        for name in ["access_token", "refresh_token"] {
            let same = cookies.filter { $0.name == name && $0.domain.contains("nhentai") }
            let hostOnly = same.filter { !$0.domain.hasPrefix(".") }
            guard !hostOnly.isEmpty else { continue }
            for c in same where c.domain.hasPrefix(".") {
                await store.deleteCookie(c)
                LogManager.shared.log("nhBridge", "removed stale app-written \(name) cookie (\(c.domain))")
            }
        }
    }

    /// Candidate access tokens, best first: host-only cookie (set by the site), then other cookies
    /// by expiry, then document.cookie, then the Keychain copy. Values are URL-decoded like the
    /// site does (`decodeURIComponent`).
    private func accessTokenCandidates() async -> [String] {
        var out: [String] = []
        func add(_ raw: String?) {
            guard let raw, !raw.isEmpty else { return }
            let v = raw.removingPercentEncoding ?? raw
            if !out.contains(v) { out.append(v) }
        }
        if let wv = webView {
            let cookies = await wv.configuration.websiteDataStore.httpCookieStore.allCookies()
            let tokens = cookies.filter { $0.name == "access_token" && $0.domain.contains("nhentai") }
            let ordered = tokens.sorted { a, b in
                let ah = !a.domain.hasPrefix("."), bh = !b.domain.hasPrefix(".")
                if ah != bh { return ah }
                return (a.expiresDate ?? .distantPast) > (b.expiresDate ?? .distantPast)
            }
            ordered.forEach { add($0.value) }
            if let cookieStr = try? await wv.evaluateJavaScript("document.cookie") as? String {
                for part in cookieStr.components(separatedBy: "; ") where part.hasPrefix("access_token=") {
                    add(String(part.dropFirst("access_token=".count)))
                }
            }
        }
        add(NhentaiCookieManager.loadToken())
        return out
    }

    /// Same refresh the website uses: POST /auth/refresh (SvelteKit endpoint; refresh_token is an
    /// HttpOnly cookie). On success the server sets a new access_token cookie.
    private func siteRefresh() async -> Bool {
        guard let wv = webView else { return false }
        let js = """
        try {
            const r = await fetch('/auth/refresh', {method: 'POST', credentials: 'include'});
            const t = await r.text();
            let shape = 'len=' + t.length;
            try { const j = JSON.parse(t); shape = 'keys=' + Object.keys(j).join(','); if (j.error || j.detail) shape += ' error=' + String(j.error || j.detail).slice(0, 120); } catch (e) {}
            return JSON.stringify({status: r.status, shape: shape});
        } catch (e) { return JSON.stringify({status: 0, shape: String(e && e.message || e)}); }
        """
        let raw = try? await wv.callAsyncJavaScript(js, arguments: [:], contentWorld: .page)
        var status = 0
        var shape = "no result"
        if let str = raw as? String, let d = str.data(using: .utf8),
           let j = try? JSONSerialization.jsonObject(with: d) as? [String: Any] {
            status = j["status"] as? Int ?? 0
            shape = j["shape"] as? String ?? ""
        }
        LogManager.shared.log("nhBridge", "site POST /auth/refresh: status=\(status) \(shape)")
        let ok = status >= 200 && status < 300
        if ok { await persistAuthCookies() }
        return ok
    }

    /// Diagnostics for the Favorites sync log: cookie names / domains / expiry / lengths, the page the
    /// bridge is on, and the access token's expiry. Never logs cookie or token values.
    private func logAuthState(_ label: String) async {
        guard let wv = webView else {
            LogManager.shared.log("nhBridge", "[\(label)] no bridge WebView")
            return
        }
        let cookies = await wv.configuration.websiteDataStore.httpCookieStore.allCookies()
            .filter { $0.domain.contains("nhentai") }
        let fmt = ISO8601DateFormatter()
        let inventory = cookies.map { c -> String in
            let exp = c.expiresDate.map { fmt.string(from: $0) } ?? "session"
            return "\(c.name)@\(c.domain)\(c.isHTTPOnly ? " httpOnly" : "") len=\(c.value.count) exp=\(exp)"
        }.sorted()
        LogManager.shared.log("nhBridge", "[\(label)] cookies (\(cookies.count)): \(inventory.joined(separator: " | "))")
        let page = (try? await wv.evaluateJavaScript("location.href + ' | ' + document.title") as? String) ?? "?"
        let docNames = (try? await wv.evaluateJavaScript("document.cookie.split('; ').map(c => c.split('=')[0]).join(',')") as? String) ?? "?"
        LogManager.shared.log("nhBridge", "[\(label)] page=\(page.prefix(80)) document.cookie names=\(docNames)")
        for (i, token) in (await accessTokenCandidates()).enumerated() {
            LogManager.shared.log("nhBridge", "[\(label)] token #\(i): len=\(token.count) \(Self.jwtExpiryDescription(token))")
        }
        LogManager.shared.log("nhBridge", "[\(label)] keychain loggedIn=\(NhentaiCookieManager.isLoggedIn()) hasToken=\(NhentaiCookieManager.hasToken()) apiKey=\(NhentaiCookieManager.loadAPIKey().map { "set (len=\($0.count))" } ?? "not set")")
        let backup = NhentaiCookieManager.loadAuthCookieRecords().map { "\($0.key)(len=\($0.value["value"]?.count ?? 0) domain=\($0.value["domain"] ?? "?"))" }.sorted()
        LogManager.shared.log("nhBridge", "[\(label)] login cookie backup: \(backup.isEmpty ? "none" : backup.joined(separator: ", ")); old backup names: \(NhentaiCookieManager.legacyCookieNames().joined(separator: ","))")
    }

    /// "JWT exp in 12 min" / "expired 3 h ago" / "not a JWT" (reads only the exp / iat claims)
    nonisolated static func jwtExpiryDescription(_ token: String) -> String {
        let parts = token.split(separator: ".")
        guard parts.count == 3 else { return "not a JWT" }
        var b64 = String(parts[1]).replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        while b64.count % 4 != 0 { b64 += "=" }
        guard let data = Data(base64Encoded: b64),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return "JWT (unreadable)" }
        guard let exp = (json["exp"] as? NSNumber)?.doubleValue else { return "JWT without exp" }
        let diff = exp - Date().timeIntervalSince1970
        let mins = Int(abs(diff) / 60)
        return diff > 0 ? "JWT valid for \(mins) min" : "JWT EXPIRED \(mins) min ago"
    }

    /// One GET with an explicit Authorization header (nil = cookies only). Returns (status, body).
    private func rawGet(url: String, authorization: String?) async throws -> (status: Int, body: String) {
        try await rawRequest(url: url, method: "GET", authorization: authorization)
    }

    /// One request from the nhentai.net page context. Returns (status, body).
    private func rawRequest(url: String, method: String, authorization: String?) async throws -> (status: Int, body: String) {
        guard let wv = webView else { throw URLError(.cannotConnectToHost) }
        let js = """
        try {
            const headers = {'Accept': 'application/json'};
            if (auth) headers['Authorization'] = auth;
            const response = await fetch(targetUrl, {method: method, credentials: 'include', headers: headers});
            const text = await response.text();
            return JSON.stringify({status: response.status, body: text});
        } catch (e) {
            return JSON.stringify({status: 0, body: String(e && e.message || e)});
        }
        """
        let result = try await wv.callAsyncJavaScript(
            js,
            arguments: ["targetUrl": url, "auth": authorization ?? "", "method": method],
            contentWorld: .page
        )
        guard let jsonStr = result as? String,
              let jsonData = jsonStr.data(using: .utf8),
              let json = try? JSONSerialization.jsonObject(with: jsonData) as? [String: Any],
              let status = json["status"] as? Int,
              let body = json["body"] as? String else {
            throw URLError(.badServerResponse)
        }
        return (status, body)
    }

    /// GET for endpoints that need the logged-in user (e.g. /api/v2/favorites).
    ///
    /// Mirrors the website's own client: `Authorization: User <access_token cookie>`, and on 401
    /// POST /auth/refresh, then retry with the new cookie. Every distinct token candidate is tried
    /// (stale app-written copies can sit next to the real one). Last resorts: the API refresh
    /// endpoint and `Bearer`. 429 backs off and retries.
    func fetchAuthenticated(url: String) async throws -> Data {
        if !isReady { await initialize() }
        guard isReady else { throw URLError(.cannotConnectToHost) }

        await ensureAuthCookies()
        await pruneDuplicateAuthCookies()
        await logAuthState("before")
        var last = AuthFetchError(status: 401, detail: "no access_token cookie - not logged in")
        var tried = Set<String>()

        func attempt(_ header: String, label: String) async throws -> Data? {
            guard !tried.contains(header) else { return nil }
            tried.insert(header)
            await throttle(url, authed: true)
            var outcome = try await rawGet(url: url, authorization: header)
            var retries = 0
            while outcome.status == 429 && retries < 3 {
                let wait = 10 * (retries + 1)
                LogManager.shared.log("nhBridge", "auth GET 429, waiting \(wait)s...")
                try await Task.sleep(nanoseconds: UInt64(wait) * 1_000_000_000)
                retries += 1
                outcome = try await rawGet(url: url, authorization: header)
            }
            LogManager.shared.log("nhBridge", "auth GET [\(label)] \(url.suffix(60)): status=\(outcome.status) size=\(outcome.body.count)")
            if outcome.status == 200, let data = outcome.body.data(using: .utf8) { return data }
            LogManager.shared.log("nhBridge", "  response: \(outcome.body.prefix(160))")
            last = AuthFetchError(status: outcome.status, detail: String(outcome.body.prefix(200)))
            if outcome.status == 429 { throw last }
            return nil
        }

        func tryAll(_ round: String) async throws -> Data? {
            let candidates = await accessTokenCandidates()
            LogManager.shared.log("nhBridge", "auth \(round): \(candidates.count) token candidate(s)")
            for (i, token) in candidates.enumerated() {
                if let data = try await attempt("User \(token)", label: "\(round) User #\(i)") {
                    NhentaiCookieManager.saveToken(token)
                    await persistAuthCookies()
                    return data
                }
            }
            return nil
        }

        // 0) API key (doesn't expire or rotate)
        if let key = NhentaiCookieManager.loadAPIKey() {
            if let data = try await attempt("Key \(key)", label: "API key") { return data }
            LogManager.shared.log("nhBridge", "API key was rejected (status \(last.status)), trying the login cookies")
        }

        // 1) current cookie(s), as the site does
        if let data = try await tryAll("initial") { return data }

        // 2) the site's refresh, then retry
        if await siteRefresh() {
            await logAuthState("after site refresh")
            if let data = try await tryAll("after site refresh") { return data }
        }

        // 3) API refresh endpoint (needs a readable refresh_token), then retry
        if let newToken = await refreshAccessToken() {
            if let data = try await attempt("User \(newToken)", label: "after API refresh") {
                NhentaiCookieManager.saveToken(newToken)
                return data
            }
        }

        // Diagnostics: is the token rejected everywhere, or only by /favorites? (status only, no profile data)
        if let token = await accessTokenCandidates().first,
           let probe = try? await rawGet(url: "https://nhentai.net/api/v2/user", authorization: "User \(token)") {
            LogManager.shared.log("nhBridge", "probe GET /api/v2/user [User #0]: status=\(probe.status)")
        }
        LogManager.shared.log("nhBridge", "auth GET failed: status=\(last.status) body=\(last.detail)")
        throw last
    }

    /// POST / DELETE needing the account (favorite add / remove). API key first, then the login
    /// cookie (refreshed once through the site on 401). Returns the response body.
    func sendAuthenticated(url: String, method: String) async throws -> Data {
        if !isReady { await initialize() }
        guard isReady else { throw URLError(.cannotConnectToHost) }
        await ensureAuthCookies()
        var headers: [(String, String)] = []
        if let key = NhentaiCookieManager.loadAPIKey() { headers.append(("Key \(key)", "API key")) }
        if let token = await cookieAccessToken() { headers.append(("User \(token)", "login")) }
        var last = AuthFetchError(status: 401, detail: "no API key or login")
        func run(_ header: String, _ label: String) async throws -> Data? {
            await throttle(url, authed: true)
            let o = try await rawRequest(url: url, method: method, authorization: header)
            LogManager.shared.log("nhBridge", "\(method) \(url.suffix(60)) [\(label)]: status=\(o.status)")
            if (200..<300).contains(o.status) { return o.body.data(using: .utf8) ?? Data() }
            last = AuthFetchError(status: o.status, detail: String(o.body.prefix(200)))
            LogManager.shared.log("nhBridge", "  response: \(o.body.prefix(160))")
            if o.status == 429 { throw last }
            return nil
        }
        for (h, label) in headers {
            if let d = try await run(h, label) { return d }
        }
        if last.status == 401, await siteRefresh(), let token = await cookieAccessToken() {
            if let d = try await run("User \(token)", "login after refresh") { return d }
        }
        throw last
    }

    /// Check an API key with GET /api/v2/user. Returns the HTTP status (200 = works), 0 on network error.
    func checkAPIKey(_ key: String) async -> Int {
        if !isReady { await initialize() }
        guard isReady else { return 0 }
        let url = "https://nhentai.net/api/v2/user"
        await throttle(url, authed: true)
        let status = (try? await rawRequest(url: url, method: "GET", authorization: "Key \(key)"))?.status ?? 0
        LogManager.shared.log("nhBridge", "API key check: status=\(status)")
        return status
    }

    /// POSTリクエスト（お気に入りトグル等）
    func post(url: String, csrfToken: String? = nil) async throws -> Data {
        if !isReady { await initialize() }
        // 初期化失敗/タイムアウト時はエラーを返す (永久ハングさせない)
        guard isReady, let wv = webView else { throw URLError(.cannotConnectToHost) }

        // WKWebViewのCookieストアからaccess_tokenを直接取得（最新のものを使う）
        let wvStore = wv.configuration.websiteDataStore.httpCookieStore
        let allCookies = await wvStore.allCookies()
        let accessTokenCookies = allCookies.filter { $0.name == "access_token" && $0.domain.contains("nhentai") }
        // 有効期限が最も遅いものを選択
        let accessToken = accessTokenCookies
            .sorted { ($0.expiresDate ?? .distantPast) > ($1.expiresDate ?? .distantPast) }
            .first?.value ?? ""
        LogManager.shared.log("nhBridge", "POST auth token: len=\(accessToken.count) (from \(accessTokenCookies.count) cookies)")

        let js = """
        const headers = {'X-Requested-With': 'XMLHttpRequest'};
        if (csrf) headers['X-CSRFToken'] = csrf;
        if (authToken) headers['Authorization'] = 'User ' + authToken;
        const response = await fetch(targetUrl, {
            method: 'POST',
            headers: headers,
            credentials: 'include'
        });
        const text = await response.text();
        return JSON.stringify({status: response.status, body: text});
        """

        let result = try await wv.callAsyncJavaScript(
            js,
            arguments: ["targetUrl": url, "csrf": csrfToken ?? "", "authToken": accessToken],
            contentWorld: .page
        )

        guard let jsonStr = result as? String,
              let jsonData = jsonStr.data(using: .utf8),
              let json = try? JSONSerialization.jsonObject(with: jsonData) as? [String: Any],
              let status = json["status"] as? Int,
              let body = json["body"] as? String else {
            throw URLError(.badServerResponse)
        }

        LogManager.shared.log("nhBridge", "POST \(url.suffix(60)): status=\(status)")

        guard let data = body.data(using: .utf8) else {
            throw URLError(.badServerResponse)
        }
        return data
    }

    /// refresh_tokenを使って新しいaccess_tokenを取得
    private func refreshAccessToken() async -> String? {
        guard let wv = webView else { return nil }

        // document.cookieから直接refresh_tokenを取得（WKCookieStoreは古いトークンが残る）
        let cookieStr = try? await wv.evaluateJavaScript("document.cookie") as? String
        var refreshToken: String?
        if let cookieStr {
            for part in cookieStr.components(separatedBy: "; ") {
                if part.hasPrefix("refresh_token=") {
                    refreshToken = String(part.dropFirst("refresh_token=".count))
                    break
                }
            }
        }

        // HttpOnly cookies are not visible to document.cookie → fall back to the cookie store
        if refreshToken == nil || refreshToken?.isEmpty == true {
            let cookies = await wv.configuration.websiteDataStore.httpCookieStore.allCookies()
            refreshToken = cookies
                .filter { $0.name == "refresh_token" && $0.domain.contains("nhentai") && !$0.value.isEmpty }
                .sorted { ($0.expiresDate ?? .distantPast) > ($1.expiresDate ?? .distantPast) }
                .first?.value
        }

        guard let refreshToken, !refreshToken.isEmpty else {
            LogManager.shared.log("nhBridge", "refreshToken: no refresh_token in document.cookie")
            return nil
        }

        LogManager.shared.log("nhBridge", "refreshToken: refreshing (len=\(refreshToken.count))")

        let js = """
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
        """

        guard let result = try? await wv.callAsyncJavaScript(
            js,
            arguments: ["rt": refreshToken],
            contentWorld: .page
        ),
              let jsonStr = result as? String,
              let jsonData = jsonStr.data(using: .utf8),
              let json = try? JSONSerialization.jsonObject(with: jsonData) as? [String: Any],
              let status = json["status"] as? Int,
              let body = json["body"] as? String else {
            LogManager.shared.log("nhBridge", "refreshToken: JS execution failed")
            return nil
        }

        LogManager.shared.log("nhBridge", "refreshToken: status=\(status)")

        if status == 200, let bodyData = body.data(using: .utf8),
           let tokenJson = try? JSONSerialization.jsonObject(with: bodyData) as? [String: Any],
           let newAccess = tokenJson["access_token"] as? String {
            LogManager.shared.log("nhBridge", "refreshToken: got new access_token (len=\(newAccess.count))")
            // 新しいトークンをdocument.cookieに直接セット
            let cookieStore = wv.configuration.websiteDataStore.httpCookieStore
            if let newRefresh = tokenJson["refresh_token"] as? String {
                if let cookie = HTTPCookie(properties: [
                    .name: "refresh_token", .value: newRefresh,
                    .originURL: URL(string: "https://nhentai.net/")!, .path: "/", .secure: "TRUE"
                ]) {
                    await cookieStore.setCookie(cookie)
                }
            }
            if let cookie = HTTPCookie(properties: [
                .name: "access_token", .value: newAccess,
                .originURL: URL(string: "https://nhentai.net/")!, .path: "/", .secure: "TRUE"
            ]) {
                await cookieStore.setCookie(cookie)
            }
            return newAccess
        }

        LogManager.shared.log("nhBridge", "refreshToken: failed body=\(body.prefix(200))")
        return nil
    }

    // MARK: - お気に入りトグル

    /// 別WebViewでギャラリーページを開き、#favoriteボタンをクリック
    /// 429リトライ付き、disabled検知あり
    func toggleFavoriteViaPage(galleryId: Int) async throws -> Bool {
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .default()
        let favWV = WKWebView(frame: CGRect(x: 0, y: 0, width: 375, height: 812), configuration: config)
        #if !targetEnvironment(macCatalyst)
        favWV.customUserAgent = Self.platformUA
        #endif

        let pageUrl = URL(string: "https://nhentai.net/g/\(galleryId)/")!

        // 429リトライ付きでページ読み込み（最大3回）
        var pageLoaded = false
        for attempt in 1...3 {
            let delegate = FavNavigationDelegate()
            favWV.navigationDelegate = delegate

            LogManager.shared.log("nhBridge", "toggleFav: loading /g/\(galleryId)/ (attempt \(attempt))")
            favWV.load(URLRequest(url: pageUrl))
            await delegate.waitForLoad(timeout: 15)

            let title = try? await favWV.evaluateJavaScript("document.title") as? String
            if title?.contains("429") == true {
                LogManager.shared.log("nhBridge", "toggleFav: 429, waiting \(attempt * 5)s...")
                try? await Task.sleep(nanoseconds: UInt64(attempt * 5) * 1_000_000_000)
                continue
            }
            pageLoaded = true
            break
        }

        guard pageLoaded else {
            LogManager.shared.log("nhBridge", "toggleFav: failed after 3 attempts (429)")
            favWV.stopLoading()
            return false
        }

        LogManager.shared.log("nhBridge", "toggleFav: page loaded, waiting for SPA hydration...")

        // ボタン出現をポーリング
        var buttonFound = false
        for attempt in 1...24 {
            try await Task.sleep(nanoseconds: 500_000_000)
            let found = (try? await favWV.callAsyncJavaScript(
                "return !!document.querySelector('#favorite') || !!document.querySelector('button:has(i.fa-heart)');",
                arguments: [:], contentWorld: .page
            )) as? Bool ?? false
            if found {
                buttonFound = true
                LogManager.shared.log("nhBridge", "toggleFav: button found after \(attempt * 500)ms")
                break
            }
        }

        guard buttonFound else {
            LogManager.shared.log("nhBridge", "toggleFav: no button found")
            favWV.stopLoading()
            return false
        }

        // ボタンクリック
        let clickJS = """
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
        """

        let result = try? await favWV.callAsyncJavaScript(clickJS, arguments: [:], contentWorld: .page)
        favWV.stopLoading()

        guard let jsonStr = result as? String,
              let jsonData = jsonStr.data(using: .utf8),
              let json = try? JSONSerialization.jsonObject(with: jsonData) as? [String: Any] else {
            LogManager.shared.log("nhBridge", "toggleFav: JS failed")
            return false
        }

        let success = json["success"] as? Bool ?? false
        LogManager.shared.log("nhBridge", "toggleFav: success=\(success) detail=\(json)")
        return success
    }

    // MARK: - HTMLページ取得

    /// HTMLページ取得（ステータスコードも返す）
    func fetchHTML(url: String) async throws -> (html: String, status: Int) {
        if !isReady { await initialize() }
        // 初期化失敗/タイムアウト時はエラーを返す (永久ハングさせない)
        guard isReady, let wv = webView else { throw URLError(.cannotConnectToHost) }

        let js = """
        const response = await fetch(targetUrl, {credentials: 'include'});
        const text = await response.text();
        return JSON.stringify({status: response.status, body: text});
        """

        let result = try await wv.callAsyncJavaScript(
            js,
            arguments: ["targetUrl": url],
            contentWorld: .page
        )

        guard let jsonStr = result as? String,
              let jsonData = jsonStr.data(using: .utf8),
              let json = try? JSONSerialization.jsonObject(with: jsonData) as? [String: Any],
              let status = json["status"] as? Int,
              let body = json["body"] as? String else {
            throw URLError(.badServerResponse)
        }

        return (html: body, status: status)
    }
}

/// toggleFavoriteViaPage用のナビゲーションデリゲート
@MainActor
private final class FavNavigationDelegate: NSObject, WKNavigationDelegate {
    private var continuation: CheckedContinuation<Void, Never>?
    private var loaded = false

    func waitForLoad(timeout: TimeInterval) async {
        if loaded { return }
        await withCheckedContinuation { (cont: CheckedContinuation<Void, Never>) in
            self.continuation = cont
            // タイムアウト
            Task { @MainActor in
                try? await Task.sleep(nanoseconds: UInt64(timeout * 1_000_000_000))
                if let c = self.continuation {
                    self.continuation = nil
                    self.loaded = true
                    LogManager.shared.log("nhBridge", "FavNav: timeout after \(timeout)s")
                    c.resume()
                }
            }
        }
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        guard let cont = continuation else { return }
        // Cloudflareチャレンジかチェック
        webView.evaluateJavaScript("document.title") { [weak self] result, _ in
            guard let self else { return }
            let title = (result as? String) ?? ""
            let isChallenge = title.lowercased().contains("just a moment")
                || title.lowercased().contains("cloudflare")
            if isChallenge {
                LogManager.shared.log("nhBridge", "FavNav: Cloudflare challenge, waiting...")
                return // タイムアウトまで待つか次のdidFinishを待つ
            }
            LogManager.shared.log("nhBridge", "FavNav: loaded title=\(title.prefix(50))")
            self.loaded = true
            self.continuation = nil
            cont.resume()
        }
    }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) {
        LogManager.shared.log("nhBridge", "FavNav: failed \(error.localizedDescription)")
        if let cont = continuation {
            continuation = nil
            loaded = true
            cont.resume()
        }
    }

    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
        LogManager.shared.log("nhBridge", "FavNav: provisional failed \(error.localizedDescription)")
        if let cont = continuation {
            continuation = nil
            loaded = true
            cont.resume()
        }
    }
}
#endif
