import Cocoa
import InputMethodKit
import OSLog

private let imeLogger = Logger(subsystem: "com.voicemore.inputmethod", category: "IMK")

/// Coordinates active IMKTextInput client state and cross-process commands from Voice More.app.
@MainActor
final class IMEBridgeCoordinator {
    static let shared = IMEBridgeCoordinator()

    private weak var activeController: VoiceMoreIMKController?
    private var activeClient: (any IMKTextInput & NSObjectProtocol)?
    private var activeSessionID: String?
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
        imeLogger.info("IMEBridgeCoordinator started")
    }

    func registerActive(controller: VoiceMoreIMKController, client: Any?) {
        activeController = controller
        activeClient = client as? (any IMKTextInput & NSObjectProtocol)
        let bundleID = activeClient?.bundleIdentifier() ?? ""
        imeLogger.debug("Activated IMK client: \(bundleID, privacy: .public)")

        post(
            IMEBridge.NotificationName.ready,
            userInfo: [
                IMEBridge.Key.hasClient: activeClient != nil,
                IMEBridge.Key.clientBundleID: bundleID
            ]
        )
    }

    func unregister(controller: VoiceMoreIMKController) {
        guard activeController === controller else { return }
        activeController = nil
        activeClient = nil
        currentMarkedText = ""
        activeSessionID = nil
        lastAppliedSeq = -1
    }

    func commitCurrentMarkedText(for client: Any?) {
        guard !currentMarkedText.isEmpty,
              let textClient = (client as? (any IMKTextInput & NSObjectProtocol)) ?? activeClient else {
            return
        }
        let text = currentMarkedText
        currentMarkedText = ""
        textClient.insertText(text, replacementRange: NSRange(location: NSNotFound, length: NSNotFound))
    }

    func notifyUserInterruptedIfComposing() {
        guard let sessionID = activeSessionID, !currentMarkedText.isEmpty else { return }
        commitCurrentMarkedText(for: activeClient)
        post(
            IMEBridge.NotificationName.userInterrupted,
            userInfo: [IMEBridge.Key.sessionID: sessionID]
        )
    }

    // MARK: - Distributed Notification Handlers

    @objc private func handlePing(_ notification: Notification) {
        let sessionID = notification.userInfo?[IMEBridge.Key.sessionID] as? String ?? ""
        let client = resolvedClient()
        let bundleID = client?.bundleIdentifier() ?? ""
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
        let seq = info[IMEBridge.Key.seq] as? Int ?? 0
        if activeSessionID != sessionID {
            activeSessionID = sessionID
            lastAppliedSeq = -1
            currentMarkedText = ""
        }
        guard seq >= lastAppliedSeq else { return }
        lastAppliedSeq = seq

        guard let client = resolvedClient() else {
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
        postAck(sessionID: sessionID, kind: "updateMarked", ok: true)
    }

    @objc private func handleCommit(_ notification: Notification) {
        guard let info = notification.userInfo,
              let sessionID = info[IMEBridge.Key.sessionID] as? String,
              let text = info[IMEBridge.Key.text] as? String else {
            return
        }

        guard let client = resolvedClient() else {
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
        postAck(sessionID: sessionID, kind: "commit", ok: true)
    }

    @objc private func handleCancel(_ notification: Notification) {
        let sessionID = notification.userInfo?[IMEBridge.Key.sessionID] as? String ?? ""
        if let client = resolvedClient(), !currentMarkedText.isEmpty {
            client.setMarkedText(
                "",
                selectionRange: NSRange(location: 0, length: 0),
                replacementRange: NSRange(location: NSNotFound, length: NSNotFound)
            )
        }
        currentMarkedText = ""
        activeSessionID = nil
        lastAppliedSeq = -1
        postAck(sessionID: sessionID, kind: "cancel", ok: true)
    }

    private func resolvedClient() -> (any IMKTextInput & NSObjectProtocol)? {
        if let activeClient {
            return activeClient
        }
        if let controllerClient = activeController?.client() as? (any IMKTextInput & NSObjectProtocol) {
            activeClient = controllerClient
            return controllerClient
        }
        return nil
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
    override func activateServer(_ sender: Any!) {
        super.activateServer(sender)
        nonisolated(unsafe) let controller = self
        nonisolated(unsafe) let clientObj: Any? = sender ?? self.client()
        MainActor.assumeIsolated {
            IMEBridgeCoordinator.shared.registerActive(controller: controller, client: clientObj)
        }
    }

    override func deactivateServer(_ sender: Any!) {
        nonisolated(unsafe) let controller = self
        nonisolated(unsafe) let clientObj: Any? = sender ?? self.client()
        MainActor.assumeIsolated {
            IMEBridgeCoordinator.shared.commitCurrentMarkedText(for: clientObj)
            IMEBridgeCoordinator.shared.unregister(controller: controller)
        }
        super.deactivateServer(sender)
    }

    override func commitComposition(_ sender: Any!) {
        nonisolated(unsafe) let clientObj: Any? = sender ?? self.client()
        MainActor.assumeIsolated {
            IMEBridgeCoordinator.shared.commitCurrentMarkedText(for: clientObj)
        }
    }

    override func handle(_ event: NSEvent!, client sender: Any!) -> Bool {
        // Transparent pass-through: if the user presses any real key while VoiceMoreIME is active,
        // commit any pending marked text and let the event flow normally so typing is never blocked.
        if event?.type == .keyDown {
            MainActor.assumeIsolated {
                IMEBridgeCoordinator.shared.notifyUserInterruptedIfComposing()
            }
        }
        return false
    }
}
