import Foundation
import Combine

@MainActor
class AuthViewModel: ObservableObject {
    @Published var memberID: String = ""
    @Published var passHash: String = ""
    @Published var igneous: String = ""
    @Published var isLoggedIn: Bool = false
    @Published var errorMessage: String?
    @Published var showingLogin: Bool = false

    init() {
        isLoggedIn = CookieManager.isLoggedIn()
        // older builds kept the login in the plain settings file after a logout: delete that copy
        for key in [UDKey.lastMemberID, UDKey.lastPassHash, UDKey.lastIgneous] {
            UserDefaults.standard.removeObject(forKey: key)
        }
        if let creds = CookieManager.loadCredentials() {
            memberID = creds.memberID
            passHash = creds.passHash
            igneous = creds.igneous ?? ""
        }
    }

    func login() {
        let trimmedMemberID = memberID.trimmingCharacters(in: .whitespacesAndNewlines)
        let trimmedPassHash = passHash.trimmingCharacters(in: .whitespacesAndNewlines)

        guard !trimmedMemberID.isEmpty, !trimmedPassHash.isEmpty else {
            errorMessage = "Please enter your ID and pass hash"
            return
        }

        // passHashは32文字の16進数であるべき
        let validHash: String
        if trimmedPassHash.count == 64 {
            // 2回ペーストされた可能性 → 前半32文字を使用
            let half = String(trimmedPassHash.prefix(32))
            if half == String(trimmedPassHash.suffix(32)) {
                validHash = half
                LogManager.shared.log("Auth", "passHash was duplicated (64chars), auto-corrected to 32chars")
            } else {
                validHash = trimmedPassHash
            }
        } else {
            validHash = trimmedPassHash
        }

        let creds = CookieManager.Credentials(
            memberID: trimmedMemberID,
            passHash: validHash,
            igneous: igneous.isEmpty ? nil : igneous.trimmingCharacters(in: .whitespacesAndNewlines)
        )
        CookieManager.saveCredentials(creds)
        isLoggedIn = true
        errorMessage = nil
        showingLogin = false
    }

    func logout() {
        CookieManager.clearCredentials()
        isLoggedIn = false
        memberID = ""
        passHash = ""
        igneous = ""
    }
}
