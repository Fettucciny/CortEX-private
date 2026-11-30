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
    static func filtered(_ galleries: [NhentaiClient.NhGallery]) -> [NhentaiClient.NhGallery] {
        guard isEnabled else { return galleries }
        return galleries.filter { !isAIGenerated($0) }
    }

    static func filtered(_ galleries: [Gallery]) -> [Gallery] {
        guard isEnabled else { return galleries }
        return galleries.filter { !isAIGenerated($0) }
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
