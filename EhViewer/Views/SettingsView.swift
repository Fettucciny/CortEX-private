import SwiftUI
import UniformTypeIdentifiers
import TipKit

struct SettingsView: View {
    @ObservedObject var authVM: AuthViewModel
    @State private var readerCacheMB: Int = 0
    @State private var thumbsCacheMB: Int = 0
    @State private var animatedCacheMB: Int = 0
    @State private var showClearAnimatedConfirm = false
    @AppStorage(UDKey.onlineQualityMode) private var onlineQualityMode = 2
    @AppStorage(UDKey.personEnhancement) private var personEnhancement = false
    @AppStorage(UDKey.downloadQualityMode) private var downloadQualityMode = 2
    @AppStorage(UDKey.aiImageProcessing) private var aiImageProcessing = false
    @AppStorage(UDKey.hdrEnhancement) private var hdrEnhancement = false
    @AppStorage(UDKey.imageEnhanceFilter) private var imageEnhanceFilter = false
    /// Boomerang Mode (β) default は true。EhViewerApp.swift register defaults と一致させる
    /// (両者で default 不一致だと「register が効かない条件下で OFF 表示」になる混乱の元、2026-04-25)。
    /// アニメ再生方式: "webp" (WebP 原本 CGImageSource + CADisplayLink 逐次 decode) /
    ///              "mp4"  (旧来の HEVC MP4 変換経由 AVPlayer)。default=webp。
    @AppStorage(UDKey.animPlaybackMode) private var animPlaybackMode = "webp"
    /// プリロード再生: ▶ タップ後、全 frame を並列 decode し終えてから再生開始 (PSP PMDVis 方式)。
    /// OFF にすると即時再生 (初動 ~5.5s チェース有り)。default=true。
    @AppStorage(UDKey.preloadPlayback) private var preloadPlayback = true
    /// アニメ per-frame に NE 人物セグメンテーションを適用。人物領域のみ CISharpenLuminance + CIVibrance
    /// でブースト。静画の「通常モード NE シャープ化」を動画にも適用する本命機能。default=true。
    @AppStorage(UDKey.translationMode) private var translationMode = false
    @AppStorage(UDKey.translationLang) private var translationLang = "en"
    @AppStorage(UDKey.translationSourceLang) private var translationSourceLang = "auto"
    @AppStorage(UDKey.translationEngine) private var translationEngine = "apple"
    @AppStorage(UDKey.translationServerURL) private var translationServerURL = ServerTranslator.defaultURL
    @AppStorage(UDKey.translationServerModel) private var translationServerModel = ServerTranslator.defaultModel
    @AppStorage(UDKey.translationGlossary) private var translationGlossary = ""
    @AppStorage(UDKey.translationOCRURL) private var translationOCRURL = ServerOCR.defaultURL
    @State private var serverTesting = false
    @State private var serverTestResult: String?
    @AppStorage(UDKey.autoSaveOnRead) private var autoSaveOnRead = false
    @State private var favBackupURL: URL?
    @State private var showImportPicker = false
    @State private var phoenixImportCount = 0
    /// the JSON picker serves the favorites import and the login backup restore (one fileImporter per view)
    enum JSONPickerKind { case favorites, loginBackup }
    @State private var jsonPickerKind: JSONPickerKind = .favorites
    // login backup (LoginBackup.swift)
    @State private var loginBackupFolderName: String? = LoginBackup.folderURL?.lastPathComponent
    @State private var loginBackupDate: Date? = LoginBackup.lastBackupDate
    @State private var loginBackupMessage: String?
    @State private var showClearConfirm = false
    @State private var showClearDownloads = false
    @State private var showFullReset = false
    @State private var showFullRefresh = false
    @State private var showAnimationModeResetConfirm = false
    @State private var showReadHistoryClearConfirm = false
    @AppStorage(UDKey.grayOutReadGalleries) private var grayOutReadGalleries = true
    @State private var showPINSetup = false
    @State private var bioLockOn = false
    @State private var bioLockMessage: String?
    @State private var isPINChange = false
    @AppStorage(UDKey.useMetalPipeline) private var useMetalPipeline = false
    @AppStorage(UDKey.appTheme) private var appTheme = 0
    @AppStorage(UDKey.readerDirection) private var readerDirection = 0
    @AppStorage(UDKey.readingOrder) private var readingOrder = 1
    @State private var showBenchmark = false
    @State private var showLogViewer = false
    @AppStorage(UDKey.debugLogEnabled) private var debugLogEnabled = false
    @StateObject private var favVM = FavoritesViewModel()
    @ObservedObject private var safetyMode = SafetyMode.shared
    @ObservedObject private var ecoMode = EcoMode.shared
    @State private var showDisableSafetyConfirm = false
    @State private var tipsReset = false
    @State private var showNhLogin = false
    @State private var nhAPIKeyInput = ""
    @State private var nhHasAPIKey = NhentaiCookieManager.hasAPIKey()
    @State private var nhAPIKeyStatus: String?
    @State private var nhAPIKeyChecking = false
    @AppStorage(NhBlacklist.enabledKey) private var nhHideBlacklisted = true
    @AppStorage(UDKey.excludedTags) private var excludedTagsRaw = ""
    @State private var excludedTagInput = ""
    @State private var showNhCDNVerify = false
    @State private var nhLoggedIn = NhentaiCookieManager.isLoggedIn()
    // nhentai ID/PW フォーム自動入力用
    @State private var nhUsername: String = KeychainService.load(key: "nh_username") ?? ""
    @State private var nhPassword: String = KeychainService.load(key: "nh_password") ?? ""
    @State private var showPasswordField: Bool = false
    @State private var nhCredSaved: Bool = false
    @AppStorage(UDKey.showAdvancedSettings) private var showAdvanced = false
    // CORTEX PROTOCOL (hidden)
    @State private var versionTapCount = 0
    @State private var isCheckingUpdate = false
    @State private var updateResultMessage = ""
    @State private var showUpdateResult = false
    @State private var updateResultURL: URL?

    @MainActor private func checkForUpdate() async {
        isCheckingUpdate = true
        defer { isCheckingUpdate = false }
        guard let info = await UpdateChecker.fetchLatest() else {
            updateResultMessage = "Check failed. Check your connection."
            updateResultURL = nil
            showUpdateResult = true
            return
        }
        if info.isNewer {
            updateResultMessage = "Cort:EX \(info.tag) is available in SideStore (My Apps → Update).\nInstalled: \(AppVersion.installed)"
            updateResultURL = info.url
        } else {
            updateResultMessage = "Up to date (\(AppVersion.installed))"
            updateResultURL = nil
        }
        showUpdateResult = true
    }
    @AppStorage(UDKey.cortexProtocolUnlocked) private var cortexUnlocked = false
    @State private var showCortexActivation = false
    @State private var cortexSearchURL: URL?

    // Phase E1 (2026-04-26): 外部参照フォルダ (Mac Catalyst のみ実機能、iPhone は無表示)
    @ObservedObject private var externalFolders = ExternalFolderManager.shared
    @State private var externalFolderError: String?

    // Phase E1 Step 9 (2026-04-26): Mac DL 保存先選択
    @State private var showDLSaveDestRestart = false

    // 田中報告 2026-04-26 fix: 同 View に .fileImporter を複数 chain すると後勝ち上書きで
    // 前のが効かなくなる SwiftUI 制約回避のため、2 つの .folder picker (external / DLSaveDest)
    // を 1 つの fileImporter で discriminator 識別経由で multiplex。
    // Binding の set で nil リセットすると closure 実行時に既に nil で kind 取得できないため、
    // showFolderPicker (Bool) と folderPickerKind (enum) を分離保持。
    enum FolderPickerKind { case externalFolder, dlSaveDest, loginBackup }
    @State private var showFolderPicker = false
    @State private var folderPickerKind: FolderPickerKind = .externalFolder

    private var maxMB: Int { ImageCache.shared.maxDiskBytes / 1_048_576 }
    private var isOverLimit: Bool { readerCacheMB > maxMB }

    /// Form 本体の型推論負荷を軽減するため Section を computed property に抽出。
    @ViewBuilder
    private var animatedPlaybackSection: some View {
        Section("Animation Playback") {
            Picker("Playback Method", selection: $animPlaybackMode) {
                Text("WebP Original (recommended)").tag("webp")
                Text("MP4 Conversion (legacy)").tag("mp4")
            }
            Text("WebP: decoded frame by frame with CGImageSource, no conversion. Supports Boomerang and saves storage.\nMP4: converted to HEVC MP4 ahead of time for stable looping in AVPlayer. HDR is applied to the whole video with AVVideoComposition.")
                .font(.caption2).foregroundStyle(.secondary)

            Toggle("Preload Playback", isOn: $preloadPlayback)
            Text("After tapping ▶, all frames are decoded in parallel before playback starts. Smooth playback from frame 1 with no initial chase. Progress display + cancellation available during preload. When OFF, playback starts immediately (~5s initial chase).")
                .font(.caption2).foregroundStyle(.secondary)

            Text("Loop playback (Boomerang) moved to the reader's image settings. NPU video enhancement is always applied when the reader's 'No Enhancement Mode' is off.")
                .font(.caption2).foregroundStyle(.secondary)
        }
    }

    var body: some View {
        NavigationStack {
            Form {
                // 1. 情報
                Section("Info") {
                    HStack {
                        Text("Version"); Spacer()
                        Text(AppVersion.displayName)
                            .font(.caption.monospaced())
                            .foregroundStyle(cortexUnlocked ? Color(red: 0.85, green: 0.1, blue: 0.15) : .secondary)
                    }
                    .contentShape(Rectangle())
                    .onTapGesture {
                        if cortexUnlocked { return }
                        versionTapCount += 1
                        if versionTapCount >= 7 {
                            cortexUnlocked = true
                            showCortexActivation = true
                            #if canImport(UIKit)
                            UIImpactFeedbackGenerator(style: .heavy).impactOccurred()
                            #endif
                        } else if versionTapCount >= 4 {
                            #if canImport(UIKit)
                            UIImpactFeedbackGenerator(style: .light).impactOccurred()
                            #endif
                        }
                    }
                    .contextMenu {
                        if cortexUnlocked {
                            Button(role: .destructive) {
                                cortexUnlocked = false
                                versionTapCount = 0
                            } label: {
                                Label("Disable CORTEX PROTOCOL", systemImage: "lock.fill")
                            }
                        }
                    }

                    Toggle("Notify about original Cort:EX releases", isOn: Binding(
                        get: { !UpdateChecker.isUpstreamDisabled },
                        set: { UpdateChecker.isUpstreamDisabled = !$0 }
                    ))

                    Button {
                        Task { await checkForUpdate() }
                    } label: {
                        HStack {
                            Text("Check for updates").foregroundStyle(.primary)
                            Spacer()
                            if isCheckingUpdate {
                                ProgressView()
                            } else {
                                Image(systemName: "arrow.triangle.2.circlepath")
                                    .foregroundStyle(.secondary)
                            }
                        }
                    }
                    .disabled(isCheckingUpdate)
                    .alert("Updates", isPresented: $showUpdateResult) {
                        if let url = updateResultURL {
                            Button("Open SideStore") { UpdateChecker.open(url) }
                        }
                        Button("OK", role: .cancel) {}
                    } message: {
                        Text(updateResultMessage)
                    }
                }

                Section {
                    Button {
                        #if canImport(UIKit)
                        if let url = URL(string: "https://www.patreon.com/c/Cielchan") {
                            UIApplication.shared.open(url)
                        }
                        #endif
                    } label: {
                        HStack {
                            Image(systemName: "heart.fill")
                                .foregroundStyle(.pink)
                            Text("Support Development (Patreon)")
                                .foregroundStyle(.primary)
                            Spacer()
                            Image(systemName: "arrow.up.right")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                    }
                }

                // 2. アカウント
                Section("E-Hentai") {
                    if authVM.isLoggedIn {
                        HStack {
                            Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
                            Text("Logged in")
                        }
                        Button("Logout", role: .destructive) { authVM.logout() }
                    } else {
                        HStack {
                            Image(systemName: "xmark.circle.fill").foregroundStyle(.red)
                            Text("Not logged in")
                        }
                        Button("Login") { authVM.showingLogin = true }
                    }
                }

                nhentaiSection

                #if !targetEnvironment(macCatalyst)
                loginBackupSection
                #endif

                // 3. テーマ
                Section("Theme") {
                    Picker("Theme", selection: $appTheme) {
                        Text("System").tag(0)
                        Text("Dark").tag(1)
                        Text("Light").tag(2)
                    }
                    .pickerStyle(.segmented)
                }

                // 4. 表示
                Section("Display") {
                    Picker("Reading Direction", selection: $readerDirection) {
                        Text("Vertical Scroll").tag(0)
                        Text("Horizontal Paging").tag(1)
                    }
                    .pickerStyle(.segmented)

                    if readerDirection == 1 {
                        Picker("Binding", selection: $readingOrder) {
                            Text("Left to Right").tag(0)
                            Text("Right to Left").tag(1)
                        }
                        .pickerStyle(.segmented)
                    }

                    Button("Reset Animated Gallery Mode Choices") {
                        showAnimationModeResetConfirm = true
                    }
                    .foregroundStyle(.orange)
                    Text("Clears the saved horizontal/vertical choice for every gallery containing animated WebP.")
                        .font(.caption2).foregroundStyle(.secondary)

                    Toggle("Gray out read works", isOn: $grayOutReadGalleries)
                    Text("Shows titles of works you've opened in the reader in gray. Turning this off doesn't delete the read history.")
                        .font(.caption2).foregroundStyle(.secondary)

                    Button("Clear read history") {
                        showReadHistoryClearConfirm = true
                    }
                    .foregroundStyle(.red)
                    Text("Deletes the read history of every work opened in the reader and shows them all as unread.")
                        .font(.caption2).foregroundStyle(.secondary)
                }

                excludedTagsSection

                // 5. お気に入り
                Section("Favorites") {
                    let favCount = FavoritesCache.shared.load().count
                    HStack { Text("Cache count"); Spacer(); Text("\(favCount) items").foregroundStyle(.secondary) }
                    Button("Reload all favorites") { showFullRefresh = true }
                    Text("Fetches all pages from server. Takes time and may cause BAN.")
                        .font(.caption2).foregroundStyle(.secondary)
                }

                // 6. 画質設定（統合）
                Section("Quality Settings") {
                    Picker("Online Quality", selection: $onlineQualityMode) {
                        Text("Low Quality").tag(0)
                        Text("Low + Super Resolution").tag(1)
                        Text("Standard").tag(2)
                        Text("Standard + Filter").tag(3)
                    }
                    Picker("Downloaded Quality", selection: $downloadQualityMode) {
                        Text("Standard").tag(0)
                        Text("Standard + Filter").tag(1)
                        Text("Ultimate").tag(2)
                    }
                    Toggle("Image Enhancement Filter", isOn: $imageEnhanceFilter)
                    Toggle("HDR-style Enhancement", isOn: $hdrEnhancement)
                    Toggle("AI Super Resolution", isOn: $aiImageProcessing)
                    Toggle("Person enhancement (Neural Engine)", isOn: $personEnhancement)
                    Text("Brightens people in every page using the Neural Engine. Makes page loading slower; off by default.")
                        .font(.caption2).foregroundStyle(.secondary)

                    if !CoreMLImageProcessor.shared.modelAvailable {
                        Text("AI Super-Resolution: Model not found").font(.caption2).foregroundStyle(.secondary)
                    }
                }

                // アニメ再生モード (β)
                animatedPlaybackSection

                // 7. リアルタイム翻訳
                Section("Real-time Translation") {
                    Toggle("Translation Mode", isOn: $translationMode)
                    Picker("Target Language", selection: $translationLang) {
                        Text("Japanese").tag("ja")
                        Text("English").tag("en")
                        Text("Chinese (Simplified)").tag("zh")
                        Text("Chinese (Traditional)").tag("zh-Hant")
                        Text("Korean").tag("ko")
                    }
                    Picker("Source Language", selection: $translationSourceLang) {
                        Text("Auto").tag("auto")
                        Text("English").tag("en")
                        Text("Chinese (Simplified)").tag("zh-Hans")
                        Text("Chinese (Traditional)").tag("zh-Hant")
                        Text("Japanese").tag("ja")
                        Text("Korean").tag("ko")
                    }
                    HStack {
                        Text("Language Pack"); Spacer()
                        Text(languagePackStatus()).font(.caption).foregroundStyle(.secondary)
                    }
                    Button("Reset Translation Cache", role: .destructive) {
                        TranslationService.shared.clearCache()
                    }
                }

                translationServerSection

                // 8. セキュリティ
                Section("Security") {
                    Toggle("Biometric Lock", isOn: Binding(
                        get: { bioLockOn },
                        set: { newValue in
                            if newValue {
                                // Ask for Face ID now: registers the permission with iOS and checks it works
                                BiometricAuth.shared.enableWithCheck { ok, message in
                                    bioLockOn = ok
                                    bioLockMessage = message
                                }
                            } else {
                                BiometricAuth.shared.isEnabled = false
                                bioLockOn = false
                                bioLockMessage = nil
                            }
                        }
                    ))
                    .onAppear { bioLockOn = BiometricAuth.shared.isEnabled }
                    if let msg = bioLockMessage {
                        Text(msg).font(.caption2).foregroundStyle(.orange)
                    }
                    if PINManager.shared.hasPIN {
                        HStack {
                            Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
                            Text("PIN set")
                        }
                        Button("Change PIN") { showPINSetup = true; isPINChange = true }
                        Button("Delete PIN", role: .destructive) { PINManager.shared.removePIN() }
                    } else {
                        if PINManager.shared.isPINLost {
                            Text("iOS lost your PIN. Until you set a new one, your iPhone passcode opens the app.")
                                .font(.caption2).foregroundStyle(.orange)
                            Button("Turn off PIN lock", role: .destructive) { PINManager.shared.removePIN() }
                        }
                        Button("Set PIN") { showPINSetup = true; isPINChange = false }
                        Text("Opens the app when Touch ID or Face ID fails. Without a PIN, your iPhone passcode is used.").font(.caption2).foregroundStyle(.secondary)
                    }
                }

                // 9. ECOモード
                Section {
                    Toggle(isOn: Binding(
                        get: { ecoMode.isEnabled },
                        set: { ecoMode.isEnabled = $0 }
                    )) {
                        Label("ECO Mode", systemImage: "leaf.fill")
                    }
                    .tint(.green)
                    if ecoMode.isEnabled {
                        HStack {
                            Image(systemName: "leaf.fill").foregroundStyle(.green)
                            Text("ECO MODE ENABLED").font(.caption.bold()).foregroundStyle(.green)
                        }
                    }
                    Toggle("Sync with iOS Low Power Mode", isOn: Binding(
                        get: { ecoMode.linkToLowPower },
                        set: { ecoMode.linkToLowPower = $0 }
                    ))
                    .font(.subheadline).tint(.green)
                } header: {
                    if ecoMode.isEnabled {
                        Label("ECO MODE", systemImage: "leaf.fill").foregroundStyle(.green)
                    } else { Text("ECO") }
                }

                // 操作方法
                Section("How to Use") {
                    Button {
                        try? Tips.resetDatastore()
                        tipsReset = true
                        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { tipsReset = false }
                    } label: {
                        Label("Show Tips Again", systemImage: "lightbulb.fill")
                    }
                    if tipsReset {
                        Text("Tips will appear next time you open each screen")
                            .font(.caption2).foregroundStyle(.green)
                    }
                    Text("Re-display reader controls and favorites sync tips.")
                        .font(.caption2).foregroundStyle(.secondary)
                }

                // 高度な設定トグル
                Section {
                    Toggle("Show Advanced Settings", isOn: $showAdvanced.animation(.easeInOut(duration: 0.3)))
                }

                if showAdvanced {

                // 1. PHOENIX MODE
                Section {
                    let ehCount = FavoritesCache.shared.load().count
                    let nhCount = NhentaiFavoritesCache.shared.load().count
                    Button { favBackupURL = FavoritesBackup.export() } label: {
                        Label("Create Backup", systemImage: "arrow.down.doc")
                    }
                    if let backupURL = favBackupURL {
                        ShareLink(item: backupURL) { Label("Export", systemImage: "square.and.arrow.up") }
                        Text(backupURL.lastPathComponent).font(.caption2).foregroundStyle(.green)
                    }
                    Button { jsonPickerKind = .favorites; showImportPicker = true } label: {
                        Label("Restore from Backup", systemImage: "arrow.up.doc")
                    }
                    if phoenixImportCount > 0 {
                        Text("\(phoenixImportCount) entries restored").font(.caption2).foregroundStyle(.green)
                    }
                    Text("Save E-H: \(ehCount) / nhentai: \(nhCount) index entries as JSON. Data is preserved locally even if banned.")
                        .font(.caption2).foregroundStyle(.secondary)
                } header: {
                    Label("PHOENIX MODE", systemImage: "flame.fill").foregroundStyle(.orange)
                }

                // 2. 自動保存
                Section {
                    Toggle("Auto-save while reading", isOn: $autoSaveOnRead).tint(.blue)
                    Text("Automatically saves viewed images locally. Registered as saved when the reader is closed.")
                        .font(.caption2).foregroundStyle(.secondary)
                    if autoSaveOnRead {
                        Label("Please mind storage capacity", systemImage: "externaldrive.fill")
                            .font(.caption2).foregroundStyle(.orange)
                    }
                } header: { Text("Auto-save") }

                // 3. 画像処理エンジン
                Section("Image Processing Engine") {
                    Picker("Engine", selection: $useMetalPipeline) {
                        Text("CIFilter (Standard)").tag(false)
                        Text("Metal (Direct GPU)").tag(true)
                    }
                    .pickerStyle(.segmented)
                    HStack {
                        Text("Current"); Spacer()
                        Text(useMetalPipeline ? "Metal Compute Shader" : "CIFilter Chain").foregroundStyle(.secondary)
                    }
                }

                // 4. 検索
                Section("Search") {
                    Toggle("Auto Tag Translation", isOn: Binding(
                        get: { UserDefaults.standard.bool(forKey: UDKey.tagTranslation) },
                        set: { UserDefaults.standard.set($0, forKey: UDKey.tagTranslation) }
                    )).tint(.blue)
                    Text("Searching in Japanese converts terms to E-Hentai tags automatically (e.g. 巨乳 → female:big breasts)")
                        .font(.caption2).foregroundStyle(.secondary)
                }

                // 5. ネットワーク
                Section("Network") {
                    Toggle("Allow download on mobile data", isOn: Binding(
                        get: { NetworkMonitor.shared.allowCellularDownload },
                        set: { NetworkMonitor.shared.allowCellularDownload = $0 }
                    )).tint(.blue)
                    Text("When OFF, a confirmation dialog appears when switching from WiFi to cellular.")
                        .font(.caption2).foregroundStyle(.secondary)
                }

                // 6. デバッグ
                Section("Debug") {
                    Toggle("Debug Log", isOn: $debugLogEnabled)
                    Button("View Logs") { showLogViewer = true }
                    Button("ログをクリア", role: .destructive) { LogManager.shared.clear() }
                    Text("\(LogManager.shared.logs.count)件のログ").font(.caption2).foregroundStyle(.secondary)
                }

                // 7. キャッシュ管理
                Section("Cache Management") {
                    HStack { Text("Reader cache"); Spacer()
                        Text("\(readerCacheMB)MB / \(maxMB)MB").foregroundStyle(isOverLimit ? .red : .secondary)
                    }
                    HStack { Text("Thumbnail cache"); Spacer()
                        Text("\(thumbsCacheMB)MB").foregroundStyle(.secondary)
                    }
                    HStack { Text("Video Cache"); Spacer()
                        Text("\(animatedCacheMB)MB").foregroundStyle(.secondary)
                    }
                    if isOverLimit {
                        HStack {
                            Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.red)
                            Text("Reader cache exceeds limit").font(.caption).foregroundStyle(.red)
                        }
                    }
                    Button("Delete reader cache", role: .destructive) { showClearConfirm = true }
                    Button("Delete thumbnail cache too", role: .destructive) { ImageCache.shared.clearThumbsCache(); updateCacheSize() }
                    Button("Delete Video Cache", role: .destructive) { showClearAnimatedConfirm = true }
                    let dlCount = DownloadManager.shared.downloads.count
                    HStack { Text("Saved galleries"); Spacer(); Text("\(dlCount) items").foregroundStyle(.secondary) }
                    Button("Delete all downloads", role: .destructive) { showClearDownloads = true }
                    Button("Reset All Data (Factory State)", role: .destructive) { showFullReset = true }
                    Text("Erase Keychain (login cookies) / all downloads / cache / favorites / settings. Run before transferring to a new Mac or another user.")
                        .font(.caption2).foregroundStyle(.secondary)
                }

                // Phase E1 Step 9 (2026-04-26): DL 保存先選択 (Mac Catalyst のみ)
                #if targetEnvironment(macCatalyst)
                Section("Download folder (Mac)") {
                    HStack(spacing: 8) {
                        Image(systemName: "tray.and.arrow.down.fill")
                            .foregroundStyle(.secondary)
                        VStack(alignment: .leading, spacing: 2) {
                            if let path = externalFolders.dlSaveDestinationDisplayPath {
                                Text(path)
                                    .font(.caption.monospaced())
                                    .lineLimit(2)
                                if externalFolders.dlSaveDestinationStale {
                                    HStack(spacing: 4) {
                                        Image(systemName: "exclamationmark.triangle.fill")
                                            .foregroundStyle(.orange)
                                        Text("NAS not connected, using the default")
                                            .font(.caption2).foregroundStyle(.orange)
                                    }
                                }
                            } else {
                                Text("Default (~/Documents/EhViewer/downloads)")
                                    .font(.caption2).foregroundStyle(.secondary)
                            }
                        }
                    }
                    Button {
                        folderPickerKind = .dlSaveDest
                        showFolderPicker = true
                    } label: {
                        Label("Change...", systemImage: "folder.badge.gearshape")
                    }
                    if externalFolders.dlSaveDestinationDisplayPath != nil {
                        Button("Reset to default", role: .destructive) {
                            externalFolders.clearDLSaveDestination()
                            showDLSaveDestRestart = true
                        }
                    }
                    Text("Only new downloads go to the new path. Existing downloads stay where they are (not moved). Restart the app to apply.")
                        .font(.caption2).foregroundStyle(.secondary)
                }
                #endif

                // Phase E1 (2026-04-26): 外部参照フォルダ (Mac Catalyst のみ表示)
                #if targetEnvironment(macCatalyst)
                Section("External folders (Mac)") {
                    if externalFolders.folders.isEmpty {
                        Text("None added")
                            .font(.caption).foregroundStyle(.secondary)
                    } else {
                        ForEach(externalFolders.folders) { folder in
                            HStack(spacing: 8) {
                                Image(systemName: "externaldrive.fill")
                                    .foregroundStyle(.secondary)
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(folder.displayName)
                                        .font(.subheadline)
                                    Text(folder.addedAt, style: .date)
                                        .font(.caption2).foregroundStyle(.secondary)
                                }
                                Spacer()
                                // 田中判断 2026-04-26: Mac Catalyst の Form 内で swipeActions が
                                // 反応しないケースに対応、明示的な「ゴミ箱」ボタンを追加 (案 b)。
                                // swipeActions も併存させ、iPhone (Phase E2) でも動作するよう保持。
                                Button(role: .destructive) {
                                    externalFolders.remove(id: folder.id)
                                } label: {
                                    Image(systemName: "trash")
                                        .foregroundStyle(.red)
                                }
                                .buttonStyle(.plain)
                            }
                            .swipeActions(edge: .trailing) {
                                Button(role: .destructive) {
                                    externalFolders.remove(id: folder.id)
                                } label: {
                                    Label("Delete", systemImage: "trash")
                                }
                            }
                        }
                    }
                    Button {
                        folderPickerKind = .externalFolder
                        showFolderPicker = true
                    } label: {
                        Label("Add folder...", systemImage: "plus.circle")
                    }
                    Text("Adds external folders such as a NAS to the library by reference. Files aren't copied, so no Cort:EX storage is used.")
                        .font(.caption2).foregroundStyle(.secondary)
                }
                #endif

                // 8. ベンチマーク
                Section("Benchmark") {
                    Button("Run Benchmark") { showBenchmark = true }
                    Text("Measures CIFilter vs Metal processing speed.").font(.caption2).foregroundStyle(.secondary)
                }

                // 9. SAFETY MODE (最下部)
                Section {
                    Toggle("Safety Mode", isOn: Binding(
                        get: { safetyMode.isEnabled },
                        set: { newValue in
                            if newValue {
                                safetyMode.isEnabled = true
                            } else {
                                showDisableSafetyConfirm = true
                            }
                        }
                    )).tint(.green)
                    if !safetyMode.isEnabled {
                        HStack {
                            Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.red)
                            Text("Safety Mode OFF — BAN risk").font(.caption.bold()).foregroundStyle(.red)
                        }
                    } else {
                        HStack {
                            Image(systemName: "checkmark.shield.fill").foregroundStyle(.green)
                            Text("Safety Mode ON — BAN prevention enabled").font(.caption.bold()).foregroundStyle(.green)
                        }
                    }
                    Text("""
                    With Safety Mode ON:
                    • Parallel thumbnail connections: 6 (OFF: 20)
                    • Thumbnail prefetch: up to 50 (OFF: 100)
                    • Download URL resolving: 60s cooldown every 50 screens
                    • Ban detection in fetchThumbData
                    • 2s delay on all network requests

                    Image downloads themselves (via H@H) keep normal speed in either mode.
                    """).font(.caption2).foregroundStyle(.secondary)
                } header: {
                    if !safetyMode.isEnabled {
                        Label("Safety Mode", systemImage: "exclamationmark.triangle.fill").foregroundStyle(.red)
                    } else { Text("Safety Mode") }
                }

                } // end advanced settings
            }
            .navigationTitle("Settings")
            .moreBackButton()
            .onAppear {
                updateCacheSize()
            }
            .alert("Delete reader cache", isPresented: $showClearConfirm) {
                Button("Delete", role: .destructive) {
                    ImageCache.shared.clearReaderCache()
                    updateCacheSize()
                }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("Delete reader cache (\(readerCacheMB)MB)? Thumbnail cache will remain.")
            }
            .alert("Delete Video Cache", isPresented: $showClearAnimatedConfirm) {
                Button("Delete", role: .destructive) {
                    WebPToMP4Converter.clearAnimatedCache()
                    updateCacheSize()
                }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("Delete the converted MP4 cache (\(animatedCacheMB)MB)? It will be reconverted on next reader open.")
            }
            .alert("Delete download data", isPresented: $showClearDownloads) {
                Button("Delete all", role: .destructive) {
                    let dm = DownloadManager.shared
                    for gid in dm.downloads.keys {
                        dm.deleteDownload(gid: gid)
                    }
                }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("Delete all downloaded galleries and metadata?")
            }
            .alert("Reset All Data", isPresented: $showFullReset) {
                Button("Delete All", role: .destructive) { performFullReset() }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("All logins, downloads, caches, favorites, history, the wishlist, backups in the app, the PIN and settings will be deleted. This operation cannot be undone.")
            }
            .alert("Reload all favorites", isPresented: $showFullRefresh) {
                Button("Execute") {
                    Task { await favVM.fullRefreshFromServer() }
                }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("Fetch all pages from server. May cause BAN. Continue?")
            }
            .alert("Reset Animated Gallery Mode Choices", isPresented: $showAnimationModeResetConfirm) {
                Button("Reset", role: .destructive) {
                    DownloadManager.shared.resetAllReaderModeOverrides()
                    UserDefaults.standard.set(true, forKey: UDKey.animationDialogDontAskDefault)
                }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("All saved horizontal/vertical choices for galleries containing animated WebP will be deleted. The dialog will appear again the next time you open the reader.")
            }
            .alert("Clear read history", isPresented: $showReadHistoryClearConfirm) {
                Button("Clear all", role: .destructive) {
                    ReadHistoryStore.shared.clearAll()
                }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("Deletes \(ReadHistoryStore.shared.count) read records and marks everything unread. This can't be undone.")
            }
            .alert("Turn off Safety Mode?", isPresented: $showDisableSafetyConfirm) {
                Button("Turn OFF (at your own risk)", role: .destructive) {
                    safetyMode.isEnabled = false
                }
                Button("Keep ON", role: .cancel) {}
            } message: {
                Text("Turning Safety Mode off disables the anti-ban delays and rate limits. If your E-Hentai account gets banned, the service is unavailable for 1 hour (5 hours for a second ban the same day).\n\nImage downloads themselves aren't affected, but thumbnails, URL resolving and favorites fetching become much more likely to trigger a ban. Proceed at your own risk.")
            }
            .overlay {
                if favVM.isLoading {
                    VStack {
                        ProgressView("Fetching favorites... \(favVM.totalLoaded)")
                            .padding()
                            .background(.ultraThinMaterial)
                            .clipShape(RoundedRectangle(cornerRadius: 12))
                    }
                }
            }
        }
        .sheet(isPresented: $showPINSetup) {
            PINSetupView(isChange: isPINChange) {}
        }
        #if os(iOS)
        .fullScreenCover(isPresented: $showBenchmark) {
            BenchmarkView()
        }
        #endif
        .sheet(isPresented: $showLogViewer) {
            LogViewerView()
        }
        #if os(iOS)
        .sheet(isPresented: $showNhLogin) {
            NhentaiLoginView()
                .onDisappear { nhLoggedIn = NhentaiCookieManager.isLoggedIn() }
        }
        .onReceive(NotificationCenter.default.publisher(for: .nhentaiLoginStateChanged)) { _ in
            nhLoggedIn = NhentaiCookieManager.isLoggedIn()
        }
        .sheet(isPresented: $showNhCDNVerify) {
            NhentaiCDNVerifyView()
        }
        #endif
        .alert("CORTEX PROTOCOL", isPresented: $showCortexActivation) {
            Button("ACKNOWLEDGE") {}
        } message: {
            Text(">> HIDDEN SUBSYSTEM UNLOCKED\n>> AGE VERIFICATION: ONLINE\n>> ACCESS LEVEL: ELEVATED\n\n// Age features were added to character management")
        }
        .fileImporter(
            isPresented: $showImportPicker,
            allowedContentTypes: [.json],
            allowsMultipleSelection: false
        ) { result in
            guard case .success(let urls) = result, let url = urls.first else { return }
            switch jsonPickerKind {
            case .favorites:
                phoenixImportCount = FavoritesBackup.importBackup(from: url)
            case .loginBackup:
                restoreLogins(from: url)
            }
        }
        // 田中報告 2026-04-26 fix: 同 View に .fileImporter を chain すると後勝ち上書きで
        // 前のが効かなくなる SwiftUI 制約回避、外部参照 + DL 保存先を 1 picker で multiplex。
        // showFolderPicker (Bool) と folderPickerKind (enum) を分離保持し、Binding 即時 reset で
        // result closure 到達前に kind 紛失する race を回避。
        .fileImporter(
            isPresented: $showFolderPicker,
            allowedContentTypes: [.folder],
            allowsMultipleSelection: false
        ) { result in
            let kind = folderPickerKind
            switch result {
            case .success(let urls):
                guard let url = urls.first else { return }
                let accessing = url.startAccessingSecurityScopedResource()
                defer { if accessing { url.stopAccessingSecurityScopedResource() } }
                do {
                    switch kind {
                    case .externalFolder:
                        try externalFolders.add(url: url)
                    case .dlSaveDest:
                        try externalFolders.setDLSaveDestination(url: url)
                        showDLSaveDestRestart = true
                    case .loginBackup:
                        try LoginBackup.setFolder(url)
                        loginBackupFolderName = url.lastPathComponent
                        loginBackupMessage = "Backed up to \(url.lastPathComponent)."
                    }
                } catch {
                    externalFolderError = "Failed to add folder: \(error)"
                }
            case .failure(let error):
                externalFolderError = "Selection failed: \(error.localizedDescription)"
            }
        }
        .alert("External folder", isPresented: .constant(externalFolderError != nil)) {
            Button("OK") { externalFolderError = nil }
        } message: {
            Text(externalFolderError ?? "")
        }
        .alert("Change download folder", isPresented: $showDLSaveDestRestart) {
            Button("OK") { showDLSaveDestRestart = false }
        } message: {
            Text("Restart the app to apply the change (Cmd+Q, then reopen).")
        }
    }

    private func updateCacheSize() {
        readerCacheMB = ImageCache.shared.readerCacheSize() / 1_048_576
        thumbsCacheMB = ImageCache.shared.thumbsCacheSize() / 1_048_576
        animatedCacheMB = Int(WebPToMP4Converter.animatedCacheSize() / 1_048_576)
    }

    /// 全データリセット: Keychain / 全DL / 全キャッシュ / お気に入り / UserDefaults / Cookie 全削除。
    /// 新 Mac / 譲渡前の「工場出荷状態」リセット。
    private func performFullReset() {
        LogManager.shared.log("Security", "Full reset initiated by user.")

        // 1. Keychain 全削除 (ipb_member_id / ipb_pass_hash / igneous 他 service 全体)
        // KeychainService.deleteAll() は E-H 側 service のみなので nh 側 service も別途消す
        // (E-H 単独ログアウト経路からも deleteAll() が呼ばれるため deleteAll 側には混ぜない)
        KeychainService.deleteAll()
        NhentaiCookieManager.deleteAllCredentials()
        LoginBackup.deleteAll()

        // 2. HTTPCookieStorage 全削除 (特に E-H / exhentai / nhentai 系)
        if let cookies = HTTPCookieStorage.shared.cookies {
            for cookie in cookies { HTTPCookieStorage.shared.deleteCookie(cookie) }
        }
        NhentaiCookieManager.clearCookies()

        // 3. 全ダウンロード削除
        let dm = DownloadManager.shared
        for gid in dm.downloads.keys { dm.deleteDownload(gid: gid) }

        // 4. 全キャッシュ削除
        ImageCache.shared.clearReaderCache()
        ImageCache.shared.clearThumbsCache()
        WebPToMP4Converter.clearAnimatedCache()

        // 5. Everything else on disk: favorites, history, wishlist, backups, logs. Emptied in memory first, or the
        // running app would write them back.
        FavoritesCache.shared.save([])
        NhentaiFavoritesCache.shared.save([])
        HistoryManager.shared.clearAll()
        WishlistStore.shared.clearAll()
        ReadHistoryStore.shared.clearAll()
        PINManager.shared.removePIN()
        LogManager.shared.clear()
        LogManager.shared.deleteFiles()
        DiskWriter.deleteAppFolders()

        // 6. UserDefaults 全削除
        if let bundleID = Bundle.main.bundleIdentifier {
            UserDefaults.standard.removePersistentDomain(forName: bundleID)
        }

        // 7. AuthVM のログイン状態リセット
        authVM.logout()

        LogManager.shared.log("Security", "Full reset completed. App should be restarted.")
        updateCacheSize()
    }

    // MARK: - Login backup

    private var loginBackupSection: some View {
        Section {
            HStack {
                Image(systemName: "externaldrive.badge.checkmark").foregroundStyle(.green)
                if let date = loginBackupDate {
                    Text("Last backup \(date.formatted(.relative(presentation: .named)))")
                } else {
                    Text("No backup yet")
                }
            }
            if let name = loginBackupFolderName {
                HStack {
                    Label("Folder: \(name)", systemImage: "folder")
                    Spacer()
                    Button("Stop", role: .destructive) {
                        LoginBackup.clearFolder()
                        loginBackupFolderName = nil
                    }
                    .buttonStyle(.borderless)
                }
                Button("Change folder…") { folderPickerKind = .loginBackup; showFolderPicker = true }
            } else {
                Button("Also back up to a folder…") { folderPickerKind = .loginBackup; showFolderPicker = true }
            }
            Button("Restore from a backup file…") { jsonPickerKind = .loginBackup; showImportPicker = true }
            if let msg = loginBackupMessage {
                Text(msg).font(.caption2).foregroundStyle(.secondary)
            }
        } header: {
            Text("Login backup")
        } footer: {
            Text("Your E-Hentai cookies (including igneous), nhentai API key, token and cookies are backed up automatically whenever you leave the app. If iOS loses them, for example after SideStore re-signs CortEX with another Apple ID, they're put back when the app opens. A folder in iCloud Drive keeps a copy even if you delete the app; restore it from here after reinstalling. The file isn't encrypted, so keep it private.")
        }
        .onAppear {
            loginBackupDate = LoginBackup.lastBackupDate
            loginBackupFolderName = LoginBackup.folderURL?.lastPathComponent
        }
    }

    private func restoreLogins(from url: URL) {
        do {
            let s = try LoginBackup.restore(fromFile: url)
            authVM.isLoggedIn = CookieManager.isLoggedIn()
            nhLoggedIn = NhentaiCookieManager.isLoggedIn()
            nhHasAPIKey = NhentaiCookieManager.hasAPIKey()
            loginBackupDate = LoginBackup.lastBackupDate
            loginBackupMessage = "Restored \(s.eh.count + s.nh.count) login items."
        } catch {
            loginBackupMessage = "Couldn't restore: \(error.localizedDescription)"
        }
    }

    @ViewBuilder
    private var nhentaiSection: some View {
        Group {
        Section("nhentai") {
            if nhLoggedIn {
                HStack {
                    Image(systemName: "checkmark.circle.fill").foregroundStyle(.orange)
                    Text("Logged in")
                }
                Button("Logout", role: .destructive) {
                    NhentaiCookieManager.clearCookies()
                    nhLoggedIn = false
                }
            } else {
                HStack {
                    Image(systemName: "xmark.circle.fill").foregroundStyle(.secondary)
                    Text("Not logged in")
                }
                Button("Log in to nhentai") { showNhLogin = true }
            }

            // CDN Cloudflare認証（画像DLに必要）
            let hasCf = NhentaiCookieManager.hasCfClearance()
            HStack {
                Image(systemName: hasCf ? "shield.checkered" : "exclamationmark.shield")
                    .foregroundStyle(hasCf ? .green : .orange)
                Text(hasCf ? "CDN Verified" : "CDN Not Verified")
            }
            Button("CDN Auth (for image DL)") { showNhCDNVerify = true }
                .foregroundColor(hasCf ? .secondary : .orange)
        }

        nhAPIKeySection

        nhCredentialsSection
        }
    }

    // MARK: - nhentai API key

    private var nhAPIKeySection: some View {
        Section {
            if nhHasAPIKey {
                HStack {
                    Image(systemName: "key.fill").foregroundStyle(.green)
                    Text("API key saved")
                    Spacer()
                    if nhAPIKeyChecking { ProgressView() }
                }
                Button("Test API key") { Task { await testSavedAPIKey() } }
                    .disabled(nhAPIKeyChecking)
                Button("Remove API key", role: .destructive) {
                    NhentaiCookieManager.saveAPIKey("")
                    nhHasAPIKey = false
                    nhAPIKeyStatus = nil
                }
            }
            SecureField(nhHasAPIKey ? "Replace with a new API key" : "Paste your API key", text: $nhAPIKeyInput)
                .textContentType(.password)
                .autocapitalization(.none)
                .disableAutocorrection(true)
            Button("Save API key") { Task { await saveAPIKey() } }
                .disabled(nhAPIKeyInput.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || nhAPIKeyChecking)
            if let status = nhAPIKeyStatus {
                Text(status).font(.caption).foregroundStyle(status.hasPrefix("Works") ? .green : .orange)
            }
            if let url = URL(string: "https://nhentai.net/user/settings#apikeys") {
                Link("Create an API key on nhentai.net", destination: url)
            }
            Toggle("Hide my blacklisted tags", isOn: $nhHideBlacklisted)
        } header: {
            Text("nhentai API key")
        } footer: {
            Text("Used for favorites sync, the favorite button and nhentai's higher rate limits; the website login stays as a fallback. The key is stored in the iPhone Keychain and never shown in logs. The blacklist is the one set on your nhentai account.")
                .font(.caption2)
        }
    }

    /// Tags hidden everywhere on both sites (ExcludedTags)
    @ViewBuilder
    private var excludedTagsSection: some View {
        let entries = ExcludedTags.parse(excludedTagsRaw)
        Section {
            HStack {
                TextField("Add tag, e.g. yaoi or female:futanari", text: $excludedTagInput)
                    .autocapitalization(.none)
                    .disableAutocorrection(true)
                    .submitLabel(.done)
                    .onSubmit { addExcludedTags(to: entries) }
                Button("Add") { addExcludedTags(to: entries) }
                    .disabled(ExcludedTags.parse(excludedTagInput).isEmpty)
            }
            ForEach(entries, id: \.self) { entry in
                HStack {
                    Image(systemName: "eye.slash").foregroundStyle(.secondary)
                    Text(entry.line)
                    Spacer()
                    Button {
                        saveExcludedTags(entries.filter { $0 != entry })
                    } label: {
                        Image(systemName: "xmark.circle.fill").foregroundStyle(.secondary)
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel("Remove \(entry.line)")
                }
            }
            .onDelete { offsets in
                var list = entries
                list.remove(atOffsets: offsets)
                saveExcludedTags(list)
            }
        } header: {
            Text("Excluded tags")
        } footer: {
            Text("Works with any of these tags are hidden everywhere: browsing, search, tag pages and For You, on E-Hentai and nhentai. A bare name matches every namespace; use female:, male:, artist:, parody:, character: or group: to be specific. Separate several tags with commas.")
                .font(.caption2)
        }
    }

    private func addExcludedTags(to entries: [ExcludedTags.Entry]) {
        let new = ExcludedTags.parse(excludedTagInput).filter { !entries.contains($0) }
        excludedTagInput = ""
        guard !new.isEmpty else { return }
        saveExcludedTags(entries + new)
    }

    private func saveExcludedTags(_ entries: [ExcludedTags.Entry]) {
        excludedTagsRaw = entries.map(\.line).joined(separator: "\n")
    }

    /// Translation engine: Apple on-device, or the home server (SakuraLLM, Japanese → Chinese)
    @ViewBuilder
    private var translationServerSection: some View {
        Section {
            Picker("Engine", selection: $translationEngine) {
                Text("Apple (on-device)").tag("apple")
                Text("Home server (Sakura)").tag("server")
            }
            if translationEngine == "server" {
                LabeledContent("Server URL") {
                    TextField(ServerTranslator.defaultURL, text: $translationServerURL)
                        .multilineTextAlignment(.trailing)
                        .keyboardType(.URL)
                        .textInputAutocapitalization(.never)
                        .autocorrectionDisabled()
                }
                LabeledContent("Model") {
                    TextField(ServerTranslator.defaultModel, text: $translationServerModel)
                        .multilineTextAlignment(.trailing)
                        .textInputAutocapitalization(.never)
                        .autocorrectionDisabled()
                }
                LabeledContent("OCR URL") {
                    TextField(ServerOCR.defaultURL, text: $translationOCRURL)
                        .multilineTextAlignment(.trailing)
                        .keyboardType(.URL)
                        .textInputAutocapitalization(.never)
                        .autocorrectionDisabled()
                }
                VStack(alignment: .leading, spacing: 6) {
                    Text("Glossary (one per line, 原文->译文 #备注)")
                        .font(.caption).foregroundStyle(.secondary)
                    TextEditor(text: $translationGlossary)
                        .font(.system(.footnote, design: .monospaced))
                        .frame(minHeight: 90)
                        .textInputAutocapitalization(.never)
                        .autocorrectionDisabled()
                    Text("Example: ゆい->结衣   or   先輩->学姐 #女性")
                        .font(.caption2).foregroundStyle(.secondary)
                }
                Button {
                    Task { await testTranslationServer() }
                } label: {
                    HStack {
                        Text("Test Server")
                        if serverTesting { Spacer(); ProgressView() }
                    }
                }
                .disabled(serverTesting)
                if let serverTestResult {
                    Text(serverTestResult).font(.caption).textSelection(.enabled)
                }
            }
        } header: {
            Text("Translation Engine")
        } footer: {
            if translationEngine == "server" {
                Text("The server reads Japanese pages (manga OCR) and translates them to Chinese (Traditional is converted on the phone). Other language pairs, and pages when the server can't be reached, use the phone's own OCR and Apple's translator. Away from home, the server is reached through your VPN.")
            }
        }
    }

    private func testTranslationServer() async {
        guard let settings = ServerTranslator.current() else {
            serverTestResult = "Enter a valid URL, e.g. \(ServerTranslator.defaultURL)"
            return
        }
        serverTesting = true
        serverTestResult = nil
        let start = Date()
        do {
            let out = try await ServerTranslator.translate(["おい、待てよ！", "先輩、明日も来てくれますか？"],
                                                           history: nil, settings: settings)
            serverTestResult = String(format: "Translation OK in %.1f s: ", Date().timeIntervalSince(start))
                + out.joined(separator: " / ")
        } catch {
            serverTestResult = "Translation failed: \(error.localizedDescription)"
        }
        let ocr: String
        if let base = ServerOCR.baseURL() {
            if let h = await ServerOCR.health(base) {
                ocr = h.ok ? "OCR OK (\(h.device ?? "?"))" : "OCR not ready: \(h.error ?? "models loading")"
            } else {
                ocr = "OCR server not reachable"
            }
        } else {
            ocr = "OCR URL invalid"
        }
        serverTestResult = (serverTestResult ?? "") + "\n" + ocr
        serverTesting = false
    }

    private func saveAPIKey() async {
        let key = nhAPIKeyInput.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !key.isEmpty else { return }
        nhAPIKeyChecking = true
        defer { nhAPIKeyChecking = false }
        let status = await NhentaiWebBridge.shared.checkAPIKey(key)
        switch status {
        case 200:
            NhentaiCookieManager.saveAPIKey(key)
            nhHasAPIKey = true
            nhAPIKeyInput = ""
            nhAPIKeyStatus = "Works: key saved"
            await NhBlacklist.refreshIfNeeded(force: true)
        case 401, 403:
            nhAPIKeyStatus = "nhentai rejected this key (HTTP \(status)). It was not saved."
        case 0:
            nhAPIKeyStatus = "Couldn't reach nhentai. Try again."
        default:
            nhAPIKeyStatus = "nhentai returned HTTP \(status). The key was not saved."
        }
    }

    private func testSavedAPIKey() async {
        guard let key = NhentaiCookieManager.loadAPIKey() else { return }
        nhAPIKeyChecking = true
        defer { nhAPIKeyChecking = false }
        let status = await NhentaiWebBridge.shared.checkAPIKey(key)
        nhAPIKeyStatus = status == 200 ? "Works" : (status == 0 ? "Couldn't reach nhentai" : "nhentai rejected the key (HTTP \(status))")
    }

    // MARK: - nhentai ID/PW 保存（自動入力 + クリップボードコピー）

    private var nhCredentialsSection: some View {
        Section {
            TextField("Username or email", text: $nhUsername)
                .textContentType(.username)
                .autocapitalization(.none)
                .disableAutocorrection(true)

            HStack {
                if showPasswordField {
                    TextField("Password", text: $nhPassword)
                        .textContentType(.password)
                        .autocapitalization(.none)
                        .disableAutocorrection(true)
                } else {
                    SecureField("Password", text: $nhPassword)
                        .textContentType(.password)
                }
                Button {
                    showPasswordField.toggle()
                } label: {
                    Image(systemName: showPasswordField ? "eye.slash" : "eye")
                        .foregroundStyle(.secondary)
                }
                .buttonStyle(.plain)
            }

            HStack(spacing: 12) {
                Button(nhCredSaved ? "Saved ✓" : "Save") {
                    KeychainService.save(key: "nh_username", value: nhUsername)
                    KeychainService.save(key: "nh_password", value: nhPassword)
                    nhCredSaved = true
                    DispatchQueue.main.asyncAfter(deadline: .now() + 2) { nhCredSaved = false }
                }
                .buttonStyle(.borderedProminent)
                .disabled(nhUsername.isEmpty && nhPassword.isEmpty)

                Button("Clear", role: .destructive) {
                    KeychainService.delete(key: "nh_username")
                    KeychainService.delete(key: "nh_password")
                    nhUsername = ""
                    nhPassword = ""
                    nhCredSaved = false
                }
                .disabled(nhUsername.isEmpty && nhPassword.isEmpty)
            }

            // クリップボードコピー
            #if canImport(UIKit)
            if !nhUsername.isEmpty {
                Button {
                    UIPasteboard.general.string = nhUsername
                } label: {
                    Label("Copy Username", systemImage: "doc.on.doc")
                }
            }
            if !nhPassword.isEmpty {
                Button {
                    UIPasteboard.general.string = nhPassword
                } label: {
                    Label("Copy Password", systemImage: "key")
                }
            }
            #endif
        } header: {
            Text("nhentai login info")
        } footer: {
            Text("When saved, fields are auto-filled when the login screen opens. Cloudflare bypass and pressing the login button are manual.")
                .font(.caption2)
        }
    }

    private func languagePackStatus() -> String {
        let src = translationSourceLang
        let tgt = translationLang
        let srcName: String
        switch src {
        case "auto": srcName = "Auto"
        case "en": srcName = "English"
        case "zh-Hans": srcName = "Chinese (Simplified)"
        case "zh-Hant": srcName = "Chinese (Traditional)"
        case "ja": srcName = "Japanese"
        case "ko": srcName = "한국어"
        default: srcName = src
        }
        let tgtName: String
        switch tgt {
        case "en": tgtName = "English"
        case "zh": tgtName = "Chinese (Simplified)"
        case "zh-Hant": tgtName = "Chinese (Traditional)"
        case "ja": tgtName = "Japanese"
        case "ko": tgtName = "한국어"
        default: tgtName = tgt
        }
        return "\(srcName) → \(tgtName)"
    }
}

// MARK: - CHARACTER CENSUS View

struct CharacterCensusView: View {
    @Binding var stats: [(name: String, count: Int)]
    @Binding var ages: [String: Int]
    @Binding var ehTagCount: Int
    @Binding var nhTagCount: Int
    @Binding var isAnalyzing: Bool

    @AppStorage(UDKey.cortexProtocolUnlocked) private var cortexUnlocked = false
    @Environment(\.dismiss) private var dismiss
    @State private var searchText = ""
    @State private var selectedCharacter: String?
    @State private var cortexSearchURL: URL?
    @State private var ageInputs: [String: String] = [:]
    @State private var showResetConfirm = false
    @State private var ageExportURL: URL?
    @State private var showAgeImport = false

    // キャッシュ: キャラ名 → (代表coverURL, gid) をまとめてプリコンピュート (O(N*M) を一回で済ます)。
    // stats / FavoritesCache が変わるまでスクロール中は使い回し。
    @State private var coverURLCache: [String: URL] = [:]
    @State private var coverGidCache: [String: Int] = [:]
    /// KeychainService.load の結果も毎 cell 読まないようにキャッシュ。
    @State private var cachedIsExhentai: Bool = false

    private var filteredStats: [(name: String, count: Int)] {
        if searchText.isEmpty { return stats }
        return stats.filter { $0.name.localizedCaseInsensitiveContains(searchText) }
    }

    /// stats が更新された時に一度だけ全キャラの coverURL / gid を構築する。
    /// ForEach 内で毎回 FavoritesCache.shared.load() を叩くとスクロール重くなるため。
    private func rebuildCoverCache() {
        let ehFavs = FavoritesCache.shared.load()
        var urlMap: [String: URL] = [:]
        var gidMap: [String: Int] = [:]
        for stat in stats {
            let lowerName = stat.name
            if let g = ehFavs.first(where: {
                $0.tags.contains(where: { $0.hasPrefix("character:") && $0.dropFirst("character:".count).localizedCaseInsensitiveContains(lowerName) })
            }) {
                if let url = g.coverURL { urlMap[stat.name] = url }
                gidMap[stat.name] = g.gid
            }
        }
        coverURLCache = urlMap
        coverGidCache = gidMap
        cachedIsExhentai = KeychainService.load(key: "igneous") != nil
    }

    private func exportAges() -> URL? {
        guard !ages.isEmpty else { return nil }
        let dir = FileManager.default.temporaryDirectory
        let file = dir.appendingPathComponent("cortex_character_ages.json")
        guard let data = try? JSONSerialization.data(withJSONObject: ages, options: [.prettyPrinted, .sortedKeys]) else { return nil }
        try? data.write(to: file, options: .atomic)
        return file
    }

    private func importAges(from url: URL) {
        guard url.startAccessingSecurityScopedResource() else { return }
        defer { url.stopAccessingSecurityScopedResource() }
        guard let data = try? Data(contentsOf: url),
              let imported = try? JSONSerialization.jsonObject(with: data) as? [String: Int] else { return }
        ages.merge(imported) { _, new in new }
    }

    private var averageAge: Double? {
        let entered = ages.values.filter { $0 > 0 }
        guard !entered.isEmpty else { return nil }
        return Double(entered.reduce(0, +)) / Double(entered.count)
    }

    var body: some View {
        NavigationStack {
            List {
                // Stats header
                Section {
                    HStack {
                        VStack(alignment: .leading, spacing: 2) {
                            Text("\(stats.count)")
                                .font(.title.monospaced().bold())
                                .foregroundStyle(.cyan)
                            Text("CHARACTERS")
                                .font(.caption2.monospaced())
                                .foregroundStyle(.secondary)
                        }
                        Spacer()
                        if cortexUnlocked {
                            VStack(alignment: .trailing, spacing: 2) {
                                if let avg = averageAge {
                                    Text(String(format: "%.1f", avg))
                                        .font(.title.monospaced().bold())
                                        .foregroundStyle(.green)
                                    Text("AVG AGE (\(ages.count)/\(stats.count))")
                                        .font(.caption2.monospaced())
                                        .foregroundStyle(.secondary)
                                } else {
                                    Text("---")
                                        .font(.title.monospaced().bold())
                                        .foregroundStyle(.secondary)
                                    Text("AVG AGE")
                                        .font(.caption2.monospaced())
                                        .foregroundStyle(.secondary)
                                }
                            }
                        }
                    }
                    if isAnalyzing {
                        HStack {
                            ProgressView().tint(.cyan)
                            Text("Fetching tags from E-Hentai API...")
                                .font(.caption2.monospaced())
                                .foregroundStyle(.cyan)
                        }
                    }
                    Text("E-H: \(ehTagCount) char-tagged / nh: \(nhTagCount) char-tagged")
                        .font(.caption2.monospaced())
                        .foregroundStyle(.secondary)
                }

                // Character list
                Section {
                    ForEach(Array(filteredStats.enumerated()), id: \.element.name) { i, stat in
                        VStack(spacing: 0) {
                            HStack {
                                Text("\(i + 1).")
                                    .font(.caption.monospaced())
                                    .foregroundStyle(.secondary)
                                    .frame(width: 24, alignment: .trailing)

                                // 代表作サムネ (cache からルックアップ、毎スクロール時の O(N*M) 検索を回避)
                                // .drawingGroup() で Metal offscreen composition、スクロール中の
                                // ラスタライズ負荷を GPU に逃がす。
                                CachedImageView(url: coverURLCache[stat.name], host: cachedIsExhentai ? .exhentai : .ehentai, gid: coverGidCache[stat.name])
                                    .frame(width: 32, height: 45)
                                    .clipShape(RoundedRectangle(cornerRadius: 3))
                                    .drawingGroup()

                                Button {
                                    selectedCharacter = stat.name
                                } label: {
                                    Text(stat.name)
                                        .font(.body)
                                        .foregroundStyle(.primary)
                                }

                                Spacer()

                                Text("x\(stat.count)")
                                    .font(.caption.monospaced())
                                    .foregroundStyle(.cyan)

                                // Age badge (CORTEX PROTOCOL only)
                                if cortexUnlocked, let age = ages[stat.name] {
                                    Text("\(age)")
                                        .font(.caption.monospaced().bold())
                                        .padding(.horizontal, 6)
                                        .padding(.vertical, 2)
                                        .background(Color.green.opacity(0.2))
                                        .foregroundStyle(.green)
                                        .clipShape(RoundedRectangle(cornerRadius: 4))
                                        .onTapGesture {
                                            ages.removeValue(forKey: stat.name)
                                        }
                                }

                                // Age search (CORTEX PROTOCOL only)
                                if cortexUnlocked {
                                    Button {
                                        let q = "\(stat.name) Animecharacter Age".addingPercentEncoding(withAllowedCharacters: .urlQueryValue) ?? stat.name
                                        if let url = URL(string: "https://www.google.com/search?q=\(q)") {
                                            cortexSearchURL = url
                                        }
                                    } label: {
                                        Image(systemName: "magnifyingglass")
                                            .font(.system(size: 10))
                                            .padding(4)
                                            .background(Color.cyan.opacity(0.15))
                                            .foregroundStyle(.cyan)
                                            .clipShape(Circle())
                                    }
                                    .buttonStyle(.plain)
                                }
                            }

                            // Age input (CORTEX PROTOCOL only)
                            if cortexUnlocked && ages[stat.name] == nil {
                                HStack {
                                    Spacer()
                                    TextField("Age", text: Binding(
                                        get: { ageInputs[stat.name] ?? "" },
                                        set: { ageInputs[stat.name] = $0 }
                                    ))
                                    .font(.caption.monospaced())
                                    .keyboardType(.numberPad)
                                    .frame(width: 70)
                                    .textFieldStyle(.roundedBorder)
                                    .onSubmit {
                                        if let val = ageInputs[stat.name], let age = Int(val), age > 0 {
                                            ages[stat.name] = age
                                            ageInputs.removeValue(forKey: stat.name)
                                        }
                                    }

                                    Button {
                                        if let val = ageInputs[stat.name], let age = Int(val), age > 0 {
                                            ages[stat.name] = age
                                            ageInputs.removeValue(forKey: stat.name)
                                        }
                                    } label: {
                                        Image(systemName: "checkmark.circle.fill")
                                            .foregroundStyle(.green)
                                    }
                                    .buttonStyle(.plain)
                                    .disabled(Int(ageInputs[stat.name] ?? "") == nil)
                                }
                                .padding(.top, 2)
                            }
                        }
                    }
                } header: {
                    Text("RANKING")
                        .font(.caption.monospaced())
                }
            }
            .searchable(text: $searchText, prompt: "Character Search")
            .navigationTitle("CHARACTER CENSUS")
            .moreBackButton()
            .navigationBarTitleDisplayMode(.inline)
            .task(id: stats.count) {
                rebuildCoverCache()
            }
            .toolbar {
                if cortexUnlocked {
                    ToolbarItemGroup(placement: .topBarTrailing) {
                        // エクスポート
                        if !ages.isEmpty {
                            if let url = ageExportURL {
                                ShareLink(item: url) {
                                    Label("Export", systemImage: "square.and.arrow.up")
                                }
                            } else {
                                Button {
                                    ageExportURL = exportAges()
                                } label: {
                                    Label("Export", systemImage: "square.and.arrow.up")
                                }
                            }
                        }
                        // インポート
                        Button {
                            showAgeImport = true
                        } label: {
                            Label("Import", systemImage: "square.and.arrow.down")
                        }
                        // リセット
                        if !ages.isEmpty {
                            Button(role: .destructive) { showResetConfirm = true } label: {
                                Label("Reset", systemImage: "arrow.counterclockwise")
                            }
                            .foregroundStyle(.red)
                        }
                    }
                }
            }
            .fileImporter(isPresented: $showAgeImport, allowedContentTypes: [.json]) { result in
                if case .success(let url) = result {
                    importAges(from: url)
                }
            }
            .alert("Reset Age Data", isPresented: $showResetConfirm) {
                Button("Delete All", role: .destructive) { ages.removeAll() }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("Delete all registered age data (\(ages.count) entries)?")
            }
            .sheet(item: $cortexSearchURL) { url in
                InAppBrowserView(url: url)
            }
            .sheet(item: $selectedCharacter) { name in
                CharacterWorksView(characterName: name)
            }
        }
    }
}

extension String: @retroactive Identifiable {
    public var id: String { self }
}

// MARK: - Character Works View

struct CharacterWorksView: View {
    let characterName: String
    @Environment(\.dismiss) private var dismiss
    @State private var selectedEhGallery: Gallery?
    @State private var selectedNhGallery: NhentaiClient.NhGallery?

    private var ehWorks: [Gallery] {
        FavoritesCache.shared.load().filter { gallery in
            gallery.tags.contains(where: {
                $0.hasPrefix("character:") && $0.dropFirst("character:".count).localizedCaseInsensitiveContains(characterName)
            })
        }
    }

    private var nhWorks: [NhentaiClient.NhGallery] {
        NhentaiFavoritesCache.shared.load().filter { gallery in
            (gallery.tags ?? []).contains {
                $0.type == "character" && $0.name.localizedCaseInsensitiveContains(characterName)
            }
        }
    }

    var body: some View {
        NavigationStack {
            List {
                if !ehWorks.isEmpty {
                    Section("E-Hentai (\(ehWorks.count))") {
                        ForEach(ehWorks) { gallery in
                            Button {
                                selectedEhGallery = gallery
                            } label: {
                                HStack(spacing: 10) {
                                    CachedImageView(url: gallery.coverURL, host: KeychainService.load(key: "igneous") != nil ? .exhentai : .ehentai, gid: gallery.gid)
                                        .frame(width: 45, height: 64)
                                        .clipShape(RoundedRectangle(cornerRadius: 4))
                                    VStack(alignment: .leading, spacing: 2) {
                                        Text(gallery.title)
                                            .font(.subheadline)
                                            .foregroundStyle(.primary)
                                            .lineLimit(2)
                                        Text("GID: \(gallery.gid)")
                                            .font(.caption2.monospaced())
                                            .foregroundStyle(.secondary)
                                    }
                                }
                            }
                        }
                    }
                }

                if !nhWorks.isEmpty {
                    Section("nhentai (\(nhWorks.count))") {
                        ForEach(nhWorks) { gallery in
                            Button {
                                selectedNhGallery = gallery
                            } label: {
                                HStack(spacing: 10) {
                                    if let cover = gallery.images?.cover {
                                        AsyncImage(url: NhentaiClient.coverURL(mediaId: gallery.media_id, ext: cover.ext, path: cover.path)) { image in
                                            image.resizable().aspectRatio(contentMode: .fill)
                                        } placeholder: {
                                            Color.gray.opacity(0.2)
                                        }
                                        .frame(width: 45, height: 64)
                                        .clipShape(RoundedRectangle(cornerRadius: 4))
                                    }
                                    VStack(alignment: .leading, spacing: 2) {
                                        Text(gallery.displayTitle)
                                            .font(.subheadline)
                                            .foregroundStyle(.primary)
                                            .lineLimit(2)
                                        Text("ID: \(gallery.id)")
                                            .font(.caption2.monospaced())
                                            .foregroundStyle(.secondary)
                                    }
                                }
                            }
                        }
                    }
                }

                if ehWorks.isEmpty && nhWorks.isEmpty {
                    Text("Gallery not found")
                        .foregroundStyle(.secondary)
                }
            }
            .navigationTitle(characterName)
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button { dismiss() } label: { Label("Close", systemImage: "xmark") }
                }
            }
            .sheet(item: $selectedEhGallery) { gallery in
                NavigationStack {
                    GalleryDetailView(gallery: gallery, host: KeychainService.load(key: "igneous") != nil ? .exhentai : .ehentai)
                        .navigationDestination(for: Gallery.self) { pushed in
                            GalleryDetailView(gallery: pushed, host: KeychainService.load(key: "igneous") != nil ? .exhentai : .ehentai)
                        }
                        .toolbar {
                            ToolbarItem(placement: .cancellationAction) {
                                Button { selectedEhGallery = nil } label: { Label("Close", systemImage: "xmark") }
                            }
                        }
                }
            }
            #if canImport(UIKit)
            .fullScreenCover(item: $selectedNhGallery) { nh in
                DetailSheetNavStack(dismiss: { selectedNhGallery = nil }) {
                    NhentaiDetailView(gallery: nh)
                }
            }
            #endif
        }
    }
}
