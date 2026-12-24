import Foundation

/// "Similar works" at the bottom of a gallery's page (user's request 2026-12-23): works by the same artist
/// (or circle when there's no artist) and works sharing the gallery's most specific tags, in the gallery's
/// language. The current gallery, AI works and the user's excluded tags are left out.
nonisolated enum SimilarWorks {

    /// works per row
    static let rowLimit = 15

    struct Result<Item: Sendable>: Sendable {
        /// namespace / type of `creator`: "artist" or "group"
        var creatorType = "artist"
        var creator: String?
        var byCreator: [Item] = []
        var tags: [String] = []
        var byTags: [Item] = []

        var isEmpty: Bool { byCreator.isEmpty && byTags.isEmpty }
    }

    /// Languages that are markers, not reading languages
    private static let languageMarkers: Set<String> = ["translated", "rewrite", "speechless", "text cleaned"]

    /// Tags too common or too technical to say what a work is like
    private static let genericTags: Set<String> = [
        "sole female", "sole male", "full color", "full censorship", "mosaic censorship", "uncensored",
        "multi-work series", "story arc", "anthology", "tankoubon", "group", "big breasts", "nakadashi",
        "blowjob", "stockings", "schoolgirl uniform", "glasses", "x-ray", "ahegao", "paizuri", "defloration",
        "kissing", "bikini", "pantyhose", "dark skin", "ffm threesome", "mmf threesome", "already uploaded",
        "missing cover", "incomplete", "variant set", "artbook", "webtoon", "ai generated",
    ]

    /// A row needs at least this many works before a narrower search is tried again with fewer tags
    private static let enoughForTagRow = 6

    // MARK: - nhentai

    static func nhentai(for gallery: NhentaiClient.NhGallery) async -> Result<NhentaiClient.NhGallery> {
        var result = Result<NhentaiClient.NhGallery>()
        let tags = gallery.tags ?? []
        guard !tags.isEmpty else { return result }

        if let artist = tags.first(where: { $0.type == "artist" }) {
            result.creator = artist.name
        } else if let circle = tags.first(where: { $0.type == "group" }) {
            result.creator = circle.name
            result.creatorType = "group"
        }
        let language = tags.first(where: { $0.type == "language" && !languageMarkers.contains($0.name) })?.name

        // the most specific tags: fewest works first, but common enough that a search finds something
        result.tags = tags
            .filter { $0.type == "tag" && !genericTags.contains($0.name) && !AIContentFilter.isAITagName($0.name) }
            .sorted { ($0.count ?? Int.max) < ($1.count ?? Int.max) }
            .filter { ($0.count ?? 1000) >= 100 }
            .prefix(3)
            .map(\.name)

        var extra: [String] = []
        if AIContentFilter.isEnabled { extra.append(AIContentFilter.nhentaiQueryToken) }
        extra += ExcludedTags.nhentaiQueryTokens()

        var seen: Set<Int> = [gallery.id]
        func usable(_ items: [NhentaiClient.NhGallery]) -> [NhentaiClient.NhGallery] {
            var out: [NhentaiClient.NhGallery] = []
            for g in AIContentFilter.filtered(items) where !seen.contains(g.id) && !ExcludedTags.isExcluded(g) {
                seen.insert(g.id)
                out.append(g)
            }
            return out
        }
        func search(_ terms: [String]) async -> [NhentaiClient.NhGallery] {
            let query = (terms + extra).joined(separator: " ")
            do {
                return try await NhentaiClient.search(query: query, page: 1, sort: "popular").result
            } catch {
                LogManager.shared.log("Similar", "nh search '\(query)' failed: \(error.localizedDescription)")
                return []
            }
        }

        if let creator = result.creator {
            let creatorTerm = "\(result.creatorType):" + quoted(creator)
            var items = usable(await search([creatorTerm] + (language.map { ["language:" + quoted($0)] } ?? [])))
            if items.count < 3, language != nil {
                // few works in this language: any language
                items += usable(await search([creatorTerm]))
            }
            result.byCreator = Array(items.prefix(rowLimit))
        }

        let languageTerm = language.map { ["language:" + quoted($0)] } ?? []
        var n = result.tags.count
        var picks: [NhentaiClient.NhGallery] = []
        while n > 0 && picks.count < enoughForTagRow {
            picks += usable(await search(result.tags.prefix(n).map { "tag:" + quoted($0) } + languageTerm))
            n -= 1
        }
        result.byTags = Array(picks.prefix(rowLimit))
        LogManager.shared.log("Similar", "nh \(gallery.id): creator=\(result.byCreator.count) tags=\(result.tags) → \(result.byTags.count)")
        return result
    }

    private static func quoted(_ s: String) -> String {
        s.contains(" ") ? "\"\(s)\"" : s
    }

    // MARK: - E-Hentai

    static func ehentai(for detail: GalleryDetail, host: GalleryHost) async -> Result<Gallery> {
        var result = Result<Gallery>()
        let tags = detail.normalizedTags

        if let artist = tags["artist"]?.first {
            result.creator = artist
        } else if let circle = tags["group"]?.first {
            result.creator = circle
            result.creatorType = "group"
        }
        let language = tags["language"]?.first(where: { !languageMarkers.contains($0) })

        // E-H gives no tag counts: take three of the descriptive tags, the same three each time for a gallery
        var candidates = (["female", "male", "mixed"].flatMap { ns in (tags[ns] ?? []).map { (ns, $0) } })
            .filter { !genericTags.contains($0.1) }
        var rng = SeededGenerator(seed: UInt64(truncatingIfNeeded: detail.gallery.gid))
        candidates.shuffle(using: &rng)
        let picked = Array(candidates.prefix(3))
        result.tags = picked.map { $0.1 }

        var extra: [String] = []
        if AIContentFilter.isEnabled { extra.append(AIContentFilter.ehentaiQueryToken) }
        extra += ExcludedTags.ehentaiQueryTokens()
        let excluded = ExcludedTags.entries

        var seen: Set<Int> = [detail.gallery.gid]
        func usable(_ items: [Gallery]) -> [Gallery] {
            var out: [Gallery] = []
            for g in AIContentFilter.filtered(items) where !seen.contains(g.gid) && !ExcludedTags.isExcluded(g, entries: excluded) {
                seen.insert(g.gid)
                out.append(g)
            }
            return out
        }
        func term(_ ns: String, _ tag: String) -> String { "\(ns):\"\(tag)$\"" }
        func search(_ terms: [String]) async -> [Gallery] {
            let query = (terms + extra).joined(separator: " ")
            do {
                return try await EhClient.shared.fetchGalleryList(host: host, searchQuery: query).galleries
            } catch {
                LogManager.shared.log("Similar", "eh search '\(query)' failed: \(error.localizedDescription)")
                return []
            }
        }

        // Japanese originals carry no language tag on E-H, so only other languages are searched by name
        let languageTerm = language.map { [term("language", $0)] } ?? []

        if let creator = result.creator {
            let creatorTerm = term(result.creatorType, creator)
            var items = usable(await search([creatorTerm] + languageTerm))
            if items.count < 3, !languageTerm.isEmpty {
                items += usable(await search([creatorTerm]))
            }
            result.byCreator = Array(items.prefix(rowLimit))
        }

        var n = picked.count
        var picks: [Gallery] = []
        while n > 0 && picks.count < enoughForTagRow {
            picks += usable(await search(picked.prefix(n).map { term($0.0, $0.1) } + languageTerm))
            n -= 1
        }
        result.byTags = Array(picks.prefix(rowLimit))
        LogManager.shared.log("Similar", "eh \(detail.gallery.gid): creator=\(result.byCreator.count) tags=\(result.tags) → \(result.byTags.count)")
        return result
    }
}

/// Small deterministic random generator (SplitMix64), so a gallery gets the same tag picks each time
nonisolated struct SeededGenerator: RandomNumberGenerator {
    private var state: UInt64
    init(seed: UInt64) { state = seed }
    mutating func next() -> UInt64 {
        state &+= 0x9E37_79B9_7F4A_7C15
        var z = state
        z = (z ^ (z >> 30)) &* 0xBF58_476D_1CE4_E5B9
        z = (z ^ (z >> 27)) &* 0x94D0_49BB_1331_11EB
        return z ^ (z >> 31)
    }
}
