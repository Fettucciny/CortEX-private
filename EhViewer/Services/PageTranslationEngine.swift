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
    /// Plain Vision text recognition. Rects in image pixels, top-left origin.
    static func recognize(cgImage: CGImage, languages: [String]) -> [OCRLine] {
        let width = CGFloat(cgImage.width), height = CGFloat(cgImage.height)
        let request = VNRecognizeTextRequest()
        request.recognitionLevel = .accurate
        request.recognitionLanguages = languages
        request.usesLanguageCorrection = true
        request.minimumTextHeight = 0.006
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

    /// Vision reads vertical Japanese / Chinese columns poorly (it returns fragments or nothing,
    /// which is why many bubbles were skipped). Rotating the page 90° counter-clockwise turns each
    /// column into a normal left-to-right line, so a second pass on the rotated page finds them;
    /// the boxes are mapped back to the page.
    static func recognizeVertical(cgImage: CGImage, languages: [String]) -> [OCRLine] {
        let w = cgImage.width, h = cgImage.height
        guard let ctx = CGContext(data: nil, width: h, height: w, bitsPerComponent: 8, bytesPerRow: 0,
                                  space: CGColorSpaceCreateDeviceRGB(),
                                  bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue) else { return [] }
        // CG coords (bottom-left): (X, Y) -> (H - Y, X) = rotate +90° then shift right by H
        ctx.translateBy(x: CGFloat(h), y: 0)
        ctx.rotate(by: .pi / 2)
        ctx.draw(cgImage, in: CGRect(x: 0, y: 0, width: w, height: h))
        guard let rotated = ctx.makeImage() else { return [] }
        let W = CGFloat(w)
        return recognize(cgImage: rotated, languages: languages).compactMap { line in
            // rotated top-left rect (rx, ry, rw, rh) -> page rect (W - ry - rh, rx, rh, rw)
            let r = line.rect
            let mapped = CGRect(x: W - r.maxY, y: r.minX, width: r.height, height: r.width)
            // keep real columns only (horizontal page text comes out as garbage here)
            guard mapped.height > mapped.width * 1.2, line.text.count >= 2 else { return nil }
            return OCRLine(text: line.text, rect: mapped, confidence: line.confidence)
        }
    }

    /// Both passes merged: vertical columns from the rotated pass replace overlapping fragments
    /// from the normal pass.
    static func recognizeAll(cgImage: CGImage, languages: [String], source: String) -> [OCRLine] {
        let normal = recognize(cgImage: cgImage, languages: languages)
        guard source.hasPrefix("ja") || source.hasPrefix("zh") else { return normal }
        let vertical = recognizeVertical(cgImage: cgImage, languages: languages)
        guard !vertical.isEmpty else { return normal }
        func overlap(_ a: CGRect, _ b: CGRect) -> CGFloat {
            let i = a.intersection(b)
            guard !i.isNull, i.width > 0, i.height > 0 else { return 0 }
            return (i.width * i.height) / max(1, min(a.width * a.height, b.width * b.height))
        }
        let kept = normal.filter { n in !vertical.contains { overlap(n.rect, $0.rect) > 0.35 } }
        return kept + vertical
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
        guard g.confidence >= 0.2 else { return false }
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
    /// Erase only the original lines and write the translation in the same orientation and at about
    /// the original character size, with a white backing behind each written line only.
    /// `verticalCJK`: the target is Chinese / Japanese, so vertical source blocks are written as
    /// real vertical text (upright characters, columns top-to-bottom, right-to-left).
    static func render(original: UIImage, groups: [TextGroup], verticalCJK: Bool = false) -> UIImage? {
        guard let cg = original.cgImage else { return nil }
        let size = CGSize(width: cg.width, height: cg.height)
        let format = UIGraphicsImageRendererFormat()
        format.scale = 1
        format.opaque = true
        let renderer = UIGraphicsImageRenderer(size: size, format: format)
        return renderer.image { ctx in
            UIImage(cgImage: cg).draw(in: CGRect(origin: .zero, size: size))
            for g in groups where !g.translated.isEmpty {
                draw(g, ctx: ctx.cgContext, page: size, verticalCJK: verticalCJK)
            }
        }
    }

    private struct Layout {
        let storage: NSTextStorage
        let manager: NSLayoutManager
        let container: NSTextContainer
        let lineRects: [CGRect]
        let height: CGFloat
    }

    private static func layout(_ text: String, font: CGFloat, width: CGFloat) -> Layout {
        let para = NSMutableParagraphStyle()
        para.alignment = .center
        para.lineBreakMode = .byWordWrapping
        para.hyphenationFactor = 0.5
        para.lineHeightMultiple = 0.9
        let storage = NSTextStorage(string: text, attributes: [
            .font: UIFont.systemFont(ofSize: font, weight: .semibold),
            .foregroundColor: UIColor.black,
            .paragraphStyle: para,
        ])
        let manager = NSLayoutManager()
        let container = NSTextContainer(size: CGSize(width: max(1, width), height: .greatestFiniteMagnitude))
        container.lineFragmentPadding = 0
        manager.addTextContainer(container)
        storage.addLayoutManager(manager)
        manager.ensureLayout(for: container)
        var rects: [CGRect] = []
        manager.enumerateLineFragments(forGlyphRange: manager.glyphRange(for: container)) { _, used, _, _, _ in
            rects.append(used)
        }
        let height = manager.usedRect(for: container).height
        return Layout(storage: storage, manager: manager, container: container, lineRects: rects, height: height)
    }

    private static func draw(_ g: TextGroup, ctx: CGContext, page: CGSize, verticalCJK: Bool) {
        let pad = max(1.5, g.charSize * 0.18)

        // 1. erase the original lines only (rounded patches), not one big rectangle
        ctx.setFillColor(UIColor.white.cgColor)
        for r in g.lineRects {
            let patch = r.insetBy(dx: -pad, dy: -pad)
            ctx.addPath(UIBezierPath(roundedRect: patch, cornerRadius: min(patch.width, patch.height) * 0.3).cgPath)
        }
        ctx.fillPath()

        if verticalCJK && g.isVertical {
            drawVerticalColumns(g, area: g.rect.insetBy(dx: -pad, dy: -pad), ctx: ctx, page: page)
            return
        }

        // 2. layout area = the original text block. Letters stay upright in every case: vertical
        //    Japanese / Chinese keep their characters upright too, so tall blocks get English wrapped
        //    narrowly top-to-bottom (as scanlations do) instead of rotated text.
        var area = g.rect.insetBy(dx: -pad, dy: -pad)
        let minFont = max(9, page.width / 90)
        let start = max(minFont, min(g.charSize * 0.9, page.width / 18))

        /// Widest single word at a font size (a line can't be narrower than this without splitting it)
        func longestWord(_ f: CGFloat) -> CGFloat {
            let font = UIFont.systemFont(ofSize: f, weight: .semibold)
            return g.translated.split(whereSeparator: { $0 == " " || $0 == "\n" })
                .map { (String($0) as NSString).size(withAttributes: [.font: font]).width }
                .max() ?? 0
        }
        func fits(_ f: CGFloat) -> Bool {
            longestWord(f) <= area.width && layout(g.translated, font: f, width: area.width).height <= area.height
        }

        // 3. font: about the original character size, shrunk to fit, never below a readable floor
        var font = start
        if !fits(font) {
            var lo = minFont, hi = start
            while hi - lo > 0.5 {
                let mid = (lo + hi) / 2
                if fits(mid) { lo = mid } else { hi = mid }
            }
            font = lo
        }
        // a word still wider than the block at the floor: widen the block around its centre
        let need = longestWord(font) * 1.04
        if need > area.width {
            let w = min(need, page.width * 0.5)
            area = CGRect(x: area.midX - w / 2, y: area.minY, width: w, height: area.height)
            area.origin.x = min(max(0, area.origin.x), page.width - area.width)
        }
        let lay = layout(g.translated, font: font, width: area.width)
        // still too much text at the floor: let it run past the block downward, capped
        let stack = min(lay.height, max(area.height, area.width * 2.2))
        let overflow = lay.height > area.height

        // 4. text space -> page (upright; centred vertically unless it overflows)
        ctx.saveGState()
        var y = overflow ? area.minY : area.minY + (area.height - stack) / 2
        y = min(max(0, y), page.height - stack)
        ctx.translateBy(x: area.minX, y: y)

        // 5. white backing behind each written line, then the text
        let back = font * 0.15
        ctx.setFillColor(UIColor.white.withAlphaComponent(0.96).cgColor)
        for r in lay.lineRects where r.width > 0 {
            let b = r.insetBy(dx: -back, dy: -back * 0.4)
            ctx.addPath(UIBezierPath(roundedRect: b, cornerRadius: b.height * 0.25).cgPath)
        }
        ctx.fillPath()
        UIGraphicsPushContext(ctx)
        lay.manager.drawGlyphs(forGlyphRange: lay.manager.glyphRange(for: lay.container), at: .zero)
        UIGraphicsPopContext()
        ctx.restoreGState()
    }
    /// Vertical presentation forms for punctuation in vertical CJK text
    private static let verticalForms: [Character: Character] = [
        "，": "︐", "、": "︑", "。": "︒", "：": "︓", "；": "︔", "！": "︕", "？": "︖",
        "「": "﹁", "」": "﹂", "『": "﹃", "』": "﹄", "（": "︵", "）": "︶", "(": "︵", ")": "︶",
        "【": "︻", "】": "︼", "《": "︽", "》": "︾", "〈": "︿", "〉": "﹀",
        "…": "︙", "⋯": "︙", "—": "︱", "–": "︲", "ー": "丨", "~": "≀", "～": "≀",
    ]

    /// Chinese / Japanese translation written vertically like the original: upright characters,
    /// columns top-to-bottom, first column on the right, at about the original character size.
    private static func drawVerticalColumns(_ g: TextGroup, area: CGRect, ctx: CGContext, page: CGSize) {
        let chars = Array(g.translated).filter { !$0.isWhitespace && !$0.isNewline }
        guard !chars.isEmpty else { return }
        let minFont = max(9, page.width / 90)
        var font = max(minFont, min(g.charSize * 0.95, page.width / 18))

        func columns(_ f: CGFloat) -> (perColumn: Int, count: Int) {
            let per = max(1, Int(area.height / (f * 1.08)))
            return (per, Int((Double(chars.count) / Double(per)).rounded(.up)))
        }
        // shrink until the columns fit the block's width
        while font > minFont, CGFloat(columns(font).count) * font * 1.15 > area.width {
            font = max(minFont, font - 0.5)
        }
        let (per, count) = columns(font)
        let colW = font * 1.15, step = font * 1.08
        let totalW = CGFloat(count) * colW
        var right = totalW <= area.width ? area.maxX - (area.width - totalW) / 2 : area.maxX
        right = min(page.width, max(totalW, right))

        func columnTop(_ c: Int) -> CGFloat {
            // a single short column is centred in the block; several start at the top like the original
            let n = min(per, chars.count - c * per)
            return count == 1 ? area.minY + max(0, (area.height - CGFloat(n) * step) / 2) : area.minY
        }

        // white backing per column
        ctx.setFillColor(UIColor.white.withAlphaComponent(0.96).cgColor)
        for c in 0..<count {
            let n = min(per, chars.count - c * per)
            let r = CGRect(x: right - CGFloat(c + 1) * colW, y: columnTop(c), width: colW, height: CGFloat(n) * step)
                .insetBy(dx: -font * 0.08, dy: -font * 0.12)
            ctx.addPath(UIBezierPath(roundedRect: r, cornerRadius: colW * 0.25).cgPath)
        }
        ctx.fillPath()

        let attrs: [NSAttributedString.Key: Any] = [
            .font: UIFont.systemFont(ofSize: font, weight: .semibold),  // falls back to PingFang / Hiragino for CJK
            .foregroundColor: UIColor.black,
        ]
        UIGraphicsPushContext(ctx)
        for (i, ch) in chars.enumerated() {
            let c = i / per, r = i % per
            let glyph = String(verticalForms[ch] ?? ch) as NSString
            let size = glyph.size(withAttributes: attrs)
            let cell = CGRect(x: right - CGFloat(c + 1) * colW, y: columnTop(c) + CGFloat(r) * step, width: colW, height: step)
            glyph.draw(at: CGPoint(x: cell.midX - size.width / 2, y: cell.midY - size.height / 2), withAttributes: attrs)
        }
        UIGraphicsPopContext()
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
                PageOCR.group(PageOCR.recognizeAll(cgImage: cg, languages: langs, source: src), source: src)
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
        let verticalTarget = TranslationLanguages.joinsWithoutSpaces(targetLang)
        let rendered: UIImage? = await Task.detached(priority: .userInitiated) {
            PageTranslationRenderer.render(original: original, groups: toDraw, verticalCJK: verticalTarget)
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
