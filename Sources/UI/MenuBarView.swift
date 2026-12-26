import AppKit
import SwiftUI

struct MenuBarView: View {
    @Environment(\.openWindow) private var openWindow
    let appState: AppState

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text(verbatim: "Voice More")
                        .font(.headline)
                    Text(statusSubtitle)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                }
                Spacer()
                Circle()
                    .fill(statusDotColor)
                    .frame(width: 8, height: 8)
            }

            Divider()

            HStack {
                Label("Dictate", systemImage: "keyboard")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Spacer()
                Text(appState.settings.primaryDictationShortcutDisplay)
                    .font(.caption.weight(.semibold))
            }

            HStack {
                Label("Translate", systemImage: "translate")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Spacer()
                Text("\(appState.settings.primaryTranslationShortcutDisplay) → \(appState.activeTranslationLanguage.shortBadge)")
                    .font(.caption.weight(.semibold))
            }

            Toggle("Live Type Draft & Polish", isOn: Binding(
                get: { appState.settings.enableLiveCursorDraft },
                set: { newValue in appState.updateSettings { $0.enableLiveCursorDraft = newValue } }
            ))
            .toggleStyle(.switch)
            .controlSize(.small)

            Toggle("AI Polish (Local LLM)", isOn: Binding(
                get: { appState.settings.enableLLMRewrite },
                set: { newValue in appState.updateSettings { $0.enableLLMRewrite = newValue } }
            ))
            .toggleStyle(.switch)
            .controlSize(.small)

            Toggle("Selection Voice Edit", isOn: Binding(
                get: { appState.settings.enableSelectionEdit },
                set: { newValue in appState.updateSettings { $0.enableSelectionEdit = newValue } }
            ))
            .toggleStyle(.switch)
            .controlSize(.small)

            Toggle("Whisper Mode (Quiet Speech)", isOn: Binding(
                get: { appState.settings.enableWhisperMode },
                set: { newValue in appState.updateSettings { $0.enableWhisperMode = newValue } }
            ))
            .toggleStyle(.switch)
            .controlSize(.small)

            Toggle("Incognito Mode (Skip History)", isOn: Binding(
                get: { appState.settings.incognitoMode },
                set: { newValue in appState.updateSettings { $0.incognitoMode = newValue } }
            ))
            .toggleStyle(.switch)
            .controlSize(.small)

            if let latest = appState.historyRecords.first {
                Divider()
                VStack(alignment: .leading, spacing: 4) {
                    Text("Last Dictation")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                    Text(latest.finalText)
                        .font(.caption)
                        .lineLimit(2)
                    Button("Copy Last Result") {
                        NSPasteboard.general.clearContents()
                        NSPasteboard.general.setString(latest.finalText, forType: .string)
                    }
                    .buttonStyle(.link)
                    .font(.caption)
                }
            }

            Divider()

            HStack(spacing: 8) {
                if appState.isLoadingModels {
                    Button("Cancel Loading") {
                        appState.cancelModelLoading()
                    }
                } else {
                    Button(appState.asrLoaded ? String(localized: "Reload Models") : String(localized: "Preload Models")) {
                        appState.startPreloadModels()
                    }
                }

                Spacer()

                Button("Open Dashboard…") {
                    openDashboard()
                }
                .keyboardShortcut(",", modifiers: .command)
            }

            Button("Quit Voice More") {
                NSApplication.shared.terminate(nil)
            }
            .buttonStyle(.plain)
            .foregroundStyle(.secondary)
            .font(.caption)
        }
        .padding(14)
        .frame(width: 280)
    }

    private func openDashboard() {
        appState.setDashboardVisible(true)
        openWindow(id: "dashboard")
        NSApp.activate(ignoringOtherApps: true)
    }

    private var statusSubtitle: String {
        if !appState.permissions.allGranted {
            return String(localized: "Permissions required")
        }
        if appState.isLoadingModels {
            return appState.modelStatusMessage
        }
        if appState.asrLoaded && (!appState.settings.enableLLMRewrite || appState.llmLoaded) {
            return String(localized: "Offline & Ready")
        }
        return appState.modelStatusMessage
    }

    private var statusDotColor: Color {
        if !appState.permissions.allGranted { return .orange }
        if appState.phase.isBusy { return .red }
        if appState.asrLoaded { return .green }
        return .secondary
    }
}
