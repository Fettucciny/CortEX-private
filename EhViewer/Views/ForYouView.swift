import SwiftUI
import Combine

@MainActor
final class ForYouViewModel: ObservableObject {
    @Published var items: [NhentaiClient.NhGallery] = []
    /// full-color works for the row at the top
    @Published var colorItems: [NhentaiClient.NhGallery] = []
    /// the grid's column count, set by the view: picks are four full rows of it
    var columns = 3

    /// The most columns any screen shows (the iPhone Duo's inner screen held sideways), so the full-color row
    /// stays full after a fold or turn.
    static let maxColumns = 7
    @Published var seedTags: [String] = []
    @Published var language: String?
    @Published var isLoading = false
    @Published var errorMessage: String?

    /// ids shown in the last few refreshes, so pull-to-refresh brings new picks
    private var recentHistory: [[Int]] = []
    private var refreshTask: Task<Void, Never>?

    func loadIfNeeded() async {
        guard items.isEmpty, !isLoading else { return }
        await refresh()
    }

    /// Runs in its own Task: `.refreshable` cancels its task when the pull-down spinner goes away or
    /// the view redraws, which used to abort the refresh silently (old picks stayed).
    func refresh() async {
        if let running = refreshTask {
            await running.value
            return
        }
        let task = Task<Void, Never> { [weak self] in
            guard let self else { return }
            await self.performRefresh()
        }
        refreshTask = task
        await task.value
        refreshTask = nil
    }

    private func performRefresh() async {
        guard !isLoading else { return }
        isLoading = true
        errorMessage = nil
        defer { isLoading = false }
        let recent = Set(recentHistory.flatMap { $0 })
        do {
            let result = try await ForYouRecommender.recommend(
                recentlyShown: recent,
                count: max(ForYouRecommender.count, columns * 4),
                colorCount: Self.maxColumns)
            items = result.galleries
            colorItems = result.colorGalleries
            seedTags = result.seedTags
            language = result.language
            recentHistory.append((result.galleries + result.colorGalleries).map(\.id))
            if recentHistory.count > 4 { recentHistory.removeFirst() }
            if result.galleries.isEmpty {
                errorMessage = "Nothing matched this time. Pull down to try other tags."
            }
        } catch is CancellationError {
            LogManager.shared.log("ForYou", "refresh cancelled")
        } catch {
            LogManager.shared.log("ForYou", "refresh failed: \(error.localizedDescription)")
            errorMessage = "Couldn't load recommendations: \(error.localizedDescription)"
        }
    }
}

/// "For You" tab: a row of full-color works, then four rows of nhentai works picked from favorites' tags and
/// recent searches. Pull down for a new set.
struct ForYouView: View {
    @StateObject private var viewModel = ForYouViewModel()
    @StateObject private var navPathBox = NavigationPathBox()
    @ObservedObject private var rateLimit = NhRateLimitStatus.shared

    @Environment(\.windowSize) private var windowSize
    // iPhone Duo: more columns on the inner screen (GalleryGridColumns.phoneColumnCount)
    private var columnCount: Int { GalleryGridColumns.phoneColumnCount(windowSize: windowSize) }
    private var columns: [GridItem] {
        Array(repeating: GridItem(.flexible(), spacing: 10), count: columnCount)
    }

    var body: some View {
        NavigationStack(path: $navPathBox.path) {
            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    basedOnHeader

                    if viewModel.isLoading, let until = rateLimit.waitingUntil, until > Date() {
                        Label("Waiting for nhentai's request limit (about \(max(1, Int(until.timeIntervalSinceNow.rounded())))s)…",
                              systemImage: "hourglass")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }

                    if viewModel.items.isEmpty && viewModel.isLoading {
                        LazyVGrid(columns: columns, spacing: 14) {
                            ForEach(0..<(columnCount * 5), id: \.self) { _ in
                                placeholderTile
                            }
                        }
                    } else if viewModel.items.isEmpty {
                        ContentUnavailableView {
                            Label("No recommendations yet", systemImage: "sparkles")
                        } description: {
                            Text(viewModel.errorMessage ?? "Favorite some works or search by tag on nhentai, then pull down to refresh.")
                        }
                        .padding(.top, 40)
                    } else {
                        if !viewModel.colorItems.isEmpty {
                            // at least one full row of full-color work (user's request 2026-12-17)
                            sectionHeader("Full color", systemImage: "paintpalette")
                            LazyVGrid(columns: columns, spacing: 14) {
                                ForEach(viewModel.colorItems.prefix(columnCount), id: \.id) { gallery in
                                    Button {
                                        navPathBox.path.append(gallery)
                                    } label: {
                                        tile(gallery)
                                    }
                                    .buttonStyle(.plain)
                                }
                            }
                            sectionHeader("More for you", systemImage: "sparkles")
                        }
                        LazyVGrid(columns: columns, spacing: 14) {
                            ForEach(viewModel.items, id: \.id) { gallery in
                                Button {
                                    navPathBox.path.append(gallery)
                                } label: {
                                    tile(gallery)
                                }
                                .buttonStyle(.plain)
                            }
                        }
                        if let msg = viewModel.errorMessage {
                            Text(msg)
                                .font(.footnote)
                                .foregroundStyle(.secondary)
                        }
                    }
                }
                .padding(.horizontal, 12)
                .padding(.vertical, 10)
            }
            .refreshable { await viewModel.refresh() }
            .scrollBounceBehavior(.always)
            .navigationTitle("For You")
            #if os(iOS)
            .navigationBarTitleDisplayMode(.large)
            #endif
            .toolbar {
                ToolbarItem(placement: .automatic) {
                    if viewModel.isLoading {
                        ProgressView()
                    } else {
                        Button {
                            Task { await viewModel.refresh() }
                        } label: {
                            Label("Refresh", systemImage: "arrow.clockwise")
                        }
                    }
                }
            }
            .navigationDestination(for: NhentaiClient.NhGallery.self) { nh in
                NhentaiDetailView(gallery: nh)
            }
            .task {
                viewModel.columns = columnCount
                await viewModel.loadIfNeeded()
            }
            .onChange(of: columnCount) { _, n in viewModel.columns = n }
        }
        .environment(\.navPathBox, navPathBox)
    }

    @ViewBuilder
    private var basedOnHeader: some View {
        if !viewModel.seedTags.isEmpty || viewModel.language != nil {
            VStack(alignment: .leading, spacing: 6) {
                Text("Based on your favorites and searches")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 6) {
                        if let lang = viewModel.language {
                            chip(lang.capitalized, systemImage: "globe")
                        }
                        ForEach(viewModel.seedTags, id: \.self) { tag in
                            chip(tag, systemImage: "tag")
                        }
                    }
                }
            }
        }
    }

    private func sectionHeader(_ title: String, systemImage: String) -> some View {
        Label(title, systemImage: systemImage)
            .font(.subheadline.weight(.semibold))
            .foregroundStyle(.secondary)
            .padding(.top, 2)
    }

    private func chip(_ text: String, systemImage: String) -> some View {
        Label(text, systemImage: systemImage)
            .font(.caption.weight(.medium))
            .padding(.horizontal, 9)
            .padding(.vertical, 5)
            .background(Color.accentColor.opacity(0.14), in: Capsule())
            .foregroundStyle(Color.accentColor)
    }

    private func tile(_ gallery: NhentaiClient.NhGallery) -> some View {
        VStack(alignment: .leading, spacing: 5) {
            Color.clear
                .aspectRatio(0.7, contentMode: .fit)
                .overlay { NhentaiCoverView(gallery: gallery) }
                .fullColorCorner(FullColorTag.isFullColor(gallery), size: 22)
                .languageCorner(GalleryLanguageTag.of(gallery), size: 22)
                .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
                .overlay(alignment: .bottomTrailing) {
                    Text("\(gallery.num_pages)P")
                        .font(.caption2.weight(.semibold))
                        .padding(.horizontal, 5)
                        .padding(.vertical, 2)
                        .background(.black.opacity(0.6), in: Capsule())
                        .foregroundStyle(.white)
                        .padding(5)
                }
            Text(gallery.englishTitle)
                .font(.caption2)
                .lineLimit(2)
                .multilineTextAlignment(.leading)
                .frame(maxWidth: .infinity, alignment: .leading)
        }
        .contentShape(Rectangle())
    }

    private var placeholderTile: some View {
        VStack(alignment: .leading, spacing: 5) {
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .fill(Color.gray.opacity(0.15))
                .aspectRatio(0.7, contentMode: .fit)
                .overlay { ProgressView() }
            RoundedRectangle(cornerRadius: 3).fill(Color.gray.opacity(0.15)).frame(height: 10)
        }
    }
}
