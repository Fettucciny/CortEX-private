namespace CortEX.Services;

/// Settings keys, same strings as the iOS app's UDKey (so the meaning matches across both apps).
public static class Keys
{
    // reading / saving
    public const string AutoSaveOnRead = "autoSaveOnRead";
    public const string ReadingOrder = "readingOrder";
    public const string ReaderDirection = "readerDirection";

    // image quality / processing
    public const string OnlineQualityMode = "onlineQualityMode";
    public const string DownloadQualityMode = "downloadQualityMode";
    public const string HdrEnhancement = "hdrEnhancement";
    public const string ImageEnhanceFilter = "imageEnhanceFilter";
    public const string AiImageProcessing = "aiImageProcessing";
    public const string PersonEnhancement = "personEnhancement";
    public const string DenoiseEnabled = "denoiseEnabled";
    public const string NoFilterMode = "noFilterMode";
    public const string UseMetalPipeline = "useMetalPipeline";
    public const string AiGenreClassification = "aiGenreClassification";

    // animation
    public const string AnimPlaybackMode = "animPlaybackMode";
    public const string AnimMaxConcurrentPlay = "animMaxConcurrentPlay";
    public const string AnimationDialogDontAskDefault = "animationDialogDontAskDefault";
    public const string PreloadPlayback = "preloadPlayback";
    public const string BoomerangMode = "boomerangMode";

    // translation
    public const string TranslationMode = "translationMode";
    public const string TranslationLang = "translationLang";
    public const string TranslationSourceLang = "translationSourceLang";
    /// "apple" (on-device; on Windows: Windows OCR + no offline translator) or "server"
    public const string TranslationEngine = "translationEngine";
    public const string TranslationServerURL = "translationServerURL";
    public const string TranslationServerModel = "translationServerModel";
    public const string TranslationGlossary = "translationGlossary";
    public const string TranslationOCRURL = "translationOCRURL";
    public const string TagTranslation = "tagTranslation";

    // cortex protocol
    public const string CortexProtocolUnlocked = "cortexProtocolUnlocked";
    public const string CortexCharacterAges = "cortex_character_ages";
    public const string CortexEhTagsFetched = "cortex_eh_tags_fetched";

    // auth
    public const string BiometricLockEnabled = "biometricLockEnabled";

    // display / layout
    public const string AppTheme = "appTheme";
    public const string GalleryListLayout = "galleryListLayout";
    public const string NhSortMode = "nhSortMode";
    public const string ExcludeAIGenerated = "excludeAIGenerated";
    /// Tags hidden on both sites, one per line (ExcludedTags)
    public const string ExcludedTags = "excludedTags";
    public const string LibraryListLayout = "libraryListLayout";
    public const string DownloadsCompletedSortOrderRaw = "downloadsCompletedSortOrderRaw";
    public const string ShowAdvancedSettings = "showAdvancedSettings";
    public const string GachaSkipEffect = "gachaSkipEffect";
    public const string TipsShownOnce = "tipsShownOnce";

    // read state
    public const string GrayOutReadGalleries = "grayOutReadGalleries";
    public const string ReadHistoryKeys = "readHistory.v1";

    // power / diagnostics
    public const string EcoMode = "ecoMode";
    public const string DebugLogEnabled = "debugLogEnabled";

    // windows-only
    public const string DownloadFolder = "win.downloadFolder";
    public const string WindowPlacement = "win.windowPlacement";
    public const string ReaderWindowPlacement = "win.readerWindowPlacement";
    public const string ThumbnailSize = "win.thumbnailSize";

    public static string LocalReaderBookmark(int gid) => $"localReaderBookmark_{gid}";

    // reader (Windows-only, spec-reader §21)
    /// 0 = Auto (spread when the window is landscape and ≥ 900 DIP wide), 1 = Single, 2 = Double
    public const string ReaderSpreadMode = "readerSpreadMode";
    /// iOS `safetyMode` (missing = true); read by the reader for its load limits
    public const string ReaderSafetyMode = "safetyMode";

    // settings/shell area
    public const string SafetyModeKey = "safetyMode";
    public const string EcoLinkLowPower = "ecoLinkLowPower";
    public const string AllowCellularDownload = "allowCellularDownload";
    public const string UpdateCheckDisabled = "updateCheckDisabled";
    public const string UpdateSkippedTag = "updateSkippedTag";
    public const string UpstreamCheckDisabled = "upstreamCheckDisabled";
    public const string UpstreamSkippedTag = "upstreamSkippedTag";
    public const string UpstreamLastCheck = "upstreamLastCheck";
    public const string EnglishDefaultsV1 = "englishDefaults.v1";
    public const string DlQualityMigrated2 = "dlQualityMigrated2";
    public const string TapDiagEnabled = "tapDiagEnabled";
    public const string ShikigamiDestination = "shikigamiDestination";
    public const string WebpPerfWarningSuppressed = "webpPerfWarningSuppressed";
    /// unix seconds of the last automatic check for Windows builds (at most once a day)
    public const string UpdateLastCheck = "win.updateLastCheck";
    /// hide the window content behind the privacy screen when the window loses focus (default off)
    public const string PrivacyOnDeactivate = "win.privacyOnDeactivate";
    /// "tips.<TipName>.dismissed"
    public static string TipDismissed(string tipName) => $"tips.{tipName}.dismissed";
}
