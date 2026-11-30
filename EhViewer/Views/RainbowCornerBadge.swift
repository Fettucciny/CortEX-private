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
