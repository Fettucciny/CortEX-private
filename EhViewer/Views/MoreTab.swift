import SwiftUI

// iPhone Duo (docs/DESIGN-IPHONE-DUO.md): the tab bar holds at most five tabs. An iPhone folded the rest into the
// system's "More" tab by itself, but the Duo's inner screen showed all eight in one squeezed bar, so the less used
// pages live here on every screen.

enum MorePage: Int, CaseIterable, Identifiable {
    case history, characters, settings, wishlist

    var id: Int { rawValue }

    var title: String {
        switch self {
        case .history: "History"
        case .characters: "Favorite Character Management"
        case .settings: "Settings"
        case .wishlist: "Wishlist"
        }
    }

    var systemImage: String {
        switch self {
        case .history: "clock.arrow.circlepath"
        case .characters: "person.2.fill"
        case .settings: "gearshape.fill"
        case .wishlist: "bookmark.fill"
        }
    }
}

extension EnvironmentValues {
    /// Set while a page is open from the More tab: goes back to the More list.
    @Entry var moreBack: (() -> Void)? = nil
}

struct MoreTab: View {
    @Binding var page: MorePage?
    @ObservedObject var authVM: AuthViewModel

    var body: some View {
        if let page {
            pageView(page)
                .environment(\.moreBack, backAction)
        } else {
            menu
        }
    }

    @ViewBuilder
    private func pageView(_ item: MorePage) -> some View {
        switch item {
        case .history: HistoryView()
        case .characters: CharacterManagementTab()
        case .settings: SettingsView(authVM: authVM)
        case .wishlist: WishlistView()
        }
    }

    private var backAction: (() -> Void)? {
        let page = $page
        return { page.wrappedValue = nil }
    }

    private var menu: some View {
        NavigationStack {
            List(MorePage.allCases) { item in
                Button {
                    page = item
                } label: {
                    HStack {
                        Label(item.title, systemImage: item.systemImage)
                        Spacer()
                        Image(systemName: "chevron.right")
                            .font(.footnote.weight(.semibold))
                            .foregroundStyle(.tertiary)
                    }
                    .contentShape(Rectangle())
                }
                .foregroundStyle(.primary)
            }
            .navigationTitle("More")
        }
    }
}

extension View {
    /// A page that can be opened from the More tab puts this on its root view (inside its NavigationStack):
    /// it adds a "More" back button while the page is shown there.
    func moreBackButton() -> some View { modifier(MoreBackButton()) }
}

private struct MoreBackButton: ViewModifier {
    @Environment(\.moreBack) private var moreBack

    func body(content: Content) -> some View {
        content.toolbar {
            if let moreBack {
                ToolbarItem(placement: .topBarLeading) {
                    Button(action: moreBack) {
                        Label("More", systemImage: "chevron.backward")
                    }
                }
            }
        }
    }
}
