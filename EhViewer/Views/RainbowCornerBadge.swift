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
        // A strip is border when ~all of it is within 28 levels of the outermost strip's median
        func isBorderRow(_ y: Int, ref: Int) -> Bool {
            var off = 0
            for x in 0..<sw where abs(lum(x, y) - ref) > 28 { off += 1 }
            return off <= sw / 25
        }
        func isBorderCol(_ x: Int, ref: Int) -> Bool {
            var off = 0
            for y in 0..<sh where abs(lum(x, y) - ref) > 28 { off += 1 }
            return off <= sh / 25
        }
        func median(_ v: [Int]) -> Int { v.sorted()[v.count / 2] }

        // CGContext rows: y = 0 is the bottom of the image
        let maxH = sh * 8 / 100, maxW = sw * 8 / 100
        var bottom = 0, top = 0, left = 0, right = 0
        let refBottom = median((0..<sw).map { lum($0, 0) })
        while bottom < maxH, isBorderRow(bottom, ref: refBottom) { bottom += 1 }
        let refTop = median((0..<sw).map { lum($0, sh - 1) })
        while top < maxH, isBorderRow(sh - 1 - top, ref: refTop) { top += 1 }
        let refLeft = median((0..<sh).map { lum(0, $0) })
        while left < maxW, isBorderCol(left, ref: refLeft) { left += 1 }
        let refRight = median((0..<sh).map { lum(sw - 1, $0) })
        while right < maxW, isBorderCol(sw - 1 - right, ref: refRight) { right += 1 }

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
