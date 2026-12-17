import SwiftUI

/// Finds other-language versions of an nhentai gallery: Chinese first, English as the fallback.
/// Searches by the gallery's clean ("pretty") title, first together with its artist, then alone.
nonisolated enum NhVersionFinder {
    struct Result: Sendable {
        let language: String   // "chinese" / "english", or "" when nothing was found
        let galleries: [NhentaiClient.NhGallery]
    }

    static func languages(of g: NhentaiClient.NhGallery) -> [String] {
        (g.tags ?? []).filter { $0.type == "language" }.map { $0.name.lowercased() }
    }

    static func isChinese(_ g: NhentaiClient.NhGallery) -> Bool {
        if languages(of: g).contains("chinese") { return true }
        return (g.tagIDs ?? []).contains(29963)
    }

    /// Core title without [circle], (event), {notes} and the "|" second title.
    static func cleanTitle(_ raw: String) -> String {
        var t = raw
        for pattern in [#"\[[^\]]*\]"#, #"\([^)]*\)"#, #"\{[^}]*\}"#, #"【[^】]*】"#] {
            t = t.replacingOccurrences(of: pattern, with: " ", options: .regularExpression)
        }
        if let bar = t.firstIndex(of: "|") { t = String(t[..<bar]) }
        t = t.replacingOccurrences(of: "\"", with: " ")
        return t.split(whereSeparator: \.isWhitespace).joined(separator: " ")
    }

    static func titles(of g: NhentaiClient.NhGallery) -> [String] {
        var out: [String] = []
        for raw in [g.title.pretty, g.title.english, g.title.japanese] {
            guard let raw else { continue }
            let t = cleanTitle(raw)
            if t.count >= 3, !out.contains(t) { out.append(t) }
        }
        return out
    }

    static func find(for g: NhentaiClient.NhGallery) async -> Result {
        let artists = (g.tags ?? []).filter { $0.type == "artist" }.map(\.name)
        let titles = titles(of: g).prefix(2)
        for language in ["chinese", "english"] {
            var queries: [String] = []
            for t in titles {
                if let a = artists.first { queries.append("\"\(t)\" artist:\"\(a)\" language:\(language)") }
                queries.append("\"\(t)\" language:\(language)")
            }
            for q in queries {
                guard !Task.isCancelled else { return Result(language: "", galleries: []) }
                guard let r = try? await NhentaiClient.search(query: q, page: 1, sort: nil) else { continue }
                let hits = r.result.filter { $0.id != g.id }
                LogManager.shared.log("nhentai", "version search '\(q)': \(hits.count)")
                if !hits.isEmpty { return Result(language: language, galleries: hits) }
            }
        }
        return Result(language: "", galleries: [])
    }
}

/// Results sheet for "Find Chinese Version".
struct NhVersionResultsView: View {
    let source: NhentaiClient.NhGallery
    @Environment(\.dismiss) private var dismiss
    @State private var result: NhVersionFinder.Result?

    var body: some View {
        NavigationStack {
            Group {
                if let result {
                    if result.galleries.isEmpty {
                        ContentUnavailableView {
                            Label("No translated version found", systemImage: "globe")
                        } description: {
                            Text("Searched nhentai for a Chinese or English version of this work by its title.")
                        }
                    } else {
                        List {
                            Section {
                                ForEach(result.galleries, id: \.id) { g in
                                    NavigationLink(value: g) {
                                        NhentaiCardView(gallery: g)
                                    }
                                }
                            } header: {
                                Text(result.language == "chinese"
                                     ? "Chinese versions"
                                     : "No Chinese version found. English versions:")
                            }
                        }
                    }
                } else {
                    ProgressView("Searching…")
                }
            }
            .navigationTitle("Translated versions")
            #if os(iOS)
            .navigationBarTitleDisplayMode(.inline)
            #endif
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button { dismiss() } label: { Label("Close", systemImage: "xmark") }
                }
            }
            .navigationDestination(for: NhentaiClient.NhGallery.self) { g in
                NhentaiDetailView(gallery: g)
            }
            .task {
                if result == nil { result = await NhVersionFinder.find(for: source) }
            }
        }
    }
}
