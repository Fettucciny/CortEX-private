import SwiftUI
#if canImport(UIKit)
import UIKit
#endif

/// Which kind of screen the app is on, for the iPhone Duo (a foldable). See docs/DESIGN-IPHONE-DUO.md.
///
/// The Duo's outer screen is 466 × 678 pt; its inner screen about 669 × 951 pt. Flat iPhones are at most 440 pt on
/// their short side (Pro Max), so a phone window with a short side of 560 or more is the inner screen. The Duo
/// reports the phone idiom on both screens and moves the app between them when it folds, so never decide this by
/// the model, the idiom alone or the orientation. An iPad never counts.
enum ScreenKind: Equatable {
    case phone       // flat iPhones and the Duo's outer screen
    case foldInner   // the Duo's inner screen

    static let innerShortSide: CGFloat = 560

    static func of(_ size: CGSize) -> ScreenKind {
        #if canImport(UIKit) && !targetEnvironment(macCatalyst)
        guard UIDevice.current.userInterfaceIdiom == .phone, size.width > 0, size.height > 0 else { return .phone }
        return min(size.width, size.height) >= innerShortSide ? .foldInner : .phone
        #else
        return .phone
        #endif
    }

    /// Columns for the scrolling cover walls (lock screen, Favorites wallpaper) of a view `size` big: 4 as on an
    /// iPhone, more on the Duo's inner screen so the covers stay the iPhone's size (6 upright, 9 sideways).
    static func wallColumns(for size: CGSize) -> Int {
        guard of(size) == .foldInner else { return 4 }
        return max(4, Int(size.width / (393 / 4)))
    }

    #if canImport(UIKit)
    /// The window's size as last measured at the root (`measuresWindowSize` in ContentView); readable from any thread.
    nonisolated(unsafe) static var lastWindowSize: CGSize = .zero

    /// Use this instead of `UIScreen.main.bounds` for layout: on the iPhone Duo, UIScreen.main can be the other
    /// screen and goes stale when the phone folds or unfolds. Falls back to UIScreen.main before the first layout.
    static var windowBounds: CGRect {
        let s = lastWindowSize
        if s.width > 0, s.height > 0 { return CGRect(origin: .zero, size: s) }
        return UIScreen.main.bounds
    }

    /// The size of the app's key window right now (for code outside the view tree, such as the page controller).
    static var currentWindowSize: CGSize {
        let scenes = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }
        let scene = scenes.first { $0.activationState == .foregroundActive } ?? scenes.first
        let window = scene?.windows.first { $0.isKeyWindow } ?? scene?.windows.first
        return window?.bounds.size ?? .zero
    }

    /// True on an iPad and on the Duo's inner screen: the screens big enough for two-page spreads in landscape.
    static var isLargeScreen: Bool {
        UIDevice.current.userInterfaceIdiom == .pad || of(currentWindowSize) == .foldInner
    }
    #endif
}

extension EnvironmentValues {
    /// The whole window's size (safe areas included), set once at the root in `ContentView`.
    @Entry var windowSize: CGSize = .zero
}

extension View {
    /// Measures the window this view fills (safe areas included) and hands it down as `\.windowSize`.
    func measuresWindowSize(_ size: Binding<CGSize>) -> some View {
        self
            .background {
                GeometryReader { geo in
                    Color.clear
                        .onAppear { Self.store(geo.size, in: size) }
                        .onChange(of: geo.size) { _, new in Self.store(new, in: size) }
                }
                .ignoresSafeArea()
            }
            .environment(\.windowSize, size.wrappedValue)
    }

    private static func store(_ new: CGSize, in size: Binding<CGSize>) {
        size.wrappedValue = new
        #if canImport(UIKit)
        ScreenKind.lastWindowSize = new
        #endif
    }

    /// The unfold animation (rule 5): each time `trigger` changes, the page opens out from the middle and a soft
    /// light runs from the crease to both edges. Off with Reduce Motion (`enabled` false).
    func unfoldEffect(trigger: Int, enabled: Bool) -> some View {
        modifier(UnfoldEffect(trigger: trigger, enabled: enabled))
    }
}

struct UnfoldEffect: ViewModifier {
    let trigger: Int
    let enabled: Bool

    func body(content: Content) -> some View {
        content
            .keyframeAnimator(initialValue: CGFloat(1), trigger: trigger) { view, scale in
                view.scaleEffect(enabled ? scale : 1, anchor: .center)
            } keyframes: { _ in
                KeyframeTrack {
                    MoveKeyframe(0.94)
                    SpringKeyframe(1, duration: 0.55, spring: .init(duration: 0.55, bounce: 0.16))
                }
            }
            .overlay { if enabled && trigger > 0 { CreaseLight(trigger: trigger) } }
    }
}

/// A soft vertical light at the crease that widens to both edges and fades, each time `trigger` changes.
struct CreaseLight: View {
    let trigger: Int

    var body: some View {
        LinearGradient(colors: [.clear, .white.opacity(0.22), .white.opacity(0.12), .clear],
                       startPoint: .leading, endPoint: .trailing)
            .keyframeAnimator(initialValue: CGFloat(1), trigger: trigger) { light, t in
                light
                    .scaleEffect(x: max(0.02, t), y: 1, anchor: .center)
                    .opacity(Double(1 - t))
            } keyframes: { _ in
                KeyframeTrack {
                    MoveKeyframe(0)
                    CubicKeyframe(1, duration: 0.8)
                }
            }
            .ignoresSafeArea()
            .allowsHitTesting(false)
            .accessibilityHidden(true)
    }
}
