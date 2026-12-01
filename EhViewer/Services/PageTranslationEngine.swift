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

    static func overlapRatio(_ a: CGRect, _ b: CGRect) -> CGFloat {
        let i = a.intersection(b)
        guard !i.isNull, i.width > 0, i.height > 0 else { return 0 }
        return (i.width * i.height) / max(1, min(a.width * a.height, b.width * b.height))
    }

    /// The page rotated 90° counter-clockwise: vertical columns become horizontal lines.
    private static func rotatedCCW(_ cg: CGImage) -> CGImage? {
        let w = cg.width, h = cg.height
        guard let ctx = CGContext(data: nil, width: h, height: w, bitsPerComponent: 8, bytesPerRow: 0,
                                  space: CGColorSpaceCreateDeviceRGB(),
                                  bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue) else { return nil }
        // CG coords (bottom-left): (X, Y) -> (H - Y, X) = rotate +90° then shift right by H
        ctx.translateBy(x: CGFloat(h), y: 0)
        ctx.rotate(by: .pi / 2)
        ctx.draw(cg, in: CGRect(x: 0, y: 0, width: w, height: h))
        return ctx.makeImage()
    }

    /// Where the vertical columns are. In the rotated page Vision still finds each column as a line,
    /// but its characters lie on their side and are read as junk, so only the boxes are used here.
    static func detectColumns(cgImage: CGImage, languages: [String]) -> [CGRect] {
        guard let rotated = rotatedCCW(cgImage) else { return [] }
        let W = CGFloat(cgImage.width)
        let rw = CGFloat(rotated.width), rh = CGFloat(rotated.height)
        let page = CGRect(x: 0, y: 0, width: cgImage.width, height: cgImage.height)
        /// normalized bottom-left box in the rotated image -> top-left page rect
        func toPage(_ b: CGRect) -> CGRect {
            let r = CGRect(x: b.minX * rw, y: (1 - b.maxY) * rh, width: b.width * rw, height: b.height * rh)
            return CGRect(x: W - r.maxY, y: r.minX, width: r.height, height: r.width)
        }
        let recognize = VNRecognizeTextRequest()
        recognize.recognitionLevel = .accurate
        recognize.recognitionLanguages = languages
        recognize.usesLanguageCorrection = false
        recognize.minimumTextHeight = 0.006
        let detect = VNDetectTextRectanglesRequest()
        let handler = VNImageRequestHandler(cgImage: rotated, options: [:])
        try? handler.perform([recognize, detect])
        var boxes = (recognize.results ?? []).map { toPage($0.boundingBox) }
        for obs in detect.results ?? [] {
            let r = toPage(obs.boundingBox)
            if !boxes.contains(where: { overlapRatio($0, r) > 0.2 }) { boxes.append(r) }
        }
        return boxes
            .filter { $0.height > $0.width * 1.2 && $0.width >= 8 }
            .map { $0.insetBy(dx: -$0.width * 0.08, dy: -$0.width * 0.08).intersection(page) }
            .filter { !$0.isNull && $0.width >= 8 }
    }

    /// One character of a vertical column, as a page rect
    nonisolated struct Cell {
        let rect: CGRect
        /// a vertical-text bar (ー) or vertical dots (…): turned a quarter so it reads like horizontal text
        let rotate: Bool
    }

    /// A column cut into character cells, top to bottom, from the gaps between glyphs, plus the
    /// character size measured from the ink (Vision's boxes run larger than the glyphs).
    private static func cells(of col: CGRect, in cg: CGImage) -> (cells: [Cell], size: CGFloat) {
        let r = col.integral.intersection(CGRect(x: 0, y: 0, width: cg.width, height: cg.height))
        guard r.width >= 6, r.height >= 6, let crop = cg.cropping(to: r) else { return ([], 0) }
        let w = Int(r.width), h = Int(r.height)
        var px = [UInt8](repeating: 255, count: w * h)
        let ok = px.withUnsafeMutableBytes { raw -> Bool in
            guard let ctx = CGContext(data: raw.baseAddress, width: w, height: h, bitsPerComponent: 8, bytesPerRow: w,
                                      space: CGColorSpaceCreateDeviceGray(),
                                      bitmapInfo: CGImageAlphaInfo.none.rawValue) else { return false }
            ctx.draw(crop, in: CGRect(x: 0, y: 0, width: w, height: h))
            return true
        }
        guard ok else { return ([], 0) }
        // Ink = clearly darker than the column's paper. Relative, so coloured (pink, orange) text counts too.
        var hist = [Int](repeating: 0, count: 256)
        for v in px { hist[Int(v)] += 1 }
        func percentile(_ q: Double) -> Int {
            let target = Int(Double(px.count) * q)
            var acc = 0
            for v in 0..<256 { acc += hist[v]; if acc > target { return v } }
            return 255
        }
        let paper = percentile(0.85), darkest = percentile(0.02)
        guard paper - darkest >= 40 else { return ([], 0) }
        let inkBelow = UInt8(darkest + (paper - darkest) / 2)

        var rowInk = [Int](repeating: 0, count: h), colInk = [Int](repeating: 0, count: w)
        for y in 0..<h {
            let row = y * w
            for x in 0..<w where px[row + x] < inkBelow { rowInk[y] += 1; colInk[x] += 1 }
        }
        // character size = how wide the ink is across the column
        let minCol = max(1, h / 100)
        guard let xl = colInk.firstIndex(where: { $0 >= minCol }),
              let xr = colInk.lastIndex(where: { $0 >= minCol }) else { return ([], 0) }
        let size = max(4, CGFloat(xr - xl + 1))

        // runs of inked rows
        let minInk = max(1, (xr - xl + 1) / 30)
        var runs: [(Int, Int)] = []
        var start = -1
        for y in 0..<h {
            if rowInk[y] >= minInk {
                if start < 0 { start = y }
            } else if start >= 0 {
                runs.append((start, y)); start = -1
            }
        }
        if start >= 0 { runs.append((start, h)) }
        guard !runs.isEmpty else { return ([], size) }

        // pieces of one character (二, う, 三, …): a small piece joins its neighbour while the two
        // together are no taller than one character
        var groups: [(start: Int, end: Int, pieces: [Int])] = []
        for run in runs {
            let height = run.1 - run.0
            if let last = groups.last,
               CGFloat(run.1 - last.start) <= size,
               CGFloat(last.end - last.start) < size * 0.6 || CGFloat(height) < size * 0.6 {
                groups[groups.count - 1].end = run.1
                groups[groups.count - 1].pieces.append(height)
            } else {
                groups.append((run.0, run.1, [height]))
            }
        }

        var out: [Cell] = []
        for g in groups {
            let len = CGFloat(g.end - g.start)
            if len > size * 1.3 {
                // touching characters: split evenly
                let k = max(2, Int((len / size).rounded()))
                for j in 0..<k {
                    let y0 = CGFloat(g.start) + len * CGFloat(j) / CGFloat(k)
                    let y1 = CGFloat(g.start) + len * CGFloat(j + 1) / CGFloat(k)
                    out.append(Cell(rect: CGRect(x: r.minX, y: r.minY + y0, width: r.width, height: y1 - y0), rotate: false))
                }
                continue
            }
            // how wide the ink of this character is
            var minX = w, maxX = -1
            for y in g.start..<g.end {
                let row = y * w
                for x in 0..<w where px[row + x] < inkBelow {
                    if x < minX { minX = x }
                    if x > maxX { maxX = x }
                }
            }
            let inkW = CGFloat(max(0, maxX - minX + 1))
            var rotate = false
            if inkW < size * 0.4 {
                let bar = g.pieces.count == 1 && len >= size * 0.45
                let dots = g.pieces.count >= 2 && g.pieces.allSatisfy { CGFloat($0) <= size * 0.25 }
                rotate = bar || dots
            }
            out.append(Cell(rect: CGRect(x: r.minX, y: r.minY + CGFloat(g.start), width: r.width, height: len),
                            rotate: rotate))
        }
        return (out, size)
    }

    /// Vision sometimes draws one box around two or three neighbouring columns, or a box that takes in
    /// a sliver of the next column. The box is cut at the blank gaps of its ink; slivers are dropped.
    private static func splitColumn(_ col: CGRect, in cg: CGImage, typicalWidth: CGFloat) -> [CGRect] {
        let r = col.integral.intersection(CGRect(x: 0, y: 0, width: cg.width, height: cg.height))
        guard r.width >= 12, r.height >= 12, let crop = cg.cropping(to: r) else { return [col] }
        let w = Int(r.width), h = Int(r.height)
        var px = [UInt8](repeating: 255, count: w * h)
        let ok = px.withUnsafeMutableBytes { raw -> Bool in
            guard let ctx = CGContext(data: raw.baseAddress, width: w, height: h, bitsPerComponent: 8, bytesPerRow: w,
                                      space: CGColorSpaceCreateDeviceGray(),
                                      bitmapInfo: CGImageAlphaInfo.none.rawValue) else { return false }
            ctx.draw(crop, in: CGRect(x: 0, y: 0, width: w, height: h))
            return true
        }
        guard ok else { return [col] }
        var hist = [Int](repeating: 0, count: 256)
        for v in px { hist[Int(v)] += 1 }
        func percentile(_ q: Double) -> Int {
            let target = Int(Double(px.count) * q)
            var acc = 0
            for v in 0..<256 { acc += hist[v]; if acc > target { return v } }
            return 255
        }
        let paper = percentile(0.85), darkest = percentile(0.02)
        guard paper - darkest >= 40 else { return [col] }
        let inkBelow = UInt8(darkest + (paper - darkest) / 2)
        var colInk = [Int](repeating: 0, count: w)
        for y in 0..<h {
            let row = y * w
            for x in 0..<w where px[row + x] < inkBelow { colInk[x] += 1 }
        }
        let minInk = max(1, h / 100)
        var spans: [(Int, Int)] = []
        var start = -1
        for x in 0..<w {
            if colInk[x] >= minInk {
                if start < 0 { start = x }
            } else if start >= 0 {
                spans.append((start, x)); start = -1
            }
        }
        if start >= 0 { spans.append((start, w)) }
        guard let widest0 = spans.map({ $0.1 - $0.0 }).max(), widest0 >= 3 else { return [col] }
        // gaps narrower than a stroke belong to one column
        let gapMin = max(2, Int(Double(widest0) * 0.12))
        var merged: [(Int, Int)] = []
        for s in spans {
            if let last = merged.last, s.0 - last.1 < gapMin { merged[merged.count - 1].1 = s.1 } else { merged.append(s) }
        }
        let widest = merged.map { $0.1 - $0.0 }.max() ?? widest0
        // furigana (about half as wide) stays as its own column; slivers and specks go
        let parts = merged.filter { Double($0.1 - $0.0) >= Double(widest) * 0.3 }
        guard let first = parts.first, let last = parts.last else { return [col] }
        if last.1 - first.0 >= w - 2 && (parts.count == 1 || col.width < typicalWidth * 1.6) { return [col] }
        // about one column wide: gaps are inside the glyphs (い, ハ), only the slivers at the sides go
        if parts.count == 1 || col.width < typicalWidth * 1.6 {
            let pad = CGFloat(widest) * 0.08
            let x0 = max(0, CGFloat(first.0) - pad), x1 = min(CGFloat(w), CGFloat(last.1) + pad)
            return [CGRect(x: r.minX + x0, y: r.minY, width: x1 - x0, height: r.height)]
        }
        var out: [CGRect] = []
        for (n, p) in parts.enumerated() {
            let pw = CGFloat(p.1 - p.0)
            let leftRoom = n > 0 ? CGFloat(p.0 - parts[n - 1].1) / 2 : CGFloat(p.0)
            let rightRoom = n + 1 < parts.count ? CGFloat(parts[n + 1].0 - p.1) / 2 : CGFloat(w - p.1)
            let x0 = CGFloat(p.0) - min(pw * 0.08, leftRoom), x1 = CGFloat(p.1) + min(pw * 0.08, rightRoom)
            out.append(CGRect(x: r.minX + x0, y: r.minY, width: x1 - x0, height: r.height))
        }
        return out
    }

    /// Reads vertical columns with their characters upright: each column's cells are laid side by side
    /// as one horizontal line on a blank canvas, and a batch of lines is read in one Vision pass.
    static func readColumns(_ boxes: [CGRect], cgImage: CGImage, languages: [String]) -> [OCRLine] {
        // most boxes hold one column: their median width is about one column
        let widths = boxes.map(\.width).sorted()
        let typical = widths.isEmpty ? 0 : widths[widths.count / 2]
        let cols = boxes.flatMap { splitColumn($0, in: cgImage, typicalWidth: typical) }
        var out: [OCRLine] = []
        var i = 0
        while i < cols.count {
            let batch = Array(cols[i..<min(cols.count, i + 12)])
            out += readColumnBatch(batch, cgImage: cgImage, languages: languages)
            i += 12
        }
        return out
    }

    private static func readColumnBatch(_ cols: [CGRect], cgImage cg: CGImage, languages: [String]) -> [OCRLine] {
        let S: CGFloat = 48           // character size on the canvas
        let rowH = S * 2.2            // one line per column, a blank line between
        let cut = cols.map { cells(of: $0, in: cg) }
        let scales = cut.map { $0.size > 0 ? S / $0.size : 1 }
        func drawnWidth(_ c: Cell, _ k: CGFloat) -> CGFloat { (c.rotate ? c.rect.height : c.rect.width) * k }
        var maxW: CGFloat = S * 4
        for (n, col) in cut.enumerated() {
            maxW = max(maxW, col.cells.reduce(0) { $0 + drawnWidth($1, scales[n]) })
        }
        let cw = Int(maxW + S), ch = Int(rowH * CGFloat(cols.count) + S)
        guard let ctx = CGContext(data: nil, width: cw, height: ch, bitsPerComponent: 8, bytesPerRow: 0,
                                  space: CGColorSpaceCreateDeviceGray(),
                                  bitmapInfo: CGImageAlphaInfo.none.rawValue) else { return [] }
        ctx.setFillColor(gray: 1, alpha: 1)
        ctx.fill(CGRect(x: 0, y: 0, width: cw, height: ch))
        ctx.interpolationQuality = .high
        for (row, col) in cut.enumerated() {
            let k = scales[row]
            var x = S / 2
            let centerY = CGFloat(ch) - (S / 2 + CGFloat(row) * rowH + rowH / 2)   // CG (bottom-left) coordinates
            for c in col.cells {
                guard let img = cg.cropping(to: c.rect.integral) else { continue }
                let w = c.rect.width * k, h = c.rect.height * k
                let advance = drawnWidth(c, k)
                ctx.saveGState()
                ctx.translateBy(x: x + advance / 2, y: centerY)
                if c.rotate { ctx.rotate(by: -.pi / 2) }
                ctx.draw(img, in: CGRect(x: -w / 2, y: -h / 2, width: w, height: h))
                ctx.restoreGState()
                x += advance
            }
        }
        guard let canvas = ctx.makeImage() else { return [] }

        let request = VNRecognizeTextRequest()
        request.recognitionLevel = .accurate
        // the source language only: a Latin fallback turns stray marks into "1", "l", "TIA"…
        request.recognitionLanguages = Array(languages.prefix(1))
        request.usesLanguageCorrection = true
        request.minimumTextHeight = Float(S * 0.4 / CGFloat(ch))
        let handler = VNImageRequestHandler(cgImage: canvas, options: [:])
        do { try handler.perform([request]) } catch { return [] }

        var parts: [Int: [(x: CGFloat, text: String, conf: Float)]] = [:]
        for obs in request.results ?? [] {
            guard let c = obs.topCandidates(1).first else { continue }
            let midY = (1 - obs.boundingBox.midY) * CGFloat(ch)
            let row = Int((midY - S / 2) / rowH)
            guard row >= 0, row < cols.count else { continue }
            parts[row, default: []].append((obs.boundingBox.minX, c.string, c.confidence))
        }
        var out: [OCRLine] = []
        for (row, list) in parts {
            let sorted = list.sorted { $0.x < $1.x }
            let text = sorted.map(\.text).joined()
                .replacingOccurrences(of: " ", with: "")
                .trimmingCharacters(in: .whitespacesAndNewlines)
            guard !text.isEmpty else { continue }
            let conf = sorted.map(\.conf).reduce(0, +) / Float(sorted.count)
            out.append(OCRLine(text: text, rect: cols[row], confidence: conf))
        }
        return out
    }

    /// Text columns inside `region`, found from the ink itself (gaps between columns), as padded
    /// page rects like `detectColumns` returns.
    private static func inkColumns(in shape: PageTranslationRenderer.TextShape, cg: CGImage,
                                   charSize: CGFloat) -> [CGRect] {
        guard let region = shape.bubble else { return [] }
        let r = region.integral.intersection(CGRect(x: 0, y: 0, width: cg.width, height: cg.height))
        guard r.width >= 8, r.height >= 8, charSize >= 4, let crop = cg.cropping(to: r) else { return [] }
        let w = Int(r.width), h = Int(r.height)
        var px = [UInt8](repeating: 255, count: w * h)
        let ok = px.withUnsafeMutableBytes { raw -> Bool in
            guard let ctx = CGContext(data: raw.baseAddress, width: w, height: h, bitsPerComponent: 8, bytesPerRow: w,
                                      space: CGColorSpaceCreateDeviceGray(),
                                      bitmapInfo: CGImageAlphaInfo.none.rawValue) else { return false }
            ctx.draw(crop, in: CGRect(x: 0, y: 0, width: w, height: h))
            return true
        }
        guard ok else { return [] }
        // only the bubble's inside counts: the outline and the art around it become blank paper
        let edge = shape.s * 1.5
        for y in 0..<h {
            let row = y * w
            guard let ext = shape.insideExtent(atY: r.minY + CGFloat(y) + 0.5) else {
                for x in 0..<w { px[row + x] = 255 }
                continue
            }
            let lx = Int(ext.0 + edge - r.minX), rx = Int(ext.1 - edge - r.minX)
            for x in 0..<w where x < lx || x >= rx { px[row + x] = 255 }
        }
        var hist = [Int](repeating: 0, count: 256)
        for v in px { hist[Int(v)] += 1 }
        func percentile(_ q: Double) -> Int {
            let target = Int(Double(px.count) * q)
            var acc = 0
            for v in 0..<256 { acc += hist[v]; if acc > target { return v } }
            return 255
        }
        let paper = percentile(0.7), darkest = percentile(0.01)
        guard paper - darkest >= 40 else { return [] }
        let inkBelow = UInt8(darkest + (paper - darkest) / 2)

        var colInk = [Int](repeating: 0, count: w)
        for y in 0..<h {
            let row = y * w
            for x in 0..<w where px[row + x] < inkBelow { colInk[x] += 1 }
        }
        let minInk = max(2, h / 200)
        var spans: [(Int, Int)] = []
        var start = -1
        for x in 0..<w {
            if colInk[x] >= minInk {
                if start < 0 { start = x }
            } else if start >= 0 {
                spans.append((start, x)); start = -1
            }
        }
        if start >= 0 { spans.append((start, w)) }
        // The group's character size can be far off (a box around several columns read as one), so it's
        // measured again from the ink: the wider columns' width.
        func upperWidth(_ list: [(Int, Int)]) -> CGFloat? {
            let widths = list.map { $0.1 - $0.0 }.filter { $0 >= 3 }.sorted()
            return widths.count >= 2 ? CGFloat(widths[widths.count * 3 / 4]) : nil
        }
        // hairline gaps inside a column; then two narrow pieces of one column (川, 小…)
        let tiny = max(1, Int(min(charSize, upperWidth(spans) ?? charSize) * 0.08))
        var merged: [(Int, Int)] = []
        for s in spans {
            if let last = merged.last, s.0 - last.1 <= tiny { merged[merged.count - 1].1 = s.1 } else { merged.append(s) }
        }
        let cs = upperWidth(merged) ?? charSize
        var joined: [(Int, Int)] = []
        for s in merged {
            if let last = joined.last,
               CGFloat(last.1 - last.0) < cs * 0.62, CGFloat(s.1 - s.0) < cs * 0.62,
               CGFloat(s.1 - last.0) <= cs * 1.3 {
                joined[joined.count - 1].1 = s.1
            } else {
                joined.append(s)
            }
        }

        var out: [CGRect] = []
        for s in joined {
            let width = CGFloat(s.1 - s.0)
            guard width >= cs * 0.3 else { continue }
            // two touching columns: split evenly
            let k = width > cs * 1.8 ? max(2, Int((width / cs).rounded())) : 1
            for j in 0..<k {
                let x0 = s.0 + Int(width * CGFloat(j) / CGFloat(k)), x1 = s.0 + Int(width * CGFloat(j + 1) / CGFloat(k))
                var top = -1, bottom = -1
                for y in 0..<h {
                    let row = y * w
                    var any = false
                    for x in x0..<x1 where px[row + x] < inkBelow { any = true; break }
                    if any { if top < 0 { top = y }; bottom = y }
                }
                guard top >= 0, CGFloat(bottom - top) >= cs * 0.6 else { continue }
                let rect = CGRect(x: r.minX + CGFloat(x0) - 1, y: r.minY + CGFloat(top) - 1,
                                  width: CGFloat(x1 - x0) + 2, height: CGFloat(bottom - top) + 3)
                out.append(rect.insetBy(dx: -rect.width * 0.08, dy: -rect.width * 0.08))
            }
        }
        return out
    }

    /// Vision often finds only some columns of a vertical bubble. Inside each bubble found around a
    /// vertical group, the columns are found again from the ink and all of them are read; they replace
    /// the bubble's original lines when they read at least as much text.
    static func completeColumns(_ lines: [OCRLine], groups: [TextGroup], cgImage cg: CGImage,
                                languages: [String]) -> [OCRLine] {
        guard groups.contains(where: \.isVertical), let pixels = PageTranslationRenderer.PagePixels(cg) else { return lines }
        let page = CGSize(width: cg.width, height: cg.height)
        var bubbles: [CGRect] = []
        var columns: [CGRect] = []
        var noBubble = 0, noColumns = 0
        for g in groups where g.isVertical {
            let shape = PageTranslationRenderer.textShape(for: g, pixels: pixels, page: page)
            guard let bubble = shape.bubble else { noBubble += 1; continue }
            guard !bubbles.contains(where: { overlapRatio($0, bubble) > 0.8 }) else { continue }
            let cols = inkColumns(in: shape, cg: cg, charSize: g.charSize)
            guard !cols.isEmpty else { noColumns += 1; continue }
            bubbles.append(bubble)
            columns += cols
        }
        guard !columns.isEmpty else {
            LogManager.shared.log("Translation", "columns re-found: none (\(noBubble) vertical groups not in a closed bubble, \(noColumns) without ink columns)")
            return lines
        }
        let read = readColumns(columns, cgImage: cg, languages: languages).filter { $0.confidence >= 0.2 }

        func inside(_ l: OCRLine, _ b: CGRect) -> Bool { b.contains(CGPoint(x: l.rect.midX, y: l.rect.midY)) }
        var out = lines
        var replaced = 0
        for b in bubbles {
            let fresh = read.filter { inside($0, b) }
            let old = out.filter { inside($0, b) }
            let freshCount = fresh.reduce(0) { $0 + $1.text.count }
            let oldCount = old.reduce(0) { $0 + $1.text.count }
            guard freshCount > 0, Double(freshCount) >= Double(oldCount) * 0.8 else { continue }
            out = out.filter { !inside($0, b) } + fresh
            replaced += 1
        }
        LogManager.shared.log("Translation", "columns re-found in \(bubbles.count) bubbles: \(columns.count) columns, \(read.count) read, \(replaced) bubbles replaced; \(noBubble) vertical groups not in a closed bubble, \(noColumns) without ink columns")
        return out
    }

    /// Both passes merged: vertical columns, read upright, replace overlapping fragments from the
    /// normal pass.
    static func recognizeAll(cgImage: CGImage, languages: [String], source: String) -> [OCRLine] {
        let normal = recognize(cgImage: cgImage, languages: languages)
        guard source.hasPrefix("ja") || source.hasPrefix("zh") else { return normal }
        let cols = detectColumns(cgImage: cgImage, languages: languages)
        let vertical = readColumns(cols, cgImage: cgImage, languages: languages).filter { $0.confidence >= 0.2 }
        let kept = normal.filter { n in !vertical.contains { overlapRatio(n.rect, $0.rect) > 0.35 } }
        LogManager.shared.log("Translation", "OCR: \(normal.count) lines, \(cols.count) columns found, \(vertical.count) read, \(kept.count + vertical.count) total")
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
        for (_, all) in buckets {
            let verticalCount = all.filter(\.isVertical).count
            let vertical = verticalCount * 2 >= all.count && verticalCount > 0
            // furigana beside vertical text: much thinner columns, not part of the sentence (still erased)
            let biggest = all.map(\.charSize).max() ?? 0
            let members = vertical && all.count > 1 ? all.filter { $0.charSize >= biggest * 0.62 } : all
            let ordered: [OCRLine] = vertical
                // vertical Japanese: columns right → left
                ? members.sorted { $0.rect.midX > $1.rect.midX }
                : members.sorted {
                    abs($0.rect.midY - $1.rect.midY) < min($0.charSize, $1.charSize) * 0.5
                        ? $0.rect.minX < $1.rect.minX
                        : $0.rect.midY < $1.rect.midY
                }
            var text = ordered.map(\.text).joined(separator: noSpaces ? "" : " ")
            if vertical && (source.hasPrefix("ja") || source.hasPrefix("zh")) { text = cleanVertical(text, japanese: source.hasPrefix("ja")) }
            let rect = members.dropFirst().reduce(members[0].rect) { $0.union($1.rect) }
            let charSize = members.map(\.charSize).sorted()[members.count / 2]
            let conf = members.map(\.confidence).reduce(0, +) / Float(members.count)
            groups.append(TextGroup(text: text, rect: rect, lineRects: all.map(\.rect),
                                    isVertical: vertical, charSize: charSize, confidence: conf))
        }
        return groups.filter { shouldTranslate($0, source: source) }
    }

    /// Vertical Japanese / Chinese read column by column: Latin letters and digits there are misread
    /// marks (dots, bars, stray strokes), ASCII punctuation becomes its full-width form, and runs of
    /// dots read from a vertical "…" become "…" again.
    static func cleanVertical(_ text: String, japanese: Bool) -> String {
        var text = text
        // Japanese uses 、 not ，/； — those are furigana or stroke ends read as marks ("長；夜，月");
        // ¥ < > • are misread strokes
        let junk: Set<Character> = japanese ? ["，", ",", "；", ";", "¥", "＜", "＞", "<", ">", "•"] : ["¥", "<", ">", "•"]
        text.removeAll { junk.contains($0) }
        // a bracket without its partner is a misread stroke
        for (open, close) in [("「", "」"), ("『", "』"), ("【", "】"), ("［", "］"), ("（", "）")] as [(Character, Character)] {
            let o = text.filter { $0 == open }.count, c = text.filter { $0 == close }.count
            if o == 0 || c == 0 { text.removeAll { $0 == open || $0 == close } }
        }
        let dotLike: Set<Character> = [".", "·", ":", "：", "・", "‥", "…", "⋯", "︙", "｡", "。"]
        func isKana(_ c: Character) -> Bool {
            c.unicodeScalars.first.map { (0x3040...0x30FF).contains($0.value) } ?? false
        }
        var kept: [Character] = []
        for ch in text {
            if ch.isASCII && (ch.isLetter || ch.isNumber) { continue }
            switch ch {
            case "!": kept.append("！")
            case "?": kept.append("？")
            case ",": kept.append("、")
            case "-", "|", "_", "－":
                // a vertical "ー" after kana, otherwise a stray stroke
                if kept.last.map(isKana) == true { kept.append("ー") }
            case "/", "\\", "'", "\"", "`", "^", "*": continue
            default: kept.append(ch)
            }
        }
        // collapse dot runs (a lone "・" or "。" stays as it is)
        var out = ""
        var i = 0
        while i < kept.count {
            guard dotLike.contains(kept[i]) else { out.append(kept[i]); i += 1; continue }
            var j = i
            var units = 0
            while j < kept.count, dotLike.contains(kept[j]) {
                units += kept[j] == "…" || kept[j] == "⋯" || kept[j] == "︙" ? 2 : 1
                j += 1
            }
            if j - i == 1, kept[i] == "・" || kept[i] == "。" || kept[i] == "…" {
                out.append(kept[i])
            } else if j - i == 1, kept[i] == "." || kept[i] == "｡" {
                out.append("。")
            } else {
                out += units >= 3 ? "……" : "…"
            }
            i = j
        }
        return out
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
    /// Finds the speech bubble around each text block and writes the translation inside it, wrapped to
    /// the bubble's own shape at about the original character size. Only the original lines are erased,
    /// in the bubble's / background's own colour, and a backing sits exactly behind the written text.
    /// `verticalCJK`: the target is Chinese / Japanese, so vertical source blocks are written as
    /// real vertical text (upright characters, columns top-to-bottom, right-to-left).
    static func render(original: UIImage, groups: [TextGroup], verticalCJK: Bool = false) -> UIImage? {
        guard let cg = original.cgImage else { return nil }
        let size = CGSize(width: cg.width, height: cg.height)
        let pixels = PagePixels(cg)   // the untouched page, for bubble detection
        let format = UIGraphicsImageRendererFormat()
        format.scale = 1
        format.opaque = true
        let renderer = UIGraphicsImageRenderer(size: size, format: format)
        return renderer.image { ctx in
            UIImage(cgImage: cg).draw(in: CGRect(origin: .zero, size: size))
            // typical dialogue size on this page: much bigger text outside bubbles is sound effects
            let sizes = groups.map(\.charSize).sorted()
            let typical = sizes.isEmpty ? 0 : sizes[sizes.count / 2]
            let drawn = groups.filter { !$0.translated.isEmpty }
            var shapes = drawn.map { textShape(for: $0, pixels: pixels, page: size) }
            // several texts in one bubble: each writes beside its own lines, not across the whole bubble
            let bubbles = shapes.map(\.bubble)
            for i in drawn.indices {
                guard let b = bubbles[i] else { continue }
                let others = drawn.indices.filter { j in
                    j != i && bubbles[j].map { PageOCR.overlapRatio($0, b) > 0.8 } == true
                }
                if !others.isEmpty {
                    shapes[i] = ownArea(drawn[i], shape: shapes[i], avoiding: others.map { drawn[$0].rect })
                }
            }
            for (g, shape) in zip(drawn, shapes) {
                draw(g, shape: shape, ctx: ctx.cgContext, page: size, original: cg, pixels: pixels,
                     typicalSize: typical, cjkTarget: verticalCJK)
            }
        }
    }

    // MARK: Page pixels

    /// Downscaled RGBA copy of the page (bubble detection, background colours).
    nonisolated struct PagePixels {
        let w: Int, h: Int
        /// page pixels per buffer pixel
        let scale: CGFloat
        let px: [UInt8]

        init?(_ cg: CGImage) {
            let s = max(1, CGFloat(max(cg.width, cg.height)) / 1200)
            let w = max(1, Int((CGFloat(cg.width) / s).rounded(.up)))
            let h = max(1, Int((CGFloat(cg.height) / s).rounded(.up)))
            var buf = [UInt8](repeating: 255, count: w * h * 4)
            let ok = buf.withUnsafeMutableBytes { raw -> Bool in
                guard let ctx = CGContext(data: raw.baseAddress, width: w, height: h, bitsPerComponent: 8,
                                          bytesPerRow: w * 4, space: CGColorSpaceCreateDeviceRGB(),
                                          bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return false }
                ctx.interpolationQuality = .medium
                ctx.draw(cg, in: CGRect(x: 0, y: 0, width: w, height: h))
                return true
            }
            guard ok else { return nil }
            self.w = w; self.h = h; self.scale = s; self.px = buf
        }

        @inline(__always) func lum(_ x: Int, _ y: Int) -> Int {
            let i = (y * w + x) * 4
            return (Int(px[i]) * 3 + Int(px[i + 1]) * 6 + Int(px[i + 2])) / 10
        }

        /// Median colour of a thin ring just outside `r` (page coordinates)
        func ringColor(around r: CGRect) -> UIColor? {
            let x0 = max(0, Int(r.minX / scale) - 1), x1 = min(w - 1, Int(r.maxX / scale) + 1)
            let y0 = max(0, Int(r.minY / scale) - 1), y1 = min(h - 1, Int(r.maxY / scale) + 1)
            guard x0 < x1, y0 < y1 else { return nil }
            var rs: [Int] = [], gs: [Int] = [], bs: [Int] = []
            func add(_ x: Int, _ y: Int) {
                let i = (y * w + x) * 4
                rs.append(Int(px[i])); gs.append(Int(px[i + 1])); bs.append(Int(px[i + 2]))
            }
            for x in x0...x1 { add(x, y0); add(x, y1) }
            for y in (y0 + 1)..<y1 { add(x0, y); add(x1, y) }
            rs.sort(); gs.sort(); bs.sort()
            let m = rs.count / 2
            return UIColor(red: CGFloat(rs[m]) / 255, green: CGFloat(gs[m]) / 255, blue: CGFloat(bs[m]) / 255, alpha: 1)
        }
    }

    // MARK: Text area

    /// Where a translation may be written: the inside of its speech bubble (following the bubble's
    /// outline, with a margin), or a plain rectangle around the original text when it isn't in a bubble.
    nonisolated struct TextShape {
        /// usable area, page coordinates
        var rect: CGRect
        /// the bubble's inside, nil when the text isn't in a closed bubble
        var bubble: CGRect?
        /// colour used to erase the original text
        var paper: UIColor
        /// colour behind the written text, and the text colour
        var backing: UIColor
        var ink: UIColor
        // per buffer row / column extents of the bubble's inside (empty = plain rectangle)
        var s: CGFloat = 1
        var ox = 0, oy = 0
        var rowL: [Int] = [], rowR: [Int] = [], colT: [Int] = [], colB: [Int] = []
        /// the bubble's full inside per buffer row (not shrunk by the margin)
        var insideL: [Int] = [], insideR: [Int] = []
        /// only the text's own part of its bubble (see `ownArea`)
        var own = false

        /// The bubble's inside across the page row at y (page coordinates), nil outside it
        func insideExtent(atY y: CGFloat) -> (CGFloat, CGFloat)? {
            let i = Int(y / s) - oy
            guard i >= 0, i < insideL.count, insideL[i] >= 0 else { return nil }
            return (CGFloat(insideL[i] + ox) * s, CGFloat(insideR[i] + ox + 1) * s)
        }

        /// Horizontal room for a line between y0 and y1
        func hspan(_ y0: CGFloat, _ y1: CGFloat) -> (CGFloat, CGFloat)? {
            guard y0 >= rect.minY - 0.5, y1 <= rect.maxY + 0.5 else { return nil }
            guard !rowL.isEmpty else { return (rect.minX, rect.maxX) }
            guard let sp = Self.span(rowL, rowR, from: y0 / s - CGFloat(oy), to: y1 / s - CGFloat(oy)) else { return nil }
            return (CGFloat(sp.0 + ox) * s, CGFloat(sp.1 + ox + 1) * s)
        }

        /// Vertical room for a column between x0 and x1
        func vspan(_ x0: CGFloat, _ x1: CGFloat) -> (CGFloat, CGFloat)? {
            guard x0 >= rect.minX - 0.5, x1 <= rect.maxX + 0.5 else { return nil }
            guard !colT.isEmpty else { return (rect.minY, rect.maxY) }
            guard let sp = Self.span(colT, colB, from: x0 / s - CGFloat(ox), to: x1 / s - CGFloat(ox)) else { return nil }
            return (CGFloat(sp.0 + oy) * s, CGFloat(sp.1 + oy + 1) * s)
        }

        private static func span(_ lo: [Int], _ hi: [Int], from a: CGFloat, to b: CGFloat) -> (Int, Int)? {
            let i0 = max(0, Int(a.rounded(.down)))
            let i1 = min(lo.count - 1, max(i0, Int(b.rounded(.up)) - 1))
            guard i0 < lo.count, i0 <= i1 else { return nil }
            var l = Int.min, h = Int.max
            for i in i0...i1 {
                guard lo[i] >= 0 else { return nil }
                l = max(l, lo[i]); h = min(h, hi[i])
            }
            return l <= h ? (l, h) : nil
        }
    }

    /// Plain area: the original block (widened for narrow vertical blocks), white backing on light
    /// backgrounds, black on dark ones.
    private static func plainShape(for g: TextGroup, pixels: PagePixels?, page: CGSize) -> TextShape {
        var r = g.rect.insetBy(dx: -g.charSize * 0.3, dy: -g.charSize * 0.2)
        if g.isVertical {
            let w = max(r.width, min(r.height * 0.7, page.width * 0.3))
            r = CGRect(x: r.midX - w / 2, y: r.minY, width: w, height: r.height)
        }
        let clipped = r.intersection(CGRect(origin: .zero, size: page))
        if !clipped.isNull, clipped.width > 1, clipped.height > 1 { r = clipped }
        let bg = pixels?.ringColor(around: g.rect.insetBy(dx: -g.charSize * 0.3, dy: -g.charSize * 0.3)) ?? .white
        var cr: CGFloat = 1, cg: CGFloat = 1, cb: CGFloat = 1
        bg.getRed(&cr, green: &cg, blue: &cb, alpha: nil)
        let dark = cr * 0.3 + cg * 0.6 + cb * 0.1 < 0.43
        return TextShape(rect: r, bubble: nil, paper: bg,
                         backing: dark ? .black : .white, ink: dark ? .white : .black)
    }

    /// The text's own lines with a little room around them, inside its bubble, as a plain rectangle,
    /// stepping out of the way of the other texts in the same bubble (`avoiding`, their boxes).
    static func ownArea(_ g: TextGroup, shape: TextShape, avoiding others: [CGRect]) -> TextShape {
        func area(_ r: CGRect) -> CGFloat { r.isNull ? 0 : r.width * r.height }
        var r = g.rect.insetBy(dx: -g.charSize * 0.3, dy: -g.charSize * 0.3).intersection(shape.bubble ?? shape.rect)
        if r.isNull || r.width < 1 || r.height < 1 { r = g.rect }
        let gap = g.charSize * 0.15
        for o in others {
            guard area(r.intersection(o)) > 0 else { continue }
            // this text is the small one inside the other's box: it keeps its own box
            if area(g.rect) < area(o), area(g.rect.intersection(o)) >= 0.3 * area(g.rect) { continue }
            let cuts = [
                CGRect(x: r.minX, y: r.minY, width: o.minX - gap - r.minX, height: r.height),
                CGRect(x: o.maxX + gap, y: r.minY, width: r.maxX - o.maxX - gap, height: r.height),
                CGRect(x: r.minX, y: r.minY, width: r.width, height: o.minY - gap - r.minY),
                CGRect(x: r.minX, y: o.maxY + gap, width: r.width, height: r.maxY - o.maxY - gap),
            ].filter { $0.width >= g.charSize && $0.height >= g.charSize }
            if let best = cuts.max(by: { area($0) < area($1) }) { r = best }
        }
        var s = shape
        s.rect = r
        s.rowL = []; s.rowR = []; s.colT = []; s.colB = []
        s.own = true
        return s
    }

    /// Flood-fills the light paper around the text. A fill that stays enclosed is a speech bubble.
    static func textShape(for g: TextGroup, pixels: PagePixels?, page: CGSize) -> TextShape {
        let fallback = plainShape(for: g, pixels: pixels, page: page)
        guard let p = pixels else { return fallback }
        let s = p.scale
        let gx0 = max(0, Int(g.rect.minX / s)), gy0 = max(0, Int(g.rect.minY / s))
        let gx1 = min(p.w, Int((g.rect.maxX / s).rounded(.up))), gy1 = min(p.h, Int((g.rect.maxY / s).rounded(.up)))
        guard gx1 - gx0 >= 2, gy1 - gy0 >= 2 else { return fallback }
        let grow = Int(CGFloat(max(gx1 - gx0, gy1 - gy0)) * 1.3) + 6
        let x0 = max(0, gx0 - grow), y0 = max(0, gy0 - grow)
        let x1 = min(p.w, gx1 + grow), y1 = min(p.h, gy1 + grow)
        let bw = x1 - x0, bh = y1 - y0

        // paper level = the bright pixels between the characters
        var lums: [Int] = []
        lums.reserveCapacity((gx1 - gx0) * (gy1 - gy0))
        for y in gy0..<gy1 { for x in gx0..<gx1 { lums.append(p.lum(x, y)) } }
        lums.sort()
        let paperLum = lums[lums.count * 9 / 10]
        guard paperLum >= 150 else { return fallback }
        let threshold = max(120, paperLum - 55)

        // the original lines count as paper (their dark glyphs would block the fill)
        var inText = [Bool](repeating: false, count: bw * bh)
        for r in g.lineRects {
            let rx0 = max(0, Int(r.minX / s) - x0 - 1), rx1 = min(bw, Int((r.maxX / s).rounded(.up)) - x0 + 1)
            let ry0 = max(0, Int(r.minY / s) - y0 - 1), ry1 = min(bh, Int((r.maxY / s).rounded(.up)) - y0 + 1)
            guard rx0 < rx1, ry0 < ry1 else { continue }
            for y in ry0..<ry1 { for x in rx0..<rx1 { inText[y * bw + x] = true } }
        }
        var bright = [Bool](repeating: false, count: bw * bh)
        for y in 0..<bh {
            for x in 0..<bw { bright[y * bw + x] = p.lum(x + x0, y + y0) >= threshold }
        }
        // paper needs paper on all four sides, which closes small breaks in thin bubble outlines
        func isOpen(_ i: Int) -> Bool {
            if inText[i] { return true }
            guard bright[i] else { return false }
            let x = i % bw, y = i / bw
            return (x == 0 || bright[i - 1]) && (x == bw - 1 || bright[i + 1])
                && (y == 0 || bright[i - bw]) && (y == bh - 1 || bright[i + bw])
        }

        var seen = [Bool](repeating: false, count: bw * bh)
        var queue: [Int] = []
        for y in (gy0 - y0)..<(gy1 - y0) {
            for x in (gx0 - x0)..<(gx1 - x0) {
                let i = y * bw + x
                if isOpen(i) { seen[i] = true; queue.append(i) }
            }
        }
        var head = 0
        var sr = 0, sg = 0, sb = 0, sn = 0
        func visit(_ n: Int) {
            if !seen[n] && isOpen(n) { seen[n] = true; queue.append(n) }
        }
        while head < queue.count {
            let i = queue[head]; head += 1
            let x = i % bw, y = i / bw
            // reached the search limit: open background, not a closed bubble. The page's own edge counts
            // as a border (bubbles cut off by the page).
            let atLeft = x == 0, atRight = x == bw - 1, atTop = y == 0, atBottom = y == bh - 1
            if (atLeft && x0 > 0) || (atTop && y0 > 0) || (atRight && x1 < p.w) || (atBottom && y1 < p.h) {
                return fallback
            }
            if !inText[i] {
                let k = ((y + y0) * p.w + x + x0) * 4
                sr += Int(p.px[k]); sg += Int(p.px[k + 1]); sb += Int(p.px[k + 2]); sn += 1
            }
            if !atLeft { visit(i - 1) }
            if !atRight { visit(i + 1) }
            if !atTop { visit(i - bw) }
            if !atBottom { visit(i + bw) }
        }

        var rawL = [Int](repeating: -1, count: bh), rawR = [Int](repeating: -1, count: bh)
        var rawT = [Int](repeating: -1, count: bw), rawB = [Int](repeating: -1, count: bw)
        for i in queue {
            let x = i % bw, y = i / bw
            if rawL[y] < 0 || x < rawL[y] { rawL[y] = x }
            if x > rawR[y] { rawR[y] = x }
            if rawT[x] < 0 || y < rawT[x] { rawT[x] = y }
            if y > rawB[x] { rawB[x] = y }
        }
        guard let top = rawL.firstIndex(where: { $0 >= 0 }), let bottom = rawL.lastIndex(where: { $0 >= 0 }),
              let left = rawT.firstIndex(where: { $0 >= 0 }), let right = rawT.lastIndex(where: { $0 >= 0 }) else { return fallback }
        let bubble = CGRect(x: CGFloat(left + x0) * s, y: CGFloat(top + y0) * s,
                            width: CGFloat(right - left + 1) * s, height: CGFloat(bottom - top + 1) * s)

        // keep the text off the outline: shrink the inside by a margin, following its curve
        let m = max(1, Int((CGFloat(min(right - left, bottom - top)) * 0.07).rounded()))
        func erode(_ lo: [Int], _ hi: [Int]) -> ([Int], [Int]) {
            var l = [Int](repeating: -1, count: lo.count), h = l
            for i in lo.indices where i - m >= 0 && i + m < lo.count {
                var a = Int.min, b = Int.max, ok = true
                for j in (i - m)...(i + m) {
                    if lo[j] < 0 { ok = false; break }
                    a = max(a, lo[j]); b = min(b, hi[j])
                }
                if ok, a + m <= b - m { l[i] = a + m; h[i] = b - m }
            }
            return (l, h)
        }
        let (rowL, rowR) = erode(rawL, rawR)
        let (colT, colB) = erode(rawT, rawB)
        let rows = rowL.indices.filter { rowL[$0] >= 0 }
        let cols = colT.indices.filter { colT[$0] >= 0 }
        guard let r0 = rows.first, let r1 = rows.last, let c0 = cols.first, let c1 = cols.last else { return fallback }
        let usable = CGRect(x: CGFloat(c0 + x0) * s, y: CGFloat(r0 + y0) * s,
                            width: CGFloat(c1 - c0 + 1) * s, height: CGFloat(r1 - r0 + 1) * s)
        guard usable.width >= g.charSize, usable.height >= g.charSize else { return fallback }

        let paper = sn > 0
            ? UIColor(red: CGFloat(sr / sn) / 255, green: CGFloat(sg / sn) / 255, blue: CGFloat(sb / sn) / 255, alpha: 1)
            : UIColor.white
        return TextShape(rect: usable, bubble: bubble, paper: paper, backing: paper, ink: .black,
                         s: s, ox: x0, oy: y0, rowL: rowL, rowR: rowR, colT: colT, colB: colB,
                         insideL: rawL, insideR: rawR)
    }

    // MARK: Drawing

    /// Sound effects drawn on the art (not in a bubble): big lettering, or a few kana only. Left as they are.
    private static func isSoundEffect(_ g: TextGroup, typicalSize: CGFloat) -> Bool {
        // trailing-off dots: a voice ("ヘルタぁ…", "あっ…") in a bubble too faint to detect
        if g.text.contains(where: { $0 == "…" || $0 == "⋯" || $0 == "‥" }) { return false }
        let letters = g.text.filter { !$0.isPunctuation && !$0.isSymbol && !$0.isWhitespace }
        // sound effects are kana; big lettering with kanji is shouted dialogue ("ヘルタ！出すよ!!")
        let kanaOnly = letters.unicodeScalars.allSatisfy { (0x3040...0x30FF).contains($0.value) }
        if typicalSize > 0, g.charSize > typicalSize * 1.6 { return kanaOnly }
        guard letters.count <= 4 else { return false }
        // hiragana / katakana / prolonged sound mark only, no kanji
        return letters.unicodeScalars.allSatisfy { (0x3040...0x30FF).contains($0.value) }
    }

    private static func luminance(_ c: UIColor) -> CGFloat {
        var r: CGFloat = 1, g: CGFloat = 1, b: CGFloat = 1
        c.getRed(&r, green: &g, blue: &b, alpha: nil)
        return r * 0.3 + g * 0.6 + b * 0.1
    }

    /// The original lettering's colour: the average of the darkest pixels inside its lines, at full
    /// resolution (thin strokes would blur into the paper when downscaled).
    private static func inkColor(of g: TextGroup, in cg: CGImage) -> UIColor? {
        var lums: [Int] = [], rs: [Int] = [], gs: [Int] = [], bs: [Int] = []
        for rect in g.lineRects {
            let r = rect.integral.intersection(CGRect(x: 0, y: 0, width: cg.width, height: cg.height))
            guard r.width >= 2, r.height >= 2, let crop = cg.cropping(to: r) else { continue }
            let w = Int(r.width), h = Int(r.height)
            var buf = [UInt8](repeating: 255, count: w * h * 4)
            let ok = buf.withUnsafeMutableBytes { raw -> Bool in
                guard let ctx = CGContext(data: raw.baseAddress, width: w, height: h, bitsPerComponent: 8,
                                          bytesPerRow: w * 4, space: CGColorSpaceCreateDeviceRGB(),
                                          bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return false }
                ctx.draw(crop, in: CGRect(x: 0, y: 0, width: w, height: h))
                return true
            }
            guard ok else { continue }
            let step = max(1, (w * h) / 40_000)   // at most ~40k samples per line
            var i = 0
            while i < w * h {
                let k = i * 4
                let red = Int(buf[k]), green = Int(buf[k + 1]), blue = Int(buf[k + 2])
                lums.append((red * 3 + green * 6 + blue) / 10)
                rs.append(red); gs.append(green); bs.append(blue)
                i += step
            }
        }
        guard lums.count >= 20 else { return nil }
        let cut = lums.sorted()[lums.count / 10]
        var r = 0, gg = 0, b = 0, n = 0
        for i in lums.indices where lums[i] <= cut {
            r += rs[i]; gg += gs[i]; b += bs[i]; n += 1
        }
        guard n > 0 else { return nil }
        return UIColor(red: CGFloat(r / n) / 255, green: CGFloat(gg / n) / 255, blue: CGFloat(b / n) / 255, alpha: 1)
    }

    private static func draw(_ g: TextGroup, shape: TextShape, ctx: CGContext, page: CGSize, original: CGImage,
                             pixels: PagePixels?, typicalSize: CGFloat, cjkTarget: Bool) {
        var shape = shape
        // a few bare kana on a "bubble" that isn't white (skin, clothes): a sound effect drawn on the art
        var paperMin: CGFloat = 1
        do {
            var r: CGFloat = 1, gr: CGFloat = 1, b: CGFloat = 1
            shape.paper.getRed(&r, green: &gr, blue: &b, alpha: nil)
            paperMin = min(r, gr, b)
        }
        let bareKana = isSoundEffect(g, typicalSize: 0)
            && !g.text.contains(where: { "…⋯‥！？!?～~".contains($0) })
        if (shape.bubble == nil && isSoundEffect(g, typicalSize: typicalSize)) || (bareKana && paperMin < 0.9) {
            LogManager.shared.log("Translation", "left as sound effect: \(g.text)")
            return
        }
        // write in the original lettering's colour (pink, orange…) when it stands out from the backing
        if let ink = inkColor(of: g, in: original), abs(luminance(ink) - luminance(shape.backing)) >= 0.3 {
            shape.ink = ink
        }
        let pad = max(1.5, g.charSize * 0.18)
        // outside a bubble, no bigger than the page's dialogue
        let sizeCap = shape.bubble == nil && typicalSize > 0 ? typicalSize * 1.1 : .greatestFiniteMagnitude

        // 1. erase the original lines only, in the local paper / background colour (no visible boxes on
        //    tinted or semi-transparent bubbles)
        ctx.saveGState()
        if let b = shape.bubble { ctx.clip(to: b) }
        for r in g.lineRects {
            let patch = r.insetBy(dx: -pad, dy: -pad)
            var color = pixels?.ringColor(around: patch) ?? shape.paper
            if shape.bubble != nil, luminance(color) < luminance(shape.paper) - 0.16 { color = shape.paper }
            ctx.setFillColor(color.cgColor)
            ctx.addPath(UIBezierPath(roundedRect: patch, cornerRadius: min(patch.width, patch.height) * 0.3).cgPath)
            ctx.fillPath()
        }
        ctx.restoreGState()

        // 2. the translation. An odd-shaped "bubble" (a see-through caption box, art showing through)
        //    can leave less room than the original lines had: then it goes over the original lines
        //    instead, where it fits bigger.
        let alt: TextShape? = shape.bubble != nil && !shape.own ? ownArea(g, shape: shape, avoiding: []) : nil
        if cjkTarget && g.isVertical {
            var best = layoutColumns(g, shape: shape, page: page, sizeCap: sizeCap)
            if let alt, let b = layoutColumns(g, shape: alt, page: page, sizeCap: sizeCap),
               b.font > (best?.font ?? 0) * 1.15 { best = b }
            if let best { paintColumns(best, shape: shape, ctx: ctx) }
        } else {
            var best = layoutLines(g, shape: shape, page: page, cjkTarget: cjkTarget, sizeCap: sizeCap)
            if let alt, let b = layoutLines(g, shape: alt, page: page, cjkTarget: cjkTarget, sizeCap: sizeCap),
               b.font.pointSize > (best?.font.pointSize ?? 0) * 1.15 { best = b }
            if let best { paintLines(best, shape: shape, ctx: ctx, page: page) }
        }
    }

    /// Wrapping units: words, or single characters for Chinese / Japanese (Latin words and closing
    /// punctuation stay attached).
    private static func tokens(_ text: String, cjk: Bool) -> [String] {
        guard cjk else { return text.split(whereSeparator: { $0 == " " || $0.isNewline }).map(String.init) }
        let noLineStart: Set<Character> = ["，", "、", "。", "！", "？", "：", "；", "」", "』", "）", "】", "》",
                                           "…", "⋯", "ー", "～", ",", ".", "!", "?", ")", ":", ";"]
        var out: [String] = []
        for ch in text where !ch.isWhitespace && !ch.isNewline {
            let latin = ch.isASCII && (ch.isLetter || ch.isNumber)
            if let last = out.last,
               noLineStart.contains(ch) || (latin && last.last.map { $0.isASCII && ($0.isLetter || $0.isNumber) } == true) {
                out[out.count - 1] = last + String(ch)
            } else {
                out.append(String(ch))
            }
        }
        return out
    }

    nonisolated struct PlacedLine { let text: String; let x: CGFloat; let y: CGFloat; let width: CGFloat }
    nonisolated struct LineLayout { let lines: [PlacedLine]; let font: UIFont; let lh: CGFloat }

    /// Greedy wrap starting at `top`, each line as wide as the bubble allows at its height.
    /// strict: every line inside the shape, no word split, at most `maxLines`.
    private static func place(_ toks: [String], widths: [CGFloat], space: CGFloat, joiner: String,
                              lineHeight lh: CGFloat, top: CGFloat, maxLines: Int,
                              shape: TextShape, strict: Bool) -> [PlacedLine]? {
        var lines: [PlacedLine] = []
        var y = top, i = 0
        while i < toks.count {
            guard lines.count < maxLines else { return nil }
            let loose: (CGFloat, CGFloat)? = strict ? nil : (shape.rect.minX, shape.rect.maxX)
            guard let span = shape.hspan(y, y + lh) ?? loose else { return nil }
            let room = span.1 - span.0
            let first = i
            var used: CGFloat = 0
            while i < toks.count {
                let add = i == first ? widths[i] : used + space + widths[i]
                guard add <= room else { break }
                used = add; i += 1
            }
            if i == first {
                // a single word wider than this line
                if strict { return nil }
                used = widths[i]; i += 1
            }
            let text = toks[first..<i].joined(separator: joiner)
            lines.append(PlacedLine(text: text, x: (span.0 + span.1) / 2 - used / 2, y: y, width: used))
            y += lh
        }
        return lines
    }

    /// Horizontal lines, centred in the bubble, at the largest size (up to about the original
    /// character size) that fits inside it.
    private static func layoutLines(_ g: TextGroup, shape: TextShape, page: CGSize, cjkTarget: Bool,
                                    sizeCap: CGFloat) -> LineLayout? {
        let toks = tokens(g.translated, cjk: cjkTarget)
        guard !toks.isEmpty else { return nil }
        let joiner = cjkTarget ? "" : " "
        let area = shape.rect

        func attempt(_ size: CGFloat, strict: Bool) -> (lines: [PlacedLine], font: UIFont, lh: CGFloat)? {
            let font = UIFont.systemFont(ofSize: size, weight: .semibold)
            let attrs: [NSAttributedString.Key: Any] = [.font: font]
            let widths = toks.map { ($0 as NSString).size(withAttributes: attrs).width }
            let space = joiner.isEmpty ? 0 : (joiner as NSString).size(withAttributes: attrs).width
            let lh = (font.lineHeight * 0.95).rounded(.up)
            func run(_ top: CGFloat, _ maxLines: Int, _ strict: Bool) -> [PlacedLine]? {
                place(toks, widths: widths, space: space, joiner: joiner, lineHeight: lh, top: top,
                      maxLines: maxLines, shape: shape, strict: strict)
            }
            if strict {
                let maxLines = max(1, Int(area.height / lh))
                for n in 1...maxLines {
                    guard let lines = run(area.midY - CGFloat(n) * lh / 2, n, true) else { continue }
                    if lines.count < n, let tighter = run(area.midY - CGFloat(lines.count) * lh / 2, lines.count, true) {
                        return (tighter, font, lh)
                    }
                    return (lines, font, lh)
                }
                return nil
            }
            // doesn't fit even at the smallest size: centred on the bubble, running past it if it must
            let count = run(area.minY, .max, false)?.count ?? 1
            var top = area.midY - CGFloat(count) * lh / 2
            top = max(0, min(top, page.height - CGFloat(count) * lh))
            return run(top, .max, false).map { ($0, font, lh) }
        }

        let floor = max(8, page.width / 110)
        let hi = max(floor, min(g.charSize * 1.05, page.width / 16, sizeCap))
        var best = attempt(hi, strict: true)
        if best == nil {
            if var ok = attempt(floor, strict: true) {
                var lo = floor, top = hi
                for _ in 0..<7 {
                    let mid = (lo + top) / 2
                    if let r = attempt(mid, strict: true) { ok = r; lo = mid } else { top = mid }
                }
                best = ok
            } else {
                best = attempt(floor, strict: false)
            }
        }
        guard let best else { return nil }
        return LineLayout(lines: best.lines, font: best.font, lh: best.lh)
    }

    private static func paintLines(_ layout: LineLayout, shape: TextShape, ctx: CGContext, page: CGSize) {
        let lines = layout.lines, font = layout.font
        let attrs: [NSAttributedString.Key: Any] = [.font: font, .foregroundColor: shape.ink]
        let textHeight = font.ascender - font.descender
        var drawn: [(String, CGPoint, CGFloat)] = []
        for l in lines {
            let w = (l.text as NSString).size(withAttributes: attrs).width
            var x = l.x + l.width / 2 - w / 2
            x = max(0, min(x, page.width - w))
            drawn.append((l.text, CGPoint(x: x, y: l.y), w))
        }
        // backing exactly the size of the written text (inside a bubble it's the bubble's own colour)
        ctx.setFillColor(shape.backing.cgColor)
        for (_, p, w) in drawn { ctx.fill(CGRect(x: p.x, y: p.y, width: w, height: textHeight)) }
        UIGraphicsPushContext(ctx)
        for (text, p, _) in drawn { (text as NSString).draw(at: p, withAttributes: attrs) }
        UIGraphicsPopContext()
    }

    /// Vertical presentation forms for punctuation in vertical CJK text
    private static let verticalForms: [Character: Character] = [
        "，": "︐", "、": "︑", "。": "︒", "：": "︓", "；": "︔", "！": "︕", "？": "︖",
        "「": "﹁", "」": "﹂", "『": "﹃", "』": "﹄", "（": "︵", "）": "︶", "(": "︵", ")": "︶",
        "【": "︻", "】": "︼", "《": "︽", "》": "︾", "〈": "︿", "〉": "﹀",
        "…": "︙", "⋯": "︙", "—": "︱", "–": "︲", "ー": "丨", "~": "≀", "～": "≀",
    ]

    nonisolated struct PlacedColumn { let x: CGFloat; let top: CGFloat; let chars: ArraySlice<Character> }
    nonisolated struct ColumnLayout { let font: CGFloat; let cols: [PlacedColumn] }

    /// Chinese / Japanese translation written vertically like the original: upright characters,
    /// columns top-to-bottom, first column on the right, each column as tall as the bubble allows.
    private static func layoutColumns(_ g: TextGroup, shape: TextShape, page: CGSize, sizeCap: CGFloat) -> ColumnLayout? {
        let chars = Array(g.translated).filter { !$0.isWhitespace && !$0.isNewline }
        guard !chars.isEmpty else { return nil }
        let area = shape.rect

        func placeColumns(_ f: CGFloat, right: CGFloat, maxCols: Int, strict: Bool) -> [PlacedColumn]? {
            let colW = f * 1.12, step = f * 1.06
            // a column slot squeezed by a notch in the outline stays empty rather than holding a
            // character or two (which reads as random characters next to the full columns)
            let minPer = max(2, Int(area.height / step * 0.4))
            var cols: [PlacedColumn] = []
            var i = 0, slot = 0
            while i < chars.count {
                guard slot < maxCols else { return nil }
                let x1 = right - CGFloat(slot) * colW, x0 = x1 - colW
                slot += 1
                let loose: (CGFloat, CGFloat)? = strict ? nil : (area.minY, area.maxY)
                guard let span = shape.vspan(x0, x1) ?? loose else { return nil }
                let per = Int((span.1 - span.0) / step)
                if strict && per < minPer && chars.count - i > per { continue }
                let take = min(max(1, per), chars.count - i)
                var top = span.0
                if cols.isEmpty && take == chars.count {
                    top = (span.0 + span.1) / 2 - CGFloat(take) * step / 2   // one short column: centred
                }
                cols.append(PlacedColumn(x: x0, top: top, chars: chars[i..<(i + take)]))
                i += take
            }
            return cols
        }
        func attempt(_ f: CGFloat, strict: Bool) -> [PlacedColumn]? {
            let colW = f * 1.12
            if strict {
                let maxCols = max(1, Int(area.width / colW))
                for n in 1...maxCols {
                    guard let cols = placeColumns(f, right: area.midX + CGFloat(n) * colW / 2, maxCols: n, strict: true) else { continue }
                    if cols.count < n, let tighter = placeColumns(f, right: area.midX + CGFloat(cols.count) * colW / 2,
                                                                  maxCols: cols.count, strict: true) {
                        return tighter
                    }
                    return cols
                }
                return nil
            }
            let count = placeColumns(f, right: area.maxX, maxCols: .max, strict: false)?.count ?? 1
            var right = area.midX + CGFloat(count) * colW / 2
            right = min(page.width, max(CGFloat(count) * colW, right))
            return placeColumns(f, right: right, maxCols: .max, strict: false)
        }

        let floor = max(8, page.width / 110)
        let hi = max(floor, min(g.charSize * 0.98, page.width / 16, sizeCap))
        var font = hi
        var best = attempt(hi, strict: true)
        if best == nil {
            if var ok = attempt(floor, strict: true) {
                var lo = floor, top = hi
                for _ in 0..<7 {
                    let mid = (lo + top) / 2
                    if let r = attempt(mid, strict: true) { ok = r; lo = mid } else { top = mid }
                }
                best = ok; font = lo
            } else {
                best = attempt(floor, strict: false); font = floor
            }
        }
        guard let cols = best else { return nil }
        return ColumnLayout(font: font, cols: cols)
    }

    private static func paintColumns(_ layout: ColumnLayout, shape: TextShape, ctx: CGContext) {
        let font = layout.font, cols = layout.cols
        let colW = font * 1.12, step = font * 1.06

        // backing exactly the size of each written column
        ctx.setFillColor(shape.backing.cgColor)
        for c in cols {
            ctx.fill(CGRect(x: c.x + (colW - font) / 2, y: c.top, width: font, height: CGFloat(c.chars.count) * step))
        }
        let attrs: [NSAttributedString.Key: Any] = [
            .font: UIFont.systemFont(ofSize: font, weight: .semibold),  // falls back to PingFang / Hiragino for CJK
            .foregroundColor: shape.ink,
        ]
        UIGraphicsPushContext(ctx)
        for c in cols {
            for (r, ch) in c.chars.enumerated() {
                let glyph = String(verticalForms[ch] ?? ch) as NSString
                let size = glyph.size(withAttributes: attrs)
                let cell = CGRect(x: c.x, y: c.top + CGFloat(r) * step, width: colW, height: step)
                glyph.draw(at: CGPoint(x: cell.midX - size.width / 2, y: cell.midY - size.height / 2), withAttributes: attrs)
            }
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
    /// after a network failure the server is skipped (Apple translator) until this time
    private var serverRetryAfter = Date.distantPast
    /// the server answered the quick check (reset after a network failure)
    private var serverChecked = false
    /// Apple's language pack prepared for the fallback
    private var applePrepared = false
    /// the same for the OCR service: on-phone OCR until this time after a failure
    private var ocrRetryAfter = Date.distantPast
    private var ocrChecked = false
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
        if ServerTranslator.handles(source: sourceLang, target: targetLang) {
            LogManager.shared.log("Translation", "using the home server (Apple translator as fallback)")
        } else {
            do {
                // Shows the system download sheet if the language pack is missing
                try await session.prepareTranslation()
            } catch {
                LogManager.shared.log("Translation", "prepareTranslation failed: \(error.localizedDescription)")
                statusMessage = "Translation unavailable: \(error.localizedDescription)"
            }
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

    /// The previous page's translation, as context for the server (last ~300 characters)
    private func history(before page: Int) -> String? {
        guard page > 0, let prev = groupCache[page - 1]?.groups, !prev.isEmpty else { return nil }
        let text = prev.map(\.translated).filter { !$0.isEmpty }.joined(separator: "\n")
        guard !text.isEmpty else { return nil }
        return String(text.suffix(300))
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
            // the home server's manga OCR first (reads vertical text and finds every bubble), on-phone OCR otherwise
            var serverGroups: [TextGroup]?
            if ServerOCR.handles(source: sourceLang), Date() >= ocrRetryAfter, let base = ServerOCR.baseURL() {
                if !ocrChecked {
                    if await ServerOCR.isReachable(base) {
                        ocrChecked = true
                    } else {
                        guard !Task.isCancelled else { return true }
                        ocrRetryAfter = Date().addingTimeInterval(30)
                        LogManager.shared.log("Translation", "OCR server not reachable, on-phone OCR for 30 s")
                    }
                }
                if ocrChecked {
                    let t0 = Date()
                    do {
                        guard let jpeg = await Task.detached(priority: .userInitiated, operation: { ServerOCR.jpeg(cg) }).value
                        else { throw ServerTranslator.Failure.badReply }
                        let reply = try await ServerOCR.read(jpeg: jpeg, base: base)
                        let found = ServerOCR.groups(from: reply, pageWidth: cg.width)
                        // a small block inside a big one's box: read the big one again without it
                        let (separated, reread) = await ServerOCR.separateNested(found, page: cg, base: base)
                        serverGroups = separated
                        LogManager.shared.log("Translation", String(format: "page %d: server OCR %.2f s (%d KB), %d blocks, %d kept, %d re-read",
                                                                    page, Date().timeIntervalSince(t0), jpeg.count / 1024,
                                                                    reply.blocks.count, separated.count, reread))
                    } catch {
                        guard !Task.isCancelled else { return true }
                        LogManager.shared.log("Translation", "page \(page): server OCR failed: \(error.localizedDescription)")
                        ocrChecked = false
                        ocrRetryAfter = Date().addingTimeInterval(30)
                    }
                }
            }
            if let serverGroups {
                groups = serverGroups
            } else {
                groups = await Task.detached(priority: .userInitiated) {
                    let lines = PageOCR.recognizeAll(cgImage: cg, languages: langs, source: src)
                    let first = PageOCR.group(lines, source: src)
                    // columns Vision missed inside the bubbles it found
                    let full = PageOCR.completeColumns(lines, groups: first, cgImage: cg, languages: langs)
                    return PageOCR.group(full, source: src)
                }.value
            }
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
            LogManager.shared.log("Translation", "page \(page) read: " + String(groups.map(\.text).joined(separator: " | ").prefix(1500)))
            var viaServer = false
            if ServerTranslator.handles(source: sourceLang, target: targetLang), Date() >= serverRetryAfter {
                if let settings = ServerTranslator.current() {
                    let t0 = Date()
                    // a 3-second check first: away from home without the VPN the address just doesn't answer
                    if !serverChecked {
                        if await ServerTranslator.isReachable(settings) {
                            serverChecked = true
                        } else {
                            guard !Task.isCancelled else { return true }
                            serverRetryAfter = Date().addingTimeInterval(30)
                            LogManager.shared.log("Translation", "home server not reachable, Apple translation for 30 s")
                            statusMessage = "Home server not reachable (connect to your home network or VPN). Using Apple translation."
                        }
                    }
                    if serverChecked { do {
                        var out = try await ServerTranslator.translate(groups.map(\.text), history: history(before: page),
                                                                       settings: settings)
                        if targetLang == "zh-Hant" { out = out.map(ServerTranslator.toTraditional) }
                        for i in groups.indices where i < out.count {
                            groups[i].translated = out[i] == groups[i].text ? "" : out[i]
                        }
                        viaServer = true
                        statusMessage = nil
                        LogManager.shared.log("Translation", String(format: "page %d: server %.1f s, %d bubbles",
                                                                    page, Date().timeIntervalSince(t0), groups.count))
                        LogManager.shared.log("Translation", "page \(page) → " + String(out.joined(separator: " | ").prefix(1500)))
                    } catch {
                        guard !Task.isCancelled else { return true }   // reader closed: not a server problem
                        LogManager.shared.log("Translation", "page \(page): server failed: \(error.localizedDescription)")
                        statusMessage = "\(error.localizedDescription). Using Apple translation."
                        if (error as? ServerTranslator.Failure)?.isNetwork == true {
                            serverRetryAfter = Date().addingTimeInterval(30)
                            serverChecked = false
                        }
                    } }
                } else {
                    statusMessage = "Translation server URL is invalid. Using Apple translation."
                }
            }
            if !viaServer {
                guard !Task.isCancelled else { return true }
                // the language pack wasn't prepared up front while the server was in use
                if !applePrepared && ServerTranslator.handles(source: sourceLang, target: targetLang) {
                    applePrepared = true
                    try? await session.prepareTranslation()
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
