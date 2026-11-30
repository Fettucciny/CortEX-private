import Foundation
import Vision
import NaturalLanguage
import Combine
#if canImport(UIKit)
import UIKit
#endif
#if canImport(Translation) && !targetEnvironment(macCatalyst)
import Translation
#endif

// MARK: - Languages

/// Language settings for page translation.
nonisolated enum TranslationLanguages {
    /// Resolve the "auto" source setting. Auto-detecting short OCR fragments is unreliable, so
    /// use the gallery's language tag when there is one; untagged doujinshi are almost always Japanese.
    static func resolveSource(setting: String, galleryLanguage: String?) -> String {
        guard setting == "auto" else { return setting }
        let lang = (galleryLanguage ?? "").lowercased()
        if lang.contains("english") { return "en" }
        if lang.contains("chinese") { return "zh-Hans" }
        if lang.contains("korean") { return "ko" }
        return "ja"
    }

    static func localeLanguage(_ code: String) -> Locale.Language {
        switch code {
        case "zh", "zh-Hans": return Locale.Language(identifier: "zh-Hans")
        case "zh-Hant": return Locale.Language(identifier: "zh-Hant")
        default: return Locale.Language(identifier: String(code.prefix(2)))
        }
    }

    /// Vision recognition languages, source first.
    static func ocrLanguages(source: String) -> [String] {
        switch source {
        case "ja": return ["ja-JP", "en-US"]
        case "zh-Hans", "zh": return ["zh-Hans", "en-US"]
        case "zh-Hant": return ["zh-Hant", "en-US"]
        case "ko": return ["ko-KR", "en-US"]
        default: return ["en-US"]
        }
    }

    /// Japanese / Chinese lines are joined without spaces.
    static func joinsWithoutSpaces(_ source: String) -> Bool {
        source.hasPrefix("ja") || source.hasPrefix("zh")
    }
}

// MARK: - OCR + grouping

/// One recognized line (or vertical column) in image pixel coordinates, top-left origin.
nonisolated struct OCRLine: Sendable {
    let text: String
    let rect: CGRect
    let confidence: Float
    var isVertical: Bool { rect.height > rect.width * 1.3 && text.count >= 2 }
    /// Approximate character size = the line's thickness
    var charSize: CGFloat { min(rect.width, rect.height) }
}

/// A speech bubble / caption: nearby lines merged and translated as one text.
nonisolated struct TextGroup: Sendable {
    var text: String
    var rect: CGRect
    var lineRects: [CGRect]
    var isVertical: Bool
    var charSize: CGFloat
    var confidence: Float
    var translated: String = ""
}

nonisolated enum PageOCR {

    #if canImport(UIKit)
    static func recognize(cgImage: CGImage, languages: [String]) -> [OCRLine] {
        let width = CGFloat(cgImage.width), height = CGFloat(cgImage.height)
        let request = VNRecognizeTextRequest()
        request.recognitionLevel = .accurate
        request.recognitionLanguages = languages
        request.usesLanguageCorrection = true
        request.minimumTextHeight = 0.008
        let handler = VNImageRequestHandler(cgImage: cgImage, options: [:])
        do { try handler.perform([request]) } catch { return [] }
        let observations = request.results ?? []
        return observations.compactMap { obs in
            guard let c = obs.topCandidates(1).first else { return nil }
            let text = c.string.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !text.isEmpty else { return nil }
            let b = obs.boundingBox
            let rect = CGRect(x: b.minX * width, y: (1 - b.maxY) * height,
                              width: b.width * width, height: b.height * height)
            return OCRLine(text: text, rect: rect, confidence: c.confidence)
        }
    }
    #endif

    /// Merge lines that belong to the same bubble (close together, similar character size).
    static func group(_ lines: [OCRLine], source: String) -> [TextGroup] {
        guard !lines.isEmpty else { return [] }
        var parent = Array(lines.indices)
        func find(_ i: Int) -> Int {
            var i = i
            while parent[i] != i { parent[i] = parent[parent[i]]; i = parent[i] }
            return i
        }
        for i in lines.indices {
            for j in lines.indices where j > i {
                let a = lines[i], b = lines[j]
                let sa = max(a.charSize, 1), sb = max(b.charSize, 1)
                guard max(sa, sb) / min(sa, sb) < 2.2 else { continue }
                let gap = 0.9 * min(sa, sb)
                if a.rect.insetBy(dx: -gap, dy: -gap).intersects(b.rect) {
                    let ra = find(i), rb = find(j)
                    if ra != rb { parent[ra] = rb }
                }
            }
        }
        var buckets: [Int: [OCRLine]] = [:]
        for i in lines.indices { buckets[find(i), default: []].append(lines[i]) }

        let noSpaces = TranslationLanguages.joinsWithoutSpaces(source)
        var groups: [TextGroup] = []
        for (_, members) in buckets {
            let verticalCount = members.filter(\.isVertical).count
            let vertical = verticalCount * 2 >= members.count && verticalCount > 0
            let ordered: [OCRLine] = vertical
                // vertical Japanese: columns right → left
                ? members.sorted { $0.rect.midX > $1.rect.midX }
                : members.sorted {
                    abs($0.rect.midY - $1.rect.midY) < min($0.charSize, $1.charSize) * 0.5
                        ? $0.rect.minX < $1.rect.minX
                        : $0.rect.midY < $1.rect.midY
                }
            let text = ordered.map(\.text).joined(separator: noSpaces ? "" : " ")
            let rect = members.dropFirst().reduce(members[0].rect) { $0.union($1.rect) }
            let charSize = members.map(\.charSize).sorted()[members.count / 2]
            let conf = members.map(\.confidence).reduce(0, +) / Float(members.count)
            groups.append(TextGroup(text: text, rect: rect, lineRects: members.map(\.rect),
                                    isVertical: vertical, charSize: charSize, confidence: conf))
        }
        return groups.filter { shouldTranslate($0, source: source) }
    }

    /// Drop OCR noise, page numbers, URLs / watermarks.
    static func shouldTranslate(_ g: TextGroup, source: String) -> Bool {
        guard g.confidence >= 0.3 else { return false }
        let letters = g.text.unicodeScalars.filter { CharacterSet.letters.contains($0) }
        guard letters.count >= 2 else { return false }
        let lower = g.text.lowercased()
        if lower.contains("http") || lower.contains("www.") || lower.contains(".com") || lower.contains("@") { return false }
        // A source other than English: skip groups that are plain ASCII (credits, SFX romaji, logos)
        if !source.hasPrefix("en"), g.text.unicodeScalars.allSatisfy({ $0.isASCII }) { return false }
        return true
    }
}

// MARK: - Rendering

nonisolated enum PageTranslationRenderer {
    #if canImport(UIKit)
    /// Draw each translated group on a white rounded box, at a size readable on a phone.
    static func render(original: UIImage, groups: [TextGroup]) -> UIImage? {
        guard let cg = original.cgImage else { return nil }
        let size = CGSize(width: cg.width, height: cg.height)
        let format = UIGraphicsImageRendererFormat()
        format.scale = 1
        format.opaque = true
        let renderer = UIGraphicsImageRenderer(size: size, format: format)

        // Font limits relative to the page so text stays legible when the page is fit to screen
        let minFont = max(10, size.width / 44)
        let maxFont = max(minFont, size.width / 20)

        return renderer.image { ctx in
            UIImage(cgImage: cg).draw(in: CGRect(origin: .zero, size: size))
            for g in groups where !g.translated.isEmpty {
                draw(g, in: ctx.cgContext, pageSize: size, minFont: minFont, maxFont: maxFont)
            }
        }
    }

    private static func draw(_ g: TextGroup, in ctx: CGContext, pageSize: CGSize, minFont: CGFloat, maxFont: CGFloat) {
        let pad = max(g.charSize * 0.35, minFont * 0.3)
        let cover = g.rect.insetBy(dx: -pad, dy: -pad)

        // Text box: vertical Japanese columns are tall and narrow, so give English some width
        var box = cover
        if g.isVertical || box.width < box.height * 0.6 {
            let w = min(max(box.width, box.height * 0.8, minFont * 7), pageSize.width * 0.45)
            box = CGRect(x: cover.midX - w / 2, y: cover.minY, width: w, height: cover.height)
        }

        let text = g.translated as NSString
        let para = NSMutableParagraphStyle()
        para.alignment = .center
        para.lineBreakMode = .byWordWrapping
        para.hyphenationFactor = 0.4
        para.lineHeightMultiple = 0.92
        func attrs(_ size: CGFloat) -> [NSAttributedString.Key: Any] {
            [.font: UIFont.systemFont(ofSize: size, weight: .semibold),
             .foregroundColor: UIColor.black,
             .paragraphStyle: para]
        }
        func measure(_ size: CGFloat, width: CGFloat) -> CGSize {
            text.boundingRect(with: CGSize(width: width, height: .greatestFiniteMagnitude),
                              options: [.usesLineFragmentOrigin, .usesFontLeading],
                              attributes: attrs(size), context: nil).size
        }

        // Largest font that fits the box (cap: a bit above the original character size)
        var hi = min(maxFont, max(minFont, g.charSize * 1.05)), lo = minFont
        if measure(hi, width: box.width).height <= box.height {
            lo = hi
        } else {
            while hi - lo > 0.5 {
                let mid = (lo + hi) / 2
                if measure(mid, width: box.width).height <= box.height { lo = mid } else { hi = mid }
            }
        }
        let font = lo
        var textSize = measure(font, width: box.width)
        // Still too tall at the minimum size: widen, then let it grow downward
        if textSize.height > box.height {
            let w = min(box.width * 1.4, pageSize.width * 0.6)
            box = CGRect(x: box.midX - w / 2, y: box.minY, width: w, height: box.height)
            textSize = measure(font, width: box.width)
            if textSize.height > box.height {
                box.size.height = min(textSize.height, pageSize.height * 0.5)
            }
        }
        // Keep on the page
        box.origin.x = min(max(0, box.origin.x), pageSize.width - box.width)
        box.origin.y = min(max(0, box.origin.y), pageSize.height - box.height)

        let bg = cover.union(box).insetBy(dx: -font * 0.25, dy: -font * 0.2)
        let radius = min(bg.width, bg.height) * 0.22
        ctx.setFillColor(UIColor.white.withAlphaComponent(0.97).cgColor)
        ctx.addPath(UIBezierPath(roundedRect: bg, cornerRadius: radius).cgPath)
        ctx.fillPath()

        let drawRect = CGRect(x: box.minX, y: box.midY - textSize.height / 2,
                              width: box.width, height: textSize.height)
        text.draw(with: drawRect, options: [.usesLineFragmentOrigin, .usesFontLeading],
                  attributes: attrs(font), context: nil)
    }
    #endif
}

// MARK: - Page source

/// What the translation loop needs from a reader.
@MainActor
protocol TranslationPageSource: AnyObject {
    var pageCount: Int { get }
    var currentPage: Int { get }
    func originalImage(for page: Int) -> PlatformImage?
    func hasTranslatedImage(for page: Int) -> Bool
    func setTranslating(_ page: Int, _ on: Bool)
    func deliver(_ image: PlatformImage, for page: Int)
}

// MARK: - Engine

#if canImport(Translation) && !targetEnvironment(macCatalyst)
/// Runs inside `.translationTask { session in ... }` for as long as translation is on.
/// Apple only guarantees the session inside that closure, so the whole loop lives there
/// (the old code stored the session and used it later, which failed intermittently).
@MainActor
final class PageTranslationEngine: ObservableObject {
    /// page → original pixel width it was translated at
    private var done: [Int: Int] = [:]
    /// page → (width, translated groups), lets a released translated bitmap be redrawn without OCR
    private var groupCache: [Int: (width: Int, groups: [TextGroup])] = [:]
    private var failed: [Int: Int] = [:]
    @Published private(set) var statusMessage: String?

    private let minPageWidth = 400

    func reset() {
        done.removeAll(); groupCache.removeAll(); failed.removeAll(); statusMessage = nil
    }

    func run(session: TranslationSession, source: TranslationPageSource, sourceLang: String, targetLang: String) async {
        LogManager.shared.log("Translation", "engine start \(sourceLang) → \(targetLang)")
        if sourceLang.prefix(2) == targetLang.prefix(2) {
            statusMessage = "Source and target language are the same"
            LogManager.shared.log("Translation", "source == target, nothing to do")
            return
        }
        do {
            // Shows the system download sheet if the language pack is missing
            try await session.prepareTranslation()
        } catch {
            LogManager.shared.log("Translation", "prepareTranslation failed: \(error.localizedDescription)")
            statusMessage = "Translation unavailable: \(error.localizedDescription)"
        }

        var consecutiveErrors = 0
        while !Task.isCancelled {
            guard let page = nextPage(source) else {
                try? await Task.sleep(nanoseconds: 1_200_000_000)
                continue
            }
            let ok = await translate(page: page, source: source, session: session,
                                     sourceLang: sourceLang, targetLang: targetLang)
            consecutiveErrors = ok ? 0 : consecutiveErrors + 1
            if consecutiveErrors >= 3 {
                // e.g. language pack declined: back off instead of hammering
                try? await Task.sleep(nanoseconds: 8_000_000_000)
                consecutiveErrors = 0
            }
        }
        LogManager.shared.log("Translation", "engine stopped")
    }

    /// Current page first, then outward.
    private func nextPage(_ source: TranslationPageSource) -> Int? {
        let total = source.pageCount
        guard total > 0 else { return nil }
        let center = min(max(source.currentPage, 0), total - 1)
        for offset in 0..<total {
            for p in (offset == 0 ? [center] : [center + offset, center - offset]) {
                guard p >= 0, p < total, let img = source.originalImage(for: p) else { continue }
                let w = img.pixelWidth
                guard w >= minPageWidth, img.pixelHeight >= minPageWidth else { continue }
                if failed[p] == w { continue }
                if done[p] == w && source.hasTranslatedImage(for: p) { continue }
                if done[p] == w && groupCache[p]?.groups.isEmpty == true { continue }  // no text
                return p
            }
            if offset > 12 { break }  // don't run far ahead of the reader
        }
        return nil
    }

    private func translate(page: Int, source: TranslationPageSource, session: TranslationSession,
                           sourceLang: String, targetLang: String) async -> Bool {
        guard let original = source.originalImage(for: page) else { return true }
        let width = original.pixelWidth
        source.setTranslating(page, true)
        defer { source.setTranslating(page, false) }

        var groups: [TextGroup]
        if let cached = groupCache[page], cached.width == width {
            groups = cached.groups
        } else {
            #if canImport(UIKit)
            guard let cg = original.cgImage else { failed[page] = width; return true }
            let langs = TranslationLanguages.ocrLanguages(source: sourceLang)
            let src = sourceLang
            groups = await Task.detached(priority: .userInitiated) {
                PageOCR.group(PageOCR.recognize(cgImage: cg, languages: langs), source: src)
            }.value
            #else
            groups = []
            #endif
            guard !Task.isCancelled else { return true }
            if groups.isEmpty {
                LogManager.shared.log("Translation", "page \(page): no text")
                groupCache[page] = (width, [])
                done[page] = width
                return true
            }
            let requests = groups.enumerated().map {
                TranslationSession.Request(sourceText: $0.element.text, clientIdentifier: String($0.offset))
            }
            do {
                let responses = try await session.translations(from: requests)
                for r in responses {
                    guard let id = r.clientIdentifier, let i = Int(id), i < groups.count else { continue }
                    let t = r.targetText.trimmingCharacters(in: .whitespacesAndNewlines)
                    groups[i].translated = t.caseInsensitiveCompare(groups[i].text) == .orderedSame ? "" : t
                }
            } catch {
                LogManager.shared.log("Translation", "page \(page): translate error \(error.localizedDescription)")
                statusMessage = "Translation failed: \(error.localizedDescription)"
                failed[page] = width
                return false
            }
            groups = groups.filter { !$0.translated.isEmpty }
            groupCache[page] = (width, groups)
            LogManager.shared.log("Translation", "page \(page): \(groups.count) bubbles translated")
        }

        guard !groups.isEmpty else { done[page] = width; return true }
        #if canImport(UIKit)
        let toDraw = groups
        let rendered: UIImage? = await Task.detached(priority: .userInitiated) {
            PageTranslationRenderer.render(original: original, groups: toDraw)
        }.value
        guard !Task.isCancelled else { return true }
        if let rendered {
            source.deliver(rendered, for: page)
            statusMessage = nil
        }
        #endif
        done[page] = width
        return true
    }
}
#endif
