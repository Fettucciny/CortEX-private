import Foundation

/// "Exclude AI-generated" filter, shared by the nhentai and E-Hentai lists and searches.
///
/// Two layers:
///   1. Server side: a negative tag token is appended to the search query
///      (`nhentaiQueryToken` / `ehentaiQueryToken`).
///   2. Client side: results are dropped when a tag says "ai generated", or when the title
///      contains a standalone "AI" token (e.g. "[AI Generated] ...", "AIイラスト集", "(AI Art)").
///      This catches uploads that were never tagged.
///
/// nhentai v2 search results only carry numeric `tag_ids`, not tag names. The id of the
/// "ai generated" tag is learned from full gallery responses (`learn(from:)`) and remembered,
/// so later search results can be matched by id too.
nonisolated enum AIContentFilter {

    static var isEnabled: Bool {
        UserDefaults.standard.bool(forKey: UDKey.excludeAIGenerated)
    }

    /// nhentai v2 search syntax (documented form: `-tag:"name"`).
    static let nhentaiQueryToken = "-tag:\"ai generated\""
    /// Numeric id of nhentai's "ai generated" tag (GET /api/v2/tags/tag/ai-generated → 145703).
    /// Lets search results, which only carry tag_ids, be matched without a detail fetch.
    static let knownNhentaiAITagIDs: Set<Int> = [145703]
    /// E-Hentai tag "other:ai generated" (exact match).
    static let ehentaiQueryToken = "-other:\"ai generated$\""

    // MARK: - Matching

    /// Tag name / "namespace:name" string says AI generated.
    static func isAITagName(_ name: String) -> Bool {
        let n = name.lowercased()
        return n.contains("ai generated") || n.contains("ai-generated") || n.contains("ai_generated")
    }

    /// Title (or file name) contains an AI marker.
    static func titleLooksAIGenerated(_ title: String) -> Bool {
        // Standalone upper-case "AI" (also full-width "ＡＩ"), not part of a longer Latin word:
        // matches "[AI]", "AI Generated", "AIイラスト", "AI生成"; ignores "SAIKYOU", "Ai Hayasaka".
        if title.range(of: "(?<![A-Za-z])(AI|ＡＩ)(?![A-Za-z])", options: .regularExpression) != nil {
            return true
        }
        // Lower/mixed-case spellings like "ai generated", "ai-generated", "AI-Gen"
        if title.range(of: "(?<![A-Za-z])ai[ _-]?(generated|gen|art)(?![A-Za-z])",
                       options: [.regularExpression, .caseInsensitive]) != nil {
            return true
        }
        return false
    }

    static func isAIGenerated(_ gallery: NhentaiClient.NhGallery) -> Bool {
        if let tags = gallery.tags, tags.contains(where: { isAITagName($0.name) }) {
            return true
        }
        if let ids = gallery.tagIDs, !ids.isEmpty {
            let learned = learnedNhentaiTagIDs
            if !learned.isEmpty, ids.contains(where: { learned.contains($0) }) {
                return true
            }
        }
        let titles = [gallery.title.english, gallery.title.japanese, gallery.title.pretty]
        return titles.contains { title in
            guard let title else { return false }
            return titleLooksAIGenerated(title)
        }
    }

    static func isAIGenerated(_ gallery: Gallery) -> Bool {
        gallery.tags.contains(where: { isAITagName($0) }) || titleLooksAIGenerated(gallery.title)
    }

    /// Returns `galleries` without AI-generated works when the filter is on.
    /// Drops AI-generated works (when on) and works with blacklisted tags (NhBlacklist).
    /// Also drops works with a globally excluded tag (ExcludedTags).
    static func filtered(_ galleries: [NhentaiClient.NhGallery]) -> [NhentaiClient.NhGallery] {
        let ai = isEnabled
        let blacklist = NhBlacklist.activeIDs
        let excluded = ExcludedTags.entries
        guard ai || !blacklist.isEmpty || !excluded.isEmpty else { return galleries }
        let excludedIDs = ExcludedTags.nhentaiIDs(for: excluded)
        return galleries.filter { g in
            if NhBlacklist.isBlacklisted(g, ids: blacklist) { return false }
            if ExcludedTags.isExcluded(g, entries: excluded, ids: excludedIDs) { return false }
            return !(ai && isAIGenerated(g))
        }
    }

    static func filtered(_ galleries: [Gallery]) -> [Gallery] {
        let ai = isEnabled
        let excluded = ExcludedTags.entries
        guard ai || !excluded.isEmpty else { return galleries }
        return galleries.filter { g in
            if ExcludedTags.isExcluded(g, entries: excluded) { return false }
            return !(ai && isAIGenerated(g))
        }
    }

    // MARK: - nhentai tag id learning

    private static let learnedIDsKey = "aiGeneratedTagIDs.nhentai"

    static var learnedNhentaiTagIDs: Set<Int> {
        knownNhentaiAITagIDs.union(UserDefaults.standard.array(forKey: learnedIDsKey) as? [Int] ?? [])
    }

    /// Remember the numeric id(s) of nhentai's "ai generated" tag from a full gallery response.
    static func learn(from gallery: NhentaiClient.NhGallery) {
        guard let tags = gallery.tags else { return }
        let ids = tags.filter { isAITagName($0.name) }.map(\.id)
        guard !ids.isEmpty else { return }
        var known = learnedNhentaiTagIDs
        let before = known.count
        known.formUnion(ids)
        if known.count != before {
            UserDefaults.standard.set(Array(known), forKey: learnedIDsKey)
            LogManager.shared.log("AIFilter", "learned nhentai ai-generated tag ids: \(known.sorted())")
        }
    }
}

/// The user's nhentai tag blacklist (GET /api/v2/blacklist/ids, needs the API key or login).
/// Works with tags in it are hidden in browse, search and For You, like on the website.
nonisolated enum NhBlacklist {
    private static let idsKey = "nhBlacklistIDs"
    private static let fetchedAtKey = "nhBlacklistFetchedAt"
    static let enabledKey = "nhHideBlacklisted"

    /// On by default
    static var isEnabled: Bool {
        UserDefaults.standard.object(forKey: enabledKey) as? Bool ?? true
    }

    static var ids: Set<Int> {
        Set(UserDefaults.standard.array(forKey: idsKey) as? [Int] ?? [])
    }

    /// Blacklist in effect (empty when turned off)
    static var activeIDs: Set<Int> { isEnabled ? ids : [] }

    static func isBlacklisted(_ g: NhentaiClient.NhGallery, ids: Set<Int>) -> Bool {
        guard !ids.isEmpty, let tagIDs = g.tagIDs else { return false }
        return tagIDs.contains(where: ids.contains)
    }

    /// Refresh at most every 30 minutes (or when forced, e.g. after saving an API key).
    static func refreshIfNeeded(force: Bool = false) async {
        guard NhentaiCookieManager.canUseAccount() else { return }
        let last = UserDefaults.standard.double(forKey: fetchedAtKey)
        if !force, Date().timeIntervalSince1970 - last < 1800 { return }
        UserDefaults.standard.set(Date().timeIntervalSince1970, forKey: fetchedAtKey)
        do {
            let data = try await NhentaiWebBridge.shared.fetchAuthenticated(url: "https://nhentai.net/api/v2/blacklist/ids")
            let list = try JSONDecoder().decode([Int].self, from: data)
            UserDefaults.standard.set(list, forKey: idsKey)
            LogManager.shared.log("nhFav", "blacklist: \(list.count) tag ids")
        } catch {
            LogManager.shared.log("nhFav", "blacklist fetch failed: \(error.localizedDescription)")
        }
    }
}

/// Tags the user hides everywhere (Settings > Excluded tags): browse, search, tag pages and For You
/// on both sites. Stored as one tag per line under `UDKey.excludedTags`; a line is either a bare
/// name ("yaoi") that matches in any namespace, or "namespace:name" ("female:big breasts", "artist:x").
///
/// Same two layers as AIContentFilter: negative tokens in the search query (the first
/// `maxQueryTokens` tags), and client-side matching against the tags that come back. nhentai list
/// items only carry tag ids, so each tag's id is learned from full gallery responses, the For You tag
/// cache, or GET /api/v2/tags/{type}/{slug}, and remembered.
nonisolated enum ExcludedTags {

    struct Entry: Hashable, Sendable {
        /// nil = any namespace
        let namespace: String?
        let name: String
        var line: String { namespace.map { "\($0):\(name)" } ?? name }
    }

    static let maxQueryTokens = 15

    private static let namespaceAliases: [String: String] = [
        "f": "female", "female": "female", "m": "male", "male": "male", "x": "mixed", "mixed": "mixed",
        "o": "other", "other": "other", "a": "artist", "artist": "artist", "g": "group", "group": "group",
        "circle": "group", "p": "parody", "parody": "parody", "series": "parody", "c": "character",
        "character": "character", "char": "character", "l": "language", "language": "language",
        "lang": "language", "cos": "cosplayer", "cosplayer": "cosplayer", "tag": "tag",
        "category": "category", "reclass": "category"
    ]

    /// One user-typed tag → entry (nil when empty). Strips search syntax the user may paste in
    /// (`-`, quotes, a trailing `$`).
    static func normalize(_ text: String) -> Entry? {
        var t = text.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        while t.hasPrefix("-") { t.removeFirst() }
        var namespace: String?
        if let colon = t.firstIndex(of: ":"), let ns = namespaceAliases[String(t[..<colon]).trimmingCharacters(in: .whitespaces)] {
            namespace = ns == "tag" ? nil : ns
            t = String(t[t.index(after: colon)...])
        }
        t = t.trimmingCharacters(in: CharacterSet(charactersIn: "\"'$ ").union(.whitespaces))
        t = t.replacingOccurrences(of: "_", with: " ")
        t = t.split(whereSeparator: \.isWhitespace).joined(separator: " ")
        return t.isEmpty ? nil : Entry(namespace: namespace, name: t)
    }

    static func parse(_ raw: String) -> [Entry] {
        var seen = Set<Entry>()
        return raw.split(whereSeparator: { $0.isNewline || $0 == "," })
            .compactMap { normalize(String($0)) }
            .filter { seen.insert($0).inserted }
    }

    static var raw: String { UserDefaults.standard.string(forKey: UDKey.excludedTags) ?? "" }
    static var entries: [Entry] { parse(raw) }
    static var isActive: Bool { !entries.isEmpty }

    static func save(_ entries: [Entry]) {
        UserDefaults.standard.set(entries.map(\.line).joined(separator: "\n"), forKey: UDKey.excludedTags)
    }

    /// Comparison form: "big-breasts", "big_breasts" and "Big Breasts" are the same tag.
    private static func key(_ s: String) -> String {
        s.lowercased().replacingOccurrences(of: "-", with: " ").replacingOccurrences(of: "_", with: " ")
            .trimmingCharacters(in: .whitespaces)
    }

    /// nhentai tag type for an entry's namespace (nil = any type). E-Hentai's female/male/mixed/other
    /// tags are plain "tag" on nhentai.
    private static func nhentaiType(_ e: Entry) -> String? {
        guard let ns = e.namespace else { return nil }
        switch ns {
        case "female", "male", "mixed", "other", "cosplayer": return "tag"
        default: return ns
        }
    }

    // MARK: - Query tokens

    static func nhentaiQueryTokens(_ entries: [Entry] = ExcludedTags.entries) -> [String] {
        entries.prefix(maxQueryTokens).map { "-\(nhentaiType($0) ?? "tag"):\"\($0.name)\"" }
    }

    static func ehentaiQueryTokens(_ entries: [Entry] = ExcludedTags.entries) -> [String] {
        entries.prefix(maxQueryTokens).compactMap { e -> String? in
            guard let ns = e.namespace else { return "-\"\(e.name)$\"" }
            return ns == "category" ? nil : "-\(ns):\"\(e.name)$\""
        }
    }

    // MARK: - Matching

    /// E-Hentai tag string ("female:big breasts" or "big breasts")
    static func matches(ehTag tag: String, _ e: Entry) -> Bool {
        var ns: String?
        var name = tag
        if let colon = tag.firstIndex(of: ":") {
            ns = String(tag[..<colon]).lowercased()
            name = String(tag[tag.index(after: colon)...])
        }
        guard key(name) == key(e.name) else { return false }
        guard let ens = e.namespace, let ns else { return true }
        return (namespaceAliases[ns] ?? ns) == ens
    }

    static func matches(nhTag t: NhentaiClient.NhTag, _ e: Entry) -> Bool {
        matches(nhType: t.type, name: t.name, e)
    }

    static func matches(nhType: String, name: String, _ e: Entry) -> Bool {
        guard key(name) == key(e.name) else { return false }
        guard let type = nhentaiType(e) else { return true }
        return nhType == type
    }

    static func isExcluded(_ g: Gallery, entries: [Entry]) -> Bool {
        !entries.isEmpty && g.tags.contains { tag in entries.contains { matches(ehTag: tag, $0) } }
    }

    static func isExcluded(_ g: NhentaiClient.NhGallery, entries: [Entry], ids: Set<Int>) -> Bool {
        guard !entries.isEmpty else { return false }
        if let tags = g.tags, !tags.isEmpty {
            return tags.contains { t in entries.contains { matches(nhTag: t, $0) } }
        }
        guard !ids.isEmpty, let tagIDs = g.tagIDs else { return false }
        return tagIDs.contains(where: ids.contains)
    }

    static func isExcluded(_ g: NhentaiClient.NhGallery) -> Bool {
        let e = entries
        return isExcluded(g, entries: e, ids: nhentaiIDs(for: e))
    }

    // MARK: - nhentai tag ids

    private static let idsKey = "excludedTagIDs.nhentai"
    /// Entries whose id lookup found nothing (not retried in this run)
    private static let missLock = NSLock()
    nonisolated(unsafe) private static var misses = Set<String>()

    private static var learned: [String: [Int]] {
        UserDefaults.standard.dictionary(forKey: idsKey) as? [String: [Int]] ?? [:]
    }

    static func nhentaiIDs(for entries: [Entry]) -> Set<Int> {
        let map = learned
        return Set(entries.flatMap { map[$0.line] ?? [] })
    }

    private static func remember(_ id: Int, for e: Entry) {
        var map = learned
        guard !(map[e.line] ?? []).contains(id) else { return }
        map[e.line, default: []].append(id)
        UserDefaults.standard.set(map, forKey: idsKey)
        LogManager.shared.log("ExcludedTags", "nhentai tag id \(id) for '\(e.line)'")
    }

    /// Remember the ids of excluded tags seen in a full gallery response.
    static func learn(from gallery: NhentaiClient.NhGallery) {
        guard let tags = gallery.tags else { return }
        let e = entries
        guard !e.isEmpty else { return }
        for t in tags {
            for entry in e where matches(nhTag: t, entry) { remember(t.id, for: entry) }
        }
    }

    /// Look up ids for entries that have none yet: the For You tag cache first, then the nhentai API.
    static func resolveNhentaiIDs() async {
        let map = learned
        let missed = missLock.withLock { misses }
        let pending = entries.filter { map[$0.line] == nil && !missed.contains($0.line) }
        guard !pending.isEmpty else { return }
        let cache = ForYouRecommender.loadTagCache()
        for e in pending {
            let cached = cache.filter { matches(nhType: $0.value.type, name: $0.value.name, e) }
            if !cached.isEmpty {
                for id in cached.keys { remember(id, for: e) }
                continue
            }
            let types = nhentaiType(e).map { [$0] } ?? ["tag", "artist", "character", "parody", "group"]
            var found = false
            for type in types {
                let slug = e.name.replacingOccurrences(of: " ", with: "-")
                    .addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? e.name
                guard let data = try? await NhentaiWebBridge.shared.fetch(url: "https://nhentai.net/api/v2/tags/\(type)/\(slug)"),
                      let tag = try? JSONDecoder().decode(NhentaiClient.NhTag.self, from: data),
                      matches(nhTag: tag, e) else { continue }
                remember(tag.id, for: e)
                found = true
                break
            }
            if !found {
                _ = missLock.withLock { misses.insert(e.line) }
                LogManager.shared.log("ExcludedTags", "no nhentai tag found for '\(e.line)'")
            }
        }
    }
}
