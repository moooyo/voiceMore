import Carbon
import Cocoa
import InputMethodKit
import OSLog

private let imeLogger = Logger(subsystem: "com.voicemore.inputmethod", category: "IMK")

/// Coordinates active IMKTextInput client state and cross-process commands from Voice More.app.
/// Runs as a non-keyboard palette input method (TISTypeCharacterPalette) so live underlined
/// marked text and atomic commits never switch the user's keyboard input source or steal focus.
@MainActor
final class IMEBridgeCoordinator {
    static let shared = IMEBridgeCoordinator()

    private weak var activeController: VoiceMoreIMKController?
    private var activeSessionID: String?
    private var endedSessions = IMEEndedSessionTracker()
    private var watchedHostPID: pid_t = 0
    private var hostExitSource: DispatchSourceProcess?
    private var currentMarkedText: String = ""
    private var lastAppliedSeq: Int = -1
    private var started = false

    private init() {}

    func start() {
        guard !started else { return }
        started = true

        let center = DistributedNotificationCenter.default()
        center.addObserver(
            self,
            selector: #selector(handlePing(_:)),
            name: IMEBridge.NotificationName.ping,
            object: nil,
            suspensionBehavior: .deliverImmediately
        )
        center.addObserver(
            self,
            selector: #selector(handleUpdateMarked(_:)),
            name: IMEBridge.NotificationName.updateMarked,
            object: nil,
            suspensionBehavior: .deliverImmediately
        )
        center.addObserver(
            self,
            selector: #selector(handleCommit(_:)),
            name: IMEBridge.NotificationName.commit,
            object: nil,
            suspensionBehavior: .deliverImmediately
        )
        center.addObserver(
            self,
            selector: #selector(handleCommitCurrent(_:)),
            name: IMEBridge.NotificationName.commitCurrent,
            object: nil,
            suspensionBehavior: .deliverImmediately
        )
        center.addObserver(
            self,
            selector: #selector(handleCancel(_:)),
            name: IMEBridge.NotificationName.cancel,
            object: nil,
            suspensionBehavior: .deliverImmediately
        )

        // Watchdog: if the host app crashes or is force-quit while VoiceMoreIME is active,
        // clear any unfinished marked text and deselect the palette cleanly.
        NSWorkspace.shared.notificationCenter.addObserver(
            self,
            selector: #selector(handleAppTerminated(_:)),
            name: NSWorkspace.didTerminateApplicationNotification,
            object: nil
        )
        imeLogger.notice("IMEBridgeCoordinator started (palette mode)")
    }

    func registerActive(controller: VoiceMoreIMKController) {
        activeController = controller
        let client = controller.client()
        let hasClient = (client != nil)
        let bundleID = client?.bundleIdentifier() ?? ""
        imeLogger.notice("activateServer: hasClient=\(hasClient) bundle=\(bundleID, privacy: .public)")

        post(
            IMEBridge.NotificationName.ready,
            userInfo: [
                IMEBridge.Key.hasClient: hasClient,
                IMEBridge.Key.clientBundleID: bundleID
            ]
        )
    }

    /// Pure teardown called from `deactivateServer(_:)`. Never invokes XPC `insertText` back into
    /// the deactivating client while its main thread is blocked in `HIRunLoopSemaphore wait:`.
    func unregister(controller: VoiceMoreIMKController) {
        guard activeController === controller else { return }
        let orphanedSession = activeSessionID
        let hadUncommittedMarked = !currentMarkedText.isEmpty
        if let orphanedSession {
            endedSessions.markEnded(orphanedSession)
        }
        imeLogger.notice("deactivateServer: hadUncommittedMarked=\(hadUncommittedMarked)")
        activeController = nil
        currentMarkedText = ""
        activeSessionID = nil
        lastAppliedSeq = -1
        if hadUncommittedMarked, let orphanedSession {
            post(
                IMEBridge.NotificationName.userInterrupted,
                userInfo: [IMEBridge.Key.sessionID: orphanedSession]
            )
        }
        post(
            IMEBridge.NotificationName.ready,
            userInfo: [
                IMEBridge.Key.hasClient: false,
                IMEBridge.Key.clientBundleID: ""
            ]
        )
    }

    /// Verifies that the client still holds `expectedText` as a live marked draft using both
    /// `markedRange()` and live `attributedSubstring(from:)` queries so stale
    /// `IMKInputSession._markedRange` caches never trigger out-of-range inserts or duplicate text.
    private func isClientMarkedDraftSafeToCommit(
        _ client: any IMKTextInput,
        expectedText: String
    ) -> Bool {
        guard !expectedText.isEmpty else { return true }
        let marked = client.markedRange()
        guard IMEBridge.hasLiveMarkedRange(marked) else {
            imeLogger.notice(
                "Marked draft check failed: markedRange empty (loc=\(marked.location) len=\(marked.length))"
            )
            return false
        }

        let subAtMarked = client.attributedSubstring(from: marked)?.string
        if subAtMarked == expectedText {
            return true
        }

        let selected = client.selectedRange()
        let supportsDocAccess = client.supportsProperty(TSMDocumentPropertyTag(kTSMDocumentSupportDocumentAccessPropertyTag))
            || !IMEBridge.isInvalidIMKIndex(selected.location)

        let expectedUTF16Len = (expectedText as NSString).length
        var subBeforeCaret: String?
        if !IMEBridge.isInvalidIMKIndex(selected.location), selected.location >= expectedUTF16Len {
            let caretRange = NSRange(location: selected.location - expectedUTF16Len, length: expectedUTF16Len)
            if caretRange != marked {
                subBeforeCaret = client.attributedSubstring(from: caretRange)?.string
            }
        }

        let safe = IMEBridge.isClientMarkedDraftSafeToCommit(
            expectedMarkedText: expectedText,
            markedRange: marked,
            supportsDocumentAccess: supportsDocAccess,
            substringAtMarkedRange: subAtMarked,
            substringBeforeCaret: subBeforeCaret
        )
        if !safe {
            imeLogger.notice(
                "Marked draft check rejected stale/corrupted client state: marked=(\(marked.location),\(marked.length)) sel=(\(selected.location),\(selected.length)) docAccess=\(supportsDocAccess)"
            )
        }
        return safe
    }

    /// Commits `currentMarkedText` ONLY if the client still holds a consistent live marked draft.
    private func commitCurrentMarkedTextIfLive(for controller: VoiceMoreIMKController) {
        guard !currentMarkedText.isEmpty else { return }
        let text = currentMarkedText
        currentMarkedText = ""
        guard let textClient = controller.client() else { return }
        guard isClientMarkedDraftSafeToCommit(textClient, expectedText: text) else {
            return
        }
        textClient.insertText(text, replacementRange: NSRange(location: NSNotFound, length: NSNotFound))
    }

    func notifyUserInterruptedIfComposing(for controller: VoiceMoreIMKController) {
        guard let sessionID = activeSessionID, !currentMarkedText.isEmpty else { return }
        endedSessions.markEnded(sessionID)
        commitCurrentMarkedTextIfLive(for: controller)
        activeSessionID = nil
        lastAppliedSeq = -1
        post(
            IMEBridge.NotificationName.userInterrupted,
            userInfo: [IMEBridge.Key.sessionID: sessionID]
        )
    }

    // MARK: - Host Crash Watchdog

    @objc private func handleAppTerminated(_ notification: Notification) {
        guard let app = notification.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication,
              app.bundleIdentifier == IMEBridge.hostBundleID else {
            return
        }
        handleHostExited(pid: app.processIdentifier)
    }

    private func watchHostProcessIfNeeded(from userInfo: [AnyHashable: Any]?) {
        guard let pidNum = userInfo?[IMEBridge.Key.hostPID] as? NSNumber else { return }
        let hostPID = pid_t(pidNum.int32Value)
        guard hostPID > 0, hostPID != watchedHostPID else { return }
        hostExitSource?.cancel()
        hostExitSource = nil
        watchedHostPID = hostPID

        let source = DispatchSource.makeProcessSource(identifier: hostPID, eventMask: .exit, queue: .main)
        source.setEventHandler { [weak self] in
            MainActor.assumeIsolated {
                self?.handleHostExited(pid: hostPID)
            }
        }
        hostExitSource = source
        source.resume()
    }

    private func handleHostExited(pid exitedPID: pid_t) {
        if watchedHostPID == exitedPID {
            hostExitSource?.cancel()
            hostExitSource = nil
            watchedHostPID = 0
        }
        let otherLiveHost = NSRunningApplication.runningApplications(withBundleIdentifier: IMEBridge.hostBundleID)
            .contains { $0.processIdentifier != exitedPID && !$0.isTerminated }
        guard !otherLiveHost else { return }

        clearCurrentMarkedText()
        deselectSelfPalette()
        imeLogger.notice("Host pid=\(exitedPID) exited while VoiceMoreIME palette active; cleared and deselected")
    }

    private func deselectSelfPalette() {
        let filter = [kTISPropertyInputSourceID: IMEBridge.imeInputSourceID] as CFDictionary
        guard let list = TISCreateInputSourceList(filter, false)?.takeRetainedValue() as? [TISInputSource],
              let source = list.first else {
            return
        }
        _ = TISDeselectInputSource(source)
    }

    // MARK: - Distributed Notification Handlers

    @objc private func handlePing(_ notification: Notification) {
        watchHostProcessIfNeeded(from: notification.userInfo)
        let sessionID = notification.userInfo?[IMEBridge.Key.sessionID] as? String ?? ""
        let client = activeController?.client()
        let bundleID = client?.bundleIdentifier() ?? ""
        imeLogger.debug("handlePing: hasClient=\(client != nil) bundle=\(bundleID, privacy: .public)")
        post(
            IMEBridge.NotificationName.pong,
            userInfo: [
                IMEBridge.Key.sessionID: sessionID,
                IMEBridge.Key.hasClient: client != nil,
                IMEBridge.Key.clientBundleID: bundleID
            ]
        )
    }

    @objc private func handleUpdateMarked(_ notification: Notification) {
        guard let info = notification.userInfo,
              let sessionID = info[IMEBridge.Key.sessionID] as? String,
              let text = info[IMEBridge.Key.text] as? String else {
            return
        }
        watchHostProcessIfNeeded(from: info)
        if endedSessions.isEnded(sessionID) {
            postAck(sessionID: sessionID, kind: "updateMarked", ok: false)
            return
        }
        let seq = info[IMEBridge.Key.seq] as? Int ?? 0
        if activeSessionID != sessionID {
            activeSessionID = sessionID
            lastAppliedSeq = -1
            currentMarkedText = ""
        }
        guard seq >= lastAppliedSeq else { return }
        lastAppliedSeq = seq

        guard let client = activeController?.client() else {
            imeLogger.notice("handleUpdateMarked failed: no client")
            postAck(sessionID: sessionID, kind: "updateMarked", ok: false)
            return
        }

        let attributed = NSAttributedString(
            string: text,
            attributes: [
                .underlineStyle: NSUnderlineStyle.single.rawValue,
                .markedClauseSegment: 0
            ]
        )
        let utf16Length = (text as NSString).length
        let selectionRange = NSRange(location: utf16Length, length: 0)
        let replacementRange = NSRange(location: NSNotFound, length: NSNotFound)

        client.setMarkedText(attributed, selectionRange: selectionRange, replacementRange: replacementRange)
        currentMarkedText = text
        imeLogger.notice("handleUpdateMarked ok: len=\(text.count)")
        postAck(sessionID: sessionID, kind: "updateMarked", ok: true)
    }

    @objc private func handleCommit(_ notification: Notification) {
        guard let info = notification.userInfo,
              let sessionID = info[IMEBridge.Key.sessionID] as? String,
              let text = info[IMEBridge.Key.text] as? String else {
            return
        }

        if endedSessions.isEnded(sessionID)
            || (activeSessionID != nil && activeSessionID != sessionID) {
            imeLogger.notice("handleCommit rejected stale or ended session")
            postAck(sessionID: sessionID, kind: "commit", ok: false)
            return
        }

        guard let client = activeController?.client() else {
            imeLogger.notice("handleCommit failed: no client")
            endedSessions.markEnded(sessionID)
            currentMarkedText = ""
            activeSessionID = nil
            lastAppliedSeq = -1
            postAck(sessionID: sessionID, kind: "commit", ok: false)
            return
        }

        let hadLocalMarked = !currentMarkedText.isEmpty
        if hadLocalMarked {
            guard isClientMarkedDraftSafeToCommit(client, expectedText: currentMarkedText) else {
                endedSessions.markEnded(sessionID)
                currentMarkedText = ""
                activeSessionID = nil
                lastAppliedSeq = -1
                postAck(sessionID: sessionID, kind: "commit", ok: false)
                return
            }
        }

        // Single atomic insertText replaces all underlined marked text with final polished prose.
        endedSessions.markEnded(sessionID)
        currentMarkedText = ""
        activeSessionID = nil
        lastAppliedSeq = -1
        client.insertText(text, replacementRange: NSRange(location: NSNotFound, length: NSNotFound))
        imeLogger.notice("handleCommit ok: len=\(text.count)")
        postAck(sessionID: sessionID, kind: "commit", ok: true)
    }

    /// Explicitly commits whatever marked text `VoiceMoreIME` currently owns BEFORE the host
    /// deselects the palette, ensuring `deactivateServer` stays a pure no-op and ordering cleanly
    /// behind any in-flight `updateMarked` notification.
    @objc private func handleCommitCurrent(_ notification: Notification) {
        guard let info = notification.userInfo,
              let sessionID = info[IMEBridge.Key.sessionID] as? String else {
            return
        }

        if endedSessions.isEnded(sessionID)
            || (activeSessionID != nil && activeSessionID != sessionID) {
            imeLogger.notice("handleCommitCurrent rejected stale or ended session")
            postAck(sessionID: sessionID, kind: "commitCurrent", ok: false)
            return
        }

        endedSessions.markEnded(sessionID)
        let text = currentMarkedText
        currentMarkedText = ""
        activeSessionID = nil
        lastAppliedSeq = -1

        guard !text.isEmpty else {
            imeLogger.debug("handleCommitCurrent ok: no marked text to commit")
            postAck(sessionID: sessionID, kind: "commitCurrent", ok: true)
            return
        }

        guard let client = activeController?.client() else {
            imeLogger.notice("handleCommitCurrent failed: no client")
            postAck(sessionID: sessionID, kind: "commitCurrent", ok: false)
            return
        }

        guard isClientMarkedDraftSafeToCommit(client, expectedText: text) else {
            postAck(sessionID: sessionID, kind: "commitCurrent", ok: true)
            return
        }

        client.insertText(text, replacementRange: NSRange(location: NSNotFound, length: NSNotFound))
        imeLogger.notice("handleCommitCurrent ok: len=\(text.count)")
        postAck(sessionID: sessionID, kind: "commitCurrent", ok: true)
    }

    @objc private func handleCancel(_ notification: Notification) {
        let sessionID = notification.userInfo?[IMEBridge.Key.sessionID] as? String ?? ""
        if let active = activeSessionID, !sessionID.isEmpty, sessionID != active {
            return
        }
        if !sessionID.isEmpty {
            endedSessions.markEnded(sessionID)
        }
        clearCurrentMarkedText()
        postAck(sessionID: sessionID, kind: "cancel", ok: true)
    }

    @discardableResult
    func clearMarkedTextIfComposing(for controller: VoiceMoreIMKController) -> Bool {
        guard !currentMarkedText.isEmpty else { return false }
        let cancelledSession = activeSessionID
        let text = currentMarkedText
        if let client = controller.client() ?? activeController?.client(),
           isClientMarkedDraftSafeToCommit(client, expectedText: text) {
            client.setMarkedText(
                "",
                selectionRange: NSRange(location: 0, length: 0),
                replacementRange: NSRange(location: NSNotFound, length: NSNotFound)
            )
        }
        currentMarkedText = ""
        activeSessionID = nil
        lastAppliedSeq = -1
        if let cancelledSession {
            endedSessions.markEnded(cancelledSession)
            post(
                IMEBridge.NotificationName.userInterrupted,
                userInfo: [IMEBridge.Key.sessionID: cancelledSession]
            )
        }
        return true
    }

    private func clearCurrentMarkedText() {
        let text = currentMarkedText
        if let client = activeController?.client(),
           !text.isEmpty,
           isClientMarkedDraftSafeToCommit(client, expectedText: text) {
            client.setMarkedText(
                "",
                selectionRange: NSRange(location: 0, length: 0),
                replacementRange: NSRange(location: NSNotFound, length: NSNotFound)
            )
        }
        if let active = activeSessionID {
            endedSessions.markEnded(active)
        }
        currentMarkedText = ""
        activeSessionID = nil
        lastAppliedSeq = -1
    }

    private func postAck(sessionID: String, kind: String, ok: Bool) {
        post(
            IMEBridge.NotificationName.ack,
            userInfo: [
                IMEBridge.Key.sessionID: sessionID,
                IMEBridge.Key.kind: kind,
                IMEBridge.Key.ok: ok
            ]
        )
    }

    private func post(_ name: Notification.Name, userInfo: [AnyHashable: Any]) {
        DistributedNotificationCenter.default().postNotificationName(
            name,
            object: nil,
            userInfo: userInfo,
            deliverImmediately: true
        )
    }
}

@objc(VoiceMoreIMKController)
final class VoiceMoreIMKController: IMKInputController {
    override init!(server: IMKServer!, delegate: Any!, client inputClient: Any!) {
        super.init(server: server, delegate: delegate, client: inputClient)
        imeLogger.notice("VoiceMoreIMKController init")
    }

    override func activateServer(_ sender: Any!) {
        super.activateServer(sender)
        nonisolated(unsafe) let controller = self
        MainActor.assumeIsolated {
            IMEBridgeCoordinator.shared.registerActive(controller: controller)
        }
    }

    override func deactivateServer(_ sender: Any!) {
        nonisolated(unsafe) let controller = self
        MainActor.assumeIsolated {
            IMEBridgeCoordinator.shared.unregister(controller: controller)
        }
        super.deactivateServer(sender)
    }

    override func commitComposition(_ sender: Any!) {
        nonisolated(unsafe) let controller = self
        MainActor.assumeIsolated {
            IMEBridgeCoordinator.shared.notifyUserInterruptedIfComposing(for: controller)
        }
    }

    override func handle(_ event: NSEvent!, client sender: Any!) -> Bool {
        if event?.type == .keyDown {
            let keyCode = event?.keyCode ?? 0
            nonisolated(unsafe) let controller = self
            return MainActor.assumeIsolated {
                if keyCode == 53 {
                    return IMEBridgeCoordinator.shared.clearMarkedTextIfComposing(for: controller)
                }
                IMEBridgeCoordinator.shared.notifyUserInterruptedIfComposing(for: controller)
                return false
            }
        }
        return false
    }
}
