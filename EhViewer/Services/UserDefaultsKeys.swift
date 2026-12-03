import Foundation

/// UserDefaults キーの一元管理 (基盤衛生 A1、2026-06-10)。
/// 文字列リテラル直書き 100 箇所超で同一キーが最大 8 ファイルに重複しており、
/// タイポがコンパイルエラーにならない構造だった。キーの「値」は既存の永続データとの
/// 互換のため絶対に変更しないこと (識別子名だけ Swift 風に整形)。
/// 純定数のみ → nonisolated (どのスレッドからでも参照可)。
nonisolated enum UDKey {
    // MARK: - 読書 / 保存
    static let autoSaveOnRead = "autoSaveOnRead"
    static let readingOrder = "readingOrder"
    static let readerDirection = "readerDirection"

    // MARK: - 画質 / 画像処理
    static let onlineQualityMode = "onlineQualityMode"
    static let downloadQualityMode = "downloadQualityMode"
    static let dlQualityMigrated2 = "dlQualityMigrated2"
    static let hdrEnhancement = "hdrEnhancement"
    static let imageEnhanceFilter = "imageEnhanceFilter"
    static let aiImageProcessing = "aiImageProcessing"
    /// Neural Engine person-segmentation enhancement on every page (was always on; now opt-in, off by default)
    static let personEnhancement = "personEnhancement"
    static let denoiseEnabled = "denoiseEnabled"
    static let noFilterMode = "noFilterMode"
    static let useMetalPipeline = "useMetalPipeline"
    static let aiGenreClassification = "aiGenreClassification"

    // MARK: - アニメ再生
    static let animPlaybackMode = "animPlaybackMode"
    static let animMaxConcurrentPlay = "animMaxConcurrentPlay"
    static let animationDialogDontAskDefault = "animationDialogDontAskDefault"
    /// WebP 動画の性能警告 (A17 以下端末) を今後表示しない。2026-07-21 SE2 実測より。
    static let webpPerfWarningSuppressed = "webpPerfWarningSuppressed"
    static let preloadPlayback = "preloadPlayback"
    static let boomerangMode = "boomerangMode"

    // MARK: - 翻訳
    static let translationMode = "translationMode"
    static let translationLang = "translationLang"
    static let translationSourceLang = "translationSourceLang"
    /// "apple" (on-device) or "server" (self-hosted Sakura, Japanese → Chinese)
    static let translationEngine = "translationEngine"
    static let translationServerURL = "translationServerURL"
    static let translationServerModel = "translationServerModel"
    /// Sakura glossary, one "src->dst #note" per line
    static let translationGlossary = "translationGlossary"
    /// manga OCR service on the home server (comic-text-detector + manga-ocr)
    static let translationOCRURL = "translationOCRURL"
    static let tagTranslation = "tagTranslation"

    // MARK: - CORTEX PROTOCOL
    static let cortexProtocolUnlocked = "cortexProtocolUnlocked"
    /// SHIKIGAMI 打電先 "IP:port"。デバッグ設定画面のみで操作。空=打電しない。ハードコード禁止。
    static let shikigamiDestination = "shikigamiDestination"
    static let cortexCharacterAges = "cortex_character_ages"
    static let cortexEhTagsFetched = "cortex_eh_tags_fetched"

    // MARK: - 認証 / 資格情報バックアップ
    static let lastMemberID = "lastMemberID"
    static let lastPassHash = "lastPassHash"
    static let lastIgneous = "lastIgneous"
    static let lastNhCookies = "lastNhCookies"
    static let biometricLockEnabled = "biometricLockEnabled"

    // MARK: - 表示 / レイアウト
    static let appTheme = "appTheme"
    static let galleryListLayout = "galleryListLayout"
    /// nhentai browse sort (NhSortMode.rawValue)
    static let nhSortMode = "nhSortMode"
    /// Hide AI-generated works (tag "ai generated" or "AI" in the title) on both sites
    static let excludeAIGenerated = "excludeAIGenerated"
    /// Tags hidden on both sites, one per line (ExcludedTags)
    static let excludedTags = "excludedTags"
    static let libraryListLayout = "libraryListLayout"
    static let downloadsCompletedSortOrderRaw = "downloadsCompletedSortOrderRaw"
    static let showAdvancedSettings = "showAdvancedSettings"
    static let gachaSkipEffect = "gachaSkipEffect"
    static let tipsShownOnce = "tipsShownOnce"

    // MARK: - 既読管理
    static let grayOutReadGalleries = "grayOutReadGalleries"
    static let readHistoryKeys = "readHistory.v1"

    // MARK: - 省電力 / 診断
    static let ecoMode = "ecoMode"
    static let ecoLinkLowPower = "ecoLinkLowPower"
    static let debugLogEnabled = "debugLogEnabled"
    static let allowCellularDownload = "allowCellularDownload"

    // MARK: - DL / 移行フラグ
    static let abortAllOnLaunch = "com.kanayayuutou.cortex.abortAllOnLaunch"
    static let autoSaveOnlyMigrated = "com.kanayayuutou.cortex.autoSaveOnlyMigrated"
    static let phoenixBackupDone = "phoenixBackupDone"

    // MARK: - 動的キー
    static func localReaderBookmark(gid: Int) -> String { "localReaderBookmark_\(gid)" }
}
