import AppKit
import SwiftUI

struct MenuBarView: View {
    @Environment(\.openWindow) private var openWindow
    @Environment(\.dismiss) private var dismiss
    @Environment(\.colorScheme) private var colorScheme
    let appState: AppState

    @State private var copiedRecently = false
    @State private var copyResetTask: Task<Void, Never>?

    private var tileSurface: Color {
        colorScheme == .dark ? Color.white.opacity(0.09) : Color.black.opacity(0.055)
    }

    private var latestRecognizedRecord: DictationRecord? {
        appState.visibleHistoryRecords.first { !$0.isUnrecognized && !$0.finalText.isEmpty }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            // 1. Header
            HStack(spacing: 10) {
                AppGlyphIcon(size: 34)

                VStack(alignment: .leading, spacing: 1) {
                    Text(verbatim: "Voice More")
                        .font(.body.weight(.semibold))
                    StatusRowView(status: appState.appStatus, dotSize: 7)
                }

                Spacer(minLength: 4)

                Button {
                    openMainWindow(tab: .general)
                } label: {
                    Image(systemName: "gearshape")
                        .font(.system(size: 14.5))
                        .foregroundStyle(.secondary)
                        .frame(width: 30, height: 30)
                        .contentShape(Circle())
                }
                .buttonStyle(.plain)
                .help(String(localized: "Settings"))
                .accessibilityLabel(String(localized: "Settings"))
            }
            .padding(.horizontal, 4)
            .padding(.top, 2)

            // 2. Shortcuts & Translation Language
            VStack(spacing: 0) {
                HStack(spacing: 8) {
                    Text(String(localized: "history.filter.dictation", defaultValue: "Dictation"))
                        .font(.body)
                    Spacer()
                    if let primary = appState.settings.dictationShortcuts.first {
                        ShortcutKeycapsView(binding: primary, size: .compact)
                    }
                }
                .frame(height: 36)
                .padding(.horizontal, 12)

                Divider()
                    .padding(.horizontal, 12)

                HStack(spacing: 8) {
                    Text("Translate to")
                        .font(.body)

                    Menu {
                        ForEach(appState.configuredTranslationLanguages) { lang in
                            Button {
                                appState.selectTranslationLanguage(lang.code)
                            } label: {
                                if lang.code == appState.activeTranslationLanguage.code {
                                    Label(lang.shortBadge, systemImage: "checkmark")
                                } else {
                                    Text(lang.shortBadge)
                                }
                            }
                        }
                    } label: {
                        HStack(spacing: 4) {
                            Text(appState.activeTranslationLanguage.shortBadge)
                                .font(.callout.weight(.medium))
                                .foregroundStyle(.primary)
                            Image(systemName: "chevron.up.chevron.down")
                                .font(.system(size: 9.5, weight: .semibold))
                                .foregroundStyle(.secondary)
                        }
                        .padding(.horizontal, 9)
                        .frame(height: 24)
                        .background(
                            RoundedRectangle(cornerRadius: 7, style: .continuous)
                                .fill(colorScheme == .dark ? Color.white.opacity(0.12) : Color.black.opacity(0.07))
                        )
                    }
                    .menuStyle(.button)
                    .buttonStyle(.plain)
                    .menuIndicator(.hidden)
                    .fixedSize()
                    .accessibilityLabel(String(localized: "Target Languages"))

                    Spacer()

                    if let trans = appState.settings.translationShortcuts.first {
                        ShortcutKeycapsView(binding: trans, size: .compact)
                    }
                }
                .frame(height: 36)
                .padding(.horizontal, 12)
            }
            .background(tileSurface, in: RoundedRectangle(cornerRadius: 14, style: .continuous))

            // 3. 2x3 Control Center Toggle Grid
            LazyVGrid(
                columns: [
                    GridItem(.flexible(), spacing: 8),
                    GridItem(.flexible(), spacing: 8)
                ],
                spacing: 8
            ) {
                toggleTile(
                    title: String(localized: "AI Polish"),
                    symbol: "sparkles",
                    isOn: appState.settings.enableLLMRewrite
                ) {
                    appState.updateSettings { $0.enableLLMRewrite.toggle() }
                }

                toggleTile(
                    title: String(localized: "Type As You Speak"),
                    symbol: "character.cursor.ibeam",
                    isOn: appState.settings.enableLiveCursorDraft
                ) {
                    appState.updateSettings { $0.enableLiveCursorDraft.toggle() }
                }

                toggleTile(
                    title: String(localized: "Selection Edit"),
                    symbol: "highlighter",
                    isOn: appState.settings.enableSelectionEdit
                ) {
                    appState.updateSettings { $0.enableSelectionEdit.toggle() }
                }

                toggleTile(
                    title: String(localized: "Quiet Voice"),
                    symbol: "ear",
                    isOn: appState.settings.enableWhisperMode
                ) {
                    appState.updateSettings { $0.enableWhisperMode.toggle() }
                }

                toggleTile(
                    title: String(localized: "Incognito"),
                    symbol: "eye.slash",
                    isOn: appState.settings.incognitoMode
                ) {
                    appState.updateSettings { $0.incognitoMode.toggle() }
                }

                toggleTile(
                    title: String(localized: "Sounds"),
                    symbol: "speaker.wave.2",
                    isOn: appState.settings.enableInteractionSounds
                ) {
                    appState.updateSettings { $0.enableInteractionSounds.toggle() }
                }
            }

            // 4. Last Result
            if let latest = latestRecognizedRecord {
                HStack(spacing: 8) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Last Result")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                        Text(latest.finalText.replacingOccurrences(of: "\n", with: " "))
                            .font(.body)
                            .lineLimit(2)
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)

                    Button {
                        copyLatest(latest.finalText)
                    } label: {
                        Image(systemName: copiedRecently ? "checkmark" : "doc.on.doc")
                            .font(.system(size: 13.5, weight: copiedRecently ? .bold : .regular))
                            .foregroundStyle(copiedRecently ? Color("StatusGreenText") : .secondary)
                            .frame(width: 30, height: 30)
                            .contentShape(Circle())
                    }
                    .buttonStyle(.plain)
                    .help(String(localized: "Copy"))
                    .accessibilityLabel(String(localized: "Copy"))
                }
                .padding(.vertical, 10)
                .padding(.leading, 12)
                .padding(.trailing, 8)
                .background(tileSurface, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
            }

            // 5. Footer Actions
            HStack {
                Button {
                    openMainWindow(tab: nil)
                } label: {
                    Text("Open Voice More")
                        .font(.body)
                        .padding(.horizontal, 14)
                        .frame(height: 30)
                        .background(tileSurface, in: Capsule())
                }
                .buttonStyle(.plain)

                Spacer()

                Button {
                    appState.commitPendingDeletion()
                    NSApplication.shared.terminate(nil)
                } label: {
                    Text("Quit")
                        .font(.body)
                        .padding(.horizontal, 14)
                        .frame(height: 30)
                        .background(tileSurface, in: Capsule())
                }
                .buttonStyle(.plain)
            }
        }
        .padding(12)
        .frame(width: 372)
        .environment(\.controlActiveState, .active)
        .onDisappear {
            copyResetTask?.cancel()
            copyResetTask = nil
            copiedRecently = false
        }
    }

    private func toggleTile(
        title: String,
        symbol: String,
        isOn: Bool,
        action: @escaping () -> Void
    ) -> some View {
        Button(action: action) {
            HStack(spacing: 8) {
                ZStack {
                    Circle()
                        .fill(isOn ? Color.accentColor : Color.primary.opacity(0.09))
                        .frame(width: 30, height: 30)
                    Image(systemName: symbol)
                        .font(.system(size: 13.5, weight: .medium))
                        .foregroundStyle(isOn ? .white : .primary)
                }

                Text(title)
                    .font(.system(size: 12.5))
                    .foregroundStyle(.primary)
                    .lineLimit(1)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, 8)
            .frame(height: 48)
            .background(tileSurface, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
            .contentShape(RoundedRectangle(cornerRadius: 14, style: .continuous))
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(isOn ? .isSelected : [])
    }

    private func copyLatest(_ text: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
        copiedRecently = true
        copyResetTask?.cancel()
        copyResetTask = Task {
            try? await Task.sleep(for: .seconds(1.2))
            guard !Task.isCancelled else { return }
            copiedRecently = false
        }
    }

    private func openMainWindow(tab: DashboardTab?) {
        dismiss()
        appState.commitPendingDeletion()
        appState.dismissToast()
        if let tab {
            appState.selectedTab = tab
        }
        appState.setDashboardVisible(true)
        openWindow(id: "dashboard")
        NSApp.activate(ignoringOtherApps: true)
    }
}
