import Foundation
import Security

/// Automatic backup of the logins kept in the keychain (user's request 2026-12-23): E-Hentai's cookies
/// (ipb_member_id, ipb_pass_hash, igneous), nhentai's API key, token and cookies, and the saved nhentai
/// username and password.
///
/// - Each time the app goes to the background (and at launch) the current logins are written to a file in
///   Application Support, and, if the user picked one, to a folder outside the app (iCloud Drive), which
///   survives deleting the app. The file mirrors the keychain: logging out removes the login from it too.
/// - The keychain items are device-only, and they disappear when SideStore re-signs the app under another
///   team. A marker item in its own keychain service tells that apart from a logout: when the marker is
///   gone but a backup exists, launch puts the logins back.
/// - A backup file from the folder can be restored by hand after reinstalling (Settings → Login backup).
///
/// Values are never logged. The file isn't encrypted (a key kept in the keychain would be lost with it).
nonisolated enum LoginBackup {

    struct Snapshot: Codable, Equatable {
        var version = 1
        var savedAt = Date()
        /// keychain items of KeychainService (E-Hentai + saved nhentai username / password)
        var eh: [String: String] = [:]
        /// keychain items of NhentaiCookieManager
        var nh: [String: String] = [:]

        var isEmpty: Bool { eh.isEmpty && nh.isEmpty }

        static func == (a: Snapshot, b: Snapshot) -> Bool { a.eh == b.eh && a.nh == b.nh }
    }

    static let ehKeys = ["ipb_member_id", "ipb_pass_hash", "igneous", "nh_username", "nh_password"]
    static let nhKeys = NhentaiCookieManager.backupKeys

    static let fileName = "CortEX-logins.json"
    private static let folderBookmarkKey = "loginBackup.folderBookmark"
    private static let markerService = "com.kanayayuutou.CortEX.loginBackup"
    private static let markerAccount = "marker"

    // MARK: - Current logins

    static func current() -> Snapshot {
        var s = Snapshot()
        for key in ehKeys {
            if let v = KeychainService.load(key: key), !v.isEmpty, !(key == "igneous" && v == "mystery") { s.eh[key] = v }
        }
        for key in nhKeys {
            if let v = NhentaiCookieManager.backupValue(forKey: key), !v.isEmpty { s.nh[key] = v }
        }
        return s
    }

    /// Writes the logins into the keychain (all of them, replacing what's there for those keys)
    static func apply(_ s: Snapshot) {
        for (key, value) in s.eh where ehKeys.contains(key) { KeychainService.save(key: key, value: value) }
        for (key, value) in s.nh where nhKeys.contains(key) { NhentaiCookieManager.restoreBackupValue(value, forKey: key) }
        setMarker()
    }

    // MARK: - Automatic

    /// At launch, before anything reads the logins: put them back if the keychain lost them.
    static func restoreIfKeychainLost() {
        #if !targetEnvironment(macCatalyst)
        guard !hasMarker() else { return }
        guard let saved = load(from: localFile), !saved.isEmpty else {
            setMarker()
            return
        }
        let now = current()
        // only fill what's missing: never overwrite a login made since
        var fill = Snapshot()
        fill.eh = saved.eh.filter { now.eh[$0.key] == nil }
        fill.nh = saved.nh.filter { now.nh[$0.key] == nil }
        apply(fill)
        LogManager.shared.log("LoginBackup", "keychain was empty: restored \(fill.eh.count) E-H + \(fill.nh.count) nh items from the backup of \(saved.savedAt)")
        #endif
    }

    /// Writes the backup when the logins changed since the last one (local file + chosen folder)
    static func update() {
        #if !targetEnvironment(macCatalyst)
        setMarker()
        let now = current()
        let previous = load(from: localFile)
        if let previous, previous == now { return }
        if previous == nil && now.isEmpty { return }
        write(now, to: localFile)
        writeToFolder(now)
        LogManager.shared.log("LoginBackup", "saved \(now.eh.count) E-H + \(now.nh.count) nh items")
        #endif
    }

    /// Full reset: the backup goes too (or launch would bring the logins back)
    static func deleteAll() {
        try? FileManager.default.removeItem(at: localFile)
        deleteMarker()
        UserDefaults.standard.removeObject(forKey: folderBookmarkKey)
    }

    static var lastBackupDate: Date? { load(from: localFile)?.savedAt }

    // MARK: - Folder outside the app

    /// Folder picked by the user (security-scoped bookmark)
    static var folderURL: URL? {
        guard let data = UserDefaults.standard.data(forKey: folderBookmarkKey) else { return nil }
        var stale = false
        guard let url = try? URL(resolvingBookmarkData: data, options: [], relativeTo: nil, bookmarkDataIsStale: &stale) else { return nil }
        if stale, let fresh = try? url.bookmarkData() { UserDefaults.standard.set(fresh, forKey: folderBookmarkKey) }
        return url
    }

    /// Remembers the folder and writes a backup there now. Call with access to `url` already started.
    static func setFolder(_ url: URL) throws {
        let data = try url.bookmarkData()
        UserDefaults.standard.set(data, forKey: folderBookmarkKey)
        writeToFolder(current())
    }

    static func clearFolder() {
        UserDefaults.standard.removeObject(forKey: folderBookmarkKey)
    }

    /// Reads a backup file picked by the user and puts its logins in the keychain
    static func restore(fromFile url: URL) throws -> Snapshot {
        let accessing = url.startAccessingSecurityScopedResource()
        defer { if accessing { url.stopAccessingSecurityScopedResource() } }
        var readError: Error?
        var data: Data?
        NSFileCoordinator().coordinate(readingItemAt: url, options: [], error: nil) { u in
            do { data = try Data(contentsOf: u) } catch { readError = error }
        }
        if let readError { throw readError }
        guard let data else { throw CocoaError(.fileReadUnknown) }
        let s = try decoder.decode(Snapshot.self, from: data)
        guard !s.isEmpty else { throw CocoaError(.fileReadCorruptFile) }
        apply(s)
        write(current(), to: localFile)
        LogManager.shared.log("LoginBackup", "restored \(s.eh.count) E-H + \(s.nh.count) nh items from a file")
        return s
    }

    private static func writeToFolder(_ s: Snapshot) {
        guard let folder = folderURL else { return }
        let accessing = folder.startAccessingSecurityScopedResource()
        defer { if accessing { folder.stopAccessingSecurityScopedResource() } }
        let target = folder.appendingPathComponent(fileName)
        guard let data = try? encoder.encode(s) else { return }
        var coordError: NSError?
        NSFileCoordinator().coordinate(writingItemAt: target, options: .forReplacing, error: &coordError) { u in
            do {
                try data.write(to: u, options: .atomic)
            } catch {
                LogManager.shared.log("LoginBackup", "folder write failed: \(error.localizedDescription)")
            }
        }
        if let coordError { LogManager.shared.log("LoginBackup", "folder write failed: \(coordError.localizedDescription)") }
    }

    // MARK: - Local file

    private static var localFile: URL {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        let dir = base.appendingPathComponent("LoginBackup", isDirectory: true)
        if !FileManager.default.fileExists(atPath: dir.path) {
            try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        }
        return dir.appendingPathComponent(fileName)
    }

    private static let encoder: JSONEncoder = {
        let e = JSONEncoder()
        e.dateEncodingStrategy = .iso8601
        e.outputFormatting = [.prettyPrinted, .sortedKeys]
        return e
    }()

    private static let decoder: JSONDecoder = {
        let d = JSONDecoder()
        d.dateDecodingStrategy = .iso8601
        return d
    }()

    private static func load(from url: URL) -> Snapshot? {
        guard let data = try? Data(contentsOf: url) else { return nil }
        return try? decoder.decode(Snapshot.self, from: data)
    }

    private static func write(_ s: Snapshot, to url: URL) {
        guard let data = try? encoder.encode(s) else { return }
        do {
            #if os(iOS)
            try data.write(to: url, options: [.atomic, .completeFileProtectionUntilFirstUserAuthentication])
            #else
            try data.write(to: url, options: .atomic)
            #endif
        } catch {
            LogManager.shared.log("LoginBackup", "write failed: \(error.localizedDescription)")
        }
    }

    // MARK: - Keychain marker

    private static var markerQuery: [String: Any] {
        [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: markerService,
            kSecAttrAccount as String: markerAccount,
        ]
    }

    private static func hasMarker() -> Bool {
        var q = markerQuery
        q[kSecReturnData as String] = false
        q[kSecMatchLimit as String] = kSecMatchLimitOne
        return SecItemCopyMatching(q as CFDictionary, nil) == errSecSuccess
    }

    private static func setMarker() {
        guard !hasMarker() else { return }
        var item = markerQuery
        item[kSecValueData as String] = Data("1".utf8)
        item[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        SecItemAdd(item as CFDictionary, nil)
    }

    private static func deleteMarker() {
        SecItemDelete(markerQuery as CFDictionary)
    }
}
