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

final class HotkeyMonitor: @unchecked Sendable {
    private let lock = NSLock()
    private var stateMachine: MultiModeHotkeyStateMachine
    private var isSuspended: Bool = false
    private var observeUserKeyDown: Bool = false
    private var eventTap: CFMachPort?
    private var runLoopSource: CFRunLoopSource?
    private var tapRunLoop: CFRunLoop?
    private var tapThread: Thread?
    private var exitSemaphore: DispatchSemaphore?
    private let onEvent: @Sendable (HotkeyEvent) -> Void
    private let onUserKeyDown: (@Sendable () -> Void)?

    init(
        activationMode: HotkeyActivationMode,
        dictationShortcuts: [ShortcutBinding],
        translationShortcuts: [ShortcutBinding],
        onEvent: @escaping @Sendable (HotkeyEvent) -> Void,
        onUserKeyDown: (@Sendable () -> Void)? = nil
    ) {
        self.stateMachine = MultiModeHotkeyStateMachine(
            activationMode: activationMode,
            dictationShortcuts: dictationShortcuts,
            translationShortcuts: translationShortcuts
        )
        self.onEvent = onEvent
        self.onUserKeyDown = onUserKeyDown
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
        lock.withLock {
            isSuspended = suspended
            if suspended {
                stateMachine.reset()
            }
        }
    }

    /// Enables or disables forwarding idle user keyDown events (only needed during the brief
    /// post-release rewrite guard window so everyday typing triggers zero wakeups).
    func setObserveUserKeyDown(_ enabled: Bool) {
        lock.withLock { observeUserKeyDown = enabled }
    }

    var isObservingUserKeyDown: Bool {
        lock.withLock { observeUserKeyDown }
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
            let mask = (1 << CGEventType.flagsChanged.rawValue) | (1 << CGEventType.keyDown.rawValue)
            let callback: CGEventTapCallBack = { _, type, event, userInfo in
                guard let userInfo else {
                    return Unmanaged.passUnretained(event)
                }
                let monitor = Unmanaged<HotkeyMonitor>.fromOpaque(userInfo).takeUnretainedValue()
                let shouldConsume = monitor.process(type: type, event: event)
                return shouldConsume ? nil : Unmanaged.passUnretained(event)
            }

            // Prefer an active event tap when Accessibility is trusted so Esc cancel and non-modifier
            // shortcut triggers (e.g. Option+T, F5) can be consumed without leaking into the active app
            // or interrupting VoiceMoreIME; fall back to .listenOnly if only Input Monitoring is granted.
            let tap: CFMachPort?
            if AXIsProcessTrusted() {
                tap = CGEvent.tapCreate(
                    tap: .cgSessionEventTap,
                    place: .headInsertEventTap,
                    options: .defaultTap,
                    eventsOfInterest: CGEventMask(mask),
                    callback: callback,
                    userInfo: refcon
                ) ?? CGEvent.tapCreate(
                    tap: .cgSessionEventTap,
                    place: .headInsertEventTap,
                    options: .listenOnly,
                    eventsOfInterest: CGEventMask(mask),
                    callback: callback,
                    userInfo: refcon
                )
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
        let (tap, rl, thread, exitSem): (CFMachPort?, CFRunLoop?, Thread?, DispatchSemaphore?) = lock.withLock {
            let current = (eventTap, tapRunLoop, tapThread, exitSemaphore)
            eventTap = nil
            runLoopSource = nil
            tapRunLoop = nil
            tapThread = nil
            exitSemaphore = nil
            stateMachine.reset()
            return current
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

    /// Processes an incoming event and returns `true` if the active tap should consume it.
    private func process(type: CGEventType, event: CGEvent) -> Bool {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            let (wasActive, tap): (Bool, CFMachPort?) = lock.withLock {
                let active = (stateMachine.phase != .idle)
                stateMachine.reset()
                return (active, eventTap)
            }
            if let tap {
                CGEvent.tapEnable(tap: tap, enable: true)
            }
            // Keep AppState synchronized if a timeout reset happens mid-recording.
            if wasActive {
                onEvent(.cancelRecording)
            }
            return false
        }

        // Ignore synthetic keystrokes injected by Voice More itself while pasting.
        if event.getIntegerValueField(.eventSourceUserData) == TextInjector.syntheticEventMarker {
            return false
        }

        let keyCode = event.getIntegerValueField(.keyboardEventKeycode)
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
            // Ignore OS auto-repeat keyDown events on held non-modifier keys.
            if event.getIntegerValueField(.keyboardEventAutorepeat) != 0 {
                return false
            }
            let (emitted, shouldNotifyUserKeyDown): (HotkeyEvent?, Bool) = lock.withLock {
                guard !isSuspended else { return (nil, false) }
                if let ev = stateMachine.handleKeyDown(keyCode: keyCode, flags: flags, at: now) {
                    return (ev, false)
                }
                return (nil, observeUserKeyDown)
            }
            if let emitted {
                onEvent(emitted)
                return Self.shouldConsumeKeyDown(event: emitted, keyCode: keyCode)
            } else if shouldNotifyUserKeyDown {
                onUserKeyDown?()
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
