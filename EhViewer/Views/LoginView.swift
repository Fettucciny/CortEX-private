import SwiftUI
#if canImport(UIKit)
import WebKit
#endif

struct LoginView: View {
    @ObservedObject var authVM: AuthViewModel
    @Environment(\.dismiss) private var dismiss
    @State private var showHelp = false
    @State private var showWebLogin = false
    @State private var cookieClearStatus: String?
    /// 田中要望 2026-04-27: 1 回目フォーラム到達後の「閉じて再起動」シミュレート用。
    /// hasRelaunchedWebLogin: 次回 sheet 提示時 isRelaunched で渡す値 (= 「2 回目モーダル」を意味)
    /// isRelaunchPending: onDismiss が「閉じて再起動」由来か「手動 ×」由来か区別するフラグ
    @State private var hasRelaunchedWebLogin = false
    @State private var isRelaunchPending = false

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    VStack(alignment: .leading, spacing: 6) {
                        Text("Log in with your E-Hentai account.")
                            .font(.subheadline.bold())
                        Text("You can browse E-Hentai without logging in.\nLog in to use EXhentai (all galleries).")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                }

                Section {
                    VStack(alignment: .leading, spacing: 4) {
                        Text("How to obtain cookies:")
                            .font(.caption.bold())
                        Text("1. Log in to e-hentai.org in Safari\n2. Check the cookies in the developer tools\n3. Copy ipb_member_id and ipb_pass_hash\n4. igneous is for EXhentai (optional)")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                }

                Section("Credentials") {
                    TextField("ipb_member_id", text: $authVM.memberID)
                        #if os(iOS)
                        .textInputAutocapitalization(.never)
                        #endif
                        .autocorrectionDisabled()
                    TextField("ipb_pass_hash", text: $authVM.passHash)
                        #if os(iOS)
                        .textInputAutocapitalization(.never)
                        #endif
                        .autocorrectionDisabled()
                        .onChange(of: authVM.passHash) { _, newValue in
                            if newValue.count > 32 {
                                authVM.passHash = String(newValue.prefix(32))
                            }
                        }
                    TextField("igneous", text: $authVM.igneous)
                        #if os(iOS)
                        .textInputAutocapitalization(.never)
                        #endif
                        .autocorrectionDisabled()
                    Text("Required for EXhentai. E-Hentai works without it")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }

                if let error = authVM.errorMessage {
                    Section {
                        Text(error)
                            .foregroundStyle(.red)
                    }
                }

                Section {
                    Button("Login") {
                        authVM.login()
                    }
                    .frame(maxWidth: .infinity)
                    .bold()

                    Button("Use Without Login") {
                        dismiss()
                    }
                    .frame(maxWidth: .infinity)
                    .foregroundStyle(.secondary)

                    #if canImport(UIKit)
                    Button {
                        showWebLogin = true
                    } label: {
                        Label("Login via browser", systemImage: "globe")
                            .frame(maxWidth: .infinity)
                    }
                    .foregroundStyle(.orange)

                    Button(role: .destructive) {
                        clearBrowserEhCookies()
                    } label: {
                        Label(cookieClearStatus ?? "Clear EH cookies in the browser", systemImage: "trash")
                            .frame(maxWidth: .infinity)
                            .font(.caption)
                    }
                    #endif
                }
            }
            .navigationTitle("Login")
            #if os(iOS)
            .navigationBarTitleDisplayMode(.inline)
            #endif
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button {
                        dismiss()
                    } label: {
                        Label("Cancel", systemImage: "xmark")
                    }
                }
                ToolbarItem(placement: .automatic) {
                    Button {
                        showHelp = true
                    } label: {
                        Label("Help", systemImage: "info.circle")
                    }
                }
            }
            .sheet(isPresented: $showHelp) {
                LoginHelpView()
            }
            #if canImport(UIKit)
            .sheet(isPresented: $showWebLogin, onDismiss: {
                if isRelaunchPending {
                    // 「閉じて再起動」由来の dismiss → 0.5 秒後に sheet 再提示 (= 新規 WKWebView)
                    isRelaunchPending = false
                    DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) {
                        showWebLogin = true
                    }
                } else {
                    // ユーザー手動 × 閉じる → 次回はまた初回扱い
                    hasRelaunchedWebLogin = false
                }
            }) {
                EhExHentaiLoginView(
                    authVM: authVM,
                    isRelaunched: hasRelaunchedWebLogin,
                    onRequestRelaunch: { _, _ in
                        // 1 回目フォーラム到達 → WKWebView インスタンス物理破棄 + モーダル dismiss
                        hasRelaunchedWebLogin = true
                        isRelaunchPending = true
                        showWebLogin = false
                    }
                )
            }
            #endif
        }
    }

    #if canImport(UIKit)
    /// ブラウザログイン sheet を開かずに、共有 WKWebsiteDataStore の EH cookie を消す。
    /// sheet 内のクリアメニューは cookie 残存時に自動フローが完走して sheet が閉じてしまい
    /// 押せない (2026-07-11 田中報告) ため、sheet の外に配置。
    private func clearBrowserEhCookies() {
        let store = WKWebsiteDataStore.default().httpCookieStore
        store.getAllCookies { cookies in
            let targets = cookies.filter { $0.domain.contains("e-hentai.org") || $0.domain.contains("exhentai.org") }
            LogManager.shared.log("EhAuth", "clearing \(targets.count) eh/exh cookies from LoginView")
            let group = DispatchGroup()
            for c in targets {
                group.enter()
                store.delete(c) { group.leave() }
            }
            group.notify(queue: .main) {
                cookieClearStatus = "Cleared (\(targets.count))"
                DispatchQueue.main.asyncAfter(deadline: .now() + 2.5) {
                    cookieClearStatus = nil
                }
            }
        }
    }
    #endif
}

// MARK: - ログインヘルプ

struct LoginHelpView: View {
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 20) {

                    GroupBox {
                        VStack(alignment: .leading, spacing: 8) {
                            Label("How to Get Cookies", systemImage: "list.number")
                                .font(.headline)

                            stepRow(1, "Go to e-hentai.org in Safari and log in")
                            stepRow(2, "Go to exhentai.org (OK if no Sad Panda)")
                            stepRow(3, "Get cookies via browser dev tools or Shortcuts app")
                            stepRow(4, "Copy and enter the following values:")

                            VStack(alignment: .leading, spacing: 4) {
                                cookieItem("ipb_member_id", "number (user ID)")
                                cookieItem("ipb_pass_hash", "long alphanumeric string")
                                cookieItem("igneous", "Required for EXhentai. E-Hentai works without it")
                            }
                            .padding(.leading, 28)
                        }
                    }

                    GroupBox {
                        VStack(alignment: .leading, spacing: 8) {
                            Label("Easy Method", systemImage: "star.fill")
                                .font(.headline)
                                .foregroundStyle(.orange)

                            Text("If already logged in to exhentai in Safari:")
                                .font(.subheadline)

                            Text("1. Create a new shortcut in the Shortcuts app\n2. Add the 'Run JavaScript on Web Page' action\n3. Script: document.cookie\n4. Run the shortcut with exhentai open in Safari\n5. Copy the values from the cookies shown")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                    }

                    GroupBox {
                        VStack(alignment: .leading, spacing: 8) {
                            Label("Difference between E-Hentai and EXhentai", systemImage: "info.circle.fill")
                                .font(.headline)
                                .foregroundStyle(.blue)

                            bulletItem("E-Hentai: no login needed. Some tags are hidden")
                            bulletItem("EXhentai: login required. All content available")
                            bulletItem("Other adult content is available on both")
                        }
                    }

                    GroupBox {
                        VStack(alignment: .leading, spacing: 8) {
                            Label("Notes", systemImage: "exclamationmark.triangle.fill")
                                .font(.headline)
                                .foregroundStyle(.red)

                            bulletItem("igneous is only for EXhentai. Not needed if you only use E-Hentai")
                            bulletItem("Cookies may be invalidated periodically")
                            bulletItem("When using VPN, use the same country IP as when you logged in")
                        }
                    }
                }
                .padding()
            }
            .navigationTitle("How to Login")
            #if os(iOS)
            .navigationBarTitleDisplayMode(.inline)
            #endif
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button { dismiss() } label: { Label("OK", systemImage: "checkmark") }
                }
            }
        }
    }

    private func stepRow(_ num: Int, _ text: String) -> some View {
        HStack(alignment: .top, spacing: 8) {
            Text("\(num).")
                .font(.subheadline.bold())
                .foregroundStyle(.blue)
                .frame(width: 20)
            Text(text)
                .font(.subheadline)
        }
    }

    private func cookieItem(_ name: String, _ desc: String) -> some View {
        HStack(spacing: 4) {
            Text(name)
                .font(.caption.monospaced().bold())
                .foregroundStyle(.blue)
            Text("— \(desc)")
                .font(.caption)
                .foregroundStyle(.secondary)
        }
    }

    private func bulletItem(_ text: String) -> some View {
        HStack(alignment: .top, spacing: 6) {
            Text("•").font(.subheadline)
            Text(text).font(.caption)
        }
        .foregroundStyle(.secondary)
    }
}
