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
        case waitingForClient
        case active
        case closing
        case unavailable
        case closed
    }

    enum UnavailableReason: Equatable, Sendable {
        case paletteNotInstalled
        case paletteDisabled
        case secureInput(owner: SecureInputOwner?)
        case selectFailed
        case clientTimeout(targetPredatesPalette: Bool)
        case updateFailed
    }

    let sessionID: String = UUID().uuidString
    private static var currentOwnerSessionID: String?
    private let targetPID: pid_t
    private let targetBundleID: String
    private var pendingPreexistingMarkedRange: NSRange?
    private(set) var state: State = .idle
    private(set) var unavailableReason: UnavailableReason?
    private(set) var isCommittingFinal = false
    private var didSelectPalette = false
    private var sawClientReady = false
    private var sequence: Int = 0
    private var activationTask: Task<Bool, Never>?
    private var closingTask: Task<Void, Never>?
    private var finalCommitWaiters: [CheckedContinuation<Void, Never>] = []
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

    init(
        targetPID: pid_t = 0,
        targetBundleID: String = "",
        preexistingMarkedRange: NSRange? = nil,
        onUserInterrupted: @escaping () -> Void
    ) {
        self.targetPID = targetPID
        self.targetBundleID = targetBundleID
        self.pendingPreexistingMarkedRange = preexistingMarkedRange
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
        let installStatus = InputSourceSwitcher.status()
        switch installStatus {
        case .notInstalled:
            unavailableReason = .paletteNotInstalled
            imeBridgeLogger.notice("VoiceMoreIME palette not installed; skipping live cursor draft")
            state = .unavailable
            return
        case .installedDisabled:
            unavailableReason = .paletteDisabled
            imeBridgeLogger.notice("VoiceMoreIME palette installed but disabled in TIS; skipping live cursor draft")
            state = .unavailable
            return
        case .enabled:
            break
        }

        if InputSourceSwitcher.isSecureInputActive() {
            let owner = InputSourceSwitcher.secureInputOwner()
            unavailableReason = .secureInput(owner: owner)
            imeBridgeLogger.notice(
                "Secure Event Input active (owner=\(owner?.appName ?? "unknown", privacy: .public) pid=\(owner?.pid ?? 0) bundle=\(owner?.bundleID ?? "", privacy: .public)); skipping live cursor draft"
            )
            state = .unavailable
            return
        }

        state = .activating
        unavailableReason = nil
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

    /// Waits for in-flight palette activation, or performs a non-blocking readiness check when
    /// waiting asynchronously for a slow client to attach during recording.
    func ensureActive() async -> Bool {
        switch state {
        case .active:
            return true
        case .closing, .unavailable, .closed, .idle:
            return false
        case .waitingForClient:
            if sawClientReady && isTargetFrontmostForAttach() {
                state = .active
                unavailableReason = nil
                return true
            }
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
        var payload: [AnyHashable: Any] = [
            IMEBridge.Key.sessionID: sessionID,
            IMEBridge.Key.seq: sequence,
            IMEBridge.Key.text: text,
            IMEBridge.Key.targetBundleID: targetBundleID,
            IMEBridge.Key.hostPID: NSNumber(value: ProcessInfo.processInfo.processIdentifier)
        ]
        if let preRange = pendingPreexistingMarkedRange {
            payload[IMEBridge.Key.preexistingMarkedLocation] = preRange.location
            payload[IMEBridge.Key.preexistingMarkedLength] = preRange.length
        }
        let ok = await sendAndWaitAck(
            name: IMEBridge.NotificationName.updateMarked,
            ackKind: "updateMarked",
            userInfo: payload,
            timeoutMs: 220
        )
        if ok {
            pendingPreexistingMarkedRange = nil
        } else {
            // If commitCurrentMarkedAndClose() or cancel() already took ownership while this
            // updateMarked was in flight, do not tear down the active closing handshake.
            guard state == .active else { return false }
            unavailableReason = .updateFailed
            imeBridgeLogger.warning("IME updateMarked did not ACK cleanly; closing live cursor draft")
            await teardownAndDeselect(clearMarked: false, nextState: .unavailable)
        }
        return ok
    }

    func commitText(_ text: String) async -> Bool {
        if state == .waitingForClient {
            await teardownAndDeselect(clearMarked: false, nextState: .closed)
            return false
        }
        guard state == .active else { return false }

        isCommittingFinal = true
        defer {
            isCommittingFinal = false
            let waiters = finalCommitWaiters
            finalCommitWaiters.removeAll()
            for waiter in waiters {
                waiter.resume()
            }
        }

        var commitPayload: [AnyHashable: Any] = [
            IMEBridge.Key.sessionID: sessionID,
            IMEBridge.Key.text: text,
            IMEBridge.Key.targetBundleID: targetBundleID
        ]
        if let preRange = pendingPreexistingMarkedRange {
            commitPayload[IMEBridge.Key.preexistingMarkedLocation] = preRange.location
            commitPayload[IMEBridge.Key.preexistingMarkedLength] = preRange.length
        }
        let ok = await sendAndWaitAck(
            name: IMEBridge.NotificationName.commit,
            ackKind: "commit",
            userInfo: commitPayload,
            timeoutMs: 260
        )
        pendingPreexistingMarkedRange = nil
        if ok {
            // Give the target app's NSTextInputClient ~45ms to apply insertText and sync state
            // before deselecting the palette, plus ~15ms after deselect so TSM's no-op
            // deactivateServer finishes before any buffered user key replays.
            await Task { try? await Task.sleep(for: .milliseconds(45)) }.value
            await teardownAndDeselect(clearMarked: false, nextState: .closed)
            await Task { try? await Task.sleep(for: .milliseconds(15)) }.value
        } else {
            await teardownAndDeselect(clearMarked: false, nextState: .closed)
        }
        return ok
    }

    /// Awaits an in-flight final polished commit (`commitText`) if one is currently completing.
    func waitForInFlightCommitIfNeeded() async {
        guard isCommittingFinal else { return }
        await withCheckedContinuation { continuation in
            finalCommitWaiters.append(continuation)
        }
    }

    /// Explicitly commits whatever marked text `VoiceMoreIME` currently owns BEFORE deselecting
    /// the palette, so `deactivateServer` stays a pure no-op and client composing state settles
    /// cleanly before any buffered user key is replayed.
    func commitCurrentMarkedAndClose(
        preDeselectSettleMs: Int = 15,
        postDeselectSettleMs: Int = 15
    ) async {
        if isCommittingFinal {
            await waitForInFlightCommitIfNeeded()
            return
        }
        if let existing = closingTask {
            await existing.value
            return
        }
        guard state == .active else {
            closeImmediately()
            return
        }

        state = .closing
        activationTask?.cancel()
        activationTask = nil
        finishPendingContinuations()

        let task = Task { @MainActor [weak self] in
            guard let self else { return }
            let ok = await self.sendAndWaitAck(
                name: IMEBridge.NotificationName.commitCurrent,
                ackKind: "commitCurrent",
                userInfo: [
                    IMEBridge.Key.sessionID: self.sessionID,
                    IMEBridge.Key.targetBundleID: self.targetBundleID
                ],
                timeoutMs: 120
            )
            if ok && preDeselectSettleMs > 0 {
                await Task { try? await Task.sleep(for: .milliseconds(preDeselectSettleMs)) }.value
            }
            self.finishPendingContinuations()
            self.removeObservers()
            self.state = .closed
            self.deselectIfOwner()
            if postDeselectSettleMs > 0 {
                await Task { try? await Task.sleep(for: .milliseconds(postDeselectSettleMs)) }.value
            }
            self.closingTask = nil
        }
        closingTask = task
        await task.value
    }

    /// Synchronously posts a final `commitCurrent` or `cancel` command during app termination
    /// (`applicationWillTerminate`) before the palette is deselected so `VoiceMoreIME` never
    /// leaves orphaned underlined marked text in the target app.
    /// Returns `true` if a command was posted and the caller should briefly spin the RunLoop
    /// before calling `deselectPaletteInputSource()`.
    @discardableResult
    func postSynchronousTerminationCommand(commitCurrent: Bool) -> Bool {
        guard state == .active || state == .closing else { return false }
        activationTask?.cancel()
        activationTask = nil
        finishPendingContinuations()
        removeObservers()
        state = .closed
        let name = commitCurrent
            ? IMEBridge.NotificationName.commitCurrent
            : IMEBridge.NotificationName.cancel
        post(
            name,
            userInfo: [
                IMEBridge.Key.sessionID: sessionID,
                IMEBridge.Key.targetBundleID: targetBundleID
            ]
        )
        return true
    }

    func cancel() async {
        activationTask?.cancel()
        activationTask = nil
        if let existing = closingTask {
            await existing.value
            return
        }
        await teardownAndDeselect(clearMarked: state == .active, nextState: .closed)
    }

    /// Synchronously deselects the palette without committing (used when no marked draft is live
    /// or when `VoiceMoreIME` itself already handled teardown).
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
        if isCommittingFinal {
            await waitForInFlightCommitIfNeeded()
            return
        }
        if let existing = closingTask {
            await existing.value
            return
        }
        closeImmediately()
    }

    // MARK: - Internal Handshake & Deselect

    private func performSelectAndHandshake() async -> Bool {
        guard state == .activating else { return state == .active }
        if InputSourceSwitcher.isSecureInputActive() {
            let owner = InputSourceSwitcher.secureInputOwner()
            unavailableReason = .secureInput(owner: owner)
            imeBridgeLogger.notice(
                "Secure Event Input became active before palette select (owner=\(owner?.appName ?? "unknown", privacy: .public) pid=\(owner?.pid ?? 0))"
            )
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
            unavailableReason = .selectFailed
            imeBridgeLogger.notice("Failed to select VoiceMoreIME palette; skipping live cursor draft")
            await teardownAndDeselect(clearMarked: false, nextState: .unavailable)
            return false
        }

        let hasClient: Bool
        if sawClientReady {
            hasClient = true
        } else {
            hasClient = await waitForClientReady(timeoutMs: 500)
        }

        guard !Task.isCancelled, state == .activating else {
            if state != .active {
                await teardownAndDeselect(clearMarked: false, nextState: .unavailable)
            }
            return state == .active
        }

        if hasClient {
            state = .active
            unavailableReason = nil
            imeBridgeLogger.notice("VoiceMoreIME palette active and attached to IMK client")
            return true
        }

        // Keep the non-activating palette selected and observers listening so slow cold-start
        // IMK clients (e.g. Electron / Java) can still attach asynchronously during recording,
        // while the Voice Bar immediately shows the fallback preview with zero delay.
        let predatesPalette = InputSourceSwitcher.doesProcessPredatePaletteRegistration(pid: targetPID)
        unavailableReason = .clientTimeout(targetPredatesPalette: predatesPalette)
        state = .waitingForClient
        if predatesPalette {
            imeBridgeLogger.notice(
                "VoiceMoreIME palette client not ready within 500ms; \(self.targetBundleID, privacy: .public) (pid=\(self.targetPID)) predates palette registration and likely needs reopen"
            )
        } else {
            imeBridgeLogger.notice(
                "VoiceMoreIME palette client not ready within 500ms for \(self.targetBundleID, privacy: .public) (pid=\(self.targetPID)); keeping async listener active"
            )
        }
        return false
    }

    private func isTargetFrontmostForAttach() -> Bool {
        guard targetPID > 0 else { return true }
        return NSWorkspace.shared.frontmostApplication?.processIdentifier == targetPID
    }

    private func handleClientReadySignal(hasClient: Bool, clientBundleID: String?) {
        let matchesTarget = IMEBridge.matchesClientBundle(
            expectedTargetBundleID: targetBundleID,
            clientBundleID: clientBundleID
        )
        let effectiveReady = hasClient && matchesTarget
        sawClientReady = effectiveReady
        guard effectiveReady else { return }

        if let pending = readyContinuation {
            readyContinuation = nil
            readyRetryTask?.cancel()
            readyRetryTask = nil
            readyTimeoutTask?.cancel()
            readyTimeoutTask = nil
            pending.resume(returning: true)
            return
        }

        if state == .waitingForClient, isTargetFrontmostForAttach() {
            state = .active
            unavailableReason = nil
            imeBridgeLogger.notice(
                "VoiceMoreIME palette attached asynchronously while recording for \(self.targetBundleID, privacy: .public)"
            )
        }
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
                for delayMs in [75, 110, 160] {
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
        ackTimeoutTask = nil
        if let stale = ackContinuation {
            ackContinuation = nil
            expectedAckKind = nil
            stale.resume(returning: false)
        }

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
            // Wait for VoiceMoreIME's "cancel" ACK (up to 120ms) + brief settle inside an
            // uncancelled Task so setMarkedText("") completes before TISDeselectInputSource
            // triggers pure-teardown deactivateServer.
            let acked = await Task { @MainActor [weak self] in
                guard let self else { return false }
                return await self.sendAndWaitAck(
                    name: IMEBridge.NotificationName.cancel,
                    ackKind: "cancel",
                    userInfo: [
                        IMEBridge.Key.sessionID: self.sessionID,
                        IMEBridge.Key.targetBundleID: self.targetBundleID
                    ],
                    timeoutMs: 120
                )
            }.value
            if acked {
                await Task { try? await Task.sleep(for: .milliseconds(15)) }.value
            }
        }

        finishPendingContinuations()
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
            let clientBundleID = note.userInfo?[IMEBridge.Key.clientBundleID] as? String
            Task { @MainActor [weak self] in
                self?.handleClientReadySignal(hasClient: hasClient, clientBundleID: clientBundleID)
            }
        }

        let pongObs = center.addObserver(
            forName: IMEBridge.NotificationName.pong,
            object: nil,
            queue: .main
        ) { [weak self] note in
            let sid = note.userInfo?[IMEBridge.Key.sessionID] as? String
            let hasClient = (note.userInfo?[IMEBridge.Key.hasClient] as? NSNumber)?.boolValue ?? false
            let clientBundleID = note.userInfo?[IMEBridge.Key.clientBundleID] as? String
            Task { @MainActor [weak self] in
                guard let self, sid == self.sessionID else { return }
                if hasClient {
                    self.handleClientReadySignal(hasClient: true, clientBundleID: clientBundleID)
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
                guard let self,
                      sid == self.sessionID,
                      !self.isCommittingFinal,
                      self.state != .closing,
                      self.state != .closed else {
                    return
                }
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
