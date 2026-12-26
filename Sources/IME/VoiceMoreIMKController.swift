import Carbon
import Cocoa
import InputMethodKit
import OSLog

private let imeLogger = Logger(subsystem: "com.voicemore.inputmethod", category: "IMK")

/// Coordinates active IMKTextInput client state and cross-process commands from Voice More.app.
@MainActor
final class IMEBridgeCoordinator {
    static let shared = IMEBridgeCoordinator()

    private weak var activeController: VoiceMoreIMKController?
    private var activeSessionID: String?
    private var lastKnownRestoreInputSourceID: String?
    private var watchedHostPID: pid_t = 0
    private var hostExitSource: DispatchSourceProcess?
    private var currentMarkedText: String = ""
    private var lastAppliedSeq: Int = -1
    private var started = false
    private var pendingNudgeRestore: DispatchWorkItem?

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
            selector: #selector(handleCancel(_:)),
            name: IMEBridge.NotificationName.cancel,
            object: nil,
            suspensionBehavior: .deliverImmediately
        )
        center.addObserver(
            self,
            selector: #selector(handleNudge(_:)),
            name: IMEBridge.NotificationName.nudge,
            object: nil,
            suspensionBehavior: .deliverImmediately
        )

        // Watchdog: if the host app crashes or is force-quit while VoiceMoreIME is selected,
        // automatically restore the user's previous input source so they are never stuck on VoiceMoreIME.
        NSWorkspace.shared.notificationCenter.addObserver(
            self,
            selector: #selector(handleAppTerminated(_:)),
            name: NSWorkspace.didTerminateApplicationNotification,
            object: nil
        )
        imeLogger.notice("IMEBridgeCoordinator started")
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

    func unregister(controller: VoiceMoreIMKController) {
        guard activeController === controller else { return }
        imeLogger.notice("deactivateServer")
        activeController = nil
        currentMarkedText = ""
        activeSessionID = nil
        lastAppliedSeq = -1
        post(
            IMEBridge.NotificationName.ready,
            userInfo: [
                IMEBridge.Key.hasClient: false,
                IMEBridge.Key.clientBundleID: ""
            ]
        )
    }

    func commitCurrentMarkedText(for controller: VoiceMoreIMKController) {
        guard !currentMarkedText.isEmpty,
              let textClient = controller.client() else {
            return
        }
        let text = currentMarkedText
        currentMarkedText = ""
        textClient.insertText(text, replacementRange: NSRange(location: NSNotFound, length: NSNotFound))
    }

    func notifyUserInterruptedIfComposing(for controller: VoiceMoreIMKController) {
        guard let sessionID = activeSessionID, !currentMarkedText.isEmpty else { return }
        commitCurrentMarkedText(for: controller)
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

    private func watchHostProcessIfNeeded(_ hostPID: pid_t) {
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

        guard let cur = TISCopyCurrentKeyboardInputSource()?.takeRetainedValue(),
              let idPtr = TISGetInputSourceProperty(cur, kTISPropertyInputSourceID) else {
            return
        }
        let curID = Unmanaged<CFString>.fromOpaque(idPtr).takeUnretainedValue() as String
        guard curID == IMEBridge.imeInputSourceID || curID == IMEBridge.imeBundleID else {
            return
        }

        if let restoreID = lastKnownRestoreInputSourceID, selectEnabledInputSource(id: restoreID) {
            imeLogger.notice("Host pid=\(exitedPID) exited while VoiceMoreIME active; restored \(restoreID, privacy: .public)")
            return
        }
        if let fallbackID = firstNonVoiceMoreInputSourceID(), selectEnabledInputSource(id: fallbackID) {
            imeLogger.notice("Host pid=\(exitedPID) exited while VoiceMoreIME active; restored fallback \(fallbackID, privacy: .public)")
        }
    }

    private func recordRestoreInputSource(from userInfo: [AnyHashable: Any]?) {
        if let pidNum = userInfo?[IMEBridge.Key.hostPID] as? NSNumber {
            watchHostProcessIfNeeded(pid_t(pidNum.int32Value))
        }
        guard let id = userInfo?[IMEBridge.Key.restoreInputSourceID] as? String,
              !id.isEmpty,
              id != IMEBridge.imeInputSourceID,
              id != IMEBridge.imeBundleID else {
            return
        }
        lastKnownRestoreInputSourceID = id
    }

    private func selectEnabledInputSource(id: String) -> Bool {
        let filter = [kTISPropertyInputSourceID: id] as CFDictionary
        guard let list = TISCreateInputSourceList(filter, false)?.takeRetainedValue() as? [TISInputSource],
              let source = list.first else {
            return false
        }
        return TISSelectInputSource(source) == noErr
    }

    private func firstNonVoiceMoreInputSourceID() -> String? {
        let filter = [kTISPropertyInputSourceCategory: kTISCategoryKeyboardInputSource] as CFDictionary
        guard let list = TISCreateInputSourceList(filter, false)?.takeRetainedValue() as? [TISInputSource] else {
            return nil
        }
        for source in list {
            guard let selPtr = TISGetInputSourceProperty(source, kTISPropertyInputSourceIsSelectCapable),
                  Unmanaged<CFBoolean>.fromOpaque(selPtr).takeUnretainedValue() == kCFBooleanTrue,
                  let idPtr = TISGetInputSourceProperty(source, kTISPropertyInputSourceID) else {
                continue
            }
            let id = Unmanaged<CFString>.fromOpaque(idPtr).takeUnretainedValue() as String
            if id != IMEBridge.imeInputSourceID && id != IMEBridge.imeBundleID {
                return id
            }
        }
        return nil
    }

    // MARK: - Distributed Notification Handlers

    @objc private func handlePing(_ notification: Notification) {
        recordRestoreInputSource(from: notification.userInfo)
        let sessionID = notification.userInfo?[IMEBridge.Key.sessionID] as? String ?? ""
        let client = activeController?.client()
        let bundleID = client?.bundleIdentifier() ?? ""
        imeLogger.notice("handlePing: hasClient=\(client != nil) bundle=\(bundleID, privacy: .public)")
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
        recordRestoreInputSource(from: info)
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

        guard let client = activeController?.client() else {
            imeLogger.notice("handleCommit failed: no client")
            currentMarkedText = ""
            activeSessionID = nil
            postAck(sessionID: sessionID, kind: "commit", ok: false)
            return
        }

        // Single atomic insertText replaces all underlined marked text with final polished prose.
        client.insertText(text, replacementRange: NSRange(location: NSNotFound, length: NSNotFound))
        currentMarkedText = ""
        activeSessionID = nil
        lastAppliedSeq = -1
        imeLogger.notice("handleCommit ok: len=\(text.count)")
        postAck(sessionID: sessionID, kind: "commit", ok: true)
    }

    @objc private func handleCancel(_ notification: Notification) {
        let sessionID = notification.userInfo?[IMEBridge.Key.sessionID] as? String ?? ""
        if let active = activeSessionID, !sessionID.isEmpty, sessionID != active {
            return
        }
        clearCurrentMarkedText()
        postAck(sessionID: sessionID, kind: "cancel", ok: true)
    }

    @discardableResult
    func clearMarkedTextIfComposing(for controller: VoiceMoreIMKController) -> Bool {
        guard !currentMarkedText.isEmpty else { return false }
        if let client = controller.client() ?? activeController?.client() {
            client.setMarkedText(
                "",
                selectionRange: NSRange(location: 0, length: 0),
                replacementRange: NSRange(location: NSNotFound, length: NSNotFound)
            )
        }
        currentMarkedText = ""
        activeSessionID = nil
        lastAppliedSeq = -1
        return true
    }

    private func clearCurrentMarkedText() {
        if let client = activeController?.client(), !currentMarkedText.isEmpty {
            client.setMarkedText(
                "",
                selectionRange: NSRange(location: 0, length: 0),
                replacementRange: NSRange(location: NSNotFound, length: NSNotFound)
            )
        }
        currentMarkedText = ""
        activeSessionID = nil
        lastAppliedSeq = -1
    }

    @objc private func handleNudge(_ notification: Notification) {
        let sessionID = notification.userInfo?[IMEBridge.Key.sessionID] as? String
        guard let pidNum = notification.userInfo?[IMEBridge.Key.targetPID] as? NSNumber else {
            if let sessionID, !sessionID.isEmpty {
                postAck(sessionID: sessionID, kind: "nudge", ok: false)
            }
            return
        }
        let targetPID = pid_t(pidNum.int32Value)
        guard targetPID > 0,
              targetPID != ProcessInfo.processInfo.processIdentifier,
              let target = NSRunningApplication(processIdentifier: targetPID),
              !target.isTerminated else {
            if let sessionID, !sessionID.isEmpty {
                postAck(sessionID: sessionID, kind: "nudge", ok: false)
            }
            return
        }

        // Work around macOS 14-27 HIToolbox CJK-to-CJK TISSelectInputSource bug (FB13405764):
        // briefly activating this zero-window LSUIElement helper (~15ms) and cooperatively yielding
        // activation back to the target app forces TSM/IMK to commit the newly selected input method
        // without ever flashing Voice More's dashboard window.
        pendingNudgeRestore?.cancel()
        NSApp.activate(ignoringOtherApps: true)
        let work = DispatchWorkItem { [weak self] in
            self?.pendingNudgeRestore = nil
            var ok = false
            if let liveTarget = NSRunningApplication(processIdentifier: targetPID),
               !liveTarget.isTerminated {
                NSApp.yieldActivation(to: liveTarget)
                liveTarget.activate()
                ok = true
            }
            if let sessionID, !sessionID.isEmpty {
                self?.postAck(sessionID: sessionID, kind: "nudge", ok: ok)
            }
        }
        pendingNudgeRestore = work
        DispatchQueue.main.asyncAfter(deadline: .now() + .milliseconds(15), execute: work)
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
            IMEBridgeCoordinator.shared.commitCurrentMarkedText(for: controller)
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
        // Transparent pass-through: if the user presses a real typing key while VoiceMoreIME is active,
        // commit any pending marked text and let the event flow normally so typing is never blocked.
        // Escape (keyCode 53) cancels dictation instead of committing unfinished marked text.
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
