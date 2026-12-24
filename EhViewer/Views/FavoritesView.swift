import SwiftUI
import TipKit

struct FavoritesView: View {
    @StateObject private var viewModel = FavoritesViewModel()
    @ObservedObject var authVM: AuthViewModel
    @ObservedObject private var favCache = FavoritesCache.shared
    @ObservedObject private var nhFavCache = NhentaiFavoritesCache.shared
    @State private var showWallpaper = false
    @State private var favSource: GallerySource = .nhentai
    @State private var nhFavorites: [NhentaiClient.NhGallery] = []
    @State private var isLoadingNh = false
    @State private var nhErrorMessage: String?
    @State private var showSyncLog = false
    @State private var searchText = ""
    @State private var nhSortOrder: FavoritesSort = .dateDesc
    @State private var tabBarHidden = false
    /// サーバー側と同期成功したIDsのセット（緑チェックマーク表示用）
    @State private var nhSyncedIds: Set<Int> = []
    @StateObject private var navPathBox = NavigationPathBox()
    @State private var previewEhGallery: Gallery?
    @State private var previewNhGallery: NhentaiClient.NhGallery?
    @State private var previewEhReader: GalleryPreviewReaderRequest?
    @State private var previewNhReader: NhentaiPreviewReaderRequest?

    var body: some View {
        NavigationStack(path: $navPathBox.path) {
            VStack(spacing: 0) {
                // ソース切替
                Picker("Source", selection: $favSource) {
                    Text("nhentai").tag(GallerySource.nhentai)
                    Text("E-Hentai").tag(GallerySource.ehentai)
                }
                .pickerStyle(.segmented)
                .padding(.horizontal)
                .padding(.top, 6)

                if favSource == .nhentai {
                    nhentaiFavoritesContent
                } else {

                // ステータスバー
                HStack {
                    if !viewModel.galleries.isEmpty || viewModel.isFromCache {
                        Text("\(viewModel.totalLoaded) items")
                            .font(.caption)
                            .foregroundStyle(.secondary)

                        if viewModel.isFromCache {
                            Text("(Cache)")
                                .font(.caption)
                                .foregroundStyle(.orange)
                        }

                        Text("Updated: \(viewModel.lastUpdatedText)")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }

                    Spacer()

                    if viewModel.isLoading {
                        ProgressView()
                            .scaleEffect(0.6)
                        Text("Loading...")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }

                    Menu {
                        ForEach(FavoritesSort.allCases, id: \.self) { sort in
                            Button {
                                viewModel.sortOrder = sort
                                viewModel.applyFilter()
                            } label: {
                                HStack {
                                    Text(sort.rawValue)
                                    if viewModel.sortOrder == sort {
                                        Image(systemName: "checkmark")
                                    }
                                }
                            }
                        }
                    } label: {
                        Label("Sort", systemImage: "arrow.up.arrow.down")
                            .font(.caption)
                    }

                    Button {
                        Task { await viewModel.refreshFromServer() }
                    } label: {
                        Image(systemName: "arrow.clockwise")
                            .font(.caption)
                    }
                    .disabled(viewModel.isLoading)
                }
                .padding(.horizontal)
                .padding(.vertical, 6)

                // ギャラリーリスト
                List {
                    ForEach(viewModel.galleries) { gallery in
                        // UI 刷新 Phase 1.9 (2026-07-03): カード化 (一覧と同型)
                        CardDesign.cardChrome(GalleryCardView(gallery: gallery))
                            .listRowBackground(Color.clear)
                            .listRowSeparator(.hidden)
                            .contentShape(Rectangle())
                            .onTapGesture {
                                navPathBox.path.append(gallery)
                            }
                            // iPadでGalleryCardView内のNavigationLinkが長押しを奪うので
                            // highPriorityGestureで優先度を上げる
                            .highPriorityGesture(
                                LongPressGesture(minimumDuration: 0.4, maximumDistance: 15)
                                    .onEnded { _ in
                                        #if canImport(UIKit)
                                        UIImpactFeedbackGenerator(style: .medium).impactOccurred()
                                        #endif
                                        previewEhGallery = gallery
                                    }
                            )
                    }

                    if viewModel.galleries.isEmpty && !viewModel.isLoading {
                        ContentUnavailableView {
                            Label(
                                viewModel.searchText.isEmpty ? "No favorites" : "No results",
                                systemImage: viewModel.searchText.isEmpty ? "heart.slash" : "magnifyingglass"
                            )
                        } description: {
                            if let error = viewModel.errorMessage {
                                Text(error)
                            } else if !authVM.isLoggedIn {
                                Text("Please log in")
                            } else if viewModel.totalLoaded == 0 {
                                Text("Tap ↻ to fetch from server")
                            } else if !viewModel.searchText.isEmpty {
                                Text("No favorites matching \"\(viewModel.searchText)\"")
                            }
                        }
                    }
                }
                .listStyle(.plain)
                .scrollContentBackground(.hidden)
                .background(CardDesign.listBackground.ignoresSafeArea())
                .refreshable {
                    await viewModel.refreshFromServer()
                }
                .onScrollGeometryChange(for: CGFloat.self) { geo in
                    geo.contentOffset.y
                } action: { oldVal, newVal in
                    let delta = newVal - oldVal
                    if abs(delta) > 100 { return }
                    if delta > 8 { tabBarHidden = true }
                    else if delta < -5 { tabBarHidden = false }
                }

                } // end E-Hentai else
            }
            .navigationTitle("Favorites")
            #if os(iOS)
            .navigationBarTitleDisplayMode(.inline)
            .toolbar(.visible, for: .tabBar)  // always shown (no hide-on-scroll)
            // Show the tab bar again when leaving this tab: a hidden tab bar otherwise stays
            // hidden on the next tab, whose own (unchanged) "visible" value is never re-applied.
            .onDisappear { tabBarHidden = false }
            .animation(.smooth(duration: 0.25), value: tabBarHidden)
            #endif
            .toolbar {
                ToolbarItem(placement: .automatic) {
                    Button {
                        showWallpaper = true
                    } label: {
                        Label("Wallpaper", systemImage: "rectangle.grid.3x2.fill")
                    }
                }
            }
            #if os(iOS)
            .fullScreenCover(isPresented: $showWallpaper) {
                WallpaperView {
                    AppDelegate.orientationLock = .all
                    showWallpaper = false
                }
                .onAppear {
                    AppDelegate.orientationLock = .portrait
                    // 現在横画面なら縦に戻す
                    // (not on the iPhone Duo's inner screen, which is free to turn)
                    if ScreenKind.of(ScreenKind.currentWindowSize) != .foldInner,
                       let scene = UIApplication.shared.connectedScenes.first as? UIWindowScene {
                        scene.requestGeometryUpdate(.iOS(interfaceOrientations: .portrait))
                    }
                }
            }
            #endif
            .searchable(text: $searchText, prompt: "Search favorites...")
            .onChange(of: searchText) {
                if favSource == .ehentai {
                    viewModel.searchText = searchText
                    viewModel.applyFilter()
                }
            }
            .onChange(of: favSource) { _, newSource in
                searchText = ""
                viewModel.searchText = ""
                viewModel.applyFilter()
                if newSource == .nhentai {
                    loadNhFromCache()
                }
            }
            .navigationDestination(for: Gallery.self) { gallery in
                GalleryDetailView(gallery: gallery, host: authVM.isLoggedIn ? .exhentai : .ehentai)
            }
            .navigationDestination(for: NhentaiClient.NhGallery.self) { nh in
                NhentaiDetailView(gallery: nh)
            }
            .navigationDestination(for: CategoryFilter.self) { filter in
                TagSearchResultView(searchQuery: filter.query, host: authVM.isLoggedIn ? .exhentai : .ehentai, title: filter.displayTitle)
            }
            .navigationDestination(for: TagSearch.self) { search in
                TagSearchResultView(searchQuery: search.query, host: authVM.isLoggedIn ? .exhentai : .ehentai, title: search.displayTitle)
            }
            .navigationDestination(for: UploaderSearch.self) { search in
                TagSearchResultView(searchQuery: search.query, host: authVM.isLoggedIn ? .exhentai : .ehentai, title: search.displayTitle)
            }
            .overlay {
                if viewModel.isLoading && viewModel.galleries.isEmpty {
                    ProgressView("Loading from server...")
                }
                if let g = previewEhGallery {
                    let host: GalleryHost = authVM.isLoggedIn ? .exhentai : .ehentai
                    GalleryPreviewOverlay(
                        gallery: g,
                        host: host,
                        onDismiss: { previewEhGallery = nil },
                        onTapPage: { thumbnails, page in
                            previewEhReader = GalleryPreviewReaderRequest(gallery: g, page: page, thumbnails: thumbnails)
                        }
                    )
                }
                if let nh = previewNhGallery {
                    NhentaiPreviewOverlay(
                        gallery: nh,
                        onDismiss: { previewNhGallery = nil },
                        onTapPage: { loadedGallery, page in
                            previewNhReader = NhentaiPreviewReaderRequest(gallery: loadedGallery, page: page)
                        }
                    )
                }
            }
            #if os(iOS)
            .fullScreenCover(item: $previewEhReader) { req in
                let host: GalleryHost = authVM.isLoggedIn ? .exhentai : .ehentai
                GalleryReaderView(gallery: req.gallery, host: host, initialPage: req.page, thumbnails: req.thumbnails, route: .onlineFavorites)
                    .onAppear {
                        HistoryManager.shared.record(gallery: req.gallery, page: req.page)
                        previewEhGallery = nil
                    }
            }
            .fullScreenCover(item: $previewNhReader) { req in
                NhentaiReaderView(gallery: req.gallery, initialPage: req.page, route: .nhFavorites)
                    .onAppear {
                        HistoryManager.shared.recordNhentai(gallery: req.gallery, page: req.page)
                        previewNhGallery = nil
                    }
            }
            #endif
            .onAppear {
                viewModel.loadFromCacheOnly()
            }
            .onChange(of: favCache.version) { _, _ in
                viewModel.loadFromCacheOnly()
            }
            .onChange(of: authVM.isLoggedIn) {
                if !authVM.isLoggedIn {
                    viewModel.galleries = []
                    // allGalleries も必ずクリアする: 残すと applyFilter (検索/並替) が
                    // displayGalleries 経由でお気に入りを復活させてしまう (2026-06-10 fix)
                    viewModel.allGalleries = []
                    viewModel.totalLoaded = 0
                    viewModel.errorMessage = nil
                }
            }
        }
        .environment(\.navPathBox, navPathBox)
    }

    // MARK: - nhentaiお気に入り

    private var nhentaiFavoritesContent: some View {
        Group {
            // ステータスバー
            if !nhFavorites.isEmpty || nhFavCache.hasCachedData {
                HStack {
                    Text("\(nhFavorites.count) items")
                        .font(.caption)
                        .foregroundStyle(.secondary)

                    if !isLoadingNh && nhFavCache.hasCachedData {
                        Text("(Cache)")
                            .font(.caption)
                            .foregroundStyle(.orange)
                    }

                    Text("Updated: \(nhFavCache.lastUpdatedText)")
                        .font(.caption)
                        .foregroundStyle(.secondary)

                    Spacer()

                    if isLoadingNh {
                        ProgressView()
                            .scaleEffect(0.6)
                        Text("Loading...")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }

                    Menu {
                        ForEach(FavoritesSort.allCases, id: \.self) { sort in
                            Button {
                                nhSortOrder = sort
                            } label: {
                                HStack {
                                    Text(sort.rawValue)
                                    if nhSortOrder == sort {
                                        Image(systemName: "checkmark")
                                    }
                                }
                            }
                        }
                    } label: {
                        Label("Sort", systemImage: "arrow.up.arrow.down")
                            .font(.caption)
                    }

                    Button {
                        Task { await syncNhFavorites() }
                    } label: {
                        Image(systemName: "arrow.clockwise")
                            .font(.caption)
                    }
                    .disabled(isLoadingNh)

                    Button {
                        showSyncLog = true
                    } label: {
                        Image(systemName: "doc.text.magnifyingglass")
                            .font(.caption)
                    }
                }
                .padding(.horizontal)
                .padding(.vertical, 6)
            }

            TipView(FavoritesSyncTip(), arrowEdge: .top)
                .padding(.horizontal)

            // Sync failed but cached favorites are shown: say so, with the log one tap away
            if let error = nhErrorMessage, !nhFavorites.isEmpty {
                HStack(alignment: .top, spacing: 8) {
                    Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.orange)
                    Text(error).font(.caption).frame(maxWidth: .infinity, alignment: .leading)
                    Button("Details") { showSyncLog = true }
                        .font(.caption.weight(.semibold))
                }
                .padding(10)
                .background(Color.orange.opacity(0.12), in: RoundedRectangle(cornerRadius: 10))
                .padding(.horizontal)
            }

            if isLoadingNh && nhFavorites.isEmpty {
                VStack {
                    Spacer()
                    ProgressView("Syncing nhentai favorites...")
                    Spacer()
                }
            } else if nhFavorites.isEmpty {
                VStack {
                    Spacer()
                    if NhentaiCookieManager.canUseAccount() {
                        ContentUnavailableView {
                            Label("No nhentai favorites", systemImage: "heart")
                        } description: {
                            if let error = nhErrorMessage {
                                Text(error)
                            }
                        } actions: {
                            Button {
                                Task { await syncNhFavorites() }
                            } label: {
                                Label("Sync from Server", systemImage: "arrow.clockwise")
                            }
                            .buttonStyle(.borderedProminent)
                            Button {
                                showSyncLog = true
                            } label: {
                                Label("Show sync log", systemImage: "doc.text.magnifyingglass")
                            }
                        }
                    } else {
                        ContentUnavailableView {
                            Label("nhentai Not Logged In", systemImage: "person.crop.circle.badge.exclamationmark")
                        } description: {
                            Text("Please log in to nhentai from Settings")
                        } actions: {
                            Button {
                                showSyncLog = true
                            } label: {
                                Label("Show sync log", systemImage: "doc.text.magnifyingglass")
                            }
                        }
                    }
                    Spacer()
                }
            } else {
                List {
                    ForEach(filteredNhFavorites) { nh in
                        // UI 刷新 Phase 1.9 (2026-07-03): カード化 (一覧と同型)
                        CardDesign.cardChrome(NhentaiCardView(gallery: nh))
                            .listRowBackground(Color.clear)
                            .listRowSeparator(.hidden)
                            .overlay(alignment: .topTrailing) {
                                if nhSyncedIds.contains(nh.id) {
                                    Image(systemName: "checkmark.circle.fill")
                                        .font(.caption)
                                        .foregroundStyle(.white, .green)
                                        .padding(6)
                                }
                            }
                            .contentShape(Rectangle())
                            .onTapGesture {
                                navPathBox.path.append(nh)
                            }
                            .onLongPressGesture(minimumDuration: 0.4, maximumDistance: 15) {
                                #if canImport(UIKit)
                                UIImpactFeedbackGenerator(style: .medium).impactOccurred()
                                #endif
                                previewNhGallery = nh
                            }
                    }
                }
                #if os(iOS)
                .listStyle(.insetGrouped)
                #endif
                .scrollContentBackground(.hidden)
                .background(CardDesign.listBackground.ignoresSafeArea())
                .refreshable { await syncNhFavorites() }
                .onScrollGeometryChange(for: CGFloat.self) { geo in
                    geo.contentOffset.y
                } action: { oldVal, newVal in
                    let delta = newVal - oldVal
                    if abs(delta) > 100 { return }
                    if delta > 8 { tabBarHidden = true }
                    else if delta < -5 { tabBarHidden = false }
                }
            }
        }
        .onAppear {
            loadNhFromCache()
        }
        .onChange(of: nhFavCache.version) { _, _ in
            loadNhFromCache()
        }
        .sheet(isPresented: $showSyncLog) {
            SyncLogView()
        }
    }

    /// キャッシュからnhentaiお気に入りを読み込み
    private func loadNhFromCache() {
        let cached = nhFavCache.load()
        if !cached.isEmpty {
            nhFavorites = cached
        }
    }

    /// nhentaiお気に入りをサーバーと同期（WKWebView HTML解析）
    private func syncNhFavorites() async {
        let t0 = CFAbsoluteTimeGetCurrent()
        LogManager.shared.log("nhFav", "=== syncNhFavorites START ===")
        LogManager.shared.log("nhFav", "isLoggedIn=\(NhentaiCookieManager.isLoggedIn()) hasCf=\(NhentaiCookieManager.hasCfClearance())")
        isLoadingNh = true
        nhErrorMessage = nil

        // 現在キャッシュのスナップショット（同期失敗時の復元用）
        let cachedSnapshot = nhFavCache.load()

        do {
            #if canImport(UIKit)
            // 1) v2 API (`Authorization: User <token>`): returns the list items directly.
            // 2) Fallback: the /favorites/ web page (raw HTML, then a rendered WKWebView).
            var ids: [Int] = []
            var listItems: [Int: NhentaiClient.NhGallery] = [:]
            var apiError: Error?
            do {
                let favs = try await NhentaiClient.fetchAllFavoritesViaAPI()
                ids = favs.map(\.id)
                listItems = Dictionary(favs.map { ($0.id, $0) }, uniquingKeysWith: { first, _ in first })
                LogManager.shared.log("nhFav", "API returned \(ids.count) favorites")
            } catch {
                apiError = error
                LogManager.shared.log("nhFav", "API favorites failed: \(error.localizedDescription) - falling back to web page")
                do {
                    let fetcher = NhentaiFavoritesFetcher()
                    ids = try await fetcher.fetchAllFavoriteIds()
                    LogManager.shared.log("nhFav", "WKWebView returned \(ids.count) IDs")
                } catch {
                    LogManager.shared.log("nhFav", "web page favorites failed: \(error.localizedDescription)")
                    throw apiError ?? error
                }
            }

            // 0 IDs with an API failure = we never actually reached the favorites list
            if ids.isEmpty, let apiError {
                LogManager.shared.log("nhFav", "sync got 0 IDs and API failed - showing error")
                nhErrorMessage = "Couldn't load favorites: \(apiError.localizedDescription)"
                nhFavorites = cachedSnapshot
                nhSyncedIds = []
                isLoadingNh = false
                return
            }

            // 失敗判定: キャッシュは非空なのにIDs=0が返った場合は認証失敗等とみなし
            // キャッシュを破壊せずに失敗表示だけする
            if ids.isEmpty && !cachedSnapshot.isEmpty {
                LogManager.shared.log("nhFav", "sync returned 0 IDs but cache has \(cachedSnapshot.count) items - preserving cache")
                nhErrorMessage = "Sync failed (keeping cached favorites)"
                nhFavorites = cachedSnapshot
                nhSyncedIds = []  // 失敗なのでチェックマーク全削除
                isLoadingNh = false
                return
            }

            // 成功時: IDsをsyncedIdsに記録
            nhSyncedIds = Set(ids)

            // キャッシュ済みギャラリーを辞書化（APIコール削減）
            // キャッシュに同 id が重複していても落ちないよう uniquingKeysWith で後勝ちマージ
            // (uniqueKeysWithValues は重複キーで即クラッシュ)
            let cachedDict = Dictionary(cachedSnapshot.map { ($0.id, $0) }, uniquingKeysWith: { _, new in new })
            LogManager.shared.log("nhFav", "cache has \(cachedDict.count) items, need to fetch \(ids.filter { cachedDict[$0] == nil }.count) new")

            var galleries: [NhentaiClient.NhGallery] = []
            for (i, id) in ids.enumerated() {
                if let cachedGallery = cachedDict[id] {
                    galleries.append(cachedGallery)
                } else if let item = listItems[id] {
                    // API list item already has title + thumbnail; full detail loads on open
                    galleries.append(item)
                } else if let g = try? await NhentaiClient.fetchGallery(id: id) {
                    // pacing: NhentaiWebBridge's rate limiter
                    galleries.append(g)
                }
                if (i + 1) % 10 == 0 || i == ids.count - 1 {
                    nhFavorites = galleries
                    nhFavCache.save(galleries)
                }
            }

            nhFavCache.save(galleries)
            nhFavorites = galleries
            LogManager.shared.log("nhFav", "synced: \(galleries.count) items")
            LogManager.shared.log("Perf", "syncNhFavorites: \(Int((CFAbsoluteTimeGetCurrent() - t0) * 1000))ms total=\(galleries.count)")
            #else
            let serverFavs = try await NhentaiClient.fetchAllFavorites()
            nhFavCache.save(serverFavs)
            nhFavorites = serverFavs
            #endif
        } catch {
            // 例外時もキャッシュを破壊せず維持
            nhErrorMessage = "Sync failed: \(error.localizedDescription) (keeping cached favorites)"
            nhFavorites = cachedSnapshot
            nhSyncedIds = []  // 失敗なのでチェックマーク全削除
            LogManager.shared.log("nhFav", "sync failed: \(error.localizedDescription) - preserving \(cachedSnapshot.count) cached items")
        }
        isLoadingNh = false
    }

    /// nhentaiお気に入りの検索フィルタ+ソート
    private var filteredNhFavorites: [NhentaiClient.NhGallery] {
        var result = nhFavorites

        // 検索フィルタ
        if !searchText.isEmpty {
            let query = searchText.lowercased()
            result = result.filter {
                $0.displayTitle.lowercased().contains(query)
                || $0.englishTitle.lowercased().contains(query)
                || ($0.title.pretty?.lowercased().contains(query) ?? false)
            }
        }

        // ソート
        switch nhSortOrder {
        case .dateDesc:
            break  // サーバーからの順序（追加日・新しい順）をそのまま使用
        case .dateAsc:
            result.reverse()
        case .title:
            result.sort { $0.displayTitle.localizedCaseInsensitiveCompare($1.displayTitle) == .orderedAscending }
        }

        return result
    }
}
