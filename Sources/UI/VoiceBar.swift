import AppKit
import QuartzCore
import SwiftUI

private final class NonActivatingVoiceBarPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }

    /// Prevent AppKit from clamping cross-display moves back onto the previous screen
    /// when displays have negative origins, vertical stacking, or mismatched heights.
    override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect {
        frameRect
    }
}

struct VoiceBarScreenGeometry: Equatable, Sendable {
    let displayID: UInt32
    let frame: CGRect
    let visibleFrame: CGRect
}

enum VoiceBarPlacement {
    static func selectScreen(
        for mouseLocation: CGPoint,
        screens: [VoiceBarScreenGeometry]
    ) -> VoiceBarScreenGeometry? {
        guard !screens.isEmpty else { return nil }
        if let exact = screens.first(where: { screen in
            mouseLocation.x >= screen.frame.minX && mouseLocation.x <= screen.frame.maxX
                && mouseLocation.y >= screen.frame.minY && mouseLocation.y <= screen.frame.maxY
        }) {
            return exact
        }
        return screens.min { lhs, rhs in
            squaredDistance(from: mouseLocation, to: lhs.frame) < squaredDistance(from: mouseLocation, to: rhs.frame)
        }
    }

    static func panelFrame(
        barSize: CGSize,
        in visibleFrame: CGRect,
        bottomMargin: CGFloat = VoiceBarController.bottomMargin,
        panelInset: CGFloat = VoiceBarController.panelInset
    ) -> CGRect {
        let clampedBarWidth = min(barSize.width, max(110, visibleFrame.width - 16))
        let panelWidth = clampedBarWidth + panelInset * 2
        let panelHeight = barSize.height + panelInset * 2
        let desiredX = round(visibleFrame.midX - panelWidth / 2)
        let minAllowedX = visibleFrame.minX - panelInset
        let maxAllowedX = visibleFrame.maxX + panelInset - panelWidth
        let x = minAllowedX <= maxAllowedX
            ? min(max(desiredX, minAllowedX), maxAllowedX)
            : desiredX
        let y = round(visibleFrame.minY + bottomMargin - panelInset)
        return CGRect(x: x, y: y, width: panelWidth, height: panelHeight)
    }

    /// Returns the effective usable frame for placing the Voice Bar on `screen`.
    /// When a fullscreen Space occupies `screen`, macOS hides the Dock even though `NSScreen.visibleFrame`
    /// still subtracts the persistent Dock area; using `screen.frame` avoids leaving a ghost-Dock gap.
    static func effectiveVisibleFrame(
        for screen: VoiceBarScreenGeometry,
        isFullscreenOnDisplay: Bool
    ) -> CGRect {
        isFullscreenOnDisplay ? screen.frame : screen.visibleFrame
    }

    /// Detects whether a native fullscreen app window currently occupies the entire bounds of `displayID`.
    static func isDisplayOccupiedByFullscreenApp(
        displayID: UInt32,
        displayBounds: CGRect,
        onScreenWindows: [[String: Any]]
    ) -> Bool {
        let ignoredOwners: Set<String> = ["Finder", "Dock", "Window Server", "Wallpaper"]
        for info in onScreenWindows {
            let layer = (info[kCGWindowLayer as String] as? Int) ?? -1
            guard layer == 0 else { continue }
            if let owner = info[kCGWindowOwnerName as String] as? String, ignoredOwners.contains(owner) {
                continue
            }
            guard let boundsDict = info[kCGWindowBounds as String] as? NSDictionary,
                  let winRect = CGRect(dictionaryRepresentation: boundsDict) else {
                continue
            }
            if abs(winRect.minX - displayBounds.minX) <= 2,
               abs(winRect.minY - displayBounds.minY) <= 2,
               winRect.width >= displayBounds.width - 2,
               winRect.height >= displayBounds.height - 2 {
                return true
            }
        }
        return false
    }

    /// Geometry for an animated Voice Bar size transition that expands the panel first (preventing
    /// shadow/overshoot clipping) and keeps the bar's screen coordinates continuous before and after.
    struct ResizeTransitionGeometry: Equatable, Sendable {
        let unionPanelFrame: CGRect
        let targetPanelFrame: CGRect
        let startGlassFrameInUnion: CGRect
        let endGlassFrameInUnion: CGRect
        let finalGlassFrameInTarget: CGRect
    }

    static func transitionGeometry(
        fromPanelFrame oldPanelFrame: CGRect,
        currentGlassFrameInOldPanel: CGRect,
        toBarSize newBarSize: CGSize,
        in visibleFrame: CGRect,
        bottomMargin: CGFloat = VoiceBarController.bottomMargin,
        panelInset: CGFloat = VoiceBarController.panelInset
    ) -> ResizeTransitionGeometry {
        let targetPanelFrame = panelFrame(
            barSize: newBarSize,
            in: visibleFrame,
            bottomMargin: bottomMargin,
            panelInset: panelInset
        )
        let effectiveNewBarSize = CGSize(
            width: max(110, targetPanelFrame.width - panelInset * 2),
            height: max(52, targetPanelFrame.height - panelInset * 2)
        )

        let unionMinX = min(oldPanelFrame.minX, targetPanelFrame.minX)
        let unionMaxX = max(oldPanelFrame.maxX, targetPanelFrame.maxX)
        let unionHeight = max(oldPanelFrame.height, targetPanelFrame.height)
        let unionPanelFrame = CGRect(
            x: unionMinX,
            y: targetPanelFrame.minY,
            width: unionMaxX - unionMinX,
            height: unionHeight
        )

        let startGlassScreenX = oldPanelFrame.minX + currentGlassFrameInOldPanel.minX
        let startGlassFrameInUnion = CGRect(
            x: startGlassScreenX - unionPanelFrame.minX,
            y: panelInset,
            width: currentGlassFrameInOldPanel.width,
            height: currentGlassFrameInOldPanel.height
        )
        let endGlassFrameInUnion = CGRect(
            x: (targetPanelFrame.minX + panelInset) - unionPanelFrame.minX,
            y: panelInset,
            width: effectiveNewBarSize.width,
            height: effectiveNewBarSize.height
        )
        let finalGlassFrameInTarget = CGRect(
            x: panelInset,
            y: panelInset,
            width: effectiveNewBarSize.width,
            height: effectiveNewBarSize.height
        )

        return ResizeTransitionGeometry(
            unionPanelFrame: unionPanelFrame,
            targetPanelFrame: targetPanelFrame,
            startGlassFrameInUnion: startGlassFrameInUnion,
            endGlassFrameInUnion: endGlassFrameInUnion,
            finalGlassFrameInTarget: finalGlassFrameInTarget
        )
    }

    private static func squaredDistance(from point: CGPoint, to rect: CGRect) -> CGFloat {
        let dx = max(rect.minX - point.x, 0, point.x - rect.maxX)
        let dy = max(rect.minY - point.y, 0, point.y - rect.maxY)
        return dx * dx + dy * dy
    }
}

/// Transparent root view around the Voice Bar glass pill that passes clicks in the
/// 24pt shadow margin straight through to underlying apps.
private final class PassThroughContainerView: NSView {
    weak var interactiveView: NSView?

    override func hitTest(_ point: NSPoint) -> NSView? {
        guard let target = interactiveView, target.frame.contains(point) else {
            return nil
        }
        return super.hitTest(point)
    }
}

@MainActor
final class VoiceBarController {
    nonisolated static let panelInset: CGFloat = 24
    nonisolated static let bottomMargin: CGFloat = 34
    nonisolated static let cornerRadius: CGFloat = 26

    private var panel: NSPanel?
    private var containerView: PassThroughContainerView?
    private var glassView: NSGlassEffectView?
    private var hostingView: NSHostingView<VoiceBarContentView>?
    private weak var appState: AppState?
    private var currentBarSize = CGSize(width: 232, height: 52)
    private var anchoredDisplayID: UInt32?
    private var cachedPlacementArea: CGRect?
    private var isPanelVisible = false
    private var awaitingInitialSizeSnap = false
    private var sessionShownAt: TimeInterval = 0
    private var resizeGeneration: UInt64 = 0
    nonisolated(unsafe) private var screenObserver: NSObjectProtocol?

    deinit {
        if let screenObserver {
            NotificationCenter.default.removeObserver(screenObserver)
        }
    }

    func bind(appState: AppState) {
        self.appState = appState
        if screenObserver == nil {
            screenObserver = NotificationCenter.default.addObserver(
                forName: NSApplication.didChangeScreenParametersNotification,
                object: nil,
                queue: .main
            ) { [weak self] _ in
                Task { @MainActor in
                    guard let self, self.isPanelVisible else { return }
                    self.resizeGeneration &+= 1
                    self.cachedPlacementArea = nil
                    self.positionPanel(barSize: self.currentBarSize)
                }
            }
        }
    }

    func show() {
        guard let appState else { return }

        if panel == nil {
            let root = VoiceBarContentView(appState: appState) { [weak self] measuredSize in
                self?.applyBarSize(measuredSize, animated: true)
            }
            let hosting = NSHostingView(rootView: root)
            hosting.translatesAutoresizingMaskIntoConstraints = true
            hosting.autoresizingMask = [.width, .height]

            let glass = NSGlassEffectView(frame: NSRect(origin: .zero, size: currentBarSize))
            glass.style = .regular
            glass.cornerRadius = Self.cornerRadius
            glass.contentView = hosting
            hosting.frame = glass.bounds

            let containerSize = panelSize(for: currentBarSize)
            let container = PassThroughContainerView(frame: NSRect(origin: .zero, size: containerSize))
            container.interactiveView = glass
            glass.frame = NSRect(
                x: Self.panelInset,
                y: Self.panelInset,
                width: currentBarSize.width,
                height: currentBarSize.height
            )
            container.addSubview(glass)

            let panel = NonActivatingVoiceBarPanel(
                contentRect: NSRect(origin: .zero, size: containerSize),
                styleMask: [.borderless, .nonactivatingPanel],
                backing: .buffered,
                defer: false
            )
            panel.isFloatingPanel = true
            panel.level = .statusBar
            panel.backgroundColor = .clear
            panel.isOpaque = false
            panel.hasShadow = false
            panel.ignoresMouseEvents = false
            panel.hidesOnDeactivate = false
            panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle, .transient]
            panel.contentView = container

            self.panel = panel
            self.containerView = container
            self.glassView = glass
            self.hostingView = hosting
        }

        // Re-anchor to the screen under the cursor whenever starting a new visible session.
        let wasVisible = isPanelVisible
        if !wasVisible {
            anchoredDisplayID = resolveCurrentMouseDisplayID()
            cachedPlacementArea = nil
        }

        let measuredFit: CGSize? = hostingView.flatMap { view in
            view.invalidateIntrinsicContentSize()
            view.layoutSubtreeIfNeeded()
            let fit = view.fittingSize
            return (fit.width > 40 && fit.height >= 50) ? clampedBarSize(fit) : nil
        }

        if wasVisible {
            if let measuredFit {
                applyBarSize(measuredFit, animated: true)
            }
        } else {
            if let measuredFit {
                currentBarSize = measuredFit
            }
            resizeGeneration &+= 1
            positionPanel(barSize: currentBarSize)
            isPanelVisible = true
            awaitingInitialSizeSnap = true
            sessionShownAt = ProcessInfo.processInfo.systemUptime
        }
        panel?.orderFrontRegardless()
    }

    func hide() {
        resizeGeneration &+= 1
        isPanelVisible = false
        awaitingInitialSizeSnap = false
        anchoredDisplayID = nil
        cachedPlacementArea = nil
        appState?.isVoiceBarHovered = false
        panel?.orderOut(nil)
    }

    private func clampedBarSize(_ rawSize: CGSize) -> CGSize {
        CGSize(
            width: max(110, min(560, ceil(rawSize.width))),
            height: max(52, min(320, ceil(rawSize.height)))
        )
    }

    private func applyBarSize(_ rawSize: CGSize, animated: Bool) {
        let clamped = clampedBarSize(rawSize)
        let isInitialSnapWindow = awaitingInitialSizeSnap
            && (ProcessInfo.processInfo.systemUptime - sessionShownAt) < 0.08
        awaitingInitialSizeSnap = false

        let changed = abs(clamped.width - currentBarSize.width) > 0.5
            || abs(clamped.height - currentBarSize.height) > 0.5
        guard changed else { return }

        currentBarSize = clamped
        guard isPanelVisible else { return }

        let shouldAnimate = animated
            && !isInitialSnapWindow
            && !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        if shouldAnimate {
            animatePanel(to: clamped)
        } else {
            resizeGeneration &+= 1
            positionPanel(barSize: clamped)
        }
    }

    private func panelSize(for barSize: CGSize) -> CGSize {
        CGSize(
            width: barSize.width + Self.panelInset * 2,
            height: barSize.height + Self.panelInset * 2
        )
    }

    private func currentScreenGeometries() -> [VoiceBarScreenGeometry] {
        NSScreen.screens.map { screen in
            let id = (screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber)?.uint32Value ?? 0
            return VoiceBarScreenGeometry(
                displayID: id,
                frame: screen.frame,
                visibleFrame: screen.visibleFrame
            )
        }
    }

    private func resolveCurrentMouseDisplayID() -> UInt32? {
        let geometries = currentScreenGeometries()
        return VoiceBarPlacement.selectScreen(for: NSEvent.mouseLocation, screens: geometries)?.displayID
    }

    private func targetScreenGeometry() -> VoiceBarScreenGeometry? {
        let geometries = currentScreenGeometries()
        if let anchoredDisplayID,
           let matched = geometries.first(where: { $0.displayID == anchoredDisplayID }) {
            return matched
        }
        let chosen = VoiceBarPlacement.selectScreen(for: NSEvent.mouseLocation, screens: geometries)
            ?? geometries.first
        anchoredDisplayID = chosen?.displayID
        return chosen
    }

    private func resolvePlacementArea(for screen: VoiceBarScreenGeometry) -> CGRect {
        if let cachedPlacementArea {
            return cachedPlacementArea
        }
        let displayBounds = CGDisplayBounds(screen.displayID)
        let onScreenWindows = (CGWindowListCopyWindowInfo(
            [.optionOnScreenOnly, .excludeDesktopElements],
            kCGNullWindowID
        ) as? [[String: Any]]) ?? []
        let isFullscreen = VoiceBarPlacement.isDisplayOccupiedByFullscreenApp(
            displayID: screen.displayID,
            displayBounds: displayBounds,
            onScreenWindows: onScreenWindows
        )
        let area = VoiceBarPlacement.effectiveVisibleFrame(
            for: screen,
            isFullscreenOnDisplay: isFullscreen
        )
        cachedPlacementArea = area
        return area
    }

    private func positionPanel(barSize: CGSize) {
        guard let panel, let containerView, let glassView, let hostingView else { return }
        guard let screen = targetScreenGeometry() else { return }

        let placementArea = resolvePlacementArea(for: screen)
        let frame = VoiceBarPlacement.panelFrame(
            barSize: barSize,
            in: placementArea,
            bottomMargin: Self.bottomMargin,
            panelInset: Self.panelInset
        )
        let effectiveBarSize = CGSize(
            width: max(110, frame.width - Self.panelInset * 2),
            height: max(52, frame.height - Self.panelInset * 2)
        )

        panel.setFrame(frame, display: true)
        containerView.frame = NSRect(origin: .zero, size: frame.size)
        glassView.frame = NSRect(
            x: Self.panelInset,
            y: Self.panelInset,
            width: effectiveBarSize.width,
            height: effectiveBarSize.height
        )
        hostingView.frame = glassView.bounds
    }

    /// Expands the outer transparent panel before animating when growing, and tightens it only after
    /// the spring animation finishes when shrinking, keeping the glass bottom edge anchored at 34 pt.
    private func animatePanel(to barSize: CGSize) {
        guard let panel, let containerView, let glassView, let hostingView else { return }
        guard let screen = targetScreenGeometry() else { return }

        resizeGeneration &+= 1
        let generation = resizeGeneration

        let placementArea = resolvePlacementArea(for: screen)
        let currentGlassFrame = glassView.layer?.presentation()?.frame ?? glassView.frame
        let geom = VoiceBarPlacement.transitionGeometry(
            fromPanelFrame: panel.frame,
            currentGlassFrameInOldPanel: currentGlassFrame,
            toBarSize: barSize,
            in: placementArea,
            bottomMargin: Self.bottomMargin,
            panelInset: Self.panelInset
        )

        // Expand panel to the union bounds before starting animation so growing never clips.
        panel.setFrame(geom.unionPanelFrame, display: false)
        containerView.frame = NSRect(origin: .zero, size: geom.unionPanelFrame.size)
        glassView.frame = geom.startGlassFrameInUnion
        hostingView.frame = glassView.bounds

        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.30
            ctx.allowsImplicitAnimation = true
            ctx.timingFunction = CAMediaTimingFunction(controlPoints: 0.3, 1.22, 0.4, 1.0)
            glassView.animator().frame = geom.endGlassFrameInUnion
        }, completionHandler: { [weak self] in
            Task { @MainActor in
                guard let self, self.isPanelVisible, self.resizeGeneration == generation else { return }
                panel.setFrame(geom.targetPanelFrame, display: true)
                containerView.frame = NSRect(origin: .zero, size: geom.targetPanelFrame.size)
                glassView.frame = geom.finalGlassFrameInTarget
                hostingView.frame = glassView.bounds
            }
        })
    }
}

// MARK: - Voice Bar Content View

private struct VoiceBarMeasuredSizeKey: PreferenceKey {
    static let defaultValue: CGSize = .zero
    static func reduce(value: inout CGSize, nextValue: () -> CGSize) {
        let next = nextValue()
        if next != .zero { value = next }
    }
}

private struct ScrollEdgeFade: Equatable {
    let leading: Bool
    let trailing: Bool
}

/// Isolated live waveform subview so audio tap updates to `waveformLevels`
/// do not invalidate the entire Voice Bar layout tree.
private struct VoiceBarWaveformView: View {
    @Environment(\.colorScheme) private var colorScheme
    let appState: AppState

    private var useCompactBars: Bool {
        let locked: Bool = if case .recording(let isLocked) = appState.phase { isLocked } else { false }
        let isTranslation = appState.activeContext?.effectiveMode == .translation
        return !locked || isTranslation
    }

    private var waveformTint: Color {
        colorScheme == .dark ? Color.white.opacity(0.92) : Color.black.opacity(0.84)
    }

    var body: some View {
        let levels = useCompactBars
            ? Array(appState.waveformLevels.suffix(13))
            : appState.waveformLevels

        LiveWaveformBarsView(
            levels: levels,
            barWidth: 3.5,
            gap: 3,
            minHeight: 5,
            maxHeight: 28,
            scaleFactor: appState.settings.enableWhisperMode ? 0.45 : 1.0,
            tint: waveformTint
        )
    }
}

struct VoiceBarContentView: View {
    @Environment(\.colorScheme) private var colorScheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    let appState: AppState
    let onMeasuredSize: (CGSize) -> Void

    @State private var langEdgeFade = ScrollEdgeFade(leading: false, trailing: false)

    private var isTranslationMode: Bool {
        appState.activeContext?.effectiveMode == .translation
    }

    private var isSelectionEditMode: Bool {
        appState.activeContext?.effectiveMode == .selectionEdit
    }

    private var showsLiveDraft: Bool {
        guard !appState.isLiveCursorDraftActive else { return false }
        guard !appState.livePreviewText.isEmpty else { return false }
        switch appState.phase {
        case .recording, .transcribing, .rewriting:
            return true
        default:
            return false
        }
    }

    private var controlFill: Color {
        colorScheme == .dark ? Color.white.opacity(0.13) : Color.black.opacity(0.075)
    }

    private var sceneLabel: String? {
        guard !isTranslationMode else { return nil }
        let base: String
        if isSelectionEditMode {
            base = String(localized: "Edit")
        } else {
            base = appState.activeContext?.scene.badgeName ?? WritingScene.general.badgeName
        }
        if appState.settings.enableWhisperMode {
            let quiet = String(localized: "Quiet")
            return "\(base) · \(quiet)"
        }
        return base
    }

    var body: some View {
        contentBody
            .environment(\.controlActiveState, .active)
            .background(
                GeometryReader { geo in
                    Color.clear.preference(key: VoiceBarMeasuredSizeKey.self, value: geo.size)
                }
            )
            .onPreferenceChange(VoiceBarMeasuredSizeKey.self) { size in
                onMeasuredSize(size)
            }
            .onHover { hovering in
                appState.setVoiceBarHovered(hovering)
            }
    }

    @ViewBuilder
    private var contentBody: some View {
        if case .selectionPreview = appState.phase, let session = appState.selectionEditSession {
            selectionPreviewBody(session: session)
                .frame(width: 480)
                .fixedSize(horizontal: false, vertical: true)
        } else if showsLiveDraft {
            let draftWidth: CGFloat = isTranslationMode ? 488 : 460
            VStack(alignment: .leading, spacing: 0) {
                Text(appState.livePreviewText)
                    .font(.system(size: 14, weight: .regular))
                    .foregroundStyle(.primary)
                    .lineLimit(2)
                    .truncationMode(.head)
                    .lineSpacing(3)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.horizontal, 20)
                    .padding(.top, 12)
                    .padding(.bottom, 2)

                bottomRow(expanded: true)
            }
            .frame(width: draftWidth)
            .fixedSize(horizontal: false, vertical: true)
        } else {
            bottomRow(expanded: false)
                .fixedSize()
        }
    }

    @ViewBuilder
    private func bottomRow(expanded: Bool) -> some View {
        switch appState.phase {
        case .recording(let locked):
            recordingRow(locked: locked, expanded: expanded)

        case .transcribing:
            busyRow(
                label: String(localized: "voicebar.transcribing", defaultValue: "Transcribing…"),
                showTranslationPicker: isTranslationMode,
                expanded: expanded
            )

        case .rewriting:
            let label: String = if isTranslationMode {
                String(localized: "Translating…")
            } else if isSelectionEditMode {
                String(localized: "Rewriting…")
            } else {
                String(localized: "Polishing…")
            }
            busyRow(label: label, showTranslationPicker: isTranslationMode, expanded: expanded)

        case .loadingModels:
            busyRow(label: String(localized: "Preparing models"), showTranslationPicker: false, expanded: expanded)

        case .completed(let label):
            HStack(spacing: 8) {
                Image(systemName: "checkmark")
                    .font(.system(size: 14, weight: .bold))
                    .foregroundStyle(Color("StatusGreenText"))
                Text(label)
                    .font(.body)
                    .foregroundStyle(.primary)
                    .monospacedDigit()
                    .lineLimit(1)
            }
            .padding(.horizontal, 20)
            .frame(minWidth: 126, minHeight: 52, maxHeight: 52)

        case .copied(let label):
            HStack(spacing: 8) {
                Image(systemName: "doc.on.doc")
                    .font(.system(size: 14, weight: .medium))
                    .foregroundStyle(Color.accentColor)
                Text(label)
                    .font(.body)
                    .foregroundStyle(.primary)
                    .lineLimit(1)
            }
            .padding(.horizontal, 20)
            .frame(minWidth: 140, minHeight: 52, maxHeight: 52)

        case .keptRaw(let finalText):
            HStack(spacing: 10) {
                Image(systemName: "character.cursor.ibeam")
                    .font(.system(size: 14, weight: .medium))
                    .foregroundStyle(.primary)
                Text("Kept your words")
                    .font(.body)
                    .foregroundStyle(.primary)
                    .lineLimit(1)
                Button {
                    appState.copyKeptRawFinalText(finalText)
                } label: {
                    Text("Copy Polished Text")
                        .font(.body)
                        .foregroundStyle(.primary)
                        .lineLimit(1)
                        .padding(.horizontal, 14)
                        .frame(height: 34)
                        .background(controlFill, in: Capsule())
                }
                .buttonStyle(.plain)
            }
            .padding(.leading, 18)
            .padding(.trailing, 9)
            .frame(height: 52)

        case .error(let message, let fixTab):
            HStack(spacing: 10) {
                Image(systemName: "exclamationmark.triangle")
                    .font(.system(size: 14.5, weight: .medium))
                    .foregroundStyle(Color("StatusOrangeText"))
                Text(message)
                    .font(.body)
                    .foregroundStyle(.primary)
                    .lineLimit(1)
                if let fixTab {
                    Button {
                        appState.openSettingsFromVoiceBar(tab: fixTab)
                    } label: {
                        Text("Open Settings")
                            .font(.body)
                            .foregroundStyle(.primary)
                            .lineLimit(1)
                            .padding(.horizontal, 14)
                            .frame(height: 34)
                            .background(controlFill, in: Capsule())
                    }
                    .buttonStyle(.plain)
                }
            }
            .padding(.leading, 18)
            .padding(.trailing, fixTab == nil ? 18 : 10)
            .frame(height: 52)

        case .idle, .selectionPreview:
            EmptyView()
        }
    }

    private func recordingRow(locked: Bool, expanded: Bool) -> some View {
        HStack(spacing: 12) {
            if locked {
                Image(systemName: "lock.fill")
                    .font(.system(size: 13.5, weight: .semibold))
                    .foregroundStyle(Color("RecordingDot"))
                    .accessibilityLabel(String(localized: "Locked"))
            } else {
                Circle()
                    .fill(Color("RecordingDot"))
                    .frame(width: 9, height: 9)
                    .accessibilityLabel(String(localized: "Recording"))
            }

            if expanded && !isTranslationMode {
                Spacer(minLength: 10)
            }

            VoiceBarWaveformView(appState: appState)

            if expanded {
                Spacer(minLength: 10)
            }

            if let sceneLabel {
                Text(sceneLabel)
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                    .padding(.leading, expanded ? 0 : 2)
                    .padding(.trailing, locked ? 2 : 2)
            }

            if isTranslationMode {
                translationLanguageStrip
            }

            if locked {
                HStack(spacing: 6) {
                    Button {
                        appState.cancelRecordingFromUI()
                    } label: {
                        Image(systemName: "xmark")
                            .font(.system(size: 13, weight: .semibold))
                            .foregroundStyle(.primary)
                            .frame(width: 34, height: 34)
                            .background(controlFill, in: Circle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel(String(localized: "Cancel"))
                    .help(String(localized: "Cancel"))

                    Button {
                        appState.commitRecordingFromUI()
                    } label: {
                        Image(systemName: "checkmark")
                            .font(.system(size: 13.5, weight: .bold))
                            .foregroundStyle(.white)
                            .frame(width: 34, height: 34)
                            .background(Color.accentColor, in: Circle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel(String(localized: "Done"))
                    .help(String(localized: "Done"))
                }
            }
        }
        .padding(.leading, 18)
        .padding(.trailing, locked ? 10 : (isTranslationMode ? 10 : 16))
        .frame(height: 52)
    }

    private func busyRow(label: String, showTranslationPicker: Bool, expanded: Bool) -> some View {
        HStack(spacing: 11) {
            ThinkingWaveBarsView(tint: .accentColor)
            Text(label)
                .font(.body)
                .foregroundStyle(.primary)
                .lineLimit(1)

            if expanded || showTranslationPicker {
                Spacer(minLength: 10)
            }

            if showTranslationPicker {
                translationLanguageStrip
            }
        }
        .padding(.leading, 20)
        .padding(.trailing, showTranslationPicker ? 10 : 20)
        .frame(minWidth: showTranslationPicker ? 240 : 150, minHeight: 52, maxHeight: 52)
    }

    @ViewBuilder
    private var translationLanguageStrip: some View {
        let langs = appState.configuredTranslationLanguages
        let pillsRow = HStack(spacing: 2) {
            ForEach(langs) { lang in
                let isSelected = lang.code == appState.activeTranslationLanguage.code
                Button {
                    appState.selectTranslationLanguage(lang.code)
                } label: {
                    Text(lang.shortBadge)
                        .font(.system(size: 12, weight: isSelected ? .semibold : .regular))
                        .foregroundStyle(isSelected ? .white : .primary)
                        .padding(.horizontal, 12)
                        .frame(height: 30)
                        .background(
                            Capsule()
                                .fill(isSelected ? Color.accentColor : Color.clear)
                        )
                }
                .buttonStyle(.plain)
                .id(lang.code)
            }
        }

        if langs.count <= 4 {
            pillsRow
                .padding(1)
                .frame(height: 32)
                .background(controlFill, in: Capsule())
                .clipShape(Capsule())
                .fixedSize()
                .accessibilityLabel(String(localized: "Translate to"))
        } else {
            ScrollViewReader { proxy in
                ScrollView(.horizontal, showsIndicators: false) {
                    pillsRow
                        .padding(.horizontal, 1)
                }
                .onScrollGeometryChange(for: ScrollEdgeFade.self) { geo in
                    let offsetX = geo.contentOffset.x + geo.contentInsets.leading
                    let maxOffset = max(0, geo.contentSize.width - geo.containerSize.width)
                    return ScrollEdgeFade(
                        leading: offsetX > 2,
                        trailing: maxOffset > 2 && offsetX < maxOffset - 2
                    )
                } action: { _, newValue in
                    langEdgeFade = newValue
                }
                .mask {
                    GeometryReader { geo in
                        let width = max(geo.size.width, 1)
                        let fadeFraction = min(0.25, 24.0 / width)
                        LinearGradient(
                            stops: [
                                .init(color: langEdgeFade.leading ? .clear : .black, location: 0),
                                .init(color: .black, location: langEdgeFade.leading ? fadeFraction : 0),
                                .init(color: .black, location: langEdgeFade.trailing ? (1.0 - fadeFraction) : 1.0),
                                .init(color: langEdgeFade.trailing ? .clear : .black, location: 1.0)
                            ],
                            startPoint: .leading,
                            endPoint: .trailing
                        )
                    }
                }
                .frame(maxWidth: 250)
                .frame(height: 32)
                .background(controlFill, in: Capsule())
                .clipShape(Capsule())
                .onAppear {
                    proxy.scrollTo(appState.activeTranslationLanguage.code, anchor: .center)
                }
                .onChange(of: appState.activeTranslationLanguage.code) { _, newCode in
                    withAnimation(.easeOut(duration: 0.2)) {
                        proxy.scrollTo(newCode, anchor: .center)
                    }
                }
            }
            .accessibilityLabel(String(localized: "Translate to"))
        }
    }

    private func selectionPreviewBody(session: SelectionEditSession) -> some View {
        let recentInstructions = Array(session.turns.suffix(3).map(\.instruction).filter { !$0.isEmpty })

        return VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 6) {
                Text("Edit")
                    .font(.body.weight(.semibold))
                    .foregroundStyle(.primary)
                    .padding(.trailing, 4)

                ForEach(Array(recentInstructions.enumerated()), id: \.offset) { _, ask in
                    Text(ask)
                        .font(.callout)
                        .foregroundStyle(.primary)
                        .lineLimit(1)
                        .padding(.horizontal, 9)
                        .padding(.vertical, 2.5)
                        .background(controlFill, in: Capsule())
                }

                Spacer(minLength: 4)

                Button {
                    appState.cancelSelectionEditSession()
                } label: {
                    Image(systemName: "xmark")
                        .font(.system(size: 11.5, weight: .semibold))
                        .foregroundStyle(.primary)
                        .frame(width: 28, height: 28)
                        .background(controlFill, in: Circle())
                }
                .buttonStyle(.plain)
                .accessibilityLabel(String(localized: "Discard Edit"))
                .help(String(localized: "Discard Edit"))
            }
            .padding(.leading, 10)
            .padding(.trailing, 2)

            ViewThatFits(in: .vertical) {
                Text(session.currentDraft)
                    .font(.system(size: 15))
                    .foregroundStyle(.primary)
                    .lineSpacing(5)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .fixedSize(horizontal: false, vertical: true)
                    .textSelection(.enabled)

                ScrollView {
                    Text(session.currentDraft)
                        .font(.system(size: 15))
                        .foregroundStyle(.primary)
                        .lineSpacing(5)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .textSelection(.enabled)
                }
                .scrollIndicators(.automatic)
                .frame(height: 124)
            }
            .frame(maxHeight: 124)
            .padding(.horizontal, 10)

            HStack(spacing: 6) {
                Button {
                    appState.startSelectionFollowUpRecording()
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: "mic")
                            .font(.system(size: 13, weight: .medium))
                        Text("Keep Talking")
                            .font(.body)
                    }
                    .foregroundStyle(.primary)
                    .padding(.leading, 11)
                    .padding(.trailing, 14)
                    .frame(height: 34)
                    .background(controlFill, in: Capsule())
                }
                .buttonStyle(.plain)

                if session.canUndo {
                    Button {
                        appState.undoSelectionEditRound()
                    } label: {
                        Image(systemName: "arrow.uturn.backward")
                            .font(.system(size: 13, weight: .medium))
                            .foregroundStyle(.primary)
                            .frame(width: 34, height: 34)
                            .background(controlFill, in: Circle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel(String(localized: "Undo Last Change"))
                    .help(String(localized: "Undo Last Change"))
                }

                Spacer()

                Button {
                    appState.copySelectionEditDraft()
                } label: {
                    Text("Copy")
                        .font(.body)
                        .foregroundStyle(.primary)
                        .padding(.horizontal, 14)
                        .frame(height: 34)
                        .background(controlFill, in: Capsule())
                }
                .buttonStyle(.plain)

                Button {
                    appState.applySelectionEditDraft()
                } label: {
                    Text("Replace")
                        .font(.body.weight(.semibold))
                        .foregroundStyle(.white)
                        .padding(.horizontal, 18)
                        .frame(height: 34)
                        .background(Color.accentColor, in: Capsule())
                }
                .buttonStyle(.plain)
            }
        }
        .padding(.top, 12)
        .padding(.horizontal, 10)
        .padding(.bottom, 10)
    }
}
