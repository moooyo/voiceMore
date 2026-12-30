import ApplicationServices
import Foundation
import os

enum HotkeyAction: Equatable, Sendable {
    case startRecording
    case lockRecording
    case stopAndCommit
    case cancelRecording
}

enum HotkeyEvent: Equatable, Sendable {
    case startRecording(mode: HotkeyMode, locked: Bool)
    case switchMode(mode: HotkeyMode, locked: Bool)
    case lockRecording(mode: HotkeyMode)
    case stopAndCommit
    case cancelRecording
    case escapePressed
}

/// Legacy single-key state machine kept for unit-tested push-to-talk invariants.
struct HotkeyStateMachine: Sendable {
    enum Phase: Equatable, Sendable {
        case idle
        case holding(startedAt: TimeInterval, sawOtherKey: Bool)
        case locked
    }

    private(set) var phase: Phase = .idle
    private var lastQuickTapReleaseAt: TimeInterval?

    let doubleTapWindow: TimeInterval
    let quickTapMaxDuration: TimeInterval

    init(doubleTapWindow: TimeInterval = 0.35, quickTapMaxDuration: TimeInterval = 0.28) {
        self.doubleTapWindow = doubleTapWindow
        self.quickTapMaxDuration = quickTapMaxDuration
    }

    mutating func handleTriggerDown(at now: TimeInterval) -> HotkeyAction? {
        switch phase {
        case .idle:
            if let prevRelease = lastQuickTapReleaseAt,
               (now - prevRelease) <= doubleTapWindow {
                lastQuickTapReleaseAt = nil
                phase = .locked
                return .lockRecording
            }
            phase = .holding(startedAt: now, sawOtherKey: false)
            return .startRecording

        case .holding:
            return nil

        case .locked:
            phase = .idle
            lastQuickTapReleaseAt = nil
            return .stopAndCommit
        }
    }

    mutating func handleTriggerUp(at now: TimeInterval) -> HotkeyAction? {
        guard case .holding(let startedAt, let sawOtherKey) = phase else {
            return nil
        }
        phase = .idle

        if sawOtherKey {
            lastQuickTapReleaseAt = nil
            return .cancelRecording
        }

        let duration = now - startedAt
        if duration < quickTapMaxDuration {
            lastQuickTapReleaseAt = now
            return .cancelRecording
        }

        lastQuickTapReleaseAt = nil
        return .stopAndCommit
    }

    mutating func handleOtherKeyDown(keyCode: Int64) -> HotkeyAction? {
        if keyCode == 53 {
            switch phase {
            case .holding, .locked:
                phase = .idle
                lastQuickTapReleaseAt = nil
                return .cancelRecording
            case .idle:
                return nil
            }
        }

        if case .holding(let startedAt, let sawOtherKey) = phase, !sawOtherKey {
            phase = .holding(startedAt: startedAt, sawOtherKey: true)
            return .cancelRecording
        }
        return nil
    }

    mutating func reset() {
        phase = .idle
        lastQuickTapReleaseAt = nil
    }
}

/// Multi-mode global shortcut state machine supporting:
/// - Arbitrary shortcut bindings for Dictation and Translation (multiple per mode for external keyboards)
/// - Hold-to-Talk + Double-Tap Lock OR Single-Tap Toggle activation modes
/// - Seamless mid-hold chord upgrade (e.g. pressing Left Fn then Left Shift 40ms later upgrades to Translation)
/// - Trailing modifier-release suppression on multi-modifier chords
struct MultiModeHotkeyStateMachine: Sendable {
    enum Phase: Equatable, Sendable {
        case idle
        case holding(mode: HotkeyMode, binding: ShortcutBinding, startedAt: TimeInterval, sawOtherKey: Bool)
        case locked(mode: HotkeyMode)
    }

    var activationMode: HotkeyActivationMode
    var dictationShortcuts: [ShortcutBinding]
    var translationShortcuts: [ShortcutBinding]

    let doubleTapWindow: TimeInterval
    let quickTapMaxDuration: TimeInterval
    let chordUpgradeWindow: TimeInterval

    private(set) var phase: Phase = .idle
    private var lastQuickTap: (mode: HotkeyMode, binding: ShortcutBinding, releasedAt: TimeInterval)?
    private var toggleUpgradeCandidate: (mode: HotkeyMode, binding: ShortcutBinding, startedAt: TimeInterval)?
    private var awaitingModifiersClear = false

    init(
        activationMode: HotkeyActivationMode = .holdAndDoubleTapLock,
        dictationShortcuts: [ShortcutBinding] = [.leftFn],
        translationShortcuts: [ShortcutBinding] = [.fnLeftShift],
        doubleTapWindow: TimeInterval = 0.35,
        quickTapMaxDuration: TimeInterval = 0.28,
        chordUpgradeWindow: TimeInterval = 0.45
    ) {
        self.activationMode = activationMode
        self.dictationShortcuts = dictationShortcuts
        self.translationShortcuts = translationShortcuts
        self.doubleTapWindow = doubleTapWindow
        self.quickTapMaxDuration = quickTapMaxDuration
        self.chordUpgradeWindow = chordUpgradeWindow
    }

    mutating func reset() {
        phase = .idle
        lastQuickTap = nil
        toggleUpgradeCandidate = nil
        awaitingModifiersClear = false
    }

    /// Synchronizes state machine back to idle when recording ends externally (e.g. clicking Stop on Voice Bar).
    mutating func forceIdle() {
        phase = .idle
        lastQuickTap = nil
        toggleUpgradeCandidate = nil
        awaitingModifiersClear = false
    }

    /// Synchronizes state machine into locked recording when started from UI (e.g. Selection Edit "Speak Follow-up")
    /// so Esc cancels and pressing the hotkey stops & commits cleanly.
    mutating func forceLocked(mode: HotkeyMode) {
        phase = .locked(mode: mode)
        lastQuickTap = nil
        toggleUpgradeCandidate = nil
        awaitingModifiersClear = false
    }

    mutating func handleFlagsChanged(
        keyCode: Int64,
        flags: CGEventFlags,
        at now: TimeInterval
    ) -> HotkeyEvent? {
        let normalized = flags.intersection(ShortcutBinding.relevantModifierMask)

        if awaitingModifiersClear {
            if normalized.isEmpty {
                awaitingModifiersClear = false
            }
            return nil
        }

        switch phase {
        case .idle:
            guard let (mode, binding) = matchModifierShortcut(keyCode: keyCode, flags: normalized) else {
                return nil
            }
            if activationMode == .singleTapToggle {
                phase = .locked(mode: mode)
                lastQuickTap = nil
                if binding.isSingleModifier {
                    // Keep upgrade window open while the initial single modifier stays held so
                    // Fn -> Fn+Left Shift (Translation), Fn+T, and Fn+Delete/Arrow all work in toggle mode.
                    toggleUpgradeCandidate = (mode, binding, now)
                    awaitingModifiersClear = false
                } else {
                    toggleUpgradeCandidate = nil
                    awaitingModifiersClear = true
                }
                return .startRecording(mode: mode, locked: true)
            }

            if binding.isSingleModifier,
               let prev = lastQuickTap,
               prev.mode == mode,
               prev.binding.isEquivalent(to: binding),
               (now - prev.releasedAt) <= doubleTapWindow {
                lastQuickTap = nil
                phase = .locked(mode: mode)
                awaitingModifiersClear = true
                return .lockRecording(mode: mode)
            }

            phase = .holding(mode: mode, binding: binding, startedAt: now, sawOtherKey: false)
            return .startRecording(mode: mode, locked: false)

        case .holding(let mode, let binding, let startedAt, let sawOtherKey):
            // Allow seamless chord upgrade (e.g. Fn pressed first, Left Shift pressed 40ms later -> Translation).
            if binding.isSingleModifier,
               !sawOtherKey,
               (now - startedAt) <= chordUpgradeWindow,
               let (upgradedMode, upgradedBinding) = matchMultiModifierShortcut(keyCode: keyCode, flags: normalized) {
                phase = .holding(mode: upgradedMode, binding: upgradedBinding, startedAt: startedAt, sawOtherKey: false)
                return .switchMode(mode: upgradedMode, locked: false)
            }

            // Still holding all required modifiers of the active binding.
            if binding.isHeld(in: normalized) {
                return nil
            }

            // Active binding released.
            if sawOtherKey {
                phase = .idle
                lastQuickTap = nil
                awaitingModifiersClear = !normalized.isEmpty
                return .cancelRecording
            }

            let duration = now - startedAt
            if binding.isSingleModifier {
                phase = .idle
                if duration < quickTapMaxDuration {
                    lastQuickTap = (mode, binding, now)
                    return .cancelRecording
                }
                lastQuickTap = nil
                return .stopAndCommit
            } else {
                // Multi-modifier chord (e.g. Fn + Left Shift):
                // Quick tap locks hands-free so user doesn't need to hold two keys; long hold releases to commit.
                if duration < quickTapMaxDuration {
                    phase = .locked(mode: mode)
                    lastQuickTap = nil
                    awaitingModifiersClear = !normalized.isEmpty
                    return .lockRecording(mode: mode)
                }
                phase = .idle
                lastQuickTap = nil
                awaitingModifiersClear = !normalized.isEmpty
                return .stopAndCommit
            }

        case .locked(let activeMode):
            if let candidate = toggleUpgradeCandidate {
                if candidate.binding.isHeld(in: normalized) {
                    if (now - candidate.startedAt) <= chordUpgradeWindow,
                       let (upgradedMode, _) = matchMultiModifierShortcut(keyCode: keyCode, flags: normalized) {
                        toggleUpgradeCandidate = nil
                        phase = .locked(mode: upgradedMode)
                        awaitingModifiersClear = true
                        return .switchMode(mode: upgradedMode, locked: true)
                    }
                    return nil
                } else {
                    // Initial single-tap modifier released cleanly; stay locked until next press.
                    toggleUpgradeCandidate = nil
                    return nil
                }
            }

            guard let (matchedMode, _) = matchModifierShortcut(keyCode: keyCode, flags: normalized) else {
                return nil
            }
            // Any dictation shortcut or the active mode's shortcut commits the locked session.
            if matchedMode == .dictation || matchedMode == activeMode {
                phase = .idle
                lastQuickTap = nil
                toggleUpgradeCandidate = nil
                awaitingModifiersClear = true
                return .stopAndCommit
            }
            return nil
        }
    }

    mutating func handleKeyDown(
        keyCode: Int64,
        flags: CGEventFlags,
        at now: TimeInterval
    ) -> HotkeyEvent? {
        let normalized = flags.intersection(ShortcutBinding.relevantModifierMask)

        if keyCode == 53 {
            switch phase {
            case .holding, .locked:
                phase = .idle
                lastQuickTap = nil
                toggleUpgradeCandidate = nil
                awaitingModifiersClear = !normalized.isEmpty
                return .cancelRecording
            case .idle:
                return .escapePressed
            }
        }

        // Check non-modifier shortcuts (e.g. ⌥ + T, Fn + Space)
        if let (matchedMode, _) = matchKeyDownShortcut(keyCode: keyCode, flags: normalized) {
            switch phase {
            case .idle:
                phase = .locked(mode: matchedMode)
                lastQuickTap = nil
                toggleUpgradeCandidate = nil
                awaitingModifiersClear = !normalized.isEmpty
                return .startRecording(mode: matchedMode, locked: true)

            case .holding(_, let binding, let startedAt, let sawOtherKey):
                if binding.isSingleModifier && !sawOtherKey && (now - startedAt) <= chordUpgradeWindow {
                    phase = .locked(mode: matchedMode)
                    lastQuickTap = nil
                    toggleUpgradeCandidate = nil
                    awaitingModifiersClear = !normalized.isEmpty
                    return .switchMode(mode: matchedMode, locked: true)
                }
                return nil

            case .locked(let activeMode):
                if let candidate = toggleUpgradeCandidate,
                   candidate.binding.isHeld(in: normalized),
                   (now - candidate.startedAt) <= chordUpgradeWindow {
                    toggleUpgradeCandidate = nil
                    phase = .locked(mode: matchedMode)
                    lastQuickTap = nil
                    awaitingModifiersClear = !normalized.isEmpty
                    return .switchMode(mode: matchedMode, locked: true)
                }
                if matchedMode == .dictation || matchedMode == activeMode {
                    phase = .idle
                    lastQuickTap = nil
                    toggleUpgradeCandidate = nil
                    awaitingModifiersClear = !normalized.isEmpty
                    return .stopAndCommit
                }
                return nil
            }
        }

        // Unrelated key pressed while holding a modifier (e.g. Fn + Delete / Fn + Arrow) -> combo guard cancels.
        if case .holding(let mode, let binding, let startedAt, let sawOtherKey) = phase, !sawOtherKey {
            phase = .holding(mode: mode, binding: binding, startedAt: startedAt, sawOtherKey: true)
            return .cancelRecording
        }
        if case .locked = phase,
           let candidate = toggleUpgradeCandidate,
           candidate.binding.isHeld(in: normalized) {
            toggleUpgradeCandidate = nil
            phase = .idle
            lastQuickTap = nil
            awaitingModifiersClear = !normalized.isEmpty
            return .cancelRecording
        }
        return nil
    }

    // MARK: - Binding Matching

    private func matchModifierShortcut(keyCode: Int64, flags: CGEventFlags) -> (HotkeyMode, ShortcutBinding)? {
        // Match multi-modifier chords first (more specific than single modifiers like Left Fn).
        if let multi = matchMultiModifierShortcut(keyCode: keyCode, flags: flags) {
            return multi
        }
        for binding in translationShortcuts where binding.isSingleModifier && binding.matchesFlagsChanged(keyCode: keyCode, flags: flags) {
            return (.translation, binding)
        }
        for binding in dictationShortcuts where binding.isSingleModifier && binding.matchesFlagsChanged(keyCode: keyCode, flags: flags) {
            return (.dictation, binding)
        }
        return nil
    }

    private func matchMultiModifierShortcut(keyCode: Int64, flags: CGEventFlags) -> (HotkeyMode, ShortcutBinding)? {
        for binding in translationShortcuts where binding.isModifierOnly && !binding.isSingleModifier && binding.matchesFlagsChanged(keyCode: keyCode, flags: flags) {
            return (.translation, binding)
        }
        for binding in dictationShortcuts where binding.isModifierOnly && !binding.isSingleModifier && binding.matchesFlagsChanged(keyCode: keyCode, flags: flags) {
            return (.dictation, binding)
        }
        return nil
    }

    private func matchKeyDownShortcut(keyCode: Int64, flags: CGEventFlags) -> (HotkeyMode, ShortcutBinding)? {
        for binding in translationShortcuts where binding.matchesKeyDown(keyCode: keyCode, flags: flags) {
            return (.translation, binding)
        }
        for binding in dictationShortcuts where binding.matchesKeyDown(keyCode: keyCode, flags: flags) {
            return (.dictation, binding)
        }
        return nil
    }
}

/// Pure policy and FIFO buffering state machine for user key events arriving while VoiceMoreIME
/// has active underlined marked text on screen. Enforces `IME commit happens-before keyDown` for
/// non-keyboard Palette input methods so target apps (e.g. Flutter, AppKit, Chromium) never receive
/// Enter or editing keys while `composing == true`.
struct MarkedDraftKeyGate<Event: Sendable>: Sendable {
    enum KeyDownDecision: Equatable {
        case passThrough
        case notifyWithoutBuffering
        case bufferAndTriggerCommit
        case bufferWhileDraining
    }

    static var maxBufferedEvents: Int { 16 }

    private static func isCmdEditingKey(_ keyCode: Int64) -> Bool {
        switch keyCode {
        case 36, 76,             // Return, Keypad Enter (chat Send)
             0, 6, 7, 8, 9,      // A (Select All), Z (Undo/Redo), X (Cut), C (Copy), V (Paste)
             51, 117,            // Backspace, Forward Delete
             123, 124, 125, 126: // Left, Right, Down, Up arrows
            true
        default:
            false
        }
    }

    private static func isCtrlEditingKey(_ keyCode: Int64) -> Bool {
        switch keyCode {
        case 0, 14, 11, 3, 45, 35, // A, E, B, F, N, P (Cocoa Emacs cursor navigation)
             4, 2, 40, 13,         // H, D, K, W (Cocoa Emacs delete)
             16, 17, 31:           // Y, T, O (yank, transpose, open line)
            true
        default:
            false
        }
    }

    /// Returns true if a keyDown should be briefly buffered (~35ms) while marked text commits.
    /// System/app/window shortcuts (Cmd+Tab/Q/H/M/W/Space/`, Ctrl+Arrows/Space/Tab, Ctrl+Cmd+*,
    /// Ctrl+Option+*) pass through immediately, while normal typing, Return, editing Cmd shortcuts
    /// (Cmd+Return/A/Z/X/C/V/Delete/Arrows), and Cocoa Emacs Ctrl editing shortcuts are ordered
    /// cleanly after the IME commit.
    static func shouldBufferKeyDown(keyCode: Int64, flags: CGEventFlags) -> Bool {
        let hasCmd = flags.contains(.maskCommand)
        let hasCtrl = flags.contains(.maskControl)
        if hasCmd && hasCtrl {
            return false
        }
        if hasCtrl {
            return !flags.contains(.maskAlternate) && isCtrlEditingKey(keyCode)
        }
        if hasCmd {
            return isCmdEditingKey(keyCode)
        }
        return true
    }

    private(set) var isArmed: Bool = false
    private(set) var isDraining: Bool = false
    private(set) var bufferedKeyCodes: Set<Int64> = []
    private(set) var bufferedEvents: [Event] = []

    mutating func setArmed(_ armed: Bool) {
        if armed && isDraining {
            return
        }
        isArmed = armed
    }

    func shouldDropAutorepeat(keyCode: Int64) -> Bool {
        isDraining && bufferedKeyCodes.contains(keyCode)
    }

    mutating func handleKeyDown(
        keyCode: Int64,
        flags: CGEventFlags,
        isActiveTap: Bool,
        isAutorepeat: Bool,
        consumeWithoutReplay: Bool = false,
        makeEvent: () -> Event?
    ) -> KeyDownDecision {
        guard isDraining || isArmed else {
            return .passThrough
        }

        if isDraining {
            guard isActiveTap,
                  !isAutorepeat,
                  bufferedEvents.count < Self.maxBufferedEvents,
                  Self.shouldBufferKeyDown(keyCode: keyCode, flags: flags),
                  let ev = makeEvent() else {
                return .passThrough
            }
            bufferedKeyCodes.insert(keyCode)
            bufferedEvents.append(ev)
            return .bufferWhileDraining
        }

        guard !isAutorepeat else {
            return .passThrough
        }
        if consumeWithoutReplay {
            isArmed = false
            guard isActiveTap else {
                return .notifyWithoutBuffering
            }
            isDraining = true
            return .bufferAndTriggerCommit
        }
        guard isActiveTap,
              Self.shouldBufferKeyDown(keyCode: keyCode, flags: flags),
              let ev = makeEvent() else {
            isArmed = false
            return .notifyWithoutBuffering
        }

        isArmed = false
        isDraining = true
        bufferedKeyCodes.insert(keyCode)
        bufferedEvents.append(ev)
        return .bufferAndTriggerCommit
    }

    /// Buffers keyUp events only for keyCodes whose keyDown was buffered in the active drain
    /// window, preserving strict `keyDown -> keyUp` ordering so target apps never see stuck keys.
    mutating func handleKeyUp(
        keyCode: Int64,
        isActiveTap: Bool,
        makeEvent: () -> Event?
    ) -> Bool {
        guard isDraining,
              isActiveTap,
              bufferedKeyCodes.contains(keyCode),
              bufferedEvents.count < Self.maxBufferedEvents,
              let ev = makeEvent() else {
            return false
        }
        bufferedEvents.append(ev)
        return true
    }

    mutating func drainBufferedEvents() -> [Event] {
        isDraining = false
        bufferedKeyCodes.removeAll()
        let drained = bufferedEvents
        bufferedEvents.removeAll()
        return drained
    }

    mutating func reset() {
        isArmed = false
        isDraining = false
        bufferedKeyCodes.removeAll()
        bufferedEvents.removeAll()
    }
}

final class HotkeyMonitor: @unchecked Sendable {
    private struct BufferedCGEvent: @unchecked Sendable {
        let event: CGEvent
    }

    private enum KeyDownProcessAction {
        case passThrough
        case consumeOnly
        case emitHotkey(HotkeyEvent, consume: Bool)
        case notifyUserKeyDown
        case triggerBufferedCommit(generation: UInt64, targetPID: pid_t)
    }

    private let lock = NSLock()
    private var stateMachine: MultiModeHotkeyStateMachine
    private var markedDraftGate = MarkedDraftKeyGate<BufferedCGEvent>()
    private var markedDraftTargetPID: pid_t = 0
    private var isSuspended: Bool = false
    private var observeUserKeyDown: Bool = false
    private var consumeIdleEscape: Bool = false
    private var isActiveTap: Bool = false
    private var drainGeneration: UInt64 = 0
    private var eventTap: CFMachPort?
    private var runLoopSource: CFRunLoopSource?
    private var tapRunLoop: CFRunLoop?
    private var tapThread: Thread?
    private var exitSemaphore: DispatchSemaphore?
    private let onEvent: @Sendable (HotkeyEvent) -> Void
    private let onUserKeyDown: (@Sendable () -> Void)?
    private let onMarkedDraftKeyBuffered: (@Sendable (_ generation: UInt64, _ targetPID: pid_t) -> Void)?
    private let isTargetFrontmost: (@Sendable (pid_t) -> Bool)?

    init(
        activationMode: HotkeyActivationMode,
        dictationShortcuts: [ShortcutBinding],
        translationShortcuts: [ShortcutBinding],
        onEvent: @escaping @Sendable (HotkeyEvent) -> Void,
        onUserKeyDown: (@Sendable () -> Void)? = nil,
        onMarkedDraftKeyBuffered: (@Sendable (_ generation: UInt64, _ targetPID: pid_t) -> Void)? = nil,
        isTargetFrontmost: (@Sendable (pid_t) -> Bool)? = nil
    ) {
        self.stateMachine = MultiModeHotkeyStateMachine(
            activationMode: activationMode,
            dictationShortcuts: dictationShortcuts,
            translationShortcuts: translationShortcuts
        )
        self.onEvent = onEvent
        self.onUserKeyDown = onUserKeyDown
        self.onMarkedDraftKeyBuffered = onMarkedDraftKeyBuffered
        self.isTargetFrontmost = isTargetFrontmost
    }

    deinit {
        stop()
    }

    func updateConfiguration(
        activationMode: HotkeyActivationMode,
        dictationShortcuts: [ShortcutBinding],
        translationShortcuts: [ShortcutBinding]
    ) {
        lock.withLock {
            stateMachine.activationMode = activationMode
            stateMachine.dictationShortcuts = dictationShortcuts
            stateMachine.translationShortcuts = translationShortcuts
            stateMachine.reset()
        }
    }

    func setSuspended(_ suspended: Bool) {
        let (drained, targetPID): ([BufferedCGEvent], pid_t) = lock.withLock {
            isSuspended = suspended
            if suspended {
                stateMachine.reset()
                let pid = markedDraftTargetPID
                let buffered = markedDraftGate.drainBufferedEvents()
                markedDraftGate.reset()
                markedDraftTargetPID = 0
                drainGeneration &+= 1
                return (buffered, pid)
            }
            return ([], 0)
        }
        if shouldReplayEvents(forTargetPID: targetPID) {
            Self.replayEvents(drained)
        }
    }

    /// Enables or disables forwarding idle user keyDown events (only needed during an active
    /// live draft / post-release rewrite guard window so everyday typing triggers zero wakeups).
    func setObserveUserKeyDown(_ enabled: Bool) {
        lock.withLock { observeUserKeyDown = enabled }
    }

    var isObservingUserKeyDown: Bool {
        lock.withLock { observeUserKeyDown }
    }

    /// Enables consuming idle Esc keyDown events while Voice More owns a cancellable post-release
    /// phase (transcribing, rewriting, or selection preview) so Esc cancels Voice More without
    /// leaking into the target app and closing its modals/popovers.
    func setConsumeIdleEscape(_ enabled: Bool) {
        lock.withLock { consumeIdleEscape = enabled }
    }

    var isConsumingIdleEscape: Bool {
        lock.withLock { consumeIdleEscape }
    }

    /// Arms or disarms the short FIFO key-buffering gate used while underlined marked text is
    /// live at the cursor (or a final atomic commit is settling).
    func setMarkedDraftKeyGateArmed(_ enabled: Bool, targetPID: pid_t = 0) {
        lock.withLock {
            markedDraftGate.setArmed(enabled)
            if enabled {
                if !markedDraftGate.isDraining {
                    markedDraftTargetPID = targetPID
                }
            } else if !markedDraftGate.isDraining {
                markedDraftTargetPID = 0
            }
        }
    }

    var isMarkedDraftKeyGateArmed: Bool {
        lock.withLock { markedDraftGate.isArmed }
    }

    /// Pure frontmost-target verification used by the 250ms drain watchdog and teardown paths
    /// so buffered keys are never replayed into a newly focused app after a focus switch.
    func shouldReplayEvents(forTargetPID targetPID: pid_t) -> Bool {
        guard targetPID > 0, let check = isTargetFrontmost else { return true }
        return check(targetPID)
    }

    /// Exits the marked-draft drain window and replays (or discards) any buffered user key events
    /// in strict FIFO order.
    func flushBufferedKeyEvents(replay: Bool, expectedGeneration: UInt64? = nil) {
        let events: [BufferedCGEvent] = lock.withLock {
            if let expectedGeneration, drainGeneration != expectedGeneration {
                return []
            }
            guard markedDraftGate.isDraining || !markedDraftGate.bufferedEvents.isEmpty else {
                return []
            }
            drainGeneration &+= 1
            markedDraftTargetPID = 0
            return markedDraftGate.drainBufferedEvents()
        }
        if replay {
            Self.replayEvents(events)
        }
    }

    func notifyRecordingEndedExternally() {
        lock.withLock { stateMachine.forceIdle() }
    }

    func notifyRecordingStartedExternally(mode: HotkeyMode) {
        lock.withLock { stateMachine.forceLocked(mode: mode) }
    }

    @discardableResult
    func start() -> Bool {
        stop()

        let readySem = DispatchSemaphore(value: 0)
        let exitSem = DispatchSemaphore(value: 0)
        let startedOK = OSAllocatedUnfairLock(initialState: false)

        // Run the active CGEventTap on a dedicated user-interactive thread + CFRunLoop so main-thread
        // UI, AX IPC, or audio engine work never stalls system-wide keyboard input or triggers tap timeouts.
        let thread = Thread { [weak self] in
            defer { exitSem.signal() }
            guard let self else {
                readySem.signal()
                return
            }

            let refcon = Unmanaged.passUnretained(self).toOpaque()
            let mask = (1 << CGEventType.flagsChanged.rawValue)
                | (1 << CGEventType.keyDown.rawValue)
                | (1 << CGEventType.keyUp.rawValue)
            let callback: CGEventTapCallBack = { _, type, event, userInfo in
                guard let userInfo else {
                    return Unmanaged.passUnretained(event)
                }
                let monitor = Unmanaged<HotkeyMonitor>.fromOpaque(userInfo).takeUnretainedValue()
                let shouldConsume = monitor.process(type: type, event: event)
                return shouldConsume ? nil : Unmanaged.passUnretained(event)
            }

            // Prefer an active event tap when Accessibility is trusted so Esc cancel, non-modifier
            // shortcut triggers (e.g. Option+T, F5), and the marked-draft FIFO gate can consume
            // events cleanly; fall back to .listenOnly if only Input Monitoring is granted.
            let tap: CFMachPort?
            var activeTapCreated = false
            if AXIsProcessTrusted() {
                if let activeTap = CGEvent.tapCreate(
                    tap: .cgSessionEventTap,
                    place: .headInsertEventTap,
                    options: .defaultTap,
                    eventsOfInterest: CGEventMask(mask),
                    callback: callback,
                    userInfo: refcon
                ) {
                    tap = activeTap
                    activeTapCreated = true
                } else {
                    tap = CGEvent.tapCreate(
                        tap: .cgSessionEventTap,
                        place: .headInsertEventTap,
                        options: .listenOnly,
                        eventsOfInterest: CGEventMask(mask),
                        callback: callback,
                        userInfo: refcon
                    )
                }
            } else {
                tap = CGEvent.tapCreate(
                    tap: .cgSessionEventTap,
                    place: .headInsertEventTap,
                    options: .listenOnly,
                    eventsOfInterest: CGEventMask(mask),
                    callback: callback,
                    userInfo: refcon
                )
            }
            guard let tap,
                  let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0),
                  let rl = CFRunLoopGetCurrent() else {
                readySem.signal()
                return
            }

            CFRunLoopAddSource(rl, source, .commonModes)
            CGEvent.tapEnable(tap: tap, enable: true)

            self.lock.withLock {
                self.eventTap = tap
                self.runLoopSource = source
                self.tapRunLoop = rl
                self.tapThread = Thread.current
                self.exitSemaphore = exitSem
                self.isActiveTap = activeTapCreated
            }

            startedOK.withLock { $0 = true }
            readySem.signal()

            CFRunLoopRun()

            CGEvent.tapEnable(tap: tap, enable: false)
            CFRunLoopRemoveSource(rl, source, .commonModes)
            CFMachPortInvalidate(tap)

            self.lock.withLock {
                if self.eventTap === tap {
                    self.eventTap = nil
                    self.runLoopSource = nil
                    self.tapRunLoop = nil
                    self.tapThread = nil
                    self.exitSemaphore = nil
                    self.isActiveTap = false
                }
            }
        }

        thread.name = "com.voicemore.hotkey-tap"
        thread.qualityOfService = .userInteractive
        thread.start()

        _ = readySem.wait(timeout: .now() + .seconds(2))
        return startedOK.withLock { $0 }
    }

    func stop() {
        let (tap, rl, thread, exitSem, drained, targetPID): (CFMachPort?, CFRunLoop?, Thread?, DispatchSemaphore?, [BufferedCGEvent], pid_t) = lock.withLock {
            let currentTap = eventTap
            let currentRL = tapRunLoop
            let currentThread = tapThread
            let currentExit = exitSemaphore
            let pid = markedDraftTargetPID
            eventTap = nil
            runLoopSource = nil
            tapRunLoop = nil
            tapThread = nil
            exitSemaphore = nil
            isActiveTap = false
            stateMachine.reset()
            let buffered = markedDraftGate.drainBufferedEvents()
            markedDraftGate.reset()
            markedDraftTargetPID = 0
            drainGeneration &+= 1
            return (currentTap, currentRL, currentThread, currentExit, buffered, pid)
        }

        if shouldReplayEvents(forTargetPID: targetPID) {
            Self.replayEvents(drained)
        }

        if let tap {
            CGEvent.tapEnable(tap: tap, enable: false)
        }
        if let rl {
            CFRunLoopStop(rl)
            CFRunLoopWakeUp(rl)
        }
        if let exitSem, Thread.current !== thread {
            _ = exitSem.wait(timeout: .now() + .seconds(1))
        }
    }

    var isRunning: Bool {
        lock.withLock { eventTap != nil }
    }

    private static func copySyntheticEvent(_ event: CGEvent) -> BufferedCGEvent? {
        guard let copied = event.copy() else { return nil }
        copied.setIntegerValueField(.eventSourceUserData, value: TextInjector.syntheticEventMarker)
        return BufferedCGEvent(event: copied)
    }

    private static func replayEvents(_ events: [BufferedCGEvent]) {
        guard !events.isEmpty else { return }
        for item in events {
            item.event.post(tap: .cgSessionEventTap)
        }
    }

    private func scheduleDrainWatchdog(generation: UInt64, targetPID: pid_t) {
        DispatchQueue.global(qos: .userInteractive).asyncAfter(deadline: .now() + .milliseconds(250)) { [weak self] in
            guard let self else { return }
            let shouldReplay = self.shouldReplayEvents(forTargetPID: targetPID)
            self.flushBufferedKeyEvents(replay: shouldReplay, expectedGeneration: generation)
        }
    }

    private func handleArmedGateKeyDownLocked(
        keyCode: Int64,
        flags: CGEventFlags,
        event: CGEvent,
        canBuffer: Bool,
        consumeWithoutReplay: Bool = false
    ) -> KeyDownProcessAction? {
        guard markedDraftGate.isArmed else { return nil }
        let decision = markedDraftGate.handleKeyDown(
            keyCode: keyCode,
            flags: flags,
            isActiveTap: canBuffer,
            isAutorepeat: false,
            consumeWithoutReplay: consumeWithoutReplay
        ) {
            Self.copySyntheticEvent(event)
        }
        switch decision {
        case .bufferAndTriggerCommit:
            drainGeneration &+= 1
            return .triggerBufferedCommit(generation: drainGeneration, targetPID: markedDraftTargetPID)
        case .notifyWithoutBuffering:
            return .notifyUserKeyDown
        case .bufferWhileDraining:
            return .consumeOnly
        case .passThrough:
            return nil
        }
    }

    /// Processes an incoming event and returns `true` if the active tap should consume it.
    private func process(type: CGEventType, event: CGEvent) -> Bool {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            let (wasActive, tap, drained, targetPID): (Bool, CFMachPort?, [BufferedCGEvent], pid_t) = lock.withLock {
                let active = (stateMachine.phase != .idle)
                let pid = markedDraftTargetPID
                stateMachine.reset()
                let buffered = markedDraftGate.drainBufferedEvents()
                markedDraftGate.reset()
                markedDraftTargetPID = 0
                drainGeneration &+= 1
                return (active, eventTap, buffered, pid)
            }
            if let tap {
                CGEvent.tapEnable(tap: tap, enable: true)
            }
            if shouldReplayEvents(forTargetPID: targetPID) {
                Self.replayEvents(drained)
            }
            // Keep AppState synchronized if a timeout reset happens mid-recording.
            if wasActive {
                onEvent(.cancelRecording)
            }
            return false
        }

        // Ignore synthetic keystrokes injected by Voice More itself (paste or FIFO gate replay).
        if event.getIntegerValueField(.eventSourceUserData) == TextInjector.syntheticEventMarker {
            return false
        }

        let keyCode = event.getIntegerValueField(.keyboardEventKeycode)

        if type == .keyUp {
            return lock.withLock {
                guard !isSuspended, markedDraftGate.isDraining else { return false }
                return markedDraftGate.handleKeyUp(
                    keyCode: keyCode,
                    isActiveTap: isActiveTap
                ) {
                    Self.copySyntheticEvent(event)
                }
            }
        }

        let flags = event.flags
        let now = ProcessInfo.processInfo.systemUptime

        if type == .flagsChanged {
            let emitted: HotkeyEvent? = lock.withLock {
                guard !isSuspended else { return nil }
                return stateMachine.handleFlagsChanged(keyCode: keyCode, flags: flags, at: now)
            }
            if let emitted {
                onEvent(emitted)
            }
            return false
        } else if type == .keyDown {
            let isAutorepeat = event.getIntegerValueField(.keyboardEventAutorepeat) != 0

            let action: KeyDownProcessAction = lock.withLock {
                guard !isSuspended else { return .passThrough }
                let canBuffer = isActiveTap && (onMarkedDraftKeyBuffered != nil)

                if markedDraftGate.isDraining {
                    if isAutorepeat {
                        return markedDraftGate.shouldDropAutorepeat(keyCode: keyCode) ? .consumeOnly : .passThrough
                    }
                    let decision = markedDraftGate.handleKeyDown(
                        keyCode: keyCode,
                        flags: flags,
                        isActiveTap: canBuffer,
                        isAutorepeat: false
                    ) {
                        Self.copySyntheticEvent(event)
                    }
                    return decision == .bufferWhileDraining ? .consumeOnly : .passThrough
                }

                // Ignore OS auto-repeat keyDown events on held non-modifier keys.
                if isAutorepeat {
                    return .passThrough
                }

                if let ev = stateMachine.handleKeyDown(keyCode: keyCode, flags: flags, at: now) {
                    if ev == .escapePressed,
                       let gateAction = handleArmedGateKeyDownLocked(
                           keyCode: keyCode,
                           flags: flags,
                           event: event,
                           canBuffer: canBuffer,
                           consumeWithoutReplay: true
                       ) {
                        return gateAction
                    }
                    if ev == .cancelRecording {
                        markedDraftGate.setArmed(false)
                    }
                    let consume = Self.shouldConsumeKeyDown(event: ev, keyCode: keyCode)
                        || (ev == .escapePressed && consumeIdleEscape)
                    return .emitHotkey(ev, consume: consume)
                }

                if let gateAction = handleArmedGateKeyDownLocked(
                    keyCode: keyCode,
                    flags: flags,
                    event: event,
                    canBuffer: canBuffer
                ) {
                    return gateAction
                }

                return observeUserKeyDown ? .notifyUserKeyDown : .passThrough
            }

            switch action {
            case .passThrough:
                return false
            case .consumeOnly:
                return true
            case .emitHotkey(let emitted, let consume):
                onEvent(emitted)
                return consume
            case .notifyUserKeyDown:
                onUserKeyDown?()
                return false
            case .triggerBufferedCommit(let generation, let targetPID):
                scheduleDrainWatchdog(generation: generation, targetPID: targetPID)
                onMarkedDraftKeyBuffered?(generation, targetPID)
                return true
            }
        }
        return false
    }

    /// Consumes Esc cancel and bound non-modifier shortcut triggers, while letting OS combo keys
    /// like Fn+Delete / Fn+Arrows (which emit `.cancelRecording` with a non-Escape keyCode) pass through.
    static func shouldConsumeKeyDown(event: HotkeyEvent, keyCode: Int64) -> Bool {
        switch event {
        case .startRecording, .switchMode, .lockRecording, .stopAndCommit:
            true
        case .cancelRecording:
            keyCode == 53
        case .escapePressed:
            false
        }
    }
}
