import SwiftUI
import Combine
import QuartzCore

/// ProMotion 120Hz CADisplayLinkドライバー
final class DisplayLinkDriver: ObservableObject {
    @Published var tick: UInt64 = 0
    private var displayLink: CADisplayLink?
    var onFrame: (() -> Void)?

    func start() {
        guard displayLink == nil else { return }
        let link = CADisplayLink(target: self, selector: #selector(handleFrame))
        #if os(iOS)
        if EcoMode.shared.isEnabled {
            link.preferredFrameRateRange = CAFrameRateRange(minimum: 20, maximum: 30, preferred: 30)
        } else {
            link.preferredFrameRateRange = CAFrameRateRange(minimum: 80, maximum: 120, preferred: 120)
        }
        #endif
        link.add(to: .main, forMode: .common)
        displayLink = link
    }

    func stop() {
        displayLink?.invalidate()
        displayLink = nil
    }

    @objc private func handleFrame(_ link: CADisplayLink) {
        onFrame?()
        tick &+= 1
    }

    deinit { stop() }
}
