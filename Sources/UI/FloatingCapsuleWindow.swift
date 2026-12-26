import AppKit
import SwiftUI

private final class NonActivatingInteractivePanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

@MainActor
final class FloatingCapsuleController {
    private var panel: NSPanel?
    private weak var appState: AppState?
    private var currentSize = CGSize(width: 340, height: 58)

    func bind(appState: AppState) {
        self.appState = appState
    }

    func show() {
        guard let appState else { return }

        if panel == nil {
            let contentView = FloatingCapsuleView(appState: appState) { [weak self] size in
                self?.resize(to: size)
            }
            let hosting = NSHostingView(rootView: contentView)
            hosting.frame = NSRect(origin: .zero, size: currentSize)

            let panel = NonActivatingInteractivePanel(
                contentRect: NSRect(origin: .zero, size: currentSize),
                styleMask: [.borderless, .nonactivatingPanel],
                backing: .buffered,
                defer: false
            )
            panel.isFloatingPanel = true
            panel.level = .floating
            panel.backgroundColor = .clear
            panel.isOpaque = false
            panel.hasShadow = false
            panel.ignoresMouseEvents = false
            panel.hidesOnDeactivate = false
            panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .transient]
            panel.contentView = hosting
            self.panel = panel
        }

        resize(to: targetPanelSize(for: appState))
        panel?.orderFrontRegardless()
    }

    func hide() {
        panel?.orderOut(nil)
    }

    func resize(to newSize: CGSize) {
        guard let panel else { return }
        if abs(currentSize.width - newSize.width) > 1 || abs(currentSize.height - newSize.height) > 1 {
            currentSize = newSize
        }
        positionBottomCenter(size: currentSize, panel: panel)
    }

    private func targetPanelSize(for appState: AppState) -> CGSize {
        if case .selectionPreview = appState.phase, appState.selectionEditSession != nil {
            return CGSize(width: 480, height: 248)
        }
        if case .typingNudge = appState.phase {
            return CGSize(width: 460, height: 64)
        }
        let isTranslation = appState.activeContext?.effectiveMode == .translation
        let hasPreview = !appState.isLiveCursorDraftActive && !appState.livePreviewText.isEmpty
        if isTranslation && hasPreview {
            return CGSize(width: 460, height: 156)
        }
        if isTranslation || hasPreview {
            return CGSize(width: 460, height: 112)
        }
        return CGSize(width: 360, height: 60)
    }

    private func positionBottomCenter(size: CGSize, panel: NSPanel) {
        let mouseLocation = NSEvent.mouseLocation
        let targetScreen = NSScreen.screens.first(where: { NSMouseInRect(mouseLocation, $0.frame, false) })
            ?? NSScreen.main
            ?? NSScreen.screens.first
        guard let screen = targetScreen else { return }

        let visible = screen.visibleFrame
        let x = visible.midX - size.width / 2
        let y = visible.minY + 34
        panel.setFrame(NSRect(x: x, y: y, width: size.width, height: size.height), display: true)
    }
}

private struct FloatingCapsuleView: View {
    let appState: AppState
    let onPreferredSizeChange: (CGSize) -> Void

    private var desiredSize: CGSize {
        if case .selectionPreview = appState.phase, appState.selectionEditSession != nil {
            return CGSize(width: 480, height: 248)
        }
        if case .typingNudge = appState.phase {
            return CGSize(width: 460, height: 64)
        }
        let isTranslation = shouldShowTranslationBar
        let hasPreview = shouldShowLivePreview
        if isTranslation && hasPreview {
            return CGSize(width: 460, height: 156)
        }
        if isTranslation || hasPreview {
            return CGSize(width: 460, height: 112)
        }
        return CGSize(width: 360, height: 60)
    }

    var body: some View {
        VStack(spacing: 8) {
            Spacer(minLength: 0)

            if case .selectionPreview = appState.phase, let session = appState.selectionEditSession {
                selectionPreviewCard(session: session)
                    .transition(.opacity.combined(with: .move(edge: .bottom)))
            } else if case .typingNudge = appState.phase {
                typingNudgePill
                    .transition(.opacity.combined(with: .move(edge: .bottom)))
            } else {
                if shouldShowLivePreview {
                    Text(trailingPreview)
                        .font(.system(size: 12.5, weight: .regular))
                        .foregroundStyle(.white.opacity(0.92))
                        .lineLimit(2)
                        .multilineTextAlignment(.center)
                        .padding(.horizontal, 14)
                        .padding(.vertical, 7)
                        .frame(maxWidth: 430)
                        .background(
                            RoundedRectangle(cornerRadius: 12, style: .continuous)
                                .fill(.black.opacity(0.76))
                                .overlay(
                                    RoundedRectangle(cornerRadius: 12, style: .continuous)
                                        .strokeBorder(.white.opacity(0.14), lineWidth: 1)
                                )
                        )
                        .shadow(color: .black.opacity(0.24), radius: 10, y: 4)
                        .transition(.opacity.combined(with: .move(edge: .bottom)))
                }

                if shouldShowTranslationBar {
                    translationLanguageBar
                        .transition(.opacity.combined(with: .move(edge: .bottom)))
                }

                capsuleBar
            }
        }
        .frame(width: desiredSize.width, height: desiredSize.height, alignment: .bottom)
        .animation(.easeOut(duration: 0.14), value: appState.livePreviewText)
        .animation(.easeOut(duration: 0.16), value: appState.phase)
        .onChange(of: desiredSize) { _, newSize in
            onPreferredSizeChange(newSize)
        }
    }

    private var capsuleBar: some View {
        HStack(spacing: 10) {
            statusLeading
            statusCenter
            if let badge = contextBadge {
                Text(badge)
                    .font(.system(size: 10.5, weight: .semibold))
                    .foregroundStyle(.white.opacity(0.88))
                    .padding(.horizontal, 7)
                    .padding(.vertical, 3)
                    .background(badgeBackground, in: Capsule())
            }
            if case .recording = appState.phase {
                HStack(spacing: 4) {
                    Button {
                        appState.commitRecordingFromUI()
                    } label: {
                        Image(systemName: "checkmark.circle.fill")
                            .font(.system(size: 16))
                            .foregroundStyle(.green)
                    }
                    .buttonStyle(.plain)
                    .help("Finish and insert")

                    Button {
                        appState.cancelRecordingFromUI()
                    } label: {
                        Image(systemName: "xmark.circle.fill")
                            .font(.system(size: 16))
                            .foregroundStyle(.white.opacity(0.55))
                    }
                    .buttonStyle(.plain)
                    .help("Cancel recording (Esc)")
                }
            }
        }
        .padding(.horizontal, 15)
        .padding(.vertical, 9)
        .frame(minWidth: 220, maxWidth: 350, minHeight: 46)
        .background(
            Capsule()
                .fill(.black.opacity(0.86))
                .overlay(
                    Capsule()
                        .strokeBorder(.white.opacity(0.16), lineWidth: 1)
                )
        )
        .shadow(color: .black.opacity(0.28), radius: 14, y: 6)
    }

    private var typingNudgePill: some View {
        HStack(spacing: 10) {
            Image(systemName: "waveform.badge.mic")
                .font(.system(size: 14, weight: .semibold))
                .foregroundStyle(.cyan)
            Text("Typing a lot? Try \(appState.settings.primaryDictationShortcutDisplay) to dictate faster")
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(.white.opacity(0.95))
                .lineLimit(1)
            Spacer(minLength: 4)
            Button("Don't show") {
                appState.disableContextualNudge()
            }
            .buttonStyle(.plain)
            .font(.system(size: 11, weight: .medium))
            .foregroundStyle(.white.opacity(0.62))

            Button {
                appState.dismissTypingNudge()
            } label: {
                Image(systemName: "xmark.circle.fill")
                    .font(.system(size: 15))
                    .foregroundStyle(.white.opacity(0.55))
            }
            .buttonStyle(.plain)
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 10)
        .frame(maxWidth: 446, minHeight: 44)
        .background(
            Capsule()
                .fill(.black.opacity(0.86))
                .overlay(
                    Capsule()
                        .strokeBorder(.cyan.opacity(0.32), lineWidth: 1)
                )
        )
        .shadow(color: .black.opacity(0.28), radius: 14, y: 6)
    }

    private var translationLanguageBar: some View {
        HStack(spacing: 6) {
            Image(systemName: "translate")
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(.cyan)

            ForEach(appState.configuredTranslationLanguages) { lang in
                let isSelected = lang.code == appState.activeTranslationLanguage.code
                Button {
                    appState.selectTranslationLanguage(lang.code)
                } label: {
                    Text(lang.shortBadge)
                        .font(.system(size: 11, weight: isSelected ? .bold : .medium))
                        .foregroundStyle(isSelected ? .black : .white.opacity(0.85))
                        .padding(.horizontal, 9)
                        .padding(.vertical, 4)
                        .background(
                            Capsule().fill(isSelected ? Color.cyan : Color.white.opacity(0.14))
                        )
                }
                .buttonStyle(.plain)
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
        .background(
            Capsule()
                .fill(.black.opacity(0.82))
                .overlay(
                    Capsule()
                        .strokeBorder(.white.opacity(0.14), lineWidth: 1)
                )
        )
        .shadow(color: .black.opacity(0.22), radius: 10, y: 4)
    }

    private func selectionPreviewCard(session: SelectionEditSession) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                Image(systemName: "sparkles")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(.purple)
                Text("Selection Edit · Round \(session.roundCount)")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(.white)
                if !session.context.appName.isEmpty && session.context.appName != "Unknown" {
                    Text(session.context.appName)
                        .font(.system(size: 10.5, weight: .medium))
                        .foregroundStyle(.white.opacity(0.75))
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(.white.opacity(0.12), in: Capsule())
                }
                Spacer()
                Button {
                    appState.cancelSelectionEditSession()
                } label: {
                    Image(systemName: "xmark")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(.white.opacity(0.65))
                }
                .buttonStyle(.plain)
                .help("Discard edit (Esc)")
            }

            if !session.latestInstruction.isEmpty {
                Text("Instruction: \(session.latestInstruction)")
                    .font(.system(size: 11))
                    .foregroundStyle(.white.opacity(0.65))
                    .lineLimit(1)
            }

            ScrollView {
                Text(session.currentDraft)
                    .font(.system(size: 13))
                    .foregroundStyle(.white.opacity(0.95))
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .textSelection(.enabled)
            }
            .frame(maxHeight: 104)
            .padding(10)
            .background(.white.opacity(0.08), in: RoundedRectangle(cornerRadius: 10, style: .continuous))

            HStack(spacing: 8) {
                Button {
                    appState.startSelectionFollowUpRecording()
                } label: {
                    Label("Speak Follow-up", systemImage: "mic.fill")
                        .font(.system(size: 11.5, weight: .semibold))
                        .foregroundStyle(.white)
                        .padding(.horizontal, 10)
                        .padding(.vertical, 6)
                        .background(.white.opacity(0.16), in: Capsule())
                }
                .buttonStyle(.plain)

                if session.canUndo {
                    Button {
                        appState.undoSelectionEditRound()
                    } label: {
                        Label("Undo", systemImage: "arrow.uturn.backward")
                            .font(.system(size: 11.5, weight: .medium))
                            .foregroundStyle(.white.opacity(0.85))
                            .padding(.horizontal, 9)
                            .padding(.vertical, 6)
                            .background(.white.opacity(0.12), in: Capsule())
                    }
                    .buttonStyle(.plain)
                }

                Spacer()

                Button {
                    appState.copySelectionEditDraft()
                } label: {
                    Text("Copy")
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(.white.opacity(0.88))
                        .padding(.horizontal, 10)
                        .padding(.vertical, 6)
                        .background(.white.opacity(0.12), in: Capsule())
                }
                .buttonStyle(.plain)

                Button {
                    appState.applySelectionEditDraft()
                } label: {
                    Label("Replace", systemImage: "checkmark")
                        .font(.system(size: 11.5, weight: .bold))
                        .foregroundStyle(.white)
                        .padding(.horizontal, 12)
                        .padding(.vertical, 6)
                        .background(Color.blue, in: Capsule())
                }
                .buttonStyle(.plain)
            }
        }
        .padding(14)
        .frame(width: 468)
        .background(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .fill(.black.opacity(0.88))
                .overlay(
                    RoundedRectangle(cornerRadius: 16, style: .continuous)
                        .strokeBorder(.white.opacity(0.16), lineWidth: 1)
                )
        )
        .shadow(color: .black.opacity(0.34), radius: 18, y: 8)
    }

    private var shouldShowTranslationBar: Bool {
        guard appState.activeContext?.effectiveMode == .translation else { return false }
        switch appState.phase {
        case .recording, .transcribing, .rewriting:
            return true
        default:
            return false
        }
    }

    private var shouldShowLivePreview: Bool {
        guard !appState.isLiveCursorDraftActive else { return false }
        guard !appState.livePreviewText.isEmpty else { return false }
        switch appState.phase {
        case .recording, .transcribing, .rewriting:
            return true
        default:
            return false
        }
    }

    private var trailingPreview: String {
        let text = appState.livePreviewText
        if text.count <= 68 {
            return text
        }
        return "…" + String(text.suffix(66))
    }

    @ViewBuilder
    private var statusLeading: some View {
        switch appState.phase {
        case .recording(let locked):
            Circle()
                .fill(locked ? Color.orange : Color.red)
                .frame(width: 9, height: 9)
                .shadow(color: (locked ? Color.orange : Color.red).opacity(0.75), radius: 5)
        case .transcribing, .rewriting, .loadingModels:
            ProgressView()
                .controlSize(.small)
                .tint(.white)
        case .completed:
            Image(systemName: "checkmark.circle.fill")
                .foregroundStyle(.green)
                .font(.system(size: 15))
        case .error:
            Image(systemName: "exclamationmark.triangle.fill")
                .foregroundStyle(.yellow)
                .font(.system(size: 15))
        case .idle, .selectionPreview, .typingNudge:
            EmptyView()
        }
    }

    @ViewBuilder
    private var statusCenter: some View {
        switch appState.phase {
        case .recording(let locked):
            HStack(spacing: 7) {
                WaveformBarsView(levels: appState.waveformLevels)
                if appState.settings.enableWhisperMode {
                    Image(systemName: "waveform.low")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(.cyan)
                }
                if appState.liveSegmentCount > 0 {
                    Text(verbatim: "✓\(appState.liveSegmentCount)")
                        .font(.system(size: 10, weight: .bold))
                        .foregroundStyle(.green)
                }
                if locked {
                    Text("LOCKED")
                        .font(.system(size: 10, weight: .bold))
                        .foregroundStyle(.orange)
                }
            }
        case .transcribing:
            Text("Transcribing…")
                .font(.system(size: 13, weight: .medium))
                .foregroundStyle(.white)
        case .rewriting:
            Text(appState.activeContext?.effectiveMode == .translation ? String(localized: "Translating…") : String(localized: "Polishing…"))
                .font(.system(size: 13, weight: .medium))
                .foregroundStyle(.white)
        case .loadingModels(let msg):
            Text(msg)
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(.white)
                .lineLimit(1)
        case .completed(let timing):
            Text("Polished · \(timing)")
                .font(.system(size: 12.5, weight: .medium))
                .foregroundStyle(.white)
        case .error(let msg):
            Text(msg)
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(.white)
                .lineLimit(1)
        case .idle, .selectionPreview, .typingNudge:
            EmptyView()
        }
    }

    private var contextBadge: String? {
        guard let ctx = appState.activeContext else { return nil }
        switch appState.phase {
        case .recording, .transcribing, .rewriting:
            switch ctx.effectiveMode {
            case .translation:
                return "→ \(appState.activeTranslationLanguage.shortBadge)"
            case .selectionEdit:
                if let session = appState.selectionEditSession {
                    return String(localized: "Edit #\(session.roundCount + 1)")
                }
                return String(localized: "Edit")
            case .dictation:
                return ctx.scene.badgeName
            }
        default:
            return nil
        }
    }

    private var badgeBackground: Color {
        if appState.activeContext?.effectiveMode == .translation {
            return Color.cyan.opacity(0.28)
        }
        if appState.activeContext?.effectiveMode == .selectionEdit {
            return Color.purple.opacity(0.32)
        }
        return Color.white.opacity(0.14)
    }
}

private struct WaveformBarsView: View {
    let levels: [Float]

    var body: some View {
        HStack(spacing: 2.5) {
            ForEach(Array(levels.enumerated()), id: \.offset) { _, level in
                Capsule()
                    .fill(.white.opacity(0.92))
                    .frame(width: 2.8, height: max(4, CGFloat(level) * 24))
                    .animation(.easeOut(duration: 0.08), value: level)
            }
        }
        .frame(height: 24)
    }
}
