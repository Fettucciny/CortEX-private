import Foundation

/// "For You" recommendations for nhentai.
///
/// Taste profile:
///   - tags + languages of the cached nhentai favorites (full galleries carry tag names; API list
///     items only carry tag ids, which are resolved through GET /api/v2/tags/ids and cached)
///   - `tag:` / `language:` tokens of recent nhentai searches (weighted higher, recent first);
///     `-tag:` tokens become exclusions
///
/// Each refresh samples a few seed tags by weight, runs 2–3 popular-sorted searches with the
/// preferred language, drops favorites / AI works / recently shown items and returns `count` picks
/// (four rows of the grid), plus a row of full-color works from their own search (2026-12-17: the user asked
/// for more picks and at least one row of full-color work).
nonisolated enum ForYouRecommender {

    struct Profile: Sendable {
        var tagWeights: [String: Double] = [:]
        var languageWeights: [String: Double] = [:]
        var excludedTags: [String] = []
        var favoriteIDs: Set<Int> = []

        var isEmpty: Bool { tagWeights.isEmpty && languageWeights.isEmpty }

        var preferredLanguage: String? {
            languageWeights.max(by: { $0.value < $1.value })?.key
        }

        func topTags(_ n: Int) -> [String] {
            tagWeights.sorted { $0.value > $1.value }.prefix(n).map(\.key)
        }
    }

    struct Result: Sendable {
        let galleries: [NhentaiClient.NhGallery]
        /// full-color works for the row at the top (not repeated in `galleries`)
        let colorGalleries: [NhentaiClient.NhGallery]
        let seedTags: [String]
        let language: String?
    }

    /// default number of picks: four rows of three
    static let count = 12

    /// nhentai's tag for full-color works
    static let fullColorTag = "full color"

    /// Languages that are markers, not reading languages
    private static let ignoredLanguages: Set<String> = ["translated", "rewrite", "speechless", "text cleaned"]

    // MARK: - Profile

    static func buildProfile() async -> Profile {
        var profile = Profile()
        let cache = await MainActor.run { NhentaiFavoritesCache.shared }
        let favorites = cache.load()
        profile.favoriteIDs = Set(favorites.map(\.id))

        // Favorites: named tags directly, id-only items via the tag cache
        var unresolved = Set<Int>()
        var tagCache = loadTagCache()
        for fav in favorites {
            if let tags = fav.tags, !tags.isEmpty {
                for tag in tags {
                    tagCache[tag.id] = (tag.type, tag.name)
                    add(type: tag.type, name: tag.name, weight: 1, to: &profile)
                }
            } else if let ids = fav.tagIDs {
                for id in ids {
                    if let info = tagCache[id] {
                        add(type: info.type, name: info.name, weight: 1, to: &profile)
                    } else {
                        unresolved.insert(id)
                    }
                }
            }
        }

        if !unresolved.isEmpty {
            let resolved = await resolveTags(Array(unresolved))
            for (id, info) in resolved { tagCache[id] = info }
            // second pass for the newly resolved ids only
            for fav in favorites where (fav.tags ?? []).isEmpty {
                for id in fav.tagIDs ?? [] where resolved[id] != nil {
                    let info = resolved[id]!
                    add(type: info.type, name: info.name, weight: 1, to: &profile)
                }
            }
        }
        saveTagCache(tagCache)

        // Search history (newest first), weighted 3× with a gentle decay
        let history: [(text: String, languages: [String])] = await MainActor.run {
            SearchHistoryStore.shared.entries(forHostKey: "nhentai").prefix(30).map { ($0.text, $0.languages) }
        }
        for (i, entry) in history.enumerated() {
            let w = 3.0 / (1.0 + Double(i) * 0.15)
            for token in parseTokens(entry.text) {
                switch (token.negated, token.namespace) {
                case (false, "tag"):
                    profile.tagWeights[token.value, default: 0] += w
                case (false, "language"):
                    if !ignoredLanguages.contains(token.value) {
                        profile.languageWeights[token.value, default: 0] += w
                    }
                case (true, "tag"):
                    if !profile.excludedTags.contains(token.value) { profile.excludedTags.append(token.value) }
                default:
                    break
                }
            }
            for lang in entry.languages where !ignoredLanguages.contains(lang.lowercased()) {
                profile.languageWeights[lang.lowercased(), default: 0] += w
            }
        }
        for t in profile.excludedTags { profile.tagWeights[t] = nil }
        if AIContentFilter.isEnabled { profile.tagWeights["ai generated"] = nil }
        let excluded = ExcludedTags.entries
        if !excluded.isEmpty {
            for tag in Array(profile.tagWeights.keys) where excluded.contains(where: { ExcludedTags.matches(nhType: "tag", name: tag, $0) }) {
                profile.tagWeights[tag] = nil
            }
        }
        return profile
    }

    private static func add(type: String, name: String, weight: Double, to profile: inout Profile) {
        let n = name.lowercased()
        switch type {
        case "tag":
            profile.tagWeights[n, default: 0] += weight
        case "language":
            if !ignoredLanguages.contains(n) { profile.languageWeights[n, default: 0] += weight }
        default:
            break
        }
    }

    struct Token { let negated: Bool; let namespace: String; let value: String }

    /// `tag:x`, `-tag:"two words"`, `language:english` …
    static func parseTokens(_ text: String) -> [Token] {
        let pattern = #"(-?)(tag|language|artist|group|parody|character|category):(?:"([^"]+)"|(\S+))"#
        guard let regex = try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive]) else { return [] }
        let ns = text as NSString
        return regex.matches(in: text, range: NSRange(location: 0, length: ns.length)).compactMap { m in
            let neg = m.range(at: 1).length > 0
            let namespace = ns.substring(with: m.range(at: 2)).lowercased()
            let raw: String
            if m.range(at: 3).location != NSNotFound { raw = ns.substring(with: m.range(at: 3)) }
            else if m.range(at: 4).location != NSNotFound { raw = ns.substring(with: m.range(at: 4)) }
            else { return nil }
            var value = raw.lowercased().trimmingCharacters(in: .whitespaces)
            value = value.trimmingCharacters(in: CharacterSet(charactersIn: "$"))
            // Older builds sent dashed slugs ("big-breasts")
            if !value.contains(" ") { value = value.replacingOccurrences(of: "-", with: " ") }
            return value.isEmpty ? nil : Token(negated: neg, namespace: namespace, value: value)
        }
    }

    // MARK: - Tag id cache

    private static let tagCacheKey = "nhTagInfoCache.v1"

    static func loadTagCache() -> [Int: (type: String, name: String)] {
        guard let raw = UserDefaults.standard.dictionary(forKey: tagCacheKey) as? [String: [String]] else { return [:] }
        var out: [Int: (type: String, name: String)] = [:]
        for (k, v) in raw where v.count == 2 {
            if let id = Int(k) { out[id] = (v[0], v[1]) }
        }
        return out
    }

    private static func saveTagCache(_ cache: [Int: (type: String, name: String)]) {
        var raw: [String: [String]] = [:]
        for (id, info) in cache { raw[String(id)] = [info.type, info.name] }
        UserDefaults.standard.set(raw, forKey: tagCacheKey)
    }

    /// GET /api/v2/tags/ids (max 100 per request, 15/min). Resolves at most 300 ids per call.
    private static func resolveTags(_ ids: [Int]) async -> [Int: (type: String, name: String)] {
        var out: [Int: (type: String, name: String)] = [:]
        let chunks = stride(from: 0, to: min(ids.count, 300), by: 100).map { Array(ids[$0..<min($0 + 100, ids.count)]) }
        for chunk in chunks {
            let url = "https://nhentai.net/api/v2/tags/ids?ids=" + chunk.map(String.init).joined(separator: ",")
            do {
                let data = try await NhentaiWebBridge.shared.fetch(url: url)
                let tags = try JSONDecoder().decode([NhentaiClient.NhTag].self, from: data)
                for t in tags { out[t.id] = (t.type, t.name) }
            } catch {
                LogManager.shared.log("ForYou", "tag id lookup failed: \(error.localizedDescription)")
                break
            }
        }
        LogManager.shared.log("ForYou", "resolved \(out.count)/\(ids.count) tag ids")
        return out
    }

    // MARK: - Recommendations

    /// - Parameter recentlyShown: ids shown in previous refreshes (avoided when possible)
    ///   - count: picks for the main grid
    ///   - colorCount: full-color picks for the row at the top
    static func recommend(recentlyShown: Set<Int>, count: Int = ForYouRecommender.count, colorCount: Int = 3) async throws -> Result {
        await NhBlacklist.refreshIfNeeded()
        await ExcludedTags.resolveNhentaiIDs()
        let profile = await buildProfile()
        let language = profile.preferredLanguage
        let pool = profile.topTags(25)
        let seeds = weightedSample(pool.map { ($0, profile.tagWeights[$0] ?? 1) }, count: 3)

        func q(_ tags: [String]) -> String {
            var parts = tags.map { "tag:" + quoted($0) }
            if let language { parts.append("language:" + quoted(language)) }
            parts += profile.excludedTags.prefix(3).map { "-tag:" + quoted($0) }
            if AIContentFilter.isEnabled { parts.append(AIContentFilter.nhentaiQueryToken) }
            parts += ExcludedTags.nhentaiQueryTokens().filter { !parts.contains($0) }
            return parts.joined(separator: " ")
        }

        var queries: [(query: String, sort: String, maxPage: Int)] = []
        if seeds.count >= 2 {
            queries.append((q(Array(seeds.prefix(2))), ["popular-week", "popular-month", "popular"].randomElement()!, 3))
        }
        if let s = seeds.last {
            queries.append((q([s]), ["popular-week", "popular"].randomElement()!, 5))
        }
        if seeds.count >= 3 {
            queries.append((q([seeds[0]]), "popular-month", 4))
        }
        if queries.isEmpty {
            // No taste data yet: popular this week (in the preferred language, if any)
            queries.append((q([]).isEmpty ? "\"\"" : q([]), "popular-week", 3))
        }

        let exclude = profile.favoriteIDs
        var buckets: [[NhentaiClient.NhGallery]] = []
        for (i, entry) in queries.enumerated() {
            try Task.checkCancellation()
            var page = Int.random(in: 1...entry.maxPage)
            var items = try await runSearch(entry.query, sort: entry.sort, page: page)
            if items.isEmpty && page > 1 {
                page = 1
                items = try await runSearch(entry.query, sort: entry.sort, page: page)
            }
            let fresh = AIContentFilter.filtered(items).filter { !exclude.contains($0.id) }
            let unseen = fresh.filter { !recentlyShown.contains($0.id) }
            buckets.append((unseen.count >= 3 ? unseen : fresh).shuffled())
            LogManager.shared.log("ForYou", "query[\(i)] '\(entry.query)' sort=\(entry.sort) page=\(page): \(items.count) → \(fresh.count) usable")
            let total = buckets.reduce(0) { $0 + $1.count }
            if i >= 1 && total >= count * 2 { break }
        }

        // Full-color row: popular full-color works with a seed tag, then any full-color works in the language
        var colorPicks: [NhentaiClient.NhGallery] = []
        var colorQueries: [[String]] = []
        if let s = seeds.first { colorQueries.append([s, fullColorTag]) }
        colorQueries.append([fullColorTag])
        for tags in colorQueries where colorPicks.count < colorCount {
            try Task.checkCancellation()
            let query = q(tags)
            let sort = ["popular-week", "popular-month", "popular"].randomElement()!
            var page = Int.random(in: 1...3)
            var items: [NhentaiClient.NhGallery]
            do {
                items = try await runSearch(query, sort: sort, page: page)
                if items.isEmpty && page > 1 {
                    page = 1
                    items = try await runSearch(query, sort: sort, page: page)
                }
            } catch is CancellationError {
                throw CancellationError()
            } catch {
                // the full-color row is extra: a failed search leaves it shorter, not the whole page empty
                LogManager.shared.log("ForYou", "color '\(query)' failed: \(error.localizedDescription)")
                continue
            }
            let taken = Set(colorPicks.map(\.id))
            let fresh = AIContentFilter.filtered(items).filter { !exclude.contains($0.id) && !taken.contains($0.id) }
            let unseen = fresh.filter { !recentlyShown.contains($0.id) }
            colorPicks += (unseen.count >= colorCount ? unseen : fresh).shuffled().prefix(colorCount - colorPicks.count)
            LogManager.shared.log("ForYou", "color '\(query)' sort=\(sort) page=\(page): \(items.count) → \(fresh.count) usable")
        }
        let colorIDs = Set(colorPicks.map(\.id))

        // Round-robin across buckets so one seed doesn't fill the grid
        var picked: [NhentaiClient.NhGallery] = []
        var seen = colorIDs
        var idx = 0
        while picked.count < count && buckets.contains(where: { idx < $0.count }) {
            for b in buckets where idx < b.count && picked.count < count {
                if seen.insert(b[idx].id).inserted { picked.append(b[idx]) }
            }
            idx += 1
        }
        return Result(galleries: picked, colorGalleries: colorPicks, seedTags: seeds, language: language)
    }

    private static func runSearch(_ query: String, sort: String, page: Int) async throws -> [NhentaiClient.NhGallery] {
        try await NhentaiClient.search(query: query, page: page, sort: sort).result
    }

    private static func quoted(_ s: String) -> String {
        s.contains(" ") ? "\"\(s)\"" : s
    }

    /// Weighted sampling without replacement
    private static func weightedSample(_ items: [(String, Double)], count: Int) -> [String] {
        var pool = items.filter { $0.1 > 0 }
        var out: [String] = []
        while out.count < count, !pool.isEmpty {
            let total = pool.reduce(0) { $0 + $1.1 }
            var r = Double.random(in: 0..<total)
            var chosen = pool.count - 1
            for (i, item) in pool.enumerated() {
                r -= item.1
                if r < 0 { chosen = i; break }
            }
            out.append(pool[chosen].0)
            pool.remove(at: chosen)
        }
        return out
    }
}
