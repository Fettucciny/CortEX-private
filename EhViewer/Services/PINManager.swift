import Foundation
import Security
import Combine

/// 4桁PINコードのKeychain管理+認証
@MainActor
final class PINManager: ObservableObject {
    static let shared = PINManager()

    // kept across launches: restarting the app must not give three more tries
    @Published var failedAttempts = UserDefaults.standard.integer(forKey: UDKey.pinFailedAttempts) {
        didSet { UserDefaults.standard.set(failedAttempts, forKey: UDKey.pinFailedAttempts) }
    }
    @Published var lockoutEndTime = UserDefaults.standard.object(forKey: UDKey.pinLockoutEnd) as? Date {
        didSet { UserDefaults.standard.set(lockoutEndTime, forKey: UDKey.pinLockoutEnd) }
    }

    private let keychainKey = "ehviewer_pin_code"
    private let maxAttempts = 3
    private let lockoutDuration: TimeInterval = 30

    private init() {
        if hasPIN { UserDefaults.standard.set(true, forKey: UDKey.pinWasSet) }
    }

    var hasPIN: Bool {
        loadPIN() != nil
    }

    /// A PIN was set but iOS dropped it (the keychain goes when the app is re-signed under another team).
    /// The app stays locked, with the iPhone passcode instead (BiometricAuth.useBackup).
    var isPINLost: Bool {
        !hasPIN && UserDefaults.standard.bool(forKey: UDKey.pinWasSet)
    }

    var isLockedOut: Bool {
        guard let end = lockoutEndTime else { return false }
        return Date() < end
    }

    var lockoutRemaining: Int {
        guard let end = lockoutEndTime else { return 0 }
        return max(0, Int(ceil(end.timeIntervalSinceNow)))
    }

    // MARK: - PIN設定

    func setPIN(_ pin: String) -> Bool {
        guard pin.count == 4, pin.allSatisfy(\.isNumber) else { return false }
        guard savePIN(pin) else { return false }
        UserDefaults.standard.set(true, forKey: UDKey.pinWasSet)
        return true
    }

    func removePIN() {
        deletePIN()
        UserDefaults.standard.removeObject(forKey: UDKey.pinWasSet)
        failedAttempts = 0
        lockoutEndTime = nil
    }

    // MARK: - PIN認証

    func verify(_ pin: String) -> Bool {
        guard !isLockedOut else { return false }
        guard let stored = loadPIN() else { return false }

        if pin == stored {
            failedAttempts = 0
            lockoutEndTime = nil
            return true
        } else {
            failedAttempts += 1
            if failedAttempts >= maxAttempts {
                lockoutEndTime = Date().addingTimeInterval(lockoutDuration)
                failedAttempts = 0
            }
            return false
        }
    }

    func verifyCurrentPIN(_ pin: String) -> Bool {
        loadPIN() == pin
    }

    // MARK: - Keychain

    private func savePIN(_ pin: String) -> Bool {
        deletePIN()
        let data = Data(pin.utf8)
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: keychainKey,
            kSecAttrAccount as String: "pin",
            kSecValueData as String: data,
            kSecAttrAccessible as String: kSecAttrAccessibleWhenUnlockedThisDeviceOnly,
        ]
        return SecItemAdd(query as CFDictionary, nil) == errSecSuccess
    }

    private func loadPIN() -> String? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: keychainKey,
            kSecAttrAccount as String: "pin",
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
        ]
        var result: AnyObject?
        guard SecItemCopyMatching(query as CFDictionary, &result) == errSecSuccess,
              let data = result as? Data else { return nil }
        return String(data: data, encoding: .utf8)
    }

    private func deletePIN() {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: keychainKey,
            kSecAttrAccount as String: "pin",
        ]
        SecItemDelete(query as CFDictionary)
    }
}
