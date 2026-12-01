import SwiftUI

/// "Full color" detection for the rainbow corner on thumbnails.
/// nhentai: tag "full color" (id 20905; nhentai has no separate "colorized" tag). Search results only
/// carry tag ids, so the id is checked as well as names. E-Hentai: "full color" / "colorized" tags.
nonisolated enum FullColorTag {
    static let nhentaiTagIDs: Set<Int> = [20905]

    static func matches(_ name: String) -> Bool {
        let n = name.lowercased()
        return n.contains("full color") || n.contains("full colour")
            || n.contains("colorized") || n.contains("colourised") || n.contains("colorised")
    }

    static func isFullColor(_ g: NhentaiClient.NhGallery) -> Bool {
        if let tags = g.tags, tags.contains(where: { matches($0.name) }) { return true }
        if let ids = g.tagIDs, ids.contains(where: nhentaiTagIDs.contains) { return true }
        return false
    }

    static func isFullColor(_ g: Gallery) -> Bool {
        g.tags.contains(where: matches)
    }
}

/// Rainbow wedge for the top-right corner of a cover. Place it in an overlay *before* the cover's
/// clip shape so the rounded corner trims it. Size it at ~3.5x the corner radius, or the rounding
/// eats the tip and the wedge no longer meets the edges.
struct RainbowCornerBadge: View {
    var size: CGFloat = 24

    var body: some View {
        CornerWedge()
            .fill(LinearGradient(
                colors: [.red, .orange, .yellow, .green, .blue, .indigo, .purple],
                startPoint: .bottomLeading, endPoint: .topTrailing
            ))
            .overlay {
                // thin light edge on the diagonal so the wedge reads on light and dark covers
                DiagonalEdge().stroke(.white.opacity(0.85), lineWidth: max(1, size / 22))
            }
            .frame(width: size, height: size)
            .accessibilityLabel("Full color")
    }

    private struct CornerWedge: Shape {
        func path(in rect: CGRect) -> Path {
            var p = Path()
            p.move(to: CGPoint(x: rect.minX, y: rect.minY))
            p.addLine(to: CGPoint(x: rect.maxX, y: rect.minY))
            p.addLine(to: CGPoint(x: rect.maxX, y: rect.maxY))
            p.closeSubpath()
            return p
        }
    }

    private struct DiagonalEdge: Shape {
        func path(in rect: CGRect) -> Path {
            var p = Path()
            p.move(to: CGPoint(x: rect.minX, y: rect.minY))
            p.addLine(to: CGPoint(x: rect.maxX, y: rect.maxY))
            return p
        }
    }
}

extension View {
    /// Adds the rainbow "full color" wedge in the top-right corner when `show` is true.
    func fullColorCorner(_ show: Bool, size: CGFloat = 24) -> some View {
        overlay(alignment: .topTrailing) {
            if show { RainbowCornerBadge(size: size) }
        }
    }

    /// Adds the language wedge (CN / JP / EN) in the top-left corner when the language is known.
    func languageCorner(_ language: GalleryLanguageTag.Code?, size: CGFloat = 24) -> some View {
        overlay(alignment: .topLeading) {
            if let language { LanguageCornerBadge(language: language, size: size) }
        }
    }
}

/// The gallery's language for the top-left cover wedge.
nonisolated enum GalleryLanguageTag {
    enum Code: String, Sendable {
        case cn = "CN", jp = "JP", en = "EN"
    }

    /// From tag names (with or without a "language:" prefix) and the title's usual markers.
    /// `untaggedIsJapanese`: E-Hentai doesn't tag Japanese originals, so a gallery whose tags are
    /// known but carry no language is Japanese.
    static func detect(tags: [String], title: String, untaggedIsJapanese: Bool = false) -> Code? {
        let langs = Set(tags.map { t -> String in
            let l = t.lowercased().trimmingCharacters(in: .whitespaces)
            return l.hasPrefix("language:") ? String(l.dropFirst("language:".count)).trimmingCharacters(in: .whitespaces) : l
        })
        if langs.contains("chinese") { return .cn }
        if langs.contains("english") { return .en }
        if langs.contains("japanese") { return .jp }
        let t = title.lowercased()
        if ["[chinese]", "中国翻訳", "中國翻譯", "汉化", "漢化", "中国語", "[中文]", "中文"].contains(where: t.contains) { return .cn }
        if t.contains("[english]") { return .en }
        if t.contains("[japanese]") || t.contains("日本語") { return .jp }
        if untaggedIsJapanese && !tags.isEmpty { return .jp }
        return nil
    }

    /// nhentai: language tags, or the well-known tag ids that v2 list items carry instead of tags.
    static func of(_ g: NhentaiClient.NhGallery) -> Code? {
        var names = (g.tags ?? []).filter { $0.type == "language" }.map(\.name)
        if let ids = g.tagIDs {
            if ids.contains(29963) { names.append("chinese") }
            if ids.contains(12227) { names.append("english") }
            if ids.contains(6346) { names.append("japanese") }
        }
        // stored title fields only (the computed titles may be main-actor isolated)
        let title = [g.title.japanese, g.title.english, g.title.pretty].compactMap { $0 }.joined(separator: " ")
        return detect(tags: names, title: title)
    }

    /// E-Hentai: language tags or the title; untagged galleries with known tags are Japanese.
    static func of(_ g: Gallery) -> Code? {
        detect(tags: g.tags, title: g.title, untaggedIsJapanese: true)
    }
}

/// Language wedge for the top-left corner of a cover, mirroring the full-color wedge on the right.
struct LanguageCornerBadge: View {
    let language: GalleryLanguageTag.Code
    var size: CGFloat = 24

    private var color: Color {
        switch language {
        case .cn: return Color(red: 0.898, green: 0.224, blue: 0.208)
        case .jp: return Color(red: 0.224, green: 0.286, blue: 0.671)
        case .en: return Color(red: 0.0, green: 0.537, blue: 0.482)
        }
    }

    var body: some View {
        ZStack(alignment: .topLeading) {
            Wedge().fill(color)
            Diagonal().stroke(.white.opacity(0.85), lineWidth: max(1, size / 22))
            Text(language.rawValue)
                .font(.system(size: (size * 0.3).rounded(), weight: .bold))
                .foregroundStyle(.white)
                .fixedSize()
                .rotationEffect(.degrees(-45))
                .position(x: size * 0.32, y: size * 0.32)
        }
        .frame(width: size, height: size)
        .allowsHitTesting(false)
        .accessibilityLabel(language.rawValue)
    }

    private struct Wedge: Shape {
        func path(in rect: CGRect) -> Path {
            var p = Path()
            p.move(to: CGPoint(x: rect.minX, y: rect.minY))
            p.addLine(to: CGPoint(x: rect.maxX, y: rect.minY))
            p.addLine(to: CGPoint(x: rect.minX, y: rect.maxY))
            p.closeSubpath()
            return p
        }
    }

    private struct Diagonal: Shape {
        func path(in rect: CGRect) -> Path {
            var p = Path()
            p.move(to: CGPoint(x: rect.maxX, y: rect.minY))
            p.addLine(to: CGPoint(x: rect.minX, y: rect.maxY))
            return p
        }
    }
}

#if canImport(UIKit)
import UIKit

/// Removes plain borders (panel gutters, scan margins) from cover thumbnails so the art fills the
/// frame and corner badges sit on the picture's edge. Only near-uniform edge strips are removed,
/// at most 8% per side.
nonisolated enum CoverTrimmer {
    static func trimmed(_ image: UIImage) -> UIImage {
        guard let cg = image.cgImage, cg.width > 40, cg.height > 40 else { return image }
        // analyse a small copy
        let sw = 96
        let sh = max(8, Int((Double(cg.height) / Double(cg.width) * Double(sw)).rounded()))
        var px = [UInt8](repeating: 0, count: sw * sh * 4)
        let drawn: Bool = px.withUnsafeMutableBytes { buf -> Bool in
            guard let ctx = CGContext(data: buf.baseAddress, width: sw, height: sh, bitsPerComponent: 8, bytesPerRow: sw * 4,
                                      space: CGColorSpaceCreateDeviceRGB(),
                                      bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return false }
            ctx.interpolationQuality = .low
            ctx.draw(cg, in: CGRect(x: 0, y: 0, width: sw, height: sh))
            return true
        }
        guard drawn else { return image }

        func lum(_ x: Int, _ y: Int) -> Int {
            let i = (y * sw + x) * 4
            return (Int(px[i]) * 3 + Int(px[i + 1]) * 6 + Int(px[i + 2])) / 10
        }
        // A strip is border when it is one even color: ~all of it within 36 levels of its own median.
        // (Each strip has its own color: a dark gutter is often followed by a thin light panel line.)
        func median(_ v: [Int]) -> Int { v.sorted()[v.count / 2] }
        func isUniform(_ values: [Int]) -> Bool {
            let m = median(values)
            let off = values.reduce(0) { $0 + (abs($1 - m) > 36 ? 1 : 0) }
            return off <= values.count / 14
        }
        func row(_ y: Int) -> [Int] { (0..<sw).map { lum($0, y) } }
        func col(_ x: Int) -> [Int] { (0..<sh).map { lum(x, $0) } }

        // CGContext rows: y = 0 is the bottom of the image
        let maxH = sh * 8 / 100, maxW = sw * 8 / 100
        var bottom = 0, top = 0, left = 0, right = 0
        while bottom < maxH, isUniform(row(bottom)) { bottom += 1 }
        while top < maxH, isUniform(row(sh - 1 - top)) { top += 1 }
        while left < maxW, isUniform(col(left)) { left += 1 }
        while right < maxW, isUniform(col(sw - 1 - right)) { right += 1 }

        guard top + bottom + left + right > 0 else { return image }
        // back to full-size pixels (+1 analysed pixel to clear the blended edge)
        let fx = Double(cg.width) / Double(sw), fy = Double(cg.height) / Double(sh)
        func pad(_ n: Int) -> Int { n > 0 ? n + 1 : 0 }
        let x0 = Int(Double(pad(left)) * fx), x1 = cg.width - Int(Double(pad(right)) * fx)
        let y0 = Int(Double(pad(top)) * fy), y1 = cg.height - Int(Double(pad(bottom)) * fy)
        guard x1 - x0 > cg.width / 2, y1 - y0 > cg.height / 2,
              let cropped = cg.cropping(to: CGRect(x: x0, y: y0, width: x1 - x0, height: y1 - y0)) else { return image }
        return UIImage(cgImage: cropped, scale: image.scale, orientation: image.imageOrientation)
    }
}
#endif
