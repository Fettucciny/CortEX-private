import Foundation
#if canImport(UIKit)
import WebKit

/// WKWebViewでnhentaiお気に入りページをレンダリングし、ギャラリーIDを抽出
@MainActor
final class NhentaiFavoritesFetcher {
    private var webView: WKWebView?

    /// 単一ページのお気に入りギャラリーIDを取得
    /// NhentaiWebBridge (API v2と同じclean cookie WebView) 経由でHTMLを取得することで、
    /// 独立したWebViewで発生する stale cookie / 二重セッション問題を回避
    func fetchFavoritePage(page: Int) async throws -> (ids: [Int], hasNext: Bool) {
        LogManager.shared.log("nhFav", "[1] fetchFavoritePage start: page=\(page) (via nhBridge)")

        let url = "https://nhentai.net/favorites/?page=\(page)"
        let data: Data
        do {
            data = try await NhentaiWebBridge.shared.fetch(url: url, cookieOnly: true)
        } catch {
            LogManager.shared.log("nhFav", "[ERROR] bridge fetch failed: \(error.localizedDescription) - trying rendered page")
            return try await fetchRenderedFavoritePage(page: page)
        }

        guard let html = String(data: data, encoding: .utf8) else {
            LogManager.shared.log("nhFav", "[ERROR] failed to decode HTML from bridge response")
            throw URLError(.cannotDecodeContentData)
        }

        // /login にリダイレクトされた場合
        if html.contains("Abandon all hope") || html.contains("name=\"username\"") {
            LogManager.shared.log("nhFav", "[ERROR] redirected to login page - session invalid")
            throw NhentaiWebBridge.AuthFetchError(status: 401, detail: "favorites page asked for login")
        }

        // 正規表現でギャラリーIDを抽出 (/g/12345/)
        var ids: [Int] = []
        let pattern = #"/g/(\d+)/"#
        if let regex = try? NSRegularExpression(pattern: pattern) {
            let matches = regex.matches(in: html, range: NSRange(html.startIndex..., in: html))
            for match in matches {
                if let range = Range(match.range(at: 1), in: html), let id = Int(html[range]) {
                    if !ids.contains(id) { ids.append(id) }
                }
            }
        }

        // 次ページの存在確認 (pagination, rel="next", Next link)
        let hasNext = html.contains("rel=\"next\"")
            || html.contains("class=\"next\"")
            || html.range(of: #"page=\#(page + 1)"#, options: .regularExpression) != nil

        LogManager.shared.log("nhFav", "[DONE] page \(page): \(ids.count) IDs, hasNext=\(hasNext), html=\(html.count) bytes")

        // The current nhentai site renders the favorites list with JavaScript, so the raw HTML
        // can come back without any /g/ links. Render the page for real before giving up.
        if ids.isEmpty {
            LogManager.shared.log("nhFav", "raw HTML had 0 IDs, trying rendered page")
            return try await fetchRenderedFavoritePage(page: page)
        }
        return (ids: ids, hasNext: hasNext)
    }

    /// Load /favorites/?page=N in an off-screen WKWebView (shared cookie store, same UA as the
    /// bridge so cf_clearance stays valid) and poll the DOM until gallery links appear.
    func fetchRenderedFavoritePage(page: Int, timeout: TimeInterval = 20) async throws -> (ids: [Int], hasNext: Bool) {
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .default()
        let wv = WKWebView(frame: CGRect(x: 0, y: 0, width: 390, height: 844), configuration: config)
        #if !targetEnvironment(macCatalyst)
        wv.customUserAgent = NhentaiWebBridge.platformUA
        #endif
        webView = wv  // keep alive while polling
        defer { wv.stopLoading(); webView = nil }

        guard let url = URL(string: "https://nhentai.net/favorites/?page=\(page)") else { throw URLError(.badURL) }
        wv.load(URLRequest(url: url))

        let probe = """
        const links = Array.from(document.querySelectorAll('a[href*="/g/"]'));
        const ids = [];
        for (const a of links) {
            const m = (a.getAttribute('href') || '').match(/\\/g\\/(\\d+)/);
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
        """

        let deadline = Date().addingTimeInterval(timeout)
        var lastState = ""
        var stableEmptyChecks = 0
        while Date() < deadline {
            try await Task.sleep(nanoseconds: 700_000_000)
            guard let raw = try? await wv.callAsyncJavaScript(probe, arguments: ["pg": page], contentWorld: .page),
                  let str = raw as? String,
                  let data = str.data(using: .utf8),
                  let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { continue }
            let ids = json["ids"] as? [Int] ?? []
            let hasNext = json["hasNext"] as? Bool ?? false
            let title = json["title"] as? String ?? ""
            lastState = "url=\(json["url"] as? String ?? "?") title=\(title.prefix(40))"
            if title.lowercased().contains("just a moment") { continue }  // Cloudflare challenge
            if json["login"] as? Bool == true {
                LogManager.shared.log("nhFav", "[RENDER] login page shown - session invalid (\(lastState))")
                throw NhentaiWebBridge.AuthFetchError(status: 401, detail: "favorites page asked for login")
            }
            if !ids.isEmpty {
                LogManager.shared.log("nhFav", "[RENDER] page \(page): \(ids.count) IDs, hasNext=\(hasNext)")
                return (ids: ids, hasNext: hasNext)
            }
            if json["empty"] as? Bool == true, json["ready"] as? String == "complete" {
                stableEmptyChecks += 1
                if stableEmptyChecks >= 3 { return (ids: [], hasNext: false) }
            }
        }
        LogManager.shared.log("nhFav", "[RENDER] timeout with 0 IDs (\(lastState))")
        throw URLError(.timedOut)  // not an empty page: that would cut the saved list short
    }

    /// 全ページのお気に入りを取得
    func fetchAllFavoriteIds() async throws -> [Int] {
        LogManager.shared.log("nhFav", "[0] fetchAllFavoriteIds start")
        var allIds: [Int] = []
        // ページ境界ズレで同 id が複数ページに混入し得るため全ページ横断で dedupe
        // (重複が永続化されると FavoritesView の Dictionary(uniqueKeysWithValues:) が起動毎クラッシュ)
        var seenIds = Set<Int>()
        var page = 1

        while true {
            let (ids, hasNext) = try await fetchFavoritePage(page: page)
            allIds.append(contentsOf: ids.filter { seenIds.insert($0).inserted })
            LogManager.shared.log("nhFav", "[DONE] page \(page): \(ids.count) IDs, hasNext=\(hasNext), total=\(allIds.count)")

            if !hasNext || ids.isEmpty { break }
            page += 1
            try await Task.sleep(nanoseconds: 1_000_000_000)
        }

        LogManager.shared.log("nhFav", "[DONE] all pages done: \(allIds.count) IDs")
        return allIds
    }
}
#endif
