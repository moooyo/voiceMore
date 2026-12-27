import AppKit
import Foundation
import OSLog

private let imeBridgeLogger = Logger(subsystem: "com.voicemore.app", category: "IMEBridge")

/// Manages temporary switching to VoiceMoreIME for zero-backspace underlined marked text
/// and guaranteed restoration of the user's previous keyboard input source.
@MainActor
final class IMELiveBridge {
    enum State: Equatable {
        case idle
        case activating
        case active
        case unavailable
        case closed
    }

    let sessionID: String = UUID().uuidString
    private static var currentOwnerSessionID: String?
    private let targetPID: pid_t
    private(set) var state: State = .idle
    private var previousInputSourceID: String?
    private var didSwitchInputSource = false
    private var didNudge = false
    private var sawClientReady = false
    private var readyFailFast = false
    private var sequence: Int = 0
    private var activationTask: Task<Bool, Never>?
    private var readyContinuation: CheckedContinuation<Bool, Never>?
    private var readyToken: UInt64 = 0
    private var readyRetryTask: Task<Void, Never>?
    private var readyTimeoutTask: Task<Void, Never>?
    private var ackContinuation: CheckedContinuation<Bool, Never>?
    private var ackToken: UInt64 = 0
    private var ackTimeoutTask: Task<Void, Never>?
    private var expectedAckKind: String?
    private let onUserInterrupted: () -> Void
    nonisolated(unsafe) private var observers: [NSObjectProtocol] = []

    init(targetPID: pid_t = 0, onUserInterrupted: @escaping () -> Void) {
        self.targetPID = targetPID
        self.onUserInterrupted = onUserInterrupted
    }

    deinit {
        let center = DistributedNotificationCenter.default()
        for obs in observers {
            center.removeObserver(obs)
        }
    }

    /// Starts delayed activation so quick taps (<140ms) and combo keys like Fn+Delete
    /// never flash the system input source.
    func beginActivation(delayMs: Int = 140) {
        guard state == .idle else { return }
        guard InputSourceSwitcher.status().isReady,
              !InputSourceSwitcher.isSecureInputActive() else {
            imeBridgeLogger.notice("IME unavailable or secure input active; skipping live cursor draft")
            state = .unavailable
            return
        }

        state = .activating
        sawClientReady = false
        installObservers()

        activationTask = Task { [weak self] in
            if delayMs > 0 {
                try? await Task.sleep(for: .milliseconds(delayMs))
            }
            guard !Task.isCancelled, let self, self.state == .activating else {
                return false
            }
            return await self.performSwitchAndHandshake()
        }
    }

    /// Waits for in-flight IME activation (triggering immediately if still in delay window).
    func ensureActive() async -> Bool {
        switch state {
        case .active:
            return true
        case .unavailable, .closed, .idle:
            return false
        case .activating:
            if let task = activationTask {
                return await task.value
            }
            return await performSwitchAndHandshake()
        }
    }

    func updateMarkedText(_ text: String) async -> Bool {
        guard await ensureActive() else { return false }
        guard state == .active else { return false }

        sequence += 1
        var payload: [AnyHashable: Any] = [
            IMEBridge.Key.sessionID: sessionID,
            IMEBridge.Key.seq: sequence,
            IMEBridge.Key.text: text,
            IMEBridge.Key.hostPID: NSNumber(value: ProcessInfo.processInfo.processIdentifier)
        ]
        if let previousInputSourceID {
            payload[IMEBridge.Key.restoreInputSourceID] = previousInputSourceID
        }
        let ok = await sendAndWaitAck(
            name: IMEBridge.NotificationName.updateMarked,
            ackKind: "updateMarked",
            userInfo: payload,
            timeoutMs: 140
        )
        if !ok {
            imeBridgeLogger.warning("IME updateMarked did not ACK cleanly; closing live cursor draft")
            await teardownAndRestore(clearMarked: false, nextState: .unavailable)
        }
        return ok
    }

    func commitText(_ text: String) async -> Bool {
        guard state == .active else { return false }

        let ok = await sendAndWaitAck(
            name: IMEBridge.NotificationName.commit,
            ackKind: "commit",
            userInfo: [
                IMEBridge.Key.sessionID: sessionID,
                IMEBridge.Key.text: text
            ],
            timeoutMs: 260
        )
        if ok {
            // Give the target app's NSTextInputClient enough frames (~80ms) to finish applying
            // insertText before switching back and triggering deactivateServer.
            try? await Task.sleep(for: .milliseconds(80))
        }
        await teardownAndRestore(clearMarked: false, nextState: .closed)
        return ok
    }

    func cancel() async {
        activationTask?.cancel()
        activationTask = nil
        await teardownAndRestore(clearMarked: state == .active, nextState: .closed)
    }

    func close() async {
        activationTask?.cancel()
        activationTask = nil
        await teardownAndRestore(clearMarked: false, nextState: .closed)
    }

    // MARK: - Internal Handshake & Restore

    private func performSwitchAndHandshake() async -> Bool {
        guard state == .activating else { return state == .active }
        guard !InputSourceSwitcher.isSecureInputActive() else {
            await teardownAndRestore(clearMarked: false, nextState: .unavailable)
            return false
        }

        let currentID = InputSourceSwitcher.currentInputSourceID()
        if let currentID, currentID != IMEBridge.imeInputSourceID, currentID != IMEBridge.imeBundleID {
            previousInputSourceID = currentID
            InputSourceSwitcher.recordRestoreTargetIfNeeded(currentID)
        } else {
            previousInputSourceID = InputSourceSwitcher.fallbackNonVoiceMoreInputSourceID()
            InputSourceSwitcher.recordRestoreTargetIfNeeded(previousInputSourceID)
        }

        // Ensure VoiceMoreIME.app is running even when installed mid-session (before next macOS login).
        await ensureIMEProcessRunning()

        sawClientReady = false
        didNudge = false
        Self.currentOwnerSessionID = sessionID
        // Mark before awaiting selectInputSource so cancellation mid-switch still triggers restoration.
        didSwitchInputSource = true
        let switched = await InputSourceSwitcher.selectInputSource(id: IMEBridge.imeInputSourceID)
        guard switched, !Task.isCancelled, state == .activating else {
            imeBridgeLogger.notice("Failed to select VoiceMoreIME; skipping live cursor draft")
            await teardownAndRestore(clearMarked: false, nextState: .unavailable)
            return false
        }

        // Allow any transient 1ms activate->deactivate bounce from CJK-to-CJK switching to settle
        // before probing the active client.
        try? await Task.sleep(for: .milliseconds(20))
        guard !Task.isCancelled, state == .activating else {
            await teardownAndRestore(clearMarked: false, nextState: .unavailable)
            return false
        }

        var hasClient = await probeClientReady(timeoutMs: 90, failFastOnNoClient: true)
        if !hasClient, !Task.isCancelled, state == .activating {
            let nudgePID = resolvedTargetPIDForActivation()
            if nudgePID > 0 {
                didNudge = true
                imeBridgeLogger.notice("Direct IMK attach pending (CJK switch); requesting zero-window activation nudge")
                // Wait for VoiceMoreIME to finish activating + yielding back to the target app so
                // first-ever cold AppKit/ViewBridge initialization never causes a premature timeout.
                _ = await sendAndWaitAck(
                    name: IMEBridge.NotificationName.nudge,
                    ackKind: "nudge",
                    userInfo: [
                        IMEBridge.Key.sessionID: sessionID,
                        IMEBridge.Key.targetPID: NSNumber(value: nudgePID)
                    ],
                    timeoutMs: 650
                )
                try? await Task.sleep(for: .milliseconds(25))
                if !Task.isCancelled, state == .activating {
                    if sawClientReady {
                        hasClient = true
                    } else {
                        hasClient = await probeClientReady(timeoutMs: 420, failFastOnNoClient: false)
                    }
                }
            }
        }
        guard hasClient, !Task.isCancelled, state == .activating else {
            imeBridgeLogger.notice("VoiceMoreIME client did not become ready within timeout; skipping live cursor draft")
            await teardownAndRestore(clearMarked: false, nextState: .unavailable)
            return false
        }

        state = .active
        imeBridgeLogger.notice("VoiceMoreIME active and attached to IMK client")
        return true
    }

    private func resolvedTargetPIDForActivation() -> pid_t {
        let selfPID = ProcessInfo.processInfo.processIdentifier
        let imePIDs = Set(
            NSRunningApplication.runningApplications(withBundleIdentifier: IMEBridge.imeBundleID)
                .map(\.processIdentifier)
        )
        let frontPID = NSWorkspace.shared.frontmostApplication?.processIdentifier ?? 0
        if targetPID > 0 {
            guard frontPID == targetPID else { return 0 }
            return targetPID
        }
        if frontPID > 0, frontPID != selfPID, !imePIDs.contains(frontPID) {
            return frontPID
        }
        return 0
    }

    private func resolvedTargetPIDForRestore() -> pid_t {
        let selfPID = ProcessInfo.processInfo.processIdentifier
        let imePIDs = Set(
            NSRunningApplication.runningApplications(withBundleIdentifier: IMEBridge.imeBundleID)
                .map(\.processIdentifier)
        )
        if let frontPID = NSWorkspace.shared.frontmostApplication?.processIdentifier,
           frontPID > 0,
           frontPID != selfPID,
           !imePIDs.contains(frontPID) {
            return frontPID
        }
        return targetPID
    }

    private func ensureIMEProcessRunning() async {
        guard NSRunningApplication.runningApplications(withBundleIdentifier: IMEBridge.imeBundleID).isEmpty else {
            return
        }
        let imeURL = IMEBridge.installedIMEURL
        guard FileManager.default.fileExists(atPath: imeURL.path) else { return }

        let config = NSWorkspace.OpenConfiguration()
        config.activates = false
        config.hides = true
        _ = try? await NSWorkspace.shared.openApplication(at: imeURL, configuration: config)
        try? await Task.sleep(for: .milliseconds(120))
    }

    private func probeClientReady(timeoutMs: Int, failFastOnNoClient: Bool) async -> Bool {
        readyToken &+= 1
        let token = readyToken
        readyRetryTask?.cancel()
        readyTimeoutTask?.cancel()

        return await withCheckedContinuation { continuation in
            self.readyFailFast = failFastOnNoClient
            self.readyContinuation = continuation

            var pingInfo: [AnyHashable: Any] = [
                IMEBridge.Key.sessionID: self.sessionID,
                IMEBridge.Key.hostPID: NSNumber(value: ProcessInfo.processInfo.processIdentifier)
            ]
            if let previousInputSourceID = self.previousInputSourceID {
                pingInfo[IMEBridge.Key.restoreInputSourceID] = previousInputSourceID
            }
            post(
                IMEBridge.NotificationName.ping,
                userInfo: pingInfo
            )

            if timeoutMs > 160 {
                self.readyRetryTask = Task { @MainActor [weak self] in
                    try? await Task.sleep(for: .milliseconds(120))
                    guard !Task.isCancelled, let self,
                          self.readyToken == token,
                          self.readyContinuation != nil else { return }
                    self.post(
                        IMEBridge.NotificationName.ping,
                        userInfo: [IMEBridge.Key.sessionID: self.sessionID]
                    )
                }
            }

            self.readyTimeoutTask = Task { @MainActor [weak self] in
                try? await Task.sleep(for: .milliseconds(timeoutMs))
                guard !Task.isCancelled, let self,
                      self.readyToken == token,
                      let pending = self.readyContinuation else { return }
                self.readyContinuation = nil
                self.readyFailFast = false
                self.readyRetryTask?.cancel()
                self.readyRetryTask = nil
                self.readyTimeoutTask = nil
                pending.resume(returning: false)
            }
        }
    }

    private func sendAndWaitAck(
        name: Notification.Name,
        ackKind: String,
        userInfo: [AnyHashable: Any],
        timeoutMs: Int
    ) async -> Bool {
        ackToken &+= 1
        let token = ackToken
        ackTimeoutTask?.cancel()

        return await withCheckedContinuation { continuation in
            self.expectedAckKind = ackKind
            self.ackContinuation = continuation
            self.post(name, userInfo: userInfo)

            self.ackTimeoutTask = Task { @MainActor [weak self] in
                try? await Task.sleep(for: .milliseconds(timeoutMs))
                guard !Task.isCancelled, let self,
                      self.ackToken == token,
                      let pending = self.ackContinuation else { return }
                self.ackContinuation = nil
                self.expectedAckKind = nil
                self.ackTimeoutTask = nil
                pending.resume(returning: false)
            }
        }
    }

    private func teardownAndRestore(clearMarked: Bool, nextState: State) async {
        let wasActive = (state == .active)
        if state != .closed {
            state = nextState
        }

        readyToken &+= 1
        readyRetryTask?.cancel()
        readyRetryTask = nil
        readyTimeoutTask?.cancel()
        readyTimeoutTask = nil
        if let pending = readyContinuation {
            readyContinuation = nil
            readyFailFast = false
            pending.resume(returning: false)
        }

        ackToken &+= 1
        ackTimeoutTask?.cancel()
        ackTimeoutTask = nil
        if let pending = ackContinuation {
            ackContinuation = nil
            expectedAckKind = nil
            pending.resume(returning: false)
        }

        if clearMarked && wasActive {
            post(
                IMEBridge.NotificationName.cancel,
                userInfo: [IMEBridge.Key.sessionID: sessionID]
            )
            // Use an uncancelled task so brief settle still executes when invoked from a cancelled Task.
            await Task { try? await Task.sleep(for: .milliseconds(30)) }.value
        }

        removeObservers()

        if didSwitchInputSource {
            didSwitchInputSource = false
            let stillOwnsIME = (Self.currentOwnerSessionID == nil || Self.currentOwnerSessionID == sessionID)
            if stillOwnsIME {
                Self.currentOwnerSessionID = nil
                let restoreID = previousInputSourceID
                let needsNudge = didNudge
                let restoreTargetPID = resolvedTargetPIDForRestore()
                // Run TIS restore in an uncancelled Task so CJK retry sleeps don't short-circuit
                // when teardownAndRestore is triggered by cancelling activationTask.
                await Task { @MainActor in
                    if let restoreID {
                        guard Self.currentOwnerSessionID == nil else { return }
                        _ = await InputSourceSwitcher.selectInputSource(id: restoreID)
                        guard Self.currentOwnerSessionID == nil else { return }
                        if needsNudge || InputSourceSwitcher.isInputMethod(id: restoreID) {
                            if restoreTargetPID > 0 {
                                DistributedNotificationCenter.default().postNotificationName(
                                    IMEBridge.NotificationName.nudge,
                                    object: nil,
                                    userInfo: [IMEBridge.Key.targetPID: NSNumber(value: restoreTargetPID)],
                                    deliverImmediately: true
                                )
                                try? await Task.sleep(for: .milliseconds(40))
                            }
                        }
                    }
                    if Self.currentOwnerSessionID == nil {
                        InputSourceSwitcher.clearRestoreTarget()
                    }
                }.value
            }
            didNudge = false
        }
    }

    private func installObservers() {
        guard observers.isEmpty else { return }
        let center = DistributedNotificationCenter.default()

        let readyObs = center.addObserver(
            forName: IMEBridge.NotificationName.ready,
            object: nil,
            queue: .main
        ) { [weak self] note in
            let hasClient = (note.userInfo?[IMEBridge.Key.hasClient] as? NSNumber)?.boolValue ?? false
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.sawClientReady = hasClient
                if hasClient, let pending = self.readyContinuation {
                    self.readyContinuation = nil
                    self.readyFailFast = false
                    self.readyRetryTask?.cancel()
                    self.readyRetryTask = nil
                    self.readyTimeoutTask?.cancel()
                    self.readyTimeoutTask = nil
                    pending.resume(returning: true)
                }
            }
        }

        let pongObs = center.addObserver(
            forName: IMEBridge.NotificationName.pong,
            object: nil,
            queue: .main
        ) { [weak self] note in
            let sid = note.userInfo?[IMEBridge.Key.sessionID] as? String
            let hasClient = (note.userInfo?[IMEBridge.Key.hasClient] as? NSNumber)?.boolValue ?? false
            Task { @MainActor [weak self] in
                guard let self, sid == self.sessionID else { return }
                if hasClient {
                    self.sawClientReady = true
                    if let pending = self.readyContinuation {
                        self.readyContinuation = nil
                        self.readyFailFast = false
                        self.readyRetryTask?.cancel()
                        self.readyRetryTask = nil
                        self.readyTimeoutTask?.cancel()
                        self.readyTimeoutTask = nil
                        pending.resume(returning: true)
                    }
                } else if self.readyFailFast, let pending = self.readyContinuation {
                    self.readyContinuation = nil
                    self.readyFailFast = false
                    self.readyRetryTask?.cancel()
                    self.readyRetryTask = nil
                    self.readyTimeoutTask?.cancel()
                    self.readyTimeoutTask = nil
                    pending.resume(returning: false)
                }
            }
        }

        let ackObs = center.addObserver(
            forName: IMEBridge.NotificationName.ack,
            object: nil,
            queue: .main
        ) { [weak self] note in
            let sid = note.userInfo?[IMEBridge.Key.sessionID] as? String
            let kind = note.userInfo?[IMEBridge.Key.kind] as? String
            let ok = note.userInfo?[IMEBridge.Key.ok] as? Bool ?? false
            Task { @MainActor [weak self] in
                guard let self,
                      sid == self.sessionID,
                      kind == self.expectedAckKind,
                      let pending = self.ackContinuation else {
                    return
                }
                self.ackContinuation = nil
                self.expectedAckKind = nil
                self.ackTimeoutTask?.cancel()
                self.ackTimeoutTask = nil
                pending.resume(returning: ok)
            }
        }

        let interruptObs = center.addObserver(
            forName: IMEBridge.NotificationName.userInterrupted,
            object: nil,
            queue: .main
        ) { [weak self] note in
            let sid = note.userInfo?[IMEBridge.Key.sessionID] as? String
            Task { @MainActor [weak self] in
                guard let self, sid == self.sessionID else { return }
                self.onUserInterrupted()
                await self.teardownAndRestore(clearMarked: false, nextState: .closed)
            }
        }

        observers = [readyObs, pongObs, ackObs, interruptObs]
    }

    private func removeObservers() {
        let center = DistributedNotificationCenter.default()
        for obs in observers {
            center.removeObserver(obs)
        }
        observers.removeAll()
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
