import AppKit
import SwiftUI

@MainActor
final class FloatingCapsuleController {
    private var panel: NSPanel?
    private weak var appState: AppState?

    func bind(appState: AppState) {
        self.appState = appState
    }

    func show() {
        guard let appState else { return }

        if panel == nil {
            let contentView = FloatingCapsuleView(appState: appState)
            let hosting = NSHostingView(rootView: contentView)
            hosting.frame = NSRect(x: 0, y: 0, width: 460, height: 112)

            let panel = NSPanel(
                contentRect: NSRect(x: 0, y: 0, width: 460, height: 112),
                styleMask: [.borderless, .nonactivatingPanel],
                backing: .buffered,
                defer: false
            )
            panel.isFloatingPanel = true
            panel.level = .floating
            panel.backgroundColor = .clear
            panel.isOpaque = false
            panel.hasShadow = false
            panel.ignoresMouseEvents = true
            panel.hidesOnDeactivate = false
            panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .transient]
            panel.contentView = hosting
            self.panel = panel
        }

        positionBottomCenter()
        panel?.orderFrontRegardless()
    }

    func hide() {
        panel?.orderOut(nil)
    }

    private func positionBottomCenter() {
        guard let panel else { return }
        let mouseLocation = NSEvent.mouseLocation
        let targetScreen = NSScreen.screens.first(where: { NSMouseInRect(mouseLocation, $0.frame, false) })
            ?? NSScreen.main
            ?? NSScreen.screens.first
        guard let screen = targetScreen else { return }

        let visible = screen.visibleFrame
        let size = panel.frame.size
        let x = visible.midX - size.width / 2
        let y = visible.minY + 34
        panel.setFrameOrigin(NSPoint(x: x, y: y))
    }
}

private struct FloatingCapsuleView: View {
    let appState: AppState

    var body: some View {
        VStack(spacing: 8) {
            Spacer(minLength: 0)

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

            HStack(spacing: 12) {
                statusLeading
                statusCenter
                if let badge = contextBadge {
                    Text(badge)
                        .font(.system(size: 10.5, weight: .semibold))
                        .foregroundStyle(.white.opacity(0.85))
                        .padding(.horizontal, 7)
                        .padding(.vertical, 3)
                        .background(.white.opacity(0.14), in: Capsule())
                }
            }
            .padding(.horizontal, 16)
            .padding(.vertical, 10)
            .frame(minWidth: 210, maxWidth: 320, minHeight: 46)
            .background(
                Capsule()
                    .fill(.black.opacity(0.84))
                    .overlay(
                        Capsule()
                            .strokeBorder(.white.opacity(0.16), lineWidth: 1)
                    )
            )
            .shadow(color: .black.opacity(0.28), radius: 14, y: 6)
        }
        .frame(width: 460, height: 112, alignment: .bottom)
        .animation(.easeOut(duration: 0.14), value: appState.livePreviewText)
    }

    private var shouldShowLivePreview: Bool {
        // When typing directly into the active input box, keep the capsule compact without a duplicate preview bubble.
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
        case .idle:
            EmptyView()
        }
    }

    @ViewBuilder
    private var statusCenter: some View {
        switch appState.phase {
        case .recording(let locked):
            HStack(spacing: 8) {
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
            Text("Polishing…")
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
        case .idle:
            EmptyView()
        }
    }

    private var contextBadge: String? {
        guard let ctx = appState.activeContext else { return nil }
        switch appState.phase {
        case .recording, .transcribing, .rewriting:
            return ctx.effectiveMode == .selectionEdit ? String(localized: "Edit") : ctx.scene.badgeName
        default:
            return nil
        }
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
