import SwiftUI
import Combine

// MARK: - nhentai reader page store

/// Translated pages for NhentaiReaderView (it keeps its own `images` dictionary, not PageImageHolders).
@MainActor
final class NhTranslationStore: ObservableObject, TranslationPageSource {
    @Published var translated: [Int: PlatformImage] = [:]
    @Published var translating: Set<Int> = []

    var imageProvider: (Int) -> PlatformImage? = { _ in nil }
    var currentProvider: () -> Int = { 0 }
    var countProvider: () -> Int = { 0 }

    var pageCount: Int { countProvider() }
    var currentPage: Int { currentProvider() }
    func originalImage(for page: Int) -> PlatformImage? { imageProvider(page) }
    func hasTranslatedImage(for page: Int) -> Bool { translated[page] != nil }
    func setTranslating(_ page: Int, _ on: Bool) {
        if on { translating.insert(page) } else { translating.remove(page) }
    }
    func deliver(_ image: PlatformImage, for page: Int) {
        translated[page] = image
        // keep memory bounded: drop translations far from the reader
        let center = currentProvider()
        for key in translated.keys where abs(key - center) > 12 { translated[key] = nil }
    }
}

// MARK: - E-Hentai reader adapter

@MainActor
final class ReaderTranslationSource: TranslationPageSource {
    private let viewModel: ReaderViewModel
    private let gid: Int
    var isActive = true

    init(viewModel: ReaderViewModel, gid: Int) {
        self.viewModel = viewModel
        self.gid = gid
    }

    var pageCount: Int { viewModel.totalPages }
    var currentPage: Int { viewModel.currentIndex }
    func originalImage(for page: Int) -> PlatformImage? { viewModel.holder(for: page).originalImage }
    func hasTranslatedImage(for page: Int) -> Bool {
        let h = viewModel.holder(for: page)
        return h.translatedImage != nil || h.translatedImageEvicted
    }
    func setTranslating(_ page: Int, _ on: Bool) { viewModel.holder(for: page).isTranslating = on }
    func deliver(_ image: PlatformImage, for page: Int) {
        let holder = viewModel.holder(for: page)
        holder.translatedCacheKey = "\(gid)_\(page)"
        holder.translatedImage = image
        holder.translatedImageEvicted = false
        if isActive { holder.showTranslated() }
        // evict far pages to disk (same policy as before)
        let center = viewModel.currentIndex
        for p in 0..<viewModel.totalPages where abs(p - center) > 10 {
            let h = viewModel.holder(for: p)
            if h.translatedImage != nil && !h.translatedImageEvicted { h.evictTranslatedImage() }
        }
    }
}

#if targetEnvironment(macCatalyst)
// Translation framework isn't available on Mac Catalyst
struct TranslationManagerView: View {
    let viewModel: ReaderViewModel
    let gid: Int
    let targetLang: String
    let sourceLang: String
    let isActive: Bool
    var galleryLanguage: String? = nil
    var body: some View { Color.clear.frame(width: 0, height: 0) }
}

struct NhTranslationManagerView: View {
    let store: NhTranslationStore
    let targetLang: String
    let sourceLang: String
    let isActive: Bool
    var galleryLanguage: String? = nil
    var body: some View { Color.clear.frame(width: 0, height: 0) }
}
#else
import Translation

/// Hidden view placed once in the E-Hentai reader. The translation loop runs inside
/// `.translationTask`, the only place Apple guarantees the session is valid.
struct TranslationManagerView: View {
    let viewModel: ReaderViewModel
    let gid: Int
    let targetLang: String
    let sourceLang: String // "auto" or a language code
    let isActive: Bool
    var galleryLanguage: String? = nil

    @StateObject private var engine = PageTranslationEngine()
    @State private var config: TranslationSession.Configuration?
    @State private var adapter: ReaderTranslationSource?

    private var resolvedSource: String {
        TranslationLanguages.resolveSource(setting: sourceLang, galleryLanguage: galleryLanguage)
    }

    var body: some View {
        Color.clear.frame(width: 0, height: 0)
            .allowsHitTesting(false)
            .onAppear { if isActive { activate() } }
            .onChange(of: isActive) { _, on in on ? activate() : deactivate() }
            .onChange(of: targetLang) { _, _ in restartIfActive() }
            .onChange(of: sourceLang) { _, _ in restartIfActive() }
            .translationTask(config) { session in
                let source = adapter ?? ReaderTranslationSource(viewModel: viewModel, gid: gid)
                adapter = source
                await engine.run(session: session, source: source,
                                 sourceLang: resolvedSource, targetLang: targetLang)
            }
            .onDisappear { config = nil }
    }

    private func activate() {
        let source = adapter ?? ReaderTranslationSource(viewModel: viewModel, gid: gid)
        source.isActive = true
        adapter = source
        for i in 0..<viewModel.totalPages {
            let h = viewModel.holder(for: i)
            h.translationActive = true
            if h.translatedImage != nil || h.translatedImageEvicted { h.showTranslated() }
        }
        let target = TranslationLanguages.localeLanguage(targetLang)
        let src = TranslationLanguages.localeLanguage(resolvedSource)
        if config == nil {
            config = TranslationSession.Configuration(source: src, target: target)
        } else {
            config?.invalidate()  // re-runs the task
        }
    }

    private func deactivate() {
        config = nil  // cancels the running loop
        adapter?.isActive = false
        for i in 0..<viewModel.totalPages { viewModel.holder(for: i).showOriginal() }
    }

    private func restartIfActive() {
        guard isActive else { return }
        engine.reset()
        for i in 0..<viewModel.totalPages {
            let h = viewModel.holder(for: i)
            h.translatedImage = nil
            h.translatedImageEvicted = false
            h.showOriginal()
            h.translationActive = true
        }
        config = nil
        DispatchQueue.main.async { activate() }
    }
}

/// Same as TranslationManagerView, for NhentaiReaderView.
struct NhTranslationManagerView: View {
    @ObservedObject var store: NhTranslationStore
    let targetLang: String
    let sourceLang: String
    let isActive: Bool
    var galleryLanguage: String? = nil

    @StateObject private var engine = PageTranslationEngine()
    @State private var config: TranslationSession.Configuration?

    private var resolvedSource: String {
        TranslationLanguages.resolveSource(setting: sourceLang, galleryLanguage: galleryLanguage)
    }

    var body: some View {
        Color.clear.frame(width: 0, height: 0)
            .allowsHitTesting(false)
            .onAppear { if isActive { start() } }
            .onChange(of: isActive) { _, on in on ? start() : (config = nil) }
            .onChange(of: targetLang) { _, _ in restart() }
            .onChange(of: sourceLang) { _, _ in restart() }
            .translationTask(config) { session in
                await engine.run(session: session, source: store,
                                 sourceLang: resolvedSource, targetLang: targetLang)
            }
            .onDisappear { config = nil }
    }

    private func start() {
        let target = TranslationLanguages.localeLanguage(targetLang)
        let src = TranslationLanguages.localeLanguage(resolvedSource)
        if config == nil {
            config = TranslationSession.Configuration(source: src, target: target)
        } else {
            config?.invalidate()
        }
    }

    private func restart() {
        guard isActive else { return }
        engine.reset()
        store.translated.removeAll()
        config = nil
        DispatchQueue.main.async { start() }
    }
}
#endif
