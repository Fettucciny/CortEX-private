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

/// A release of the original app (CielDevApp/CortEX) newer than the one this build is based on.
struct UpstreamRelease {
    let tag: String
    let title: String
    let date: Date?
    let url: URL
    var isNewer: Bool { AppVersion.parse(tag) > AppVersion.number }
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

    // MARK: Original repo (CielDevApp/CortEX) releases

    static let upstreamDisabledKey = "upstreamCheckDisabled"
    private static let upstreamSkippedKey = "upstreamSkippedTag"
    private static let upstreamLastCheckKey = "upstreamLastCheck"

    static var isUpstreamDisabled: Bool {
        get { UserDefaults.standard.bool(forKey: upstreamDisabledKey) }
        set { UserDefaults.standard.set(newValue, forKey: upstreamDisabledKey) }
    }
    static func skipUpstream(_ tag: String) { UserDefaults.standard.set(tag, forKey: upstreamSkippedKey) }
    static func isUpstreamSkipped(_ tag: String) -> Bool {
        UserDefaults.standard.string(forKey: upstreamSkippedKey) == tag
    }

    /// Latest release of the original repo (GitHub API, no auth: 60 requests/hour per IP).
    /// `throttled` limits launch checks to one per hour.
    static func fetchUpstreamLatest(throttled: Bool = false) async -> UpstreamRelease? {
        let now = Date().timeIntervalSince1970
        if throttled, now - UserDefaults.standard.double(forKey: upstreamLastCheckKey) < 3600 { return nil }
        UserDefaults.standard.set(now, forKey: upstreamLastCheckKey)
        guard let url = URL(string: "https://api.github.com/repos/CielDevApp/CortEX/releases/latest") else { return nil }
        var req = URLRequest(url: url)
        req.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        req.timeoutInterval = 10
        guard let (data, _) = try? await URLSession.shared.data(for: req),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let tag = json["tag_name"] as? String else { return nil }
        let page = (json["html_url"] as? String).flatMap { URL(string: $0) }
            ?? URL(string: "https://github.com/CielDevApp/CortEX/releases/latest")!
        let date = (json["published_at"] as? String).flatMap { ISO8601DateFormatter().date(from: $0) }
        return UpstreamRelease(tag: tag, title: json["name"] as? String ?? tag, date: date, url: page)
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
    @State private var upstream: UpstreamRelease?
    @State private var showUpstream = false

    func body(content: Content) -> some View {
        content
            .task {
                // own build (SideStore source) and the original repo, checked together
                async let own = Self.ownUpdateIfEnabled()
                async let original = Self.upstreamIfEnabled()
                let i = await own
                let u = await original
                if let u, u.isNewer, !UpdateChecker.isUpstreamSkipped(u.tag) { upstream = u }
                if let i, i.isNewer, !UpdateChecker.isSkipped(i.tag) {
                    info = i
                    show = true            // the original-repo notice follows when this closes
                } else if upstream != nil {
                    showUpstream = true
                }
            }
            .onChange(of: show) { _, isShown in
                if !isShown, upstream != nil {
                    DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) { showUpstream = true }
                }
            }
            .alert("Original Cort:EX has a new release", isPresented: $showUpstream, presenting: upstream) { u in
                Button("View release") { UpdateChecker.open(u.url) }
                Button("Skip this version") { UpdateChecker.skipUpstream(u.tag) }
                Button("Later", role: .cancel) {}
            } message: { u in
                Text(upstreamMessage(u))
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

    private static func ownUpdateIfEnabled() async -> UpdateInfo? {
        guard !UpdateChecker.isDisabled else { return nil }
        return await UpdateChecker.fetchLatest()
    }

    private static func upstreamIfEnabled() async -> UpstreamRelease? {
        guard !UpdateChecker.isUpstreamDisabled else { return nil }
        return await UpdateChecker.fetchUpstreamLatest(throttled: true)
    }

    private func upstreamMessage(_ u: UpstreamRelease) -> String {
        var lines = ["\(u.tag) was released in the original repo (CielDevApp/CortEX)"]
        if let d = u.date { lines[0] += " on \(d.formatted(date: .abbreviated, time: .omitted))" }
        lines[0] += "."
        if u.title != u.tag { lines.append(u.title) }
        lines.append("Your build is based on \(AppVersion.releaseTag), so its changes aren't in your build yet.")
        return lines.joined(separator: "\n\n")
    }
}
