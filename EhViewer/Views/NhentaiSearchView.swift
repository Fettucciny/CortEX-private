import SwiftUI

/// Search form state for nhentai. Kept by the parent so the form reopens with the last search.
struct NhSearchForm: Equatable {
    var keywords = ""
    /// Comma-separated tag names, e.g. "big breasts, glasses"
    var includeTags = ""
    var excludeTags = ""
    var artists = ""
    var groups = ""
    var parodies = ""
    var characters = ""
    /// nhentai category slug, "" = any
    var category = ""
    /// nhentai language name, "" = any
    var language = ""
    var minPages = ""
    var maxPages = ""

    /// nhentai categories (same set the app already supports, see AdvancedSearchView.nhentaiSupportedCategories)
    static let categories: [(slug: String, label: String)] = [
        ("doujinshi", "Doujinshi"),
        ("manga", "Manga"),
        ("artistcg", "Artist CG"),
        ("western", "Western"),
        ("non-h", "Non-H"),
        ("misc", "Misc"),
    ]

    static let languages: [(code: String, label: String)] = [
        ("english", "English"),
        ("japanese", "Japanese"),
        ("chinese", "Chinese"),
    ]

    /// Split a comma-separated field into nhentai search values. Multi-word names are quoted,
    /// as the v2 search docs show (`tag:"big breasts"`); single words stay bare.
    private static func slugs(_ field: String) -> [String] {
        field.split(whereSeparator: { $0 == "," || $0 == "、" || $0 == "\n" })
            .map { $0.trimmingCharacters(in: .whitespaces).lowercased() }
            .filter { !$0.isEmpty }
            .map { name in
                let words = name.replacingOccurrences(of: "\"", with: "")
                    .split(separator: " ", omittingEmptySubsequences: true)
                    .joined(separator: " ")
                return words.contains(" ") ? "\"\(words)\"" : words
            }
    }

    /// One nhentai query string (`namespace:name`, `namespace:"two words"`, `pages:>=N`).
    var query: String {
        var parts: [String] = []
        let kw = keywords.trimmingCharacters(in: .whitespacesAndNewlines)
        if !kw.isEmpty { parts.append(kw) }
        parts += Self.slugs(includeTags).map { "tag:\($0)" }
        parts += Self.slugs(excludeTags).map { "-tag:\($0)" }
        parts += Self.slugs(artists).map { "artist:\($0)" }
        parts += Self.slugs(groups).map { "group:\($0)" }
        parts += Self.slugs(parodies).map { "parody:\($0)" }
        parts += Self.slugs(characters).map { "character:\($0)" }
        if !category.isEmpty { parts.append("category:\(category)") }
        if !language.isEmpty { parts.append("language:\(language)") }
        if let n = Int(minPages.trimmingCharacters(in: .whitespaces)), n > 0 { parts.append("pages:>=\(n)") }
        if let n = Int(maxPages.trimmingCharacters(in: .whitespaces)), n > 0 { parts.append("pages:<=\(n)") }
        return parts.joined(separator: " ")
    }

    var isEmpty: Bool { query.isEmpty }
}

/// nhentai-only search screen. E-Hentai keeps using AdvancedSearchView (its categories, star rating
/// and `language:x$` rules don't apply to nhentai).
struct NhentaiSearchView: View {
    @ObservedObject private var historyStore = SearchHistoryStore.shared
    @AppStorage(UDKey.excludeAIGenerated) private var excludeAI = false

    let onClose: () -> Void
    /// Returns the form (its `query` is the nhentai query string) and the chosen sort.
    let onApply: (_ form: NhSearchForm, _ sort: NhSortMode) -> Void

    @State private var form: NhSearchForm
    @State private var sort: NhSortMode

    private let hostKey = "nhentai"

    init(initialForm: NhSearchForm,
         initialSort: NhSortMode,
         onClose: @escaping () -> Void,
         onApply: @escaping (_ form: NhSearchForm, _ sort: NhSortMode) -> Void) {
        self.onClose = onClose
        self.onApply = onApply
        self._form = State(initialValue: initialForm)
        self._sort = State(initialValue: initialSort)
    }

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    TextField("Search nhentai", text: $form.keywords)
                        .textInputAutocapitalization(.never)
                        .autocorrectionDisabled()
                        .submitLabel(.search)
                        .onSubmit { apply() }
                    Picker("Sort", selection: $sort) {
                        ForEach(NhSortMode.allCases, id: \.self) { mode in
                            Text(mode.label).tag(mode)
                        }
                    }
                } header: {
                    Text("Keywords")
                }

                Section {
                    Picker("Language", selection: $form.language) {
                        Text("Any").tag("")
                        ForEach(NhSearchForm.languages, id: \.code) { entry in
                            Text(entry.label).tag(entry.code)
                        }
                    }
                    Picker("Category", selection: $form.category) {
                        Text("Any").tag("")
                        ForEach(NhSearchForm.categories, id: \.slug) { entry in
                            Text(entry.label).tag(entry.slug)
                        }
                    }
                    HStack {
                        Text("Pages")
                        Spacer()
                        TextField("Min", text: $form.minPages)
                            .keyboardType(.numberPad)
                            .multilineTextAlignment(.trailing)
                            .frame(width: 70)
                        Text("–").foregroundStyle(.secondary)
                        TextField("Max", text: $form.maxPages)
                            .keyboardType(.numberPad)
                            .multilineTextAlignment(.trailing)
                            .frame(width: 70)
                    }
                } header: {
                    Text("Filters")
                }

                Section {
                    tagField("Include tags", placeholder: "e.g. big breasts, glasses", text: $form.includeTags)
                    tagField("Exclude tags", placeholder: "e.g. yaoi, netorare", text: $form.excludeTags)
                } header: {
                    Text("Tags")
                } footer: {
                    Text("Separate multiple tags with commas. All included tags must match.")
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                }

                Section {
                    tagField("Artist", placeholder: "Artist name", text: $form.artists)
                    tagField("Group", placeholder: "Circle / group", text: $form.groups)
                    tagField("Parody", placeholder: "Series, e.g. original", text: $form.parodies)
                    tagField("Character", placeholder: "Character name", text: $form.characters)
                } header: {
                    Text("Artist & series")
                }

                Section {
                    Toggle(isOn: $excludeAI) {
                        Label("Exclude AI-generated", systemImage: "cpu")
                    }
                } footer: {
                    Text("Hides works tagged \"ai generated\" or with \"AI\" in the title. Applies to browsing and search on both sites.")
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                }

                if !form.isEmpty {
                    Section {
                        Text(form.query)
                            .font(.footnote.monospaced())
                            .foregroundStyle(.secondary)
                            .textSelection(.enabled)
                        Button("Reset all fields", role: .destructive) {
                            form = NhSearchForm()
                        }
                        .font(.footnote)
                    } header: {
                        Text("Query")
                    }
                }

                let history = historyStore.entries(forHostKey: hostKey)
                if !history.isEmpty {
                    Section {
                        // Same row layout as AdvancedSearchView (tap fix v02a-f12: contentShape outside the Button,
                        // no .buttonStyle(.plain) / .swipeActions).
                        ForEach(history) { entry in
                            Button {
                                applyHistory(entry)
                            } label: {
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(entry.displayLabel)
                                        .font(.body)
                                        .foregroundStyle(Color.primary)
                                        .lineLimit(2)
                                    Text(entry.savedAt, style: .relative)
                                        .font(.caption2)
                                        .foregroundStyle(.secondary)
                                }
                                .frame(maxWidth: .infinity, alignment: .leading)
                            }
                            .contentShape(Rectangle())
                        }
                        Button(role: .destructive) {
                            historyStore.clear(hostKey: hostKey)
                        } label: {
                            Label("Clear history", systemImage: "trash")
                        }
                        .font(.footnote)
                    } header: {
                        Text("Recent searches")
                    }
                }
            }
            .modifier(LiquidGlassFormBackground())
            .navigationTitle("nhentai search")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button { onClose() } label: { Label("Cancel", systemImage: "xmark") }
                }
                ToolbarItem(placement: .confirmationAction) {
                    Button { apply() } label: { Label("Search", systemImage: "magnifyingglass") }
                        .bold()
                }
            }
        }
    }

    private func tagField(_ title: String, placeholder: String, text: Binding<String>) -> some View {
        LabeledContent(title) {
            TextField(placeholder, text: text)
                .textInputAutocapitalization(.never)
                .autocorrectionDisabled()
                .multilineTextAlignment(.trailing)
                .submitLabel(.search)
                .onSubmit { apply() }
        }
    }

    private func apply() {
        let query = form.query
        historyStore.record(hostKey: hostKey, text: query, categories: [], languages: [])
        onApply(form, sort)
        onClose()
    }

    private func applyHistory(_ entry: SearchHistoryEntry) {
        // History stores the composed query string; older entries (from AdvancedSearchView's nhentai mode)
        // may also carry categories / languages, so fold those in too.
        var parts: [String] = []
        if !entry.text.isEmpty { parts.append(entry.text) }
        let slugByRaw = Dictionary(uniqueKeysWithValues: GalleryCategory.allCases.map { ($0.rawValue, $0) })
        for raw in entry.categories {
            if let cat = slugByRaw[raw], let slug = Self.legacyCategorySlug(cat) { parts.append("category:\(slug)") }
        }
        parts += entry.languages.map { "language:\($0)" }
        let query = parts.joined(separator: " ")
        historyStore.record(hostKey: hostKey, text: query, categories: [], languages: [])
        var keywordsOnly = NhSearchForm()
        keywordsOnly.keywords = query
        onApply(keywordsOnly, sort)
        onClose()
    }

    private static func legacyCategorySlug(_ c: GalleryCategory) -> String? {
        switch c {
        case .doujinshi: return "doujinshi"
        case .manga: return "manga"
        case .artistCG: return "artistcg"
        case .western: return "western"
        case .nonH: return "non-h"
        case .misc: return "misc"
        default: return nil
        }
    }
}
