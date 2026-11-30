import SwiftUI
#if canImport(UIKit)
import UIKit
#endif

/// App version. This fork is built by CI as `1.0.<run number>` (CFBundleShortVersionString) with the
/// run number as CFBundleVersion, and published to the SideStore source below.
/// `releaseTag` is the upstream CortEX release this fork is based on.
nonisolated enum AppVersion {
    static let releaseTag = "v02a-f47"

    /// Installed version, e.g. "1.0.28"
    static var installed: String {
        Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "1.0"
    }
    /// Installed build number (CI run number), e.g. 28
    static var build: Int {
        Int(Bundle.main.object(forInfoDictionaryKey: "CFBundleVersion") as? String ?? "") ?? 0
    }
    static var displayName: String {
        "Cort:EX \(installed) (based on \(releaseTag.replacingOccurrences(of: "v02a-f", with: "ver.02a f")))"
    }

    /// Upstream tag parsing, kept for anything still comparing upstream tags. "v02a-f11.1" → 11.1
    static var number: Double { parse(releaseTag) }
    static func parse(_ tag: String) -> Double {
        guard let r = tag.range(of: "f", options: .backwards) else { return 0 }
        let s = tag[r.upperBound...].prefix { $0.isNumber || $0 == "." }
        return Double(s) ?? 0
    }
}

struct UpdateInfo {
    /// Version string from the source, e.g. "1.0.31"
    let tag: String
    let build: Int
    let url: URL
    var isNewer: Bool { build > AppVersion.build }
}

/// Checks the user's SideStore source (public CortEX-builds repo) for a newer build. Light polling only.
@MainActor
enum UpdateChecker {
    private static let disabledKey = "updateCheckDisabled"
    private static let skippedKey = "updateSkippedTag"

    static let sourceURL = URL(string: "https://raw.githubusercontent.com/Fettucciny/CortEX-builds/main/source.json")!
    static let buildsPage = URL(string: "https://github.com/Fettucciny/CortEX-builds")!
    /// Opens the SideStore app (it lists the update under My Apps)
    static let sideStoreURL = URL(string: "sidestore://")!

    static var isDisabled: Bool {
        get { UserDefaults.standard.bool(forKey: disabledKey) }
        set { UserDefaults.standard.set(newValue, forKey: disabledKey) }
    }
    static func skip(_ tag: String) { UserDefaults.standard.set(tag, forKey: skippedKey) }
    static func isSkipped(_ tag: String) -> Bool {
        UserDefaults.standard.string(forKey: skippedKey) == tag
    }

    /// Latest build listed in the SideStore source (nil on failure).
    static func fetchLatest() async -> UpdateInfo? {
        var req = URLRequest(url: sourceURL)
        req.timeoutInterval = 10
        req.cachePolicy = .reloadIgnoringLocalCacheData
        guard let (data, _) = try? await URLSession.shared.data(for: req),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let app = (json["apps"] as? [[String: Any]])?.first else { return nil }
        let latest = (app["versions"] as? [[String: Any]])?.first
        guard let version = (latest?["version"] as? String) ?? (app["version"] as? String) else { return nil }
        let build = Int((latest?["buildVersion"] as? String) ?? "")
            ?? Int(version.split(separator: ".").last ?? "") ?? 0
        return UpdateInfo(tag: version, build: build, url: sideStoreURL)
    }

    /// Opens SideStore; falls back to the builds page if SideStore isn't installed.
    @MainActor static func open(_ url: URL) {
        #if canImport(UIKit)
        UIApplication.shared.open(url, options: [:]) { ok in
            if !ok, url != buildsPage {
                Task { @MainActor in UIApplication.shared.open(buildsPage, options: [:], completionHandler: nil) }
            }
        }
        #endif
    }
}

/// Launch-time update prompt. Applied to ContentView with .modifier.
struct UpdateCheckModifier: ViewModifier {
    @State private var info: UpdateInfo?
    @State private var show = false

    func body(content: Content) -> some View {
        content
            .task {
                guard !UpdateChecker.isDisabled else { return }
                if let i = await UpdateChecker.fetchLatest(), i.isNewer, !UpdateChecker.isSkipped(i.tag) {
                    info = i
                    show = true
                }
            }
            .alert("A new version is available", isPresented: $show, presenting: info) { i in
                Button("Open SideStore") { UpdateChecker.open(i.url) }
                Button("Skip this version") { UpdateChecker.skip(i.tag) }
                Button("Never check again", role: .destructive) { UpdateChecker.isDisabled = true }
                Button("Later", role: .cancel) {}
            } message: { i in
                Text("Cort:EX \(i.tag) is available in SideStore (My Apps → Update).\nInstalled: \(AppVersion.installed)")
            }
    }
}
