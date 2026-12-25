import SwiftUI
import LocalAuthentication
#if canImport(UIKit)
import UIKit
#endif

/// Shows the app lock in a window of its own, above everything. Inside ContentView it sat below full-screen pages:
/// a work left open could be read over the lock.
@MainActor
enum LockWindow {
    private static var window: UIWindow?

    static func show() {
        guard window == nil,
              let scene = UIApplication.shared.connectedScenes.compactMap({ $0 as? UIWindowScene }).first else { return }
        scene.windows.forEach { $0.endEditing(true) }  // the keyboard would stay above the lock
        let w = UIWindow(windowScene: scene)
        w.windowLevel = .alert  // below the app switcher blur (AppDelegate.showPrivacyScreen)
        w.overrideUserInterfaceStyle = .dark
        w.rootViewController = UIHostingController(rootView: LockScreenView())
        w.isHidden = false
        window = w
    }

    static func hide() {
        guard let w = window else { return }
        window = nil
        UIView.animate(withDuration: 0.2) { w.alpha = 0 } completion: { _ in w.isHidden = true }
    }
}

struct LockScreenView: View {
    @ObservedObject private var bioAuth = BiometricAuth.shared
    @ObservedObject private var pinManager = PINManager.shared
    @State private var lockBlur: CGFloat = 30
    @State private var lockTiles: [LockTile] = []
    @State private var lockScrollOffset: CGFloat = 0
    @StateObject private var lockDisplayLink = DisplayLinkDriver()

    struct LockTile: Identifiable {
        let id = UUID()
        let image: PlatformImage
        var x: CGFloat
        var y: CGFloat
        let width: CGFloat
        let height: CGFloat
    }

    var body: some View {
        ZStack {
            // 背景: サムネ無限スクロール + ブラー
            lockBackground
                .blur(radius: lockBlur)
                .ignoresSafeArea()

            // 暗めオーバーレイ
            Color.black.opacity(0.3).ignoresSafeArea()

            if bioAuth.showPINInput {
                pinInputScreen
            } else {
                faceIDScreen
            }
        }
        .onAppear {
            buildLockTiles()
            lockDisplayLink.onFrame = { scrollLockTiles() }
            lockDisplayLink.start()
            lockBlur = 30
        }
        .onDisappear {
            lockDisplayLink.stop()
        }
        .onChange(of: bioAuth.isUnlocked) { _, unlocked in
            // unlocked: the covers turn sharp before the window fades out (LockWindow.hide)
            withAnimation(.easeOut(duration: 0.3)) { lockBlur = unlocked ? 0 : 30 }
        }
    }

    private var lockBackground: some View {
        let _ = lockDisplayLink.tick
        // the wall's real size (not UIScreen.main: on the iPhone Duo that can be the other screen, and it goes
        // stale when the phone folds, unfolds or turns)
        let screenH = lockWallSize.height + 60

        return ZStack {
            Color.black
            ForEach(lockTiles) { tile in
                let sy = tile.y + lockScrollOffset
                if sy > -tile.height && sy < screenH + tile.height {
                    Image(platformImage: tile.image)
                        .resizable()
                        .aspectRatio(contentMode: .fill)
                        .frame(width: tile.width, height: tile.height)
                        .clipped()
                        .position(x: tile.x + tile.width / 2, y: sy + tile.height / 2)
                }
            }
        }
        .background {
            GeometryReader { geo in
                Color.clear
                    .onAppear { lockWallSizeChanged(geo.size) }
                    .onChange(of: geo.size) { _, size in lockWallSizeChanged(size) }
            }
        }
    }

    private func lockWallSizeChanged(_ size: CGSize) {
        guard size != lockWallSize, size.width > 0, size.height > 0 else { return }
        lockWallSize = size
        buildLockTiles()
    }

    /// The lock screen's cover wall size, measured (see lockBackground)
    @State private var lockWallSize: CGSize = .zero

    private func buildLockTiles() {
        // nhentai favorites first; top up with E-Hentai favorites only if there aren't enough cached nh covers.
        var images: [PlatformImage] = []
        for g in NhentaiFavoritesCache.shared.load().shuffled() {
            if let url = NhentaiClient.cardCoverURL(for: g), let img = ImageCache.shared.image(for: url) {
                images.append(img)
            }
            if images.count >= 20 { break }
        }
        if images.count < 20 {
            for g in FavoritesCache.shared.load().shuffled() {
                if let url = g.coverURL, let img = ImageCache.shared.image(for: url) {
                    images.append(img)
                }
                if images.count >= 20 { break }
            }
        }
        guard !images.isEmpty else { return }

        // built for the wall's measured size; rebuilt when it changes (fold, unfold, rotation)
        let w = lockWallSize.width, h = lockWallSize.height
        guard w > 0, h > 0 else { return }

        let cols = ScreenKind.wallColumns(for: lockWallSize)
        let tileW = w / CGFloat(cols)
        let tileH = tileW * 1.4
        let rows = max(12, Int(ceil(h * 3 / tileH)))

        lockTiles = (0..<(rows * cols)).map { i in
            let row = i / cols, col = i % cols
            return LockTile(
                image: images[i % images.count],
                x: CGFloat(col) * tileW, y: CGFloat(row) * tileH,
                width: tileW, height: tileH
            )
        }
        lockScrollOffset = 0
    }

    private static func greeting() -> String {
        let hour = Calendar.current.component(.hour, from: Date())
        let lang = "en"  // English build: always English greetings
        let table = greetingTable(lang: lang)
        let key: Int
        switch hour {
        case 5..<9: key = 0
        case 9..<12: key = 1
        case 12..<14: key = 2
        case 14..<17: key = 3
        case 17..<21: key = 4
        case 21...23, 0: key = 5
        default: key = 6
        }
        let messages = table[key]
        return messages.randomElement() ?? ""
    }

    // 7時間帯 × 多言語メッセージ
    private static func greetingTable(lang: String) -> [[String]] {
        switch lang {
        case "ja":
            return [
                ["おはようございます", "早起きですね", "朝の一冊はいかが？"],
                ["良い午前を", "何を読みましょうか"],
                ["お昼休みですか？", "ランチのお供に"],
                ["午後もお楽しみに", "いい作品見つかるかも"],
                ["おかえりなさい", "夜のお供はいかが？"],
                ["夜更かしですか？", "今日のおすすめを引いてみては", "まだ寝ないの？"],
                ["深夜ですよ…", "そろそろ寝ましょう", "お体に気をつけて"],
            ]
        case "zh":
            return [
                ["早上好", "起得真早", "来一本晨读？"],
                ["上午好", "读点什么？"],
                ["午休时间？", "休息一下？"],
                ["下午好", "也许能找到好作品"],
                ["欢迎回来", "来点夜读？"],
                ["还没睡？", "来一发？", "夜猫子？"],
                ["太晚了...", "该睡了吧？", "注意身体"],
            ]
        case "ko":
            return [
                ["좋은 아침", "일찍 일어났네요", "아침 독서 어때요?"],
                ["좋은 오전", "뭘 읽을까요?"],
                ["점심시간?", "쉬면서 한 편?"],
                ["좋은 오후", "좋은 작품 있을지도"],
                ["다녀왔어요", "저녁 독서?"],
                ["아직 안 자요?", "한 편 어때요?", "올빼미시군요?"],
                ["늦었어요...", "이제 자야죠?", "몸 조심하세요"],
            ]
        case "fr":
            return [
                ["Bonjour", "Lève-tôt !", "Une lecture matinale ?"],
                ["Bonne matinée", "Que lire ?"],
                ["Pause déjeuner ?", "Un petit moment ?"],
                ["Bon après-midi", "Peut-être une trouvaille"],
                ["Bon retour", "Lecture du soir ?"],
                ["Encore debout ?", "Un petit tirage ?", "Noctambule ?"],
                ["Il est tard...", "Au lit ?", "Prenez soin de vous"],
            ]
        case "de":
            return [
                ["Guten Morgen", "Frühaufsteher!", "Morgenlektüre?"],
                ["Guten Vormittag", "Was lesen wir?"],
                ["Mittagspause?", "Eine kleine Pause?"],
                ["Guten Nachmittag", "Vielleicht was Gutes"],
                ["Willkommen zurück", "Abendlektüre?"],
                ["Noch wach?", "Wie wär's?", "Nachteule?"],
                ["Es ist spät...", "Ab ins Bett?", "Pass auf dich auf"],
            ]
        case "es":
            return [
                ["Buenos días", "¡Madrugador!", "¿Lectura matutina?"],
                ["Buena mañana", "¿Qué leemos?"],
                ["¿Hora del almuerzo?", "¿Un descanso?"],
                ["Buenas tardes", "Quizás algo bueno"],
                ["Bienvenido", "¿Lectura nocturna?"],
                ["¿Aún despierto?", "¿Un tirada?", "¿Noctámbulo?"],
                ["Es tarde...", "¿A dormir?", "Cuídate"],
            ]
        default: // English
            return [
                ["Good morning", "Early bird!", "Morning read?"],
                ["Good morning", "What shall we read?"],
                ["Lunch break?", "A quick read?"],
                ["Good afternoon", "Maybe something good"],
                ["Welcome back", "Evening read?"],
                ["Still up?", "How about a pick?", "Night owl?"],
                ["It's late...", "Time to sleep?", "Take care"],
            ]
        }
    }

    private func scrollLockTiles() {
        lockScrollOffset -= 0.5
        guard let first = lockTiles.first,
              let minY = lockTiles.map(\.y).min(),
              let maxY = lockTiles.map(\.y).max() else { return }
        let tileH = first.height
        let totalH = maxY - minY + tileH
        for i in lockTiles.indices {
            if lockTiles[i].y + lockScrollOffset < -tileH {
                lockTiles[i].y += totalH
            }
        }
    }

    @State private var greetingMessage = ""

    private var biometryIcon: String {
        let context = LAContext()
        _ = context.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: nil)
        switch context.biometryType {
        case .faceID: return "faceid"
        case .touchID: return "touchid"
        default: return "lock.fill"
        }
    }

    private var biometryName: String {
        let context = LAContext()
        _ = context.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: nil)
        switch context.biometryType {
        case .faceID: return "Face ID"
        case .touchID: return "Touch ID"
        default: return "Passcode"
        }
    }

    private var faceIDScreen: some View {
        VStack(spacing: 24) {
            Image(systemName: biometryIcon)
                .font(.system(size: 60))
                .foregroundStyle(.white.opacity(0.7))

            Text("Cort:EX")
                .font(.title).fontWeight(.bold).foregroundStyle(.white)

            Text(greetingMessage)
                .font(.caption)
                .foregroundStyle(.white.opacity(0.5))
                .onAppear { greetingMessage = Self.greeting() }

            if let reason = bioAuth.unavailableReason {
                Text(reason)
                    .font(.caption).foregroundStyle(.orange)
                    .multilineTextAlignment(.center)
                    .padding(.horizontal, 32)
            } else if bioAuth.authFailed {
                Text("Authentication failed")
                    .font(.caption).foregroundStyle(.red)
            }

            VStack(spacing: 12) {
                if bioAuth.authFailed {
                    Button {
                        bioAuth.useBackup()
                    } label: {
                        Label(pinManager.hasPIN ? "Unlock with PIN" : "Use iPhone Passcode", systemImage: "lock.fill")
                            .font(.headline).padding()
                            .frame(maxWidth: 240)
                            .background(.blue).foregroundStyle(.white)
                            .clipShape(RoundedRectangle(cornerRadius: 12))
                    }
                }

                Button {
                    bioAuth.authenticate(userInitiated: true)
                } label: {
                    Label(bioAuth.authFailed ? "Retry with \(biometryName)" : "Unlock", systemImage: biometryIcon)
                        .font(.subheadline).padding(.vertical, 10)
                        .frame(maxWidth: 240)
                        .background(bioAuth.authFailed ? Color.gray.opacity(0.15) : .blue)
                        .foregroundStyle(bioAuth.authFailed ? Color.primary : Color.white)
                        .clipShape(RoundedRectangle(cornerRadius: 12))
                }
            }
        }
    }

    @State private var pinInputID = UUID()

    private var pinInputScreen: some View {
        VStack(spacing: 16) {
            if pinManager.isLockedOut {
                lockoutView
            } else {
                PINInputView(title: "Enter PIN") { pin in
                    if pinManager.verify(pin) {
                        bioAuth.pinVerified()
                    } else {
                        // 入力IDを変えて再レンダリング（エラーリセット）
                        pinInputID = UUID()
                        if pinManager.isLockedOut {
                            // ロックアウトに入った
                        }
                    }
                }
                .id(pinInputID)

                if pinManager.failedAttempts > 0 {
                    Text("Wrong PIN (\(3 - pinManager.failedAttempts) attempts left)")
                        .font(.caption).foregroundStyle(.red)
                }
            }

            if let reason = bioAuth.unavailableReason {
                Text(reason)
                    .font(.caption).foregroundStyle(.orange)
                    .multilineTextAlignment(.center)
                    .padding(.horizontal, 32)
            }

            if bioAuth.isEnabled {
                Button {
                    bioAuth.retryFaceID()
                } label: {
                    Label("Retry with \(biometryName)", systemImage: biometryIcon)
                        .font(.subheadline).padding(.vertical, 10)
                        .frame(maxWidth: 240)
                        .background(Color.gray.opacity(0.15))
                        .foregroundStyle(.primary)
                        .clipShape(RoundedRectangle(cornerRadius: 12))
                }
            }
        }
    }

    private var lockoutView: some View {
        VStack(spacing: 16) {
            Image(systemName: "lock.trianglebadge.exclamationmark")
                .font(.system(size: 50))
                .foregroundStyle(.red)

            Text("PIN Locked")
                .font(.title3).fontWeight(.semibold)

            Text("Retry in \(pinManager.lockoutRemaining) seconds")
                .font(.caption).foregroundStyle(.secondary)
        }
    }
}
