import SwiftUI

/// 田中要望 2026-04-30: 既存の `.searchable` (日本語有利 baseQuery 込み) を撤回し、
/// 検索ボタン → 専用画面で全カテゴリ + 言語を任意指定する新検索 UX。
///
/// `Mode` で E-Hentai / nhentai を切り替え。
///   - .ehentai: f_search + f_cats を使う既存仕様 (categoryFilter Int? + baseQuery String? を返す)
///   - .nhentai: タグ namespace を直接 query に含めて 1 本にする (categoryFilter / baseQuery は nil で
///     searchText 1 本のみ親に渡す)
struct AdvancedSearchView: View {
    enum Mode {
        case ehentai(GalleryHost)
        case nhentai

        var prompt: String {
            switch self {
            case .ehentai(let host):
                return host == .exhentai
                    ? String(localized: "Search ExHentai")
                    : String(localized: "Search E-Hentai")
            case .nhentai:
                return String(localized: "Search nhentai")
            }
        }
    }

    @Environment(\.dismiss) private var dismiss
    @ObservedObject private var historyStore = SearchHistoryStore.shared
    let mode: Mode
    /// overlay 表示の場合 dismiss() が効かないので外部から閉じる手段を渡す。
    /// nil の場合は @Environment(\.dismiss) を使う (sheet/fullScreenCover 用)。
    let onClose: (() -> Void)?
    let onApply: (_ searchText: String,
                  _ categoryFilter: Int?,
                  _ baseQuery: String?,
                  _ categories: Set<GalleryCategory>,
                  _ languages: Set<String>,
                  _ minRating: Int) -> Void

    @State private var searchText: String
    @State private var selectedCategories: Set<GalleryCategory>
    @State private var selectedLanguages: Set<String>
    @State private var minRating = 0
    @AppStorage(UDKey.excludeAIGenerated) private var excludeAI = false

    /// 履歴 store key (host ごとに分離)
    private var hostKey: String {
        switch mode {
        case .ehentai(let h): return h == .exhentai ? "exhentai" : "ehentai"
        case .nhentai: return "nhentai"
        }
    }

    init(
        mode: Mode,
        initialText: String = "",
        initialCategories: Set<GalleryCategory> = [],
        initialLanguages: Set<String> = [],
        onClose: (() -> Void)? = nil,
        onApply: @escaping (_ searchText: String,
                            _ categoryFilter: Int?,
                            _ baseQuery: String?,
                            _ categories: Set<GalleryCategory>,
                            _ languages: Set<String>,
                            _ minRating: Int) -> Void
    ) {
        self.mode = mode
        self.onClose = onClose
        self.onApply = onApply
        self._searchText = State(initialValue: initialText)
        self._selectedCategories = State(initialValue: initialCategories)
        self._selectedLanguages = State(initialValue: initialLanguages)
    }

    private func close() {
        if let onClose { onClose() } else { dismiss() }
    }

    /// 言語コードと表示名のリスト (E-Hentai のタグ namespace `language:`)
    /// `translated` は「翻訳フラグ」で言語ではない (英訳作品は `language:english + translated`)。
    /// ここに含めると除外戦略で翻訳作品全般が弾かれるので除外。
    static let allLanguages: [(code: String, label: String)] = [
        ("japanese", "Japanese"),
        ("english", "English"),
        ("chinese", "Chinese"),
        ("korean", "Korean"),
        ("french", "French"),
        ("german", "German"),
        ("italian", "Italian"),
        ("portuguese", "Portuguese"),
        ("russian", "Russian"),
        ("ukrainian", "Ukrainian"),
        ("spanish", "Spanish"),
    ]

    /// nhentai の主要言語 (実際にタグが多く付いている 3 言語に絞る)
    static let nhentaiLanguages: [(code: String, label: String)] = [
        ("japanese", "Japanese"),
        ("english", "English"),
        ("chinese", "Chinese"),
    ]

    /// nhentai 実在カテゴリ 6 種 (NClientV2/V3 の DatabaseHelper::insertCategoryTags を根拠)。
    /// imageset/gamecg/cosplay/asianporn は nhentai 公式に存在しないため除外。
    static let nhentaiSupportedCategories: [GalleryCategory] = [
        .doujinshi, .manga, .artistCG, .western, .nonH, .misc
    ]

    private var languageList: [(code: String, label: String)] {
        switch mode {
        case .ehentai: return Self.allLanguages
        case .nhentai: return Self.nhentaiLanguages
        }
    }

    private var categoryList: [GalleryCategory] {
        switch mode {
        case .ehentai: return GalleryCategory.allCases
        case .nhentai: return Self.nhentaiSupportedCategories
        }
    }

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    TextField(mode.prompt, text: $searchText)
                        .textInputAutocapitalization(.never)
                        .autocorrectionDisabled()
                        .submitLabel(.search)
                        .onSubmit { applyAndDismiss() }
                } header: {
                    Text("Search keyword")
                }

                if case .ehentai = mode {
                    Section {
                        HStack(spacing: 8) {
                            ForEach(1...5, id: \.self) { i in
                                Image(systemName: i <= minRating ? "star.fill" : "star")
                                    .font(.title2).foregroundStyle(.yellow)
                                    .contentShape(Rectangle())
                                    .onTapGesture { minRating = (minRating == i ? 0 : i) }
                            }
                            Spacer()
                            Text(minRating >= 2 ? "★\(minRating) and up only" : "Any")
                                .font(.caption).foregroundStyle(.secondary)
                        }
                    } header: {
                        Text("Minimum rating")
                    }
                }

                if case .ehentai = mode {
                    Section {
                        Toggle(isOn: $excludeAI) {
                            Label("Exclude AI-generated", systemImage: "cpu")
                        }
                    } footer: {
                        Text("Hides works tagged \"ai generated\" or with \"AI\" in the title. Applies to browsing and search on both sites.")
                            .font(.footnote)
                            .foregroundStyle(.secondary)
                    }
                }

                Section {
                    LazyVGrid(
                        columns: [GridItem(.adaptive(minimum: 110), spacing: 8)],
                        alignment: .leading,
                        spacing: 8
                    ) {
                        ForEach(categoryList, id: \.self) { cat in
                            CategoryChip(
                                category: cat,
                                selected: selectedCategories.contains(cat)
                            ) { toggle(cat) }
                        }
                    }
                    .padding(.vertical, 4)
                    HStack {
                        Button("Select All") { selectedCategories = Set(categoryList) }
                            .buttonStyle(.bordered)
                            .controlSize(.small)
                        Button("Clear") { selectedCategories.removeAll() }
                            .buttonStyle(.bordered)
                            .controlSize(.small)
                        Spacer()
                    }
                } header: {
                    Text(categoryHeader)
                } footer: {
                    if case .nhentai = mode {
                        Text("nhentai doesn't support OR queries. Multiple selections become an AND query and rarely return results — single selection recommended.")
                            .font(.footnote)
                            .foregroundStyle(.secondary)
                    }
                }

                Section {
                    ForEach(languageList, id: \.code) { entry in
                        // entry.label は "日本語" 等の動的 String なので LocalizedStringKey 経由で localize。
                        Toggle(LocalizedStringKey(entry.label), isOn: Binding(
                            get: { selectedLanguages.contains(entry.code) },
                            set: { on in
                                if on { selectedLanguages.insert(entry.code) }
                                else { selectedLanguages.remove(entry.code) }
                            }
                        ))
                    }
                    if !selectedLanguages.isEmpty {
                        Button("Clear") { selectedLanguages.removeAll() }
                            .buttonStyle(.bordered)
                            .controlSize(.small)
                    }
                } header: {
                    Text("Language (empty = all)")
                } footer: {
                    Text(languageFooter)
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                }

                let history = historyStore.entries(forHostKey: hostKey)
                if !history.isEmpty {
                    Section {
                        // fix (2026-05-16, v02a-f12): 検索履歴タップ無反応の修正。
                        // 主因は親 overlay 側の hit 吸収 (GalleryListView 側で撤去済)。
                        // 行側は以下の構成で安定動作することを実機確認済み:
                        //   - .contentShape(Rectangle()) は Button の外側に配置
                        //   - .frame(maxWidth: .infinity) は label 内に維持
                        //   - .buttonStyle(.plain) / .swipeActions は付けない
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
                                .onAppear {
                                    LogManager.shared.log("AdvSearch", "row appeared: '\(entry.displayLabel)' id=\(entry.id.uuidString.prefix(8))")
                                }
                            }
                            // tap 領域の安定化: label 内ではなく Button 外側に置く (v02a-f12 fix)
                            .contentShape(Rectangle())
                            // 注意: .buttonStyle(.plain) と .swipeActions(削除) はタップ判定に
                            // 干渉し得るため付けない (履歴削除は「履歴をすべて消去」で代替)
                        }
                        Button(role: .destructive) {
                            historyStore.clear(hostKey: hostKey)
                        } label: {
                            Label("Clear all history", systemImage: "trash")
                        }
                        .font(.footnote)
                    } header: {
                        Text("Recent searches")
                    }
                }
            }
            .modifier(LiquidGlassFormBackground())
            .navigationTitle("Search")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button { close() } label: { Label("Cancel", systemImage: "xmark") }
                }
                ToolbarItem(placement: .confirmationAction) {
                    Button { applyAndDismiss() } label: { Label("Search", systemImage: "magnifyingglass") }
                        .bold()
                }
            }
        }
    }

    private var categoryHeader: String {
        switch mode {
        case .ehentai: return String(localized: "Categories (empty = all)")
        case .nhentai: return String(localized: "Categories (empty = all, single selection recommended)")
        }
    }

    private var languageFooter: String {
        switch mode {
        case .ehentai:
            return String(localized: "Single non-Japanese selection uses strict `language:X$` match. Japanese alone or multiple selections exclude other languages instead (E-Hentai doesn't support OR).")
        case .nhentai:
            return String(localized: "nhentai doesn't support OR queries. Multiple selections become AND and often return zero results — single selection recommended.")
        }
    }

    private func toggle(_ c: GalleryCategory) {
        if selectedCategories.contains(c) {
            selectedCategories.remove(c)
        } else {
            selectedCategories.insert(c)
        }
    }

    /// nhentai の `category:` namespace で使う slug (英小文字 + spaceless)
    private static func nhentaiCategorySlug(_ c: GalleryCategory) -> String {
        switch c {
        case .doujinshi: return "doujinshi"
        case .manga: return "manga"
        case .artistCG: return "artistcg"
        case .gameCG: return "gamecg"
        case .western: return "western"
        case .nonH: return "non-h"
        case .imageSet: return "imageset"
        case .cosplay: return "cosplay"
        case .asianPorn: return "asianporn"
        case .misc: return "misc"
        }
    }

    /// 履歴 entry をタップしたら state を復元 → 即検索実行。
    private func applyHistory(_ entry: SearchHistoryEntry) {
        // 田中報告 2026-05-16: 一部 entry がタップ無反応の切り分け診断ログ。
        LogManager.shared.log("AdvSearch", "applyHistory tap: '\(entry.displayLabel)' id=\(entry.id.uuidString.prefix(8)) host=\(entry.hostKey)")
        searchText = entry.text
        let categoryRawValues = Set(entry.categories)
        selectedCategories = Set(categoryList.filter { categoryRawValues.contains($0.rawValue) })
        selectedLanguages = Set(entry.languages)
        applyAndDismiss()
    }

    private func recordHistory() {
        let trimmedText = searchText.trimmingCharacters(in: .whitespacesAndNewlines)
        let cats = selectedCategories.map { $0.rawValue }.sorted()
        let langs = selectedLanguages.sorted()
        historyStore.record(
            hostKey: hostKey,
            text: trimmedText,
            categories: cats,
            languages: langs
        )
    }

    private func applyAndDismiss() {
        recordHistory()
        let trimmedText = searchText.trimmingCharacters(in: .whitespacesAndNewlines)
        switch mode {
        case .ehentai:
            let categoryFilter: Int? = {
                guard !selectedCategories.isEmpty else { return nil }
                if selectedCategories.count == GalleryCategory.allCases.count { return nil }
                return GalleryCategory.excludeAllExcept(Array(selectedCategories))
            }()
            let baseQuery: String? = {
                guard !selectedLanguages.isEmpty else { return nil }
                // 日本語原文作品は `language:japanese` タグが付かない (タグなし=日本語デフォルト)。
                // よって日本語選択は除外戦略、それ以外単独選択は include 戦略。f_search は OR 不可。
                if selectedLanguages.contains("japanese") || selectedLanguages.count >= 2 {
                    let definedCodes = Set(Self.allLanguages.map { $0.code })
                    let toExclude = definedCodes.subtracting(selectedLanguages)
                    return toExclude.map { "-language:\($0)" }.sorted().joined(separator: " ")
                }
                if let only = selectedLanguages.first {
                    return "language:\(only)$"
                }
                return nil
            }()
            onApply(trimmedText, categoryFilter, baseQuery, selectedCategories, selectedLanguages, minRating)

        case .nhentai:
            // nhentai は単一 query 文字列で検索。タグ namespace を直接埋め込む。
            // OR 不可なので複数選択は AND 扱い → 単一選択を促す UI 表示済み。
            // 全選択は「指定なし」扱い。
            var parts: [String] = []
            if !trimmedText.isEmpty { parts.append(trimmedText) }
            // 全選択は「指定なし」扱い (nhentai はサポートカテゴリのみで判定)
            if !selectedCategories.isEmpty,
               selectedCategories.count != Self.nhentaiSupportedCategories.count {
                for cat in selectedCategories.sorted(by: { $0.rawValue < $1.rawValue }) {
                    parts.append("category:\(Self.nhentaiCategorySlug(cat))")
                }
            }
            for lang in selectedLanguages.sorted() {
                parts.append("language:\(lang)")
            }
            let nhQuery = parts.joined(separator: " ")
            onApply(nhQuery, nil, nil, selectedCategories, selectedLanguages, 0)
        }
        close()
    }
}

/// iOS 26+ の Liquid Glass エフェクト (実機で対応している場合のみ Form の標準背景を消す)。
/// 旧 OS は Form のデフォルト不透明背景のまま (chip 色が問題なく出る既存挙動を維持)。
struct LiquidGlassFormBackground: ViewModifier {
    func body(content: Content) -> some View {
        if #available(iOS 26.0, *) {
            content
                .scrollContentBackground(.hidden)
                .background(Color.clear)
                .toolbarBackground(.hidden, for: .navigationBar)
        } else {
            content
        }
    }
}

private struct CategoryChip: View {
    let category: GalleryCategory
    let selected: Bool
    let onTap: () -> Void
    var body: some View {
        Button(action: onTap) {
            Text(category.rawValue.uppercased())
                .font(.caption.bold())
                .lineLimit(1)
                .minimumScaleFactor(0.7)
                .padding(.horizontal, 12)
                .padding(.vertical, 8)
                .frame(maxWidth: .infinity)
                .background(selected ? Color(hex: category.color) : Color.gray.opacity(0.18))
                .foregroundStyle(selected ? Color.white : Color.primary)
                .clipShape(Capsule())
                .overlay(
                    Capsule().stroke(
                        selected ? Color.clear : Color.gray.opacity(0.3),
                        lineWidth: 1
                    )
                )
        }
        .buttonStyle(.plain)
    }
}
