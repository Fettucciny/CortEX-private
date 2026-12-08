import Foundation
import CoreGraphics
#if canImport(UIKit)
import UIKit
#endif

/// Finding and reading the text on a page through the home server (comic-text-detector finds the
/// blocks, manga-ocr reads them, vertical or horizontal, ignoring furigana). Japanese pages only.
/// The page is sent as a JPEG; the reply is one block per bubble with its line boxes and text.
nonisolated enum ServerOCR {
    static let defaultURL = "http://192.168.50.250:11435"

    /// Used with the home-server engine, for Japanese pages
    static func handles(source: String) -> Bool {
        ServerTranslator.isEnabled && source.hasPrefix("ja")
    }

    static func baseURL() -> URL? {
        let raw = (UserDefaults.standard.string(forKey: UDKey.translationOCRURL) ?? defaultURL)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard let url = URL(string: raw.hasSuffix("/") ? String(raw.dropLast()) : raw),
              let scheme = url.scheme?.lowercased(), scheme == "http" || scheme == "https",
              url.host != nil else { return nil }
        return url
    }

    nonisolated struct Health: Decodable {
        let ok: Bool
        let device: String?
        let error: String?
    }

    /// GET /health with a 3-second limit. `ok` is false while the models are still loading.
    static func health(_ base: URL) async -> Health? {
        var req = URLRequest(url: base.appendingPathComponent("health"))
        req.timeoutInterval = 3
        req.cachePolicy = .reloadIgnoringLocalCacheData
        guard let (data, response) = try? await URLSession.shared.data(for: req),
              (response as? HTTPURLResponse)?.statusCode == 200 else { return nil }
        return try? JSONDecoder().decode(Health.self, from: data)
    }

    static func isReachable(_ base: URL) async -> Bool {
        await health(base)?.ok == true
    }

    /// When the app opens or comes back: ask the server to load its models now. Its /health starts
    /// manga-ocr and Sakura loading side by side (~6 s; they unload after 10 / 30 idle minutes), so
    /// the first page doesn't wait ~15 s for them. Only with the home-server engine; quietly does
    /// nothing away from home.
    static func warmUp() {
        guard ServerTranslator.isEnabled, let base = baseURL() else { return }
        Task.detached(priority: .utility) { _ = await health(base) }
    }

    nonisolated struct Block: Decodable {
        let box: [Double]
        let lines: [[[Double]]]
        let vertical: Bool
        let font_size: Double
        let text: String
        let confidence: Double?
    }

    nonisolated struct Reply: Decodable {
        let width: Int
        let height: Int
        let blocks: [Block]
        let ms: [String: Int]?
    }

    #if canImport(UIKit)
    static func jpeg(_ cg: CGImage) -> Data? {
        UIImage(cgImage: cg).jpegData(compressionQuality: 0.9)
    }
    #endif

    /// POST /v1/ocr with the page JPEG.
    static func read(jpeg: Data, base: URL) async throws -> Reply {
        var req = URLRequest(url: base.appendingPathComponent("v1/ocr"))
        req.httpMethod = "POST"
        req.timeoutInterval = 20
        req.setValue("image/jpeg", forHTTPHeaderField: "Content-Type")
        req.httpBody = jpeg
        let data: Data, response: URLResponse
        do {
            (data, response) = try await URLSession.shared.data(for: req)
        } catch let e as URLError {
            throw ServerTranslator.Failure.unreachable(e.code == .timedOut ? "timed out" : e.localizedDescription)
        }
        guard let http = response as? HTTPURLResponse else { throw ServerTranslator.Failure.badReply }
        guard http.statusCode == 200 else {
            throw ServerTranslator.Failure.http(http.statusCode, String(decoding: data.prefix(160), as: UTF8.self))
        }
        guard let reply = try? JSONDecoder().decode(Reply.self, from: data) else { throw ServerTranslator.Failure.badReply }
        return reply
    }

    /// The blocks as text groups in page pixels (`pageWidth` = the image the groups are for).
    /// Furigana that came back as its own small block is dropped (its lines are still erased with
    /// the block beside it).
    static func groups(from reply: Reply, pageWidth: Int) -> [TextGroup] {
        let k = reply.width > 0 ? CGFloat(pageWidth) / CGFloat(reply.width) : 1
        struct Item { var g: TextGroup; let kanaOnly: Bool }
        var items: [Item] = []
        for b in reply.blocks where b.box.count == 4 {
            let rect = CGRect(x: b.box[0] * k, y: b.box[1] * k,
                              width: (b.box[2] - b.box[0]) * k, height: (b.box[3] - b.box[1]) * k)
            var lineRects: [CGRect] = []
            for poly in b.lines {
                let xs = poly.compactMap { $0.first }, ys = poly.compactMap { $0.count > 1 ? $0[1] : nil }
                guard let x0 = xs.min(), let x1 = xs.max(), let y0 = ys.min(), let y1 = ys.max() else { continue }
                lineRects.append(CGRect(x: x0 * k, y: y0 * k, width: (x1 - x0) * k, height: (y1 - y0) * k))
            }
            if lineRects.isEmpty { lineRects = [rect] }
            let text = normalize(b.text)
            let letters = text.filter { !$0.isPunctuation && !$0.isSymbol && !$0.isWhitespace }
            let kanaOnly = !letters.isEmpty && letters.unicodeScalars.allSatisfy { (0x3040...0x30FF).contains($0.value) }
            let g = TextGroup(text: text, rect: rect, lineRects: lineRects, isVertical: b.vertical,
                              charSize: max(4, CGFloat(b.font_size) * k), confidence: Float(b.confidence ?? 1))
            items.append(Item(g: g, kanaOnly: kanaOnly))
        }
        // furigana: short kana, about half the size of a block right next to it
        var drop = Set<Int>()
        for i in items.indices where items[i].kanaOnly && items[i].g.text.count <= 8 {
            let small = items[i].g
            var best: Int?
            for j in items.indices where j != i && !drop.contains(j) {
                let big = items[j].g
                guard small.charSize < big.charSize * 0.65,
                      big.rect.insetBy(dx: -big.charSize, dy: -big.charSize).intersects(small.rect) else { continue }
                if best == nil || big.charSize > items[best!].g.charSize { best = j }
            }
            if let j = best {
                items[j].g.lineRects += small.lineRects
                drop.insert(i)
            }
        }
        return items.indices.filter { !drop.contains($0) }.map { items[$0].g }
            .filter { PageOCR.shouldTranslate($0, source: "ja") }
    }

    /// Smaller blocks lying (partly) inside a bigger block's box: manga-ocr reads the bigger block's
    /// whole box, so their text gets mixed into it. Bigger block index → the smaller ones.
    static func nested(_ groups: [TextGroup]) -> [(outer: Int, inner: [Int])] {
        var out: [(outer: Int, inner: [Int])] = []
        for i in groups.indices {
            let a = groups[i].rect
            let inner = groups.indices.filter { j in
                let b = groups[j].rect
                guard j != i, b.width * b.height < a.width * a.height else { return false }
                let x = a.intersection(b)
                return !x.isNull && x.width * x.height >= 0.3 * b.width * b.height
            }
            if !inner.isEmpty { out.append((i, inner)) }
        }
        return out
    }

    #if canImport(UIKit)
    /// The block's box cut from the page, with the given lines painted white and a white margin
    /// around it (the detector needs some paper around the text), as JPEG
    static func crop(_ cg: CGImage, box: CGRect, blank: [CGRect], margin: CGFloat) -> Data? {
        let r = box.integral.intersection(CGRect(x: 0, y: 0, width: cg.width, height: cg.height))
        guard !r.isNull, r.width >= 8, r.height >= 8, let part = cg.cropping(to: r) else { return nil }
        let m = max(8, margin.rounded())
        let format = UIGraphicsImageRendererFormat()
        format.scale = 1
        format.opaque = true
        let size = CGSize(width: r.width + 2 * m, height: r.height + 2 * m)
        let img = UIGraphicsImageRenderer(size: size, format: format).image { ctx in
            UIColor.white.setFill()
            ctx.fill(CGRect(origin: .zero, size: size))
            UIImage(cgImage: part).draw(in: CGRect(x: m, y: m, width: r.width, height: r.height))
            for b in blank { ctx.fill(b.offsetBy(dx: m - r.minX, dy: m - r.minY)) }
        }
        return img.jpegData(compressionQuality: 0.9)
    }

    /// Reads the bigger blocks again without the smaller blocks inside them. Their lines that belong to
    /// a smaller block are dropped too (that block erases and writes there).
    static func separateNested(_ groups: [TextGroup], page cg: CGImage, base: URL) async -> (groups: [TextGroup], reread: Int) {
        var out = groups
        var reread = 0
        for (i, inner) in nested(groups) {
            let others = inner.map { groups[$0] }
            let blank = others.flatMap { o in o.lineRects.map { $0.insetBy(dx: -o.charSize * 0.2, dy: -o.charSize * 0.2) } }
            let g = groups[i]
            let box = g.rect.insetBy(dx: -g.charSize * 0.3, dy: -g.charSize * 0.3)
            guard let jpeg = await Task.detached(priority: .userInitiated, operation: {
                      crop(cg, box: box, blank: blank, margin: g.charSize * 1.5)
                  }).value,
                  let reply = try? await read(jpeg: jpeg, base: base) else { continue }
            let text = normalize(reply.blocks.map(\.text).joined())
            guard !text.isEmpty else { continue }
            out[i].text = text
            let kept = g.lineRects.filter { line in
                !others.contains { PageOCR.overlapRatio(line, $0.rect) > 0.6 }
            }
            if !kept.isEmpty { out[i].lineRects = kept }
            reread += 1
        }
        return (out, reread)
    }
    #endif

    /// manga-ocr writes "…" as "．．．"
    static func normalize(_ s: String) -> String {
        var out = ""
        var dots = 0
        func flush() {
            if dots >= 2 { out += "……" } else if dots == 1 { out += "．" }
            dots = 0
        }
        for ch in s where !ch.isNewline {
            if ch == "．" || ch == "." { dots += 1; continue }
            flush()
            out.append(ch)
        }
        flush()
        return out
    }
}
