import SwiftUI
#if canImport(UIKit)
import UIKit
#endif

/// Favorites / nhentai login trace (SyncDiagnostics), so a failed sync can be copied and shared.
/// Contains cookie names, lengths, expiry and HTTP statuses only, never cookie or token values.
struct SyncLogView: View {
    @Environment(\.dismiss) private var dismiss
    @State private var text = SyncDiagnostics.snapshot()
    @State private var copied = false

    var body: some View {
        NavigationStack {
            ScrollView {
                Text(text)
                    .font(.system(.caption2, design: .monospaced))
                    .textSelection(.enabled)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(12)
            }
            .navigationTitle("Sync log")
            #if os(iOS)
            .navigationBarTitleDisplayMode(.inline)
            #endif
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Close") { dismiss() }
                }
                ToolbarItem(placement: .primaryAction) {
                    Button {
                        #if canImport(UIKit)
                        UIPasteboard.general.string = text
                        #endif
                        copied = true
                    } label: {
                        Label(copied ? "Copied" : "Copy", systemImage: copied ? "checkmark" : "doc.on.doc")
                    }
                }
                ToolbarItem(placement: .bottomBar) {
                    HStack {
                        Button("Refresh") { text = SyncDiagnostics.snapshot(); copied = false }
                        Spacer()
                        Button("Clear", role: .destructive) {
                            SyncDiagnostics.clear()
                            text = SyncDiagnostics.snapshot()
                        }
                    }
                }
            }
        }
    }
}
