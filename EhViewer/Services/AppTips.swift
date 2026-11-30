import Foundation
import TipKit

// MARK: - リーダーTips

struct ReaderControlsTip: Tip {
    var title: Text { Text("Show Controls") }
    var message: Text? { Text("Long press to toggle controls") }
    var image: Image? { Image(systemName: "hand.tap") }
}

struct ReaderSwipeDismissTip: Tip {
    var title: Text { Text("Close Reader") }
    var message: Text? { Text("Swipe up or down to close the reader") }
    var image: Image? { Image(systemName: "arrow.up.and.down") }
}

struct RTLSliderTip: Tip {
    @Parameter
    static var isRTLMode: Bool = false

    var title: Text { Text("Right-to-Left Mode") }
    var message: Text? { Text("Slider direction is also reversed in RTL mode") }
    var image: Image? { Image(systemName: "arrow.right.to.line") }

    var rules: [Tips.Rule] {
        [#Rule(Self.$isRTLMode) { $0 }]
    }
}

// MARK: - ガチャTip

struct GachaSwipeTip: Tip {
    var title: Text { Text("Close Result") }
    var message: Text? { Text("Swipe left or right to close") }
    var image: Image? { Image(systemName: "hand.draw") }
}

// (旧 ExtremeAutoOffTip は SafetyMode 化に伴い削除。自動 OFF 仕様は廃止)

// MARK: - 自動保存Tip

struct AutoSaveTip: Tip {
    @Parameter
    static var autoSaveEnabled: Bool = false

    var title: Text { Text("Auto-save") }
    var message: Text? { Text("Viewed works are automatically saved locally") }
    var image: Image? { Image(systemName: "arrow.down.circle") }

    var rules: [Tips.Rule] {
        [#Rule(Self.$autoSaveEnabled) { $0 }]
    }
}

// MARK: - 横モードTip

struct HorizontalReaderTip: Tip {
    var title: Text { Text("Tap Edges to Turn Pages") }
    var message: Text? { Text("Tap left/right edges to turn pages. Tap center to show controls") }
    var image: Image? { Image(systemName: "hand.point.left.fill") }
}

// MARK: - 見開きTip

struct SpreadModeTip: Tip {
    var title: Text { Text("iPad Spread Mode") }
    var message: Text? { Text("Rotate iPad to landscape for 2-page spread. Double tap to zoom") }
    var image: Image? { Image(systemName: "book.pages") }
}

// MARK: - nhentaiTip

struct NhentaiSearchTip: Tip {
    var title: Text { Text("nhentai Search") }
    var message: Text? { Text("Titles auto-wrap in quotes for phrase search. Use group:name for tag search") }
    var image: Image? { Image(systemName: "magnifyingglass") }
}

// MARK: - お気に入りTip

struct FavoritesSyncTip: Tip {
    var title: Text { Text("Sync Favorites") }
    var message: Text? { Text("Tap ↻ to sync nhentai favorites. Cached for instant display next time") }
    var image: Image? { Image(systemName: "heart.circle") }
}

// MARK: - 削除作品Tip

struct RemovedGalleryTip: Tip {
    var title: Text { Text("Recover Removed Gallery") }
    var message: Text? { Text("Auto-search across nhentai, nyahentai, hitomi.la. Copy title for manual search") }
    var image: Image? { Image(systemName: "arrow.counterclockwise") }
}
