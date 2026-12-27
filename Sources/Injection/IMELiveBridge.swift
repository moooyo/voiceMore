import AppKit
import Foundation
import OSLog

private let imeBridgeLogger = Logger(subsystem: "com.voicemore.app", category: "IMEBridge")

/// Manages selecting the non-keyboard VoiceMoreIME palette for zero-flicker, zero-backspace
/// underlined marked text at the cursor without switching the user's keyboard input source.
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
    private(set) var state: State = .idle
    private var didSelectPalette = false
    private var sawClientReady = false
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

    init(onUserInterrupted: @escaping () -> Void) {
        self.onUserInterrupted = onUserInterrupted
    }

    deinit {
        let center = DistributedNotificationCenter.default()
        for obs in observers {
            center.removeObserver(obs)
        }
    }

    /// Starts delayed palette activation so quick taps (<120ms) and combo keys like Fn+Delete
    /// never incur unnecessary IPC.
    func beginActivation(delayMs: Int = 120) {
        guard state == .idle else { return }
        guard InputSourceSwitcher.status().isReady,
              !InputSourceSwitcher.isSecureInputActive() else {
            imeBridgeLogger.notice("IME palette unavailable or secure input active; skipping live cursor draft")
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
            return await self.performSelectAndHandshake()
        }
    }

    /// Waits for in-flight palette activation.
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
            return await performSelectAndHandshake()
        }
    }

    func updateMarkedText(_ text: String) async -> Bool {
        guard await ensureActive() else { return false }
        guard state == .active else { return false }

        sequence += 1
        let payload: [AnyHashable: Any] = [
            IMEBridge.Key.sessionID: sessionID,
            IMEBridge.Key.seq: sequence,
            IMEBridge.Key.text: text,
            IMEBridge.Key.hostPID: NSNumber(value: ProcessInfo.processInfo.processIdentifier)
        ]
        let ok = await sendAndWaitAck(
            name: IMEBridge.NotificationName.updateMarked,
            ackKind: "updateMarked",
            userInfo: payload,
            timeoutMs: 180
        )
        if !ok {
            imeBridgeLogger.warning("IME updateMarked did not ACK cleanly; closing live cursor draft")
            await teardownAndDeselect(clearMarked: false, nextState: .unavailable)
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
            // Give the target app's NSTextInputClient enough frames (~60ms) to finish applying
            // insertText before deselecting the palette and triggering deactivateServer.
            try? await Task.sleep(for: .milliseconds(60))
        }
        await teardownAndDeselect(clearMarked: false, nextState: .closed)
        return ok
    }

    func cancel() async {
        activationTask?.cancel()
        activationTask = nil
        await teardownAndDeselect(clearMarked: state == .active, nextState: .closed)
    }

    /// Synchronously deselects the palette (used on user keyDown/click intervention so
    /// deactivateServer commits existing marked text before the user's input lands).
    func closeImmediately() {
        activationTask?.cancel()
        activationTask = nil
        finishPendingContinuations()
        removeObservers()
        if state != .closed {
            state = .closed
        }
        deselectIfOwner()
    }

    func close() async {
        closeImmediately()
    }

    // MARK: - Internal Handshake & Deselect

    private func performSelectAndHandshake() async -> Bool {
        guard state == .activating else { return state == .active }
        guard !InputSourceSwitcher.isSecureInputActive() else {
            await teardownAndDeselect(clearMarked: false, nextState: .unavailable)
            return false
        }

        await ensureIMEProcessRunning()
        guard !Task.isCancelled, state == .activating else {
            await teardownAndDeselect(clearMarked: false, nextState: .unavailable)
            return false
        }

        sawClientReady = false
        Self.currentOwnerSessionID = sessionID
        didSelectPalette = true

        guard InputSourceSwitcher.selectPaletteInputSource(),
              !Task.isCancelled,
              state == .activating else {
            imeBridgeLogger.notice("Failed to select VoiceMoreIME palette; skipping live cursor draft")
            await teardownAndDeselect(clearMarked: false, nextState: .unavailable)
            return false
        }

        let hasClient: Bool
        if sawClientReady {
            hasClient = true
        } else {
            hasClient = await waitForClientReady(timeoutMs: 360)
        }
        guard hasClient, !Task.isCancelled, state == .activating else {
            imeBridgeLogger.notice("VoiceMoreIME palette client did not become ready within timeout; skipping live cursor draft")
            await teardownAndDeselect(clearMarked: false, nextState: .unavailable)
            return false
        }

        state = .active
        imeBridgeLogger.notice("VoiceMoreIME palette active and attached to IMK client")
        return true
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

    private func waitForClientReady(timeoutMs: Int) async -> Bool {
        if sawClientReady {
            return true
        }

        readyToken &+= 1
        let token = readyToken
        readyRetryTask?.cancel()
        readyTimeoutTask?.cancel()

        return await withCheckedContinuation { continuation in
            self.readyContinuation = continuation

            let pingInfo: [AnyHashable: Any] = [
                IMEBridge.Key.sessionID: self.sessionID,
                IMEBridge.Key.hostPID: NSNumber(value: ProcessInfo.processInfo.processIdentifier)
            ]
            self.post(IMEBridge.NotificationName.ping, userInfo: pingInfo)

            self.readyRetryTask = Task { @MainActor [weak self] in
                for delayMs in [75, 110] {
                    try? await Task.sleep(for: .milliseconds(delayMs))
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

    private func finishPendingContinuations() {
        readyToken &+= 1
        readyRetryTask?.cancel()
        readyRetryTask = nil
        readyTimeoutTask?.cancel()
        readyTimeoutTask = nil
        if let pending = readyContinuation {
            readyContinuation = nil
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
    }

    private func deselectIfOwner() {
        guard didSelectPalette else { return }
        didSelectPalette = false
        let stillOwnsIME = (Self.currentOwnerSessionID == nil || Self.currentOwnerSessionID == sessionID)
        if stillOwnsIME {
            Self.currentOwnerSessionID = nil
            InputSourceSwitcher.deselectPaletteInputSource()
        }
    }

    private func teardownAndDeselect(clearMarked: Bool, nextState: State) async {
        let wasActive = (state == .active)
        if state != .closed {
            state = nextState
        }

        finishPendingContinuations()

        if clearMarked && wasActive {
            post(
                IMEBridge.NotificationName.cancel,
                userInfo: [IMEBridge.Key.sessionID: sessionID]
            )
            // Use an uncancelled task so brief settle still executes when invoked from a cancelled Task.
            await Task { try? await Task.sleep(for: .milliseconds(30)) }.value
        }

        removeObservers()
        deselectIfOwner()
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
                        self.readyRetryTask?.cancel()
                        self.readyRetryTask = nil
                        self.readyTimeoutTask?.cancel()
                        self.readyTimeoutTask = nil
                        pending.resume(returning: true)
                    }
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
                self.closeImmediately()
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
