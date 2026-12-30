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
    private var clientVerifiedLiveSubstring: Bool = false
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
        clientVerifiedLiveSubstring = false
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

    /// Idempotently commits any pre-existing keyboard IME preedit (e.g. uncommitted Chinese Pinyin,
    /// Japanese Kana, or dead-key composition captured via `AXTextInputMarkedRange` when recording
    /// started) before VoiceMoreIME writes its own marked text or single-shot commit.
    /// Passing `replacementRange: preRange` ensures both outcomes are safe:
    /// - If preedit is still marked, TSM replaces the active input area with `existing` and ends the
    ///   keyboard IM's composition cleanly.
    /// - If preedit was already unmarked, the client replaces `preRange` with identical `existing`.
    private func flushPreexistingMarkedRangeIfNeeded(
        _ client: any IMKTextInput,
        from info: [AnyHashable: Any]
    ) {
        guard let preRange = IMEBridge.parsePreexistingMarkedRange(from: info) else { return }
        let selected = client.selectedRange()
        if !IMEBridge.isInvalidIMKIndex(selected.location) {
            let preEnd = preRange.location + preRange.length
            guard selected.location >= preRange.location, selected.location <= preEnd else {
                return
            }
        }
        guard let existing = client.attributedSubstring(from: preRange)?.string,
              !existing.isEmpty,
              (existing as NSString).length == preRange.length else {
            return
        }
        client.insertText(existing, replacementRange: preRange)
        imeLogger.notice("Flushed pre-existing keyboard IM composition: len=\(existing.count)")
    }

    private func probeClientLiveSubstringCapability(
        _ client: any IMKTextInput,
        expectedText: String
    ) {
        guard !clientVerifiedLiveSubstring, !expectedText.isEmpty else { return }
        let postMarked = client.markedRange()
        if IMEBridge.hasLiveMarkedRange(postMarked),
           let probe = client.attributedSubstring(from: postMarked)?.string,
           IMEBridge.matchesClientMarkedSubstring(expected: expectedText, actual: probe) {
            clientVerifiedLiveSubstring = true
            return
        }
        let selected = client.selectedRange()
        let expectedUTF16Len = (expectedText as NSString).length
        if !IMEBridge.isInvalidIMKIndex(selected.location), selected.location >= expectedUTF16Len {
            let caretRange = NSRange(location: selected.location - expectedUTF16Len, length: expectedUTF16Len)
            if caretRange != postMarked,
               let probe = client.attributedSubstring(from: caretRange)?.string,
               IMEBridge.matchesClientMarkedSubstring(expected: expectedText, actual: probe) {
                clientVerifiedLiveSubstring = true
            }
        }
    }

    /// Verifies that the client still holds `expectedText` as a live marked draft using both
    /// `markedRange()` and live `attributedSubstring(from:)` queries so stale
    /// `IMKInputSession._markedRange` caches never trigger out-of-range inserts or duplicate text,
    /// while avoiding false rejections on Chromium/Electron/virtualized or single-line fields.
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
        if let subAtMarked,
           IMEBridge.matchesClientMarkedSubstring(expected: expectedText, actual: subAtMarked) {
            return true
        }

        let selected = client.selectedRange()
        let expectedNS = expectedText as NSString
        let expectedUTF16Len = expectedNS.length
        var subBeforeCaret: String?
        if !IMEBridge.isInvalidIMKIndex(selected.location) {
            if selected.location >= expectedUTF16Len {
                let caretRange = NSRange(location: selected.location - expectedUTF16Len, length: expectedUTF16Len)
                if caretRange != marked {
                    subBeforeCaret = client.attributedSubstring(from: caretRange)?.string
                }
            } else if selected.location > marked.location,
                      selected.location < marked.location + marked.length {
                let clampedRange = NSRange(location: marked.location, length: selected.location - marked.location)
                if clampedRange != marked {
                    subBeforeCaret = client.attributedSubstring(from: clampedRange)?.string
                }
            }
        }

        // For long drafts in Chromium/virtualized editors that only cache a narrow window around
        // the caret, also probe a surrogate-safe tail slice when full-range probes returned nil.
        var tailBeforeCaret: String?
        if subAtMarked == nil, subBeforeCaret == nil, expectedUTF16Len > 16 {
            let approxStart = expectedUTF16Len - 16
            let charRange = expectedNS.rangeOfComposedCharacterSequence(at: approxStart)
            let tailLen = expectedUTF16Len - charRange.location
            if tailLen > 0 {
                let tailRange: NSRange?
                if !IMEBridge.isInvalidIMKIndex(selected.location), selected.location >= tailLen {
                    tailRange = NSRange(location: selected.location - tailLen, length: tailLen)
                } else if marked.length >= tailLen {
                    tailRange = NSRange(location: marked.location + marked.length - tailLen, length: tailLen)
                } else {
                    tailRange = nil
                }
                if let tailRange, tailRange != marked {
                    tailBeforeCaret = client.attributedSubstring(from: tailRange)?.string
                }
            }
        }

        let safe = IMEBridge.isClientMarkedDraftSafeToCommit(
            expectedMarkedText: expectedText,
            markedRange: marked,
            clientVerifiedLiveSubstring: clientVerifiedLiveSubstring,
            substringAtMarkedRange: subAtMarked,
            substringBeforeCaret: subBeforeCaret,
            tailSubstringBeforeCaret: tailBeforeCaret
        )
        if !safe {
            imeLogger.notice(
                "Marked draft check rejected stale/corrupted client state: marked=(\(marked.location),\(marked.length)) sel=(\(selected.location),\(selected.length)) verifiedSub=\(self.clientVerifiedLiveSubstring)"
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
        guard activeController === controller else { return }
        guard let sessionID = activeSessionID, !currentMarkedText.isEmpty else { return }
        endedSessions.markEnded(sessionID)
        commitCurrentMarkedTextIfLive(for: controller)
        clientVerifiedLiveSubstring = false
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

        guard let client = activeController?.client() else {
            imeLogger.notice("handleUpdateMarked failed: no client")
            postAck(sessionID: sessionID, kind: "updateMarked", ok: false)
            return
        }

        let targetBundleID = info[IMEBridge.Key.targetBundleID] as? String
        let clientBundleID = client.bundleIdentifier()
        guard IMEBridge.matchesClientBundle(
            expectedTargetBundleID: targetBundleID,
            clientBundleID: clientBundleID
        ) else {
            imeLogger.notice(
                "handleUpdateMarked rejected bundle mismatch (expected=\(targetBundleID ?? "", privacy: .public) got=\(clientBundleID ?? "", privacy: .public))"
            )
            endedSessions.markEnded(sessionID)
            postAck(sessionID: sessionID, kind: "updateMarked", ok: false)
            return
        }

        let seq = info[IMEBridge.Key.seq] as? Int ?? 0
        if activeSessionID != sessionID {
            activeSessionID = sessionID
            lastAppliedSeq = -1
            currentMarkedText = ""
            clientVerifiedLiveSubstring = false
        }
        guard seq >= lastAppliedSeq else { return }
        lastAppliedSeq = seq

        if currentMarkedText.isEmpty && !text.isEmpty {
            flushPreexistingMarkedRangeIfNeeded(client, from: info)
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
        probeClientLiveSubstringCapability(client, expectedText: text)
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
            clientVerifiedLiveSubstring = false
            activeSessionID = nil
            lastAppliedSeq = -1
            postAck(sessionID: sessionID, kind: "commit", ok: false)
            return
        }

        let targetBundleID = info[IMEBridge.Key.targetBundleID] as? String
        let clientBundleID = client.bundleIdentifier()
        guard IMEBridge.matchesClientBundle(
            expectedTargetBundleID: targetBundleID,
            clientBundleID: clientBundleID
        ) else {
            imeLogger.notice(
                "handleCommit rejected bundle mismatch (expected=\(targetBundleID ?? "", privacy: .public) got=\(clientBundleID ?? "", privacy: .public))"
            )
            endedSessions.markEnded(sessionID)
            if activeSessionID == sessionID {
                currentMarkedText = ""
                clientVerifiedLiveSubstring = false
                activeSessionID = nil
                lastAppliedSeq = -1
            }
            postAck(sessionID: sessionID, kind: "commit", ok: false)
            return
        }

        let hadLocalMarked = !currentMarkedText.isEmpty
        if hadLocalMarked {
            guard isClientMarkedDraftSafeToCommit(client, expectedText: currentMarkedText) else {
                endedSessions.markEnded(sessionID)
                currentMarkedText = ""
                clientVerifiedLiveSubstring = false
                activeSessionID = nil
                lastAppliedSeq = -1
                postAck(sessionID: sessionID, kind: "commit", ok: false)
                return
            }
        } else if !text.isEmpty {
            flushPreexistingMarkedRangeIfNeeded(client, from: info)
        }

        // Single atomic insertText replaces all underlined marked text with final polished prose.
        endedSessions.markEnded(sessionID)
        currentMarkedText = ""
        clientVerifiedLiveSubstring = false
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

        let targetBundleID = info[IMEBridge.Key.targetBundleID] as? String
        if let client = activeController?.client(),
           !IMEBridge.matchesClientBundle(
               expectedTargetBundleID: targetBundleID,
               clientBundleID: client.bundleIdentifier()
           ) {
            imeLogger.notice(
                "handleCommitCurrent rejected bundle mismatch (expected=\(targetBundleID ?? "", privacy: .public) got=\(client.bundleIdentifier() ?? "", privacy: .public))"
            )
            endedSessions.markEnded(sessionID)
            if activeSessionID == sessionID {
                currentMarkedText = ""
                clientVerifiedLiveSubstring = false
                activeSessionID = nil
                lastAppliedSeq = -1
            }
            postAck(sessionID: sessionID, kind: "commitCurrent", ok: false)
            return
        }

        endedSessions.markEnded(sessionID)
        let text = currentMarkedText
        let verifiedSub = clientVerifiedLiveSubstring
        currentMarkedText = ""
        clientVerifiedLiveSubstring = false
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

        clientVerifiedLiveSubstring = verifiedSub
        let safe = isClientMarkedDraftSafeToCommit(client, expectedText: text)
        clientVerifiedLiveSubstring = false
        guard safe else {
            postAck(sessionID: sessionID, kind: "commitCurrent", ok: true)
            return
        }

        client.insertText(text, replacementRange: NSRange(location: NSNotFound, length: NSNotFound))
        imeLogger.notice("handleCommitCurrent ok: len=\(text.count)")
        postAck(sessionID: sessionID, kind: "commitCurrent", ok: true)
    }

    @objc private func handleCancel(_ notification: Notification) {
        let info = notification.userInfo
        let sessionID = info?[IMEBridge.Key.sessionID] as? String ?? ""
        if let active = activeSessionID, !sessionID.isEmpty, sessionID != active {
            return
        }
        let targetBundleID = info?[IMEBridge.Key.targetBundleID] as? String
        if let client = activeController?.client(),
           !IMEBridge.matchesClientBundle(
               expectedTargetBundleID: targetBundleID,
               clientBundleID: client.bundleIdentifier()
           ) {
            if !sessionID.isEmpty {
                endedSessions.markEnded(sessionID)
            }
            postAck(sessionID: sessionID, kind: "cancel", ok: false)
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
        guard activeController === controller else { return false }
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
        clientVerifiedLiveSubstring = false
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
        clientVerifiedLiveSubstring = false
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
