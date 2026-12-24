import SwiftUI

// "Similar works" at the bottom of a gallery's page (SimilarWorks.swift). It searches only once the section
// scrolls into view, so opening a page doesn't cost extra requests.

private enum SimilarLayout {
    static let tileWidth: CGFloat = 112
}

/// nhentai gallery page
struct NhSimilarWorksSection: View {
    let gallery: NhentaiClient.NhGallery

    @State private var result: SimilarWorks.Result<NhentaiClient.NhGallery>?
    @State private var isVisible = false

    /// tags arrive with the full gallery, after the page opens
    private var tagCount: Int { gallery.tags?.count ?? 0 }

    var body: some View {
        SimilarWorksFrame(isLoading: result == nil, isEmpty: result?.isEmpty ?? false) {
            if let r = result {
                if let creator = r.creator {
                    row(title: "More by \(creator)", items: r.byCreator) {
                        NavigationLink(value: NhTagSearch(type: r.creatorType, name: creator)) {
                            Text("See all").font(.caption)
                        }
                    }
                }
                row(title: similarTagsTitle(r.tags), items: r.byTags) { EmptyView() }
            }
        }
        .onScrollVisibilityChange(threshold: 0.01) { visible in
            if visible { isVisible = true }
        }
        .task(id: "\(isVisible)-\(tagCount)") {
            guard isVisible, result == nil else { return }
            if tagCount == 0 {
                // the full gallery (with its tags) hasn't arrived: give it a moment, then stop waiting
                try? await Task.sleep(nanoseconds: 8_000_000_000)
                if !Task.isCancelled && tagCount == 0 { result = .init() }
                return
            }
            result = await SimilarWorks.nhentai(for: gallery)
        }
    }

    @ViewBuilder
    private func row<Trailing: View>(title: String, items: [NhentaiClient.NhGallery],
                                     @ViewBuilder trailing: () -> Trailing) -> some View {
        if !items.isEmpty {
            SimilarRowHeader(title: title, trailing: trailing())
            ScrollView(.horizontal, showsIndicators: false) {
                LazyHStack(alignment: .top, spacing: 10) {
                    ForEach(items, id: \.id) { g in
                        NavigationLink(value: g) {
                            SimilarTile(title: g.englishTitle, pages: g.num_pages,
                                        fullColor: FullColorTag.isFullColor(g), language: GalleryLanguageTag.of(g)) {
                                NhentaiCoverView(gallery: g)
                            }
                        }
                        .buttonStyle(.plain)
                    }
                }
            }
        }
    }
}

/// E-Hentai gallery page
struct EhSimilarWorksSection: View {
    let detail: GalleryDetail
    let host: GalleryHost

    @State private var result: SimilarWorks.Result<Gallery>?
    @State private var isVisible = false

    var body: some View {
        SimilarWorksFrame(isLoading: result == nil, isEmpty: result?.isEmpty ?? false) {
            if let r = result {
                if let creator = r.creator {
                    row(title: "More by \(creator)", items: r.byCreator) {
                        NavigationLink(value: TagSearch(namespace: r.creatorType, tag: creator)) {
                            Text("See all").font(.caption)
                        }
                    }
                }
                row(title: similarTagsTitle(r.tags), items: r.byTags) { EmptyView() }
            }
        }
        .onScrollVisibilityChange(threshold: 0.01) { visible in
            if visible { isVisible = true }
        }
        .task(id: isVisible) {
            guard isVisible, result == nil else { return }
            result = await SimilarWorks.ehentai(for: detail, host: host)
        }
    }

    @ViewBuilder
    private func row<Trailing: View>(title: String, items: [Gallery],
                                     @ViewBuilder trailing: () -> Trailing) -> some View {
        if !items.isEmpty {
            SimilarRowHeader(title: title, trailing: trailing())
            ScrollView(.horizontal, showsIndicators: false) {
                LazyHStack(alignment: .top, spacing: 10) {
                    ForEach(items, id: \.gid) { g in
                        NavigationLink(value: g) {
                            SimilarTile(title: g.title, pages: g.pageCount,
                                        fullColor: FullColorTag.isFullColor(g), language: GalleryLanguageTag.of(g)) {
                                CachedImageView(url: g.coverURL, host: host, gid: g.gid)
                            }
                        }
                        .buttonStyle(.plain)
                    }
                }
            }
        }
    }
}

// MARK: - Shared pieces

private func similarTagsTitle(_ tags: [String]) -> String {
    tags.isEmpty ? "Similar tags" : "Similar tags: " + tags.joined(separator: ", ")
}

private struct SimilarWorksFrame<Content: View>: View {
    let isLoading: Bool
    let isEmpty: Bool
    @ViewBuilder let content: () -> Content

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Label("Similar works", systemImage: "square.stack.3d.up")
                .font(.headline)
            if isLoading {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 10) {
                        ForEach(0..<6, id: \.self) { _ in
                            RoundedRectangle(cornerRadius: 10, style: .continuous)
                                .fill(Color.gray.opacity(0.15))
                                .frame(width: SimilarLayout.tileWidth, height: SimilarLayout.tileWidth / 0.7)
                                .overlay { ProgressView() }
                        }
                    }
                }
                .scrollDisabled(true)
            } else if isEmpty {
                Text("No similar works found.")
                    .font(.footnote)
                    .foregroundStyle(.secondary)
            } else {
                content()
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.top, 8)
    }
}

private struct SimilarRowHeader<Trailing: View>: View {
    let title: String
    let trailing: Trailing

    var body: some View {
        HStack(alignment: .firstTextBaseline) {
            Text(title)
                .font(.subheadline.weight(.semibold))
                .foregroundStyle(.secondary)
                .lineLimit(1)
            Spacer(minLength: 8)
            trailing
        }
        .padding(.top, 4)
    }
}

private struct SimilarTile<Cover: View>: View {
    let title: String
    let pages: Int
    let fullColor: Bool
    let language: GalleryLanguageTag.Code?
    @ViewBuilder let cover: () -> Cover

    var body: some View {
        VStack(alignment: .leading, spacing: 5) {
            Color.clear
                .aspectRatio(0.7, contentMode: .fit)
                .overlay { cover() }
                .fullColorCorner(fullColor, size: 18)
                .languageCorner(language, size: 18)
                .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
                .overlay(alignment: .bottomTrailing) {
                    Text("\(pages)P")
                        .font(.caption2.weight(.semibold))
                        .padding(.horizontal, 5)
                        .padding(.vertical, 2)
                        .background(.black.opacity(0.6), in: Capsule())
                        .foregroundStyle(.white)
                        .padding(5)
                }
            Text(title)
                .font(.caption2)
                .lineLimit(2)
                .multilineTextAlignment(.leading)
                .frame(maxWidth: .infinity, alignment: .leading)
        }
        .frame(width: SimilarLayout.tileWidth)
        .contentShape(Rectangle())
    }
}
