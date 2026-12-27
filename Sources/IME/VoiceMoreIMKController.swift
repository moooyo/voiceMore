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
    private var lastCancelledSessionID: String?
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
        watchHostProcessIfNeeded(from: info)
        if sessionID == lastCancelledSessionID {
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

        if sessionID == lastCancelledSessionID
            || (activeSessionID != nil && activeSessionID != sessionID) {
            imeLogger.notice("handleCommit rejected stale or cancelled session")
            postAck(sessionID: sessionID, kind: "commit", ok: false)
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
        if !sessionID.isEmpty {
            lastCancelledSessionID = sessionID
        }
        clearCurrentMarkedText()
        postAck(sessionID: sessionID, kind: "cancel", ok: true)
    }

    @discardableResult
    func clearMarkedTextIfComposing(for controller: VoiceMoreIMKController) -> Bool {
        guard !currentMarkedText.isEmpty else { return false }
        let cancelledSession = activeSessionID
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
        if let cancelledSession {
            lastCancelledSessionID = cancelledSession
            post(
                IMEBridge.NotificationName.userInterrupted,
                userInfo: [IMEBridge.Key.sessionID: cancelledSession]
            )
        }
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
