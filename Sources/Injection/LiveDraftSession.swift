import AppKit
import Foundation
import OSLog

private let liveDraftLogger = Logger(subsystem: "com.voicemore.app", category: "LiveDraft")

enum LiveDraftCommitOutcome: Equatable, Sendable {
    case committedInPlace
    case skippedByUser
    case fallbackToPaste
    case fallbackToClipboard
}

/// Manages real-time underlined marked-text drafting at the active cursor via VoiceMoreIME
/// and atomic in-place commit after LLM polishing.
@MainActor
final class LiveDraftSession {
    private static let terminalBundles: Set<String> = [
        "com.apple.Terminal",
        "com.googlecode.iterm2",
        "com.mitchellh.ghostty",
        "dev.warp.Warp-Stable",
        "net.kovidgoyal.kitty",
        "org.alacritty"
    ]

    let targetPID: pid_t
    let targetBundleID: String
    private(set) var insertedText: String = ""
    private(set) var hasUserIntervened: Bool = false
    private var imeBridge: IMELiveBridge?
    private var isClosed = false
    nonisolated(unsafe) private var mouseMonitor: Any?

    var isIMEAvailable: Bool {
        guard !isClosed, !hasUserIntervened, let imeBridge else { return false }
        return imeBridge.state == .activating || imeBridge.state == .active
    }

    static func supportsLiveCursorDraft(
        for context: CapturedContext,
        excludedBundleIDs: [String] = []
    ) -> Bool {
        guard context.effectiveMode == .dictation else { return false }
        guard !context.isFloatingOverlay else { return false }
        guard !terminalBundles.contains(context.bundleID) else { return false }
        guard !ContextCapture.isLauncherBundle(context.bundleID) else { return false }
        guard !isBundleExcluded(context.bundleID, excludedBundleIDs: excludedBundleIDs) else { return false }
        return true
    }

    nonisolated static func isBundleExcluded(_ bundleID: String, excludedBundleIDs: [String]) -> Bool {
        let target = bundleID.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !target.isEmpty else { return false }
        return excludedBundleIDs.contains { raw in
            let rule = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !rule.isEmpty else { return false }
            if rule.hasSuffix("*") {
                let prefix = String(rule.dropLast())
                return !prefix.isEmpty && target.hasPrefix(prefix)
            }
            return target == rule
        }
    }

    /// Resolves final text delivery after attempting an atomic IME commit:
    /// - If IME committed in place, delivery is complete.
    /// - If the user explicitly typed or clicked, skip delivery so manual edits stay untouched.
    /// - If no marked draft was ever written and the target app is still frontmost, paste once via TextInjector.
    /// - Otherwise (focus changed, or IME had written a draft and final commit failed), copy to clipboard
    ///   instead of pasting to avoid writing into the wrong app or duplicating already-inserted draft text.
    nonisolated static func resolveCommitOutcome(
        committedInPlace: Bool,
        hasUserIntervened: Bool,
        hadInsertedDraft: Bool,
        isTargetFrontmost: Bool
    ) -> LiveDraftCommitOutcome {
        if committedInPlace {
            return .committedInPlace
        }
        if hasUserIntervened {
            return .skippedByUser
        }
        if !hadInsertedDraft && isTargetFrontmost {
            return .fallbackToPaste
        }
        return .fallbackToClipboard
    }

    init?(context: CapturedContext, excludedBundleIDs: [String] = []) {
        guard Self.supportsLiveCursorDraft(for: context, excludedBundleIDs: excludedBundleIDs),
              let app = NSWorkspace.shared.frontmostApplication else {
            return nil
        }
        self.targetPID = app.processIdentifier
        self.targetBundleID = context.bundleID

        let bridge = IMELiveBridge(targetPID: app.processIdentifier) { [weak self] in
            self?.markUserIntervened()
        }
        self.imeBridge = bridge
        bridge.beginActivation(delayMs: 140)
    }

    deinit {
        if let mouseMonitor {
            NSEvent.removeMonitor(mouseMonitor)
        }
    }

    /// Arms the mouse-click intervention guard after recording finishes (during post-release
    /// transcription & LLM polish). Arming only after release ensures accidental trackpad
    /// touches during long recordings never silently cancel the final polish rewrite.
    func armRewriteGuard() {
        guard !isClosed, mouseMonitor == nil else { return }
        mouseMonitor = NSEvent.addGlobalMonitorForEvents(
            matching: [.leftMouseDown, .rightMouseDown]
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                liveDraftLogger.info("Rewrite aborted: user mouse click detected")
                self?.markUserIntervened()
            }
        }
    }

    /// Marks that the user manually typed or clicked so in-place rewrite aborts safely.
    func markUserIntervened() {
        guard !isClosed else { return }
        hasUserIntervened = true
        if let imeBridge {
            Task { @MainActor in
                await imeBridge.close()
            }
        }
    }

    /// Incrementally updates the underlined IME marked text at the cursor to match `targetText`.
    @discardableResult
    func apply(targetText: String) async -> Bool {
        guard !isClosed, !hasUserIntervened, let imeBridge else {
            liveDraftLogger.info("Skip apply: closed=\(self.isClosed) intervened=\(self.hasUserIntervened)")
            return false
        }

        // Wait for any in-flight IME activation (including the brief 15ms zero-window nudge)
        // before verifying the frontmost PID.
        if imeBridge.state == .activating {
            _ = await imeBridge.ensureActive()
            guard !isClosed, !hasUserIntervened else { return false }
        }

        guard imeBridge.state == .active else {
            return false
        }

        // Never update marked text in a different app if the user switched focus mid-dictation.
        let frontPID = NSWorkspace.shared.frontmostApplication?.processIdentifier
        guard frontPID == targetPID else {
            liveDraftLogger.info("Skip apply: frontmost PID changed (expected=\(self.targetPID), got=\(frontPID ?? -1))")
            return false
        }

        guard await imeBridge.updateMarkedText(targetText) else {
            return false
        }
        insertedText = targetText
        liveDraftLogger.debug("IME marked text updated: total=\(targetText.count)")
        return true
    }

    /// Commits the final polished text atomically via VoiceMoreIME and restores the previous input source.
    @discardableResult
    func commit(finalText: String) async -> Bool {
        guard !isClosed, !hasUserIntervened, let imeBridge else {
            await finishAsync()
            return false
        }

        if imeBridge.state == .activating {
            _ = await imeBridge.ensureActive()
            guard !isClosed, !hasUserIntervened else {
                await finishAsync()
                return false
            }
        }

        let frontPID = NSWorkspace.shared.frontmostApplication?.processIdentifier
        guard frontPID == targetPID else {
            await finishAsync()
            return false
        }

        if imeBridge.state == .active, await imeBridge.commitText(finalText) {
            insertedText = finalText
            finish()
            liveDraftLogger.info("IME atomic commit succeeded: total=\(finalText.count)")
            return true
        }

        await finishAsync()
        return false
    }

    /// Cancels an active live draft, clearing any underlined marked text and restoring the input source.
    func cancel() async {
        guard !isClosed else { return }
        isClosed = true

        if let mouseMonitor {
            NSEvent.removeMonitor(mouseMonitor)
            self.mouseMonitor = nil
        }

        if let imeBridge {
            await imeBridge.cancel()
        }
        insertedText = ""
    }

    /// Closes the session asynchronously, ensuring IME input source restoration completes cleanly.
    func finishAsync() async {
        if let imeBridge {
            await imeBridge.close()
        }
        finish()
    }

    /// Closes the session and removes event monitors.
    func finish() {
        guard !isClosed else { return }
        isClosed = true

        if let mouseMonitor {
            NSEvent.removeMonitor(mouseMonitor)
            self.mouseMonitor = nil
        }

        if let imeBridge, imeBridge.state != .closed {
            Task { @MainActor in
                await imeBridge.close()
            }
        }
    }
}
