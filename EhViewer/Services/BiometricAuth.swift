import Foundation
import LocalAuthentication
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
    private var retryAfterCancel = 0

    var isEnabled: Bool {
        get { UserDefaults.standard.bool(forKey: UDKey.biometricLockEnabled) }
        set { UserDefaults.standard.set(newValue, forKey: UDKey.biometricLockEnabled) }
    }

    var isLockActive: Bool {
        isEnabled || PINManager.shared.hasPIN
    }

    /// Face ID認証を試行
    func authenticate() {
        guard isLockActive else {
            isUnlocked = true
            return
        }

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
            context.localizedFallbackTitle = "Unlock with PIN"

            var error: NSError?
            guard context.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: &error) else {
                let code = (error as? LAError)?.code
                LogManager.shared.log("BioAuth", "canEvaluatePolicy=false code=\(error?.code ?? 0) \(error?.localizedDescription ?? "")")
                switch code {
                case .biometryNotAvailable?:
                    unavailableReason = "Face ID is off for this app. Turn it on in iOS Settings → Apps → CortEX → Face ID."
                case .biometryNotEnrolled?:
                    unavailableReason = "Face ID isn't set up on this iPhone."
                case .biometryLockout?:
                    unavailableReason = "Face ID is locked after too many tries. Unlock your iPhone with its passcode first."
                default:
                    unavailableReason = error?.localizedDescription
                }
                if PINManager.shared.hasPIN {
                    showPINInput = true
                }
                authFailed = true
                return
            }
            unavailableReason = nil
            isAuthenticating = true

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
                        if PINManager.shared.hasPIN && laCode == .userFallback { self.showPINInput = true }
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
            showPINInput = true
        }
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
                msg = "Face ID isn't allowed for this app. Turn it on in iOS Settings → Apps → CortEX → Face ID."
            case .biometryNotEnrolled?:
                msg = "Face ID isn't set up on this iPhone."
            default:
                msg = error?.localizedDescription ?? "Face ID isn't available."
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
                completion(success, success ? nil : (desc ?? "Face ID check failed."))
            }
        }
    }

    /// Face IDリトライ（PIN画面から戻る時）
    func retryFaceID() {
        faceIDFailCount = 0
        showPINInput = false
        authFailed = false
        authenticate()
    }

    func pinVerified() {
        isUnlocked = true
        authFailed = false
        showPINInput = false
        faceIDFailCount = 0
    }

    func lock() {
        guard isLockActive else { return }
        retryAfterCancel = 0
        isUnlocked = false
        authFailed = false
        showPINInput = false
        faceIDFailCount = 0
    }
}
