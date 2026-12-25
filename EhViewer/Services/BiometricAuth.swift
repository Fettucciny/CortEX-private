import Foundation
import LocalAuthentication
import Security
import Combine

@MainActor
class BiometricAuth: ObservableObject {
    static let shared = BiometricAuth()

    @Published var isUnlocked = false
    @Published var authFailed = false
    @Published var showPINInput = false
    @Published var faceIDFailCount = 0

    /// Face ID mismatches before switching to PIN (iOS itself already allows 2 tries per prompt)
    private let maxFaceIDAttempts = 2
    /// Why biometrics can't be used (shown on the lock screen), nil = available
    @Published var unavailableReason: String?
    private var isAuthenticating = false
    /// kept while the passcode sheet is up (a released context cancels it)
    private var passcodeContext: LAContext?
    private var retryAfterCancel = 0

    var isEnabled: Bool {
        get { UserDefaults.standard.bool(forKey: UDKey.biometricLockEnabled) }
        set { UserDefaults.standard.set(newValue, forKey: UDKey.biometricLockEnabled) }
    }

    var isLockActive: Bool {
        isEnabled || PINManager.shared.hasPIN || PINManager.shared.isPINLost
    }

    /// Face ID認証を試行
    /// - Parameter userInitiated: true when the user tapped a button on the lock screen. Automatic calls
    ///   (launch, the app becoming active) never bring the prompt back once the user chose PIN or Cancel or
    ///   a check failed: the Touch ID sheet makes the app inactive, so closing it fires .active, and that used
    ///   to show the fingerprint prompt again right after "Unlock with PIN".
    func authenticate(userInitiated: Bool = false) {
        guard isLockActive else {
            isUnlocked = true
            return
        }

        if !userInitiated && (showPINInput || authFailed) { return }

        // 2回失敗済み + PIN設定済み → 自動でPIN画面
        if faceIDFailCount >= maxFaceIDAttempts && PINManager.shared.hasPIN {
            showPINInput = true
            return
        }

        if isEnabled {
            // One evaluation at a time: a second evaluatePolicy (onAppear + scenePhase .active both
            // call authenticate on launch) cancels the first, and that cancel used to count as a
            // failed Face ID attempt → straight to the PIN screen.
            guard !isAuthenticating else { return }

            let context = LAContext()
            context.localizedFallbackTitle = PINManager.shared.hasPIN ? "Unlock with PIN" : "Use iPhone Passcode"

            var error: NSError?
            guard context.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: &error) else {
                let code = (error as? LAError)?.code
                LogManager.shared.log("BioAuth", "canEvaluatePolicy=false code=\(error?.code ?? 0) \(error?.localizedDescription ?? "")")
                let name = Self.name(of: context)
                switch code {
                case .biometryNotAvailable?:
                    unavailableReason = "\(name) is off for this app. Turn it on in iOS Settings → Apps → CortEX."
                case .biometryNotEnrolled?:
                    unavailableReason = "\(name) isn't set up on this iPhone."
                case .biometryLockout?:
                    unavailableReason = "\(name) is locked after too many tries."
                default:
                    unavailableReason = error?.localizedDescription
                }
                authFailed = true
                useBackup()
                return
            }
            unavailableReason = nil
            isAuthenticating = true
            let biometry = Self.name(of: context)

            context.evaluatePolicy(.deviceOwnerAuthenticationWithBiometrics,
                localizedReason: "Unlock app") { success, evalError in
                let laCode = (evalError as? LAError)?.code
                DispatchQueue.main.async {
                    self.isAuthenticating = false
                    if success {
                        self.isUnlocked = true
                        self.authFailed = false
                        self.showPINInput = false
                        self.faceIDFailCount = 0
                        self.unavailableReason = nil
                        return
                    }
                    LogManager.shared.log("BioAuth", "evaluatePolicy failed code=\(laCode?.rawValue ?? 0)")
                    switch laCode {
                    case .systemCancel?, .appCancel?:
                        // Cancelled by iOS (app switching / launch race), not a wrong face:
                        // retry once the app is active again instead of falling back to PIN.
                        self.authFailed = false
                        if self.retryAfterCancel < 2 {
                            self.retryAfterCancel += 1
                            DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) {
                                if !self.isUnlocked { self.authenticate() }
                            }
                        }
                    case .userCancel?, .userFallback?:
                        // User chose Cancel / "PINで解除"
                        self.authFailed = true
                        if laCode == .userFallback { self.useBackup() }
                    case .biometryLockout?:
                        self.unavailableReason = "\(biometry) is locked after too many tries."
                        self.authFailed = true
                        self.useBackup()
                    default:
                        self.faceIDFailCount += 1
                        self.authFailed = true
                        if self.faceIDFailCount >= self.maxFaceIDAttempts && PINManager.shared.hasPIN {
                            self.showPINInput = true
                        }
                    }
                }
            }
        } else {
            useBackup()
        }
    }

    /// The way in when biometrics can't be used: the PIN pad, or the iPhone's passcode when no PIN is saved
    /// (without it a locked Touch ID / Face ID left no way into the app).
    func useBackup() {
        if PINManager.shared.hasPIN {
            showPINInput = true
        } else {
            if PINManager.shared.isPINLost {
                unavailableReason = "iOS lost your PIN. Use your iPhone passcode, then set a new PIN in Settings → Security."
            }
            authenticateWithPasscode()
        }
    }

    private func authenticateWithPasscode() {
        guard !isAuthenticating else { return }
        let context = LAContext()
        var error: NSError?
        guard context.canEvaluatePolicy(.deviceOwnerAuthentication, error: &error) else {
            LogManager.shared.log("BioAuth", "passcode unavailable code=\(error?.code ?? 0)")
            // an iPhone without a passcode has nothing left to ask for: don't lock its owner out
            if (error as? LAError)?.code == .passcodeNotSet {
                pinVerified()
                return
            }
            unavailableReason = error?.localizedDescription
            return
        }
        isAuthenticating = true
        passcodeContext = context
        let done: @Sendable (Bool, Error?) -> Void = { success, evalError in
            let code = (evalError as? LAError)?.code.rawValue ?? 0
            DispatchQueue.main.async {
                self.isAuthenticating = false
                self.passcodeContext = nil
                if success {
                    self.pinVerified()
                } else {
                    LogManager.shared.log("BioAuth", "passcode failed code=\(code)")
                    self.authFailed = true
                }
            }
        }
        // .devicePasscode goes straight to the passcode; the plain policy would ask for the fingerprint again first
        if let access = SecAccessControlCreateWithFlags(nil, kSecAttrAccessibleWhenUnlockedThisDeviceOnly, .devicePasscode, nil) {
            context.evaluateAccessControl(access, operation: .useItem, localizedReason: "Unlock app", reply: done)
        } else {
            context.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: "Unlock app", reply: done)
        }
    }

    /// Call after canEvaluatePolicy (it fills in biometryType)
    private static func name(of context: LAContext) -> String {
        context.biometryType == .touchID ? "Touch ID" : "Face ID"
    }

    /// Turn the biometric lock on only after one successful Face ID check. The first check is
    /// also what makes iOS show the permission prompt and list the app under Settings → Face ID.
    func enableWithCheck(_ completion: @escaping @MainActor (_ enabled: Bool, _ message: String?) -> Void) {
        let context = LAContext()
        var error: NSError?
        guard context.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: &error) else {
            let code = (error as? LAError)?.code
            LogManager.shared.log("BioAuth", "enable: canEvaluatePolicy=false code=\(error?.code ?? 0)")
            let msg: String
            switch code {
            case .biometryNotAvailable?:
                msg = "\(Self.name(of: context)) isn't allowed for this app. Turn it on in iOS Settings → Apps → CortEX."
            case .biometryNotEnrolled?:
                msg = "\(Self.name(of: context)) isn't set up on this iPhone."
            default:
                msg = error?.localizedDescription ?? "\(Self.name(of: context)) isn't available."
            }
            isEnabled = false
            completion(false, msg)
            return
        }
        context.evaluatePolicy(.deviceOwnerAuthenticationWithBiometrics,
                               localizedReason: "Unlock app") { success, evalError in
            let desc = evalError?.localizedDescription
            Task { @MainActor in
                self.isEnabled = success
                if success { self.isUnlocked = true }  // checked just now
                completion(success, success ? nil : (desc ?? "Face ID check failed."))
            }
        }
    }

    /// Face IDリトライ（PIN画面から戻る時）
    func retryFaceID() {
        faceIDFailCount = 0
        showPINInput = false
        authFailed = false
        authenticate(userInitiated: true)
    }

    func pinVerified() {
        isUnlocked = true
        authFailed = false
        showPINInput = false
        faceIDFailCount = 0
        unavailableReason = nil
    }

    func lock() {
        guard isLockActive else { return }
        retryAfterCancel = 0
        isUnlocked = false
        authFailed = false
        showPINInput = false
        faceIDFailCount = 0
        unavailableReason = nil
    }
}
