import Foundation
import Combine
#if canImport(UIKit)
import UIKit
import QuartzCore
#endif

struct LogEntry: Identifiable {
    let id = UUID()
    let timestamp: Date
    let category: String
    let message: String

    var timeString: String {
        Self.formatter.string(from: timestamp)
    }

    private static let formatter: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "HH:mm:ss.SSS"
        return f
    }()
}

/// isolation 方針 (A2-c, 2026-06-11):
/// - 型としては @MainActor (UI が観察する @Published logs / CADisplayLink frame monitor)
/// - log() / appendToFile() は「あらゆるスレッドから呼ばれて呼び出し元スレッドで動く」
///   のが既存契約なので nonisolated。logs への反映は従来通り main へホップ。
/// - ファイル書込は fileQueue 直列で保護 (従来のまま)。
@MainActor
final class LogManager: ObservableObject {
    static let shared = LogManager()

    @Published var logs: [LogEntry] = []
    private let maxEntries = 1000
    /// 初回ログ判定。nonisolated な log() から無保護アクセス (従来の暗黙時代と同じ。
    /// 最悪でも Device/Build 行の重複出力どまりなので許容)
    nonisolated(unsafe) private var oldFilesChecked = false
    nonisolated(unsafe) private var headerLogged = false

    /// ファイル書き出し用キュー + パス
    private let fileQueue = DispatchQueue(label: "logmanager.file", qos: .utility)
    private lazy var logFileURL: URL = {
        let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
        let url = docs.appendingPathComponent("ehviewer.log")
        // 起動時: 前回ログを prev へ退避してから新規開始（太りすぎ防止 + クラッシュ後の証拠保全）。
        // OOM/jetsam で落ちると直前セッションのログが唯一の手掛かりになるため、削除せず 1 世代残す。
        let prev = docs.appendingPathComponent("ehviewer.prev.log")
        // Builds up to 1.0.59 wrote E-Hentai cookie values to these files: delete them once.
        let purgedKey = "log.cookieValuesPurged.v1"
        if !UserDefaults.standard.bool(forKey: purgedKey) {
            for old in [url, prev, docs.appendingPathComponent("ehviewer.log.old")] {
                try? FileManager.default.removeItem(at: old)
            }
            UserDefaults.standard.set(true, forKey: purgedKey)
        }
        if FileManager.default.fileExists(atPath: url.path) {
            try? FileManager.default.removeItem(at: prev)
            try? FileManager.default.moveItem(at: url, to: prev)
        }
        FileManager.default.createFile(atPath: url.path, contents: nil)
        return url
    }()
    /// 外部から log パス取得（デバッグ用）
    static var currentLogPath: String { shared.logFileURL.path }

    nonisolated var isEnabled: Bool {
        UserDefaults.standard.bool(forKey: UDKey.debugLogEnabled)
    }

    /// フォーマット済み1行をファイル末尾に append (どのスレッドからでも可、書込は fileQueue 直列)
    nonisolated private func appendToFile(_ line: String) {
        fileQueue.async { [weak self] in
            guard let self else { return }
            guard let data = (line + "\n").data(using: .utf8),
                  let handle = try? FileHandle(forWritingTo: self.logFileURL) else {
                return
            }
            defer { try? handle.close() }
            handle.seekToEndOfFile()
            handle.write(data)
        }
    }

    /// DateFormatter は iOS 7+ でスレッドセーフ。nonisolated な log() から使うため (unsafe) 明示
    nonisolated(unsafe) private static let timeFormatter: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "HH:mm:ss.SSS"
        return f
    }()

    /// 実行端末情報を取得
    nonisolated static var deviceSignature: String {
        #if canImport(UIKit)
        let device = UIDevice.current
        let modelName = UIDevice.deviceModelName() ?? device.model
        return "\(modelName) \(device.systemName) \(device.systemVersion)"
        #elseif canImport(AppKit)
        return "macOS \(ProcessInfo.processInfo.operatingSystemVersionString)"
        #else
        return "Unknown"
        #endif
    }

    /// どのスレッドから呼んでも呼び出し元スレッドで実行される (既存契約の明示化)。
    /// @Published logs への反映だけ main へホップ。
    nonisolated func log(_ category: String, _ message: String) {
        // Favorites / login trace is always kept (shown under Favorites → Sync log), even with debug logging off
        SyncDiagnostics.record(category, message)
        // 初回ログ時に端末情報 + ビルドタグを先に出力
        // The file is visible in the Files app and holds searches and titles: written only with logging on.
        let enabled = isEnabled
        if !oldFilesChecked {
            oldFilesChecked = true
            if !enabled { deleteFiles() }
        }
        guard enabled else { return }

        if !headerLogged {
            headerLogged = true
            let sig = Self.deviceSignature
            print("[Device] \(sig)")
            print("[Build] \(BuildInfo.tag)")
            appendToFile("[Device] \(sig)")
            appendToFile("[Build] \(BuildInfo.tag)")
            let dev = LogEntry(timestamp: Date(), category: "Device", message: sig)
            let build = LogEntry(timestamp: Date(), category: "Build", message: BuildInfo.tag)
            DispatchQueue.main.async {
                self.logs.append(dev)
                self.logs.append(build)
            }
        }
        // per-line の print() は廃止 (2026-06-10): 実機の stdout は OS ログパイプ同期書込で
        // main をブロックし得るリスクの割に、実運用のログ確認は全てファイル経由 (devicectl pull)。
        // Xcode コンソールが必要な場合のみ一時的に復活させること。
        // print("[\(category)] \(message)")
        let timeStr = Self.timeFormatter.string(from: Date())
        appendToFile("[\(timeStr)] [\(category)] \(message)")

        let entry = LogEntry(timestamp: Date(), category: category, message: message)
        DispatchQueue.main.async {
            self.logs.append(entry)
            if self.logs.count > self.maxEntries {
                self.logs.removeFirst(self.logs.count - self.maxEntries)
            }
        }
    }

    func clear() {
        logs.removeAll()
    }

    nonisolated func deleteFiles() {
        fileQueue.async {
            let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
            for name in ["ehviewer.log", "ehviewer.prev.log", "ehviewer.log.old"] {
                try? FileManager.default.removeItem(at: docs.appendingPathComponent(name))
            }
        }
    }

    // MARK: - Frame Drop Monitor

    #if canImport(UIKit)
    private var frameLink: CADisplayLink?
    private var lastFrameTime: CFTimeInterval = 0
    private var frameDropCount = 0
    private var goodFrameCount = 0

    func startFrameMonitor() {
        guard isEnabled, frameLink == nil else { return }
        let link = CADisplayLink(target: self, selector: #selector(frameCallback))
        link.add(to: .main, forMode: .common)
        frameLink = link
        lastFrameTime = 0
        log("Perf", "frameMonitor: started")
    }

    func stopFrameMonitor() {
        frameLink?.invalidate()
        frameLink = nil
        if frameDropCount > 0 || goodFrameCount > 0 {
            log("Perf", "frameMonitor: stopped (drops=\(frameDropCount) good=\(goodFrameCount))")
        }
        frameDropCount = 0
        goodFrameCount = 0
    }

    @objc private func frameCallback(_ link: CADisplayLink) {
        let now = link.timestamp
        if lastFrameTime > 0 {
            let dt = now - lastFrameTime
            let fps = 1.0 / dt
            if dt > 0.025 { // 40fps未満 = ドロップ
                frameDropCount += 1
                log("Perf", "frameDrop: \(Int(fps))fps (\(Int(dt * 1000))ms) drops=\(frameDropCount)")
            } else {
                goodFrameCount += 1
            }
        }
        lastFrameTime = now
    }
    #endif

    func allText() -> String {
        let header = "[Device] \(Self.deviceSignature)"
        let body = logs.map { "[\($0.timeString)] [\($0.category)] \($0.message)" }.joined(separator: "\n")
        return "\(header)\n\(body)"
    }
}

#if canImport(UIKit)
extension UIDevice {
    /// sysctl から hw.machine (e.g. "iPhone14,5", "iPad14,1") を取得して、
    /// 可能なら可読モデル名に変換
    nonisolated static func deviceModelName() -> String? {
        var systemInfo = utsname()
        uname(&systemInfo)
        let identifier = withUnsafePointer(to: &systemInfo.machine) {
            $0.withMemoryRebound(to: CChar.self, capacity: 1) {
                String(validatingCString: $0)
            }
        }
        return identifier
    }
}
#endif

/// Limits concurrent reader image processing (person segmentation, CoreML upscaling, filters).
actor PageFilterGate {
    static let shared = PageFilterGate(limit: 2)
    private let limit: Int
    private var running = 0
    private var waiters: [CheckedContinuation<Void, Never>] = []

    init(limit: Int) { self.limit = limit }

    func acquire() async {
        if running < limit {
            running += 1
            return
        }
        await withCheckedContinuation { waiters.append($0) }
    }

    func release() {
        if waiters.isEmpty {
            running = max(0, running - 1)
        } else {
            waiters.removeFirst().resume()  // hand the slot over
        }
    }
}

/// Always-on ring buffer of favorites / nhentai login messages, so a failed sync can be inspected
/// in the app (Favorites → Sync log) without turning on debug logging. No cookie or token values
/// are logged by those categories, only names, lengths and HTTP statuses.
nonisolated enum SyncDiagnostics {
    private static let categories: Set<String> = ["nhFav", "nhBridge", "nhAuth", "BioAuth", "ForYou", "nhLoad", "Translation"]
    private static let lock = NSLock()
    nonisolated(unsafe) private static var lines: [String] = []
    private static let maxLines = 400
    private static let formatter: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "HH:mm:ss"
        return f
    }()

    static func record(_ category: String, _ message: String) {
        guard categories.contains(category) else { return }
        lock.lock(); defer { lock.unlock() }
        lines.append("\(formatter.string(from: Date())) [\(category)] \(message)")
        if lines.count > maxLines { lines.removeFirst(lines.count - maxLines) }
    }

    static func snapshot() -> String {
        lock.lock(); defer { lock.unlock() }
        let header = "Build: \(BuildInfo.tag)"
        return ([header] + lines).joined(separator: "\n")
    }

    static func clear() {
        lock.lock(); defer { lock.unlock() }
        lines.removeAll()
    }
}
