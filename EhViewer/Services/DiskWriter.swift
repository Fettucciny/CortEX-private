import Foundation

/// Saves small JSON files one after another, each swapped in whole: a save cut short by iOS leaves the old file,
/// and two quick saves can't mix or land in the wrong order.
nonisolated enum DiskWriter {
    private static let queue = DispatchQueue(label: "diskwriter", qos: .utility)

    /// "Reset All Data": the app's folders in Documents, after any save still waiting
    static func deleteAppFolders() {
        queue.async {
            let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
            for name in ["EhViewer", "CortEX"] {
                try? FileManager.default.removeItem(at: docs.appendingPathComponent(name))
            }
            // the running app still saves here
            try? FileManager.default.createDirectory(at: docs.appendingPathComponent("EhViewer"), withIntermediateDirectories: true)
        }
    }

    static func save<T: Encodable & Sendable>(_ value: T, to url: URL) {
        queue.async {
            do {
                try JSONEncoder().encode(value).write(to: url, options: .atomic)
            } catch {
                LogManager.shared.log("Disk", "save failed: \(url.lastPathComponent): \(error.localizedDescription)")
            }
        }
    }
}
