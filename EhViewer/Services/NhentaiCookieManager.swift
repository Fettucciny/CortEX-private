import Foundation
import Security

extension Notification.Name {
    /// nhentai のログイン状態 (cookie 保存 / 削除) が変化した
    static let nhentaiLoginStateChanged = Notification.Name("Cortex.nhentaiLoginStateChanged")
}

/// nhentai用Cookie管理（E-Hentaiとは完全分離）
/// 可変状態なし (Keychain / FileManager は thread-safe) → nonisolated
/// (nonisolated な NhentaiClient から同期で呼ばれる)。
nonisolated enum NhentaiCookieManager: Sendable {
    private static let service = "com.kanayayuutou.CortEX.nhentai"

    // MARK: - Keychain操作

    /// Mac Catalyst は sandbox OFF + file-based keychain で動作。
    /// kSecUseDataProtectionKeychain は付けない (entitlement 必須化で -34018 になるため)。
    private static func baseQuery(key: String) -> [String: Any] {
        return [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: key,
        ]
    }

    /// Catalyst 用フォールバックファイル保存先 (Documents/EhViewer/nh_creds/)
    private static var fallbackDir: URL {
        let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
        let dir = docs.appendingPathComponent("EhViewer/nh_creds", isDirectory: true)
        if !FileManager.default.fileExists(atPath: dir.path) {
            try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        }
        return dir
    }

    private static func fallbackFile(_ key: String) -> URL {
        fallbackDir.appendingPathComponent("\(key).dat")
    }

    private static func save(key: String, value: String) {
        #if targetEnvironment(macCatalyst)
        try? value.write(to: fallbackFile(key), atomically: true, encoding: .utf8)
        #else
        guard let data = value.data(using: .utf8) else { return }
        let query: [String: Any] = baseQuery(key: key)
        // readable while the phone is locked, like the E-Hentai items (background downloads, login backup)
        let access = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        let update: [String: Any] = [kSecValueData as String: data, kSecAttrAccessible as String: access]
        var status = SecItemUpdate(query as CFDictionary, update as CFDictionary)
        if status == errSecItemNotFound {
            var newItem = query
            newItem[kSecValueData as String] = data
            newItem[kSecAttrAccessible as String] = access
            status = SecItemAdd(newItem as CFDictionary, nil)
        } else if status != errSecSuccess {
            SecItemDelete(query as CFDictionary)
            var newItem = query
            newItem[kSecValueData as String] = data
            newItem[kSecAttrAccessible as String] = access
            SecItemAdd(newItem as CFDictionary, nil)
        }
        #endif
    }

    private static func load(key: String) -> String? {
        #if targetEnvironment(macCatalyst)
        return try? String(contentsOf: fallbackFile(key), encoding: .utf8)
        #else
        var query: [String: Any] = baseQuery(key: key)
        query[kSecReturnData as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: AnyObject?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        guard status == errSecSuccess, let data = result as? Data else { return nil }
        return String(data: data, encoding: .utf8)
        #endif
    }

    private static func delete(key: String) {
        #if targetEnvironment(macCatalyst)
        try? FileManager.default.removeItem(at: fallbackFile(key))
        #else
        let query: [String: Any] = baseQuery(key: key)
        SecItemDelete(query as CFDictionary)
        #endif
    }

    // MARK: - Login backup (LoginBackup.swift)

    /// every login item this manager keeps
    static let backupKeys = ["nh_cookies", "nh_api_token", "nh_auth_cookies", "nh_api_key"]

    static func backupValue(forKey key: String) -> String? {
        guard backupKeys.contains(key) else { return nil }
        return load(key: key)
    }

    static func restoreBackupValue(_ value: String, forKey key: String) {
        guard backupKeys.contains(key) else { return }
        save(key: key, value: value)
        NotificationCenter.default.post(name: .nhentaiLoginStateChanged, object: nil)
    }

    // MARK: - Cookie管理

    static func saveCookies(_ cookieString: String) {
        save(key: "nh_cookies", value: cookieString)
        // 旧版が UserDefaults に平文バックアップしていた残骸を掃除
        // (session cookie の平文保存はセキュリティ上の問題のため廃止)
        UserDefaults.standard.removeObject(forKey: UDKey.lastNhCookies)
        LogManager.shared.log("nhAuth", "cookies saved (\(cookieString.count) chars)")
        NotificationCenter.default.post(name: .nhentaiLoginStateChanged, object: nil)
    }

    static func loadCookies() -> String? {
        load(key: "nh_cookies")
    }

    static func isLoggedIn() -> Bool {
        guard let cookies = loadCookies() else { return false }
        return cookies.contains("sessionid") || cookies.contains("csrftoken") || cookies.contains("access_token")
    }

    static func clearCookies() {
        defer { NotificationCenter.default.post(name: .nhentaiLoginStateChanged, object: nil) }
        delete(key: "nh_cookies")
        // v2 API token もログアウト時に削除 (残すと再ログインまで古い認証が生き残る)
        delete(key: "nh_api_token")
        delete(key: authCookiesKey)
        // 旧版の UserDefaults 平文バックアップ残骸も掃除 (restoreFromBackup は呼び出し元ゼロで廃止済)
        UserDefaults.standard.removeObject(forKey: UDKey.lastNhCookies)
        LogManager.shared.log("nhAuth", "cookies + api token cleared")
    }

    /// nh 側 Keychain service / Catalyst fallback ファイルを全削除（全データリセット用）。
    /// KeychainService.deleteAll() は E-H 側 service のみ対象なので nh はこちらで消す
    static func deleteAllCredentials() {
        #if targetEnvironment(macCatalyst)
        try? FileManager.default.removeItem(at: fallbackDir)
        #else
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
        ]
        SecItemDelete(query as CFDictionary)
        #endif
        UserDefaults.standard.removeObject(forKey: UDKey.lastNhCookies)
        NotificationCenter.default.post(name: .nhentaiLoginStateChanged, object: nil)
        LogManager.shared.log("nhAuth", "all nh credentials deleted")
    }

    /// Cookie文字列をHTTPヘッダ用に返す
    static func cookieHeader() -> String? {
        loadCookies()
    }

    /// Cloudflare cf_clearanceを持っているか
    static func hasCfClearance() -> Bool {
        loadCookies()?.contains("cf_clearance") ?? false
    }

    // MARK: - v2 API Token

    static func saveToken(_ token: String) {
        save(key: "nh_api_token", value: token)
        LogManager.shared.log("nhAuth", "API token saved (len=\(token.count))")
    }

    static func loadToken() -> String? {
        load(key: "nh_api_token")
    }

    static func hasToken() -> Bool {
        loadToken() != nil
    }

    // MARK: - API key (Authorization: Key <api_key>)
    //
    // Generated by the user at nhentai.net/user/settings#apikeys. Doesn't expire or rotate,
    // so it's preferred over the login cookies for every API call. Kept in the Keychain,
    // never logged (only whether one is set and its length).

    private static let apiKeyKey = "nh_api_key"

    static func saveAPIKey(_ key: String) {
        let trimmed = key.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.isEmpty {
            delete(key: apiKeyKey)
            LogManager.shared.log("nhAuth", "API key removed")
        } else {
            save(key: apiKeyKey, value: trimmed)
            LogManager.shared.log("nhAuth", "API key saved (len=\(trimmed.count))")
        }
        NotificationCenter.default.post(name: .nhentaiLoginStateChanged, object: nil)
    }

    static func loadAPIKey() -> String? {
        guard let k = load(key: apiKeyKey), !k.isEmpty else { return nil }
        return k
    }

    static func hasAPIKey() -> Bool { loadAPIKey() != nil }

    /// Logged in through the website, or an API key is set
    static func canUseAccount() -> Bool { isLoggedIn() || hasAPIKey() }

    // MARK: - Login cookie backup (access_token / refresh_token)
    //
    // The site's login cookies are session cookies, which WebKit drops when the app is closed.
    // They're backed up here with their attributes and put back by NhentaiWebBridge.

    static let authCookieNames = ["access_token", "refresh_token"]
    private static let authCookiesKey = "nh_auth_cookies"

    /// name → ["value", "domain", "path", "secure", "httpOnly", "savedAt"]
    static func loadAuthCookieRecords() -> [String: [String: String]] {
        guard let json = load(key: authCookiesKey), let data = json.data(using: .utf8),
              let dict = try? JSONSerialization.jsonObject(with: data) as? [String: [String: String]] else { return [:] }
        return dict
    }

    static func saveAuthCookies(_ cookies: [HTTPCookie]) {
        let auth = cookies.filter { authCookieNames.contains($0.name) && $0.domain.contains("nhentai") && !$0.value.isEmpty }
        guard !auth.isEmpty else { return }
        var dict = loadAuthCookieRecords()
        for c in auth {
            dict[c.name] = [
                "value": c.value, "domain": c.domain, "path": c.path,
                "secure": c.isSecure ? "1" : "0", "httpOnly": c.isHTTPOnly ? "1" : "0",
                "savedAt": String(Int(Date().timeIntervalSince1970)),
            ]
        }
        guard let data = try? JSONSerialization.data(withJSONObject: dict),
              let json = String(data: data, encoding: .utf8) else { return }
        save(key: authCookiesKey, value: json)
        LogManager.shared.log("nhAuth", "login cookies backed up: \(auth.map { "\($0.name)(len=\($0.value.count))" }.joined(separator: ", "))")
    }

    /// Value of a cookie from the older "name=value; ..." backup string
    static func legacyCookieValue(_ name: String) -> String? {
        guard let header = loadCookies() else { return nil }
        for part in header.components(separatedBy: "; ") where part.hasPrefix(name + "=") {
            let v = String(part.dropFirst(name.count + 1))
            if !v.isEmpty { return v }
        }
        return nil
    }

    /// Names in the older backup string (diagnostics only)
    static func legacyCookieNames() -> [String] {
        (loadCookies() ?? "").components(separatedBy: "; ").compactMap { $0.split(separator: "=").first.map(String.init) }
    }
}
