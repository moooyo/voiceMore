import ApplicationServices
import Foundation

enum HotkeyAction: Equatable, Sendable {
    case startRecording
    case lockRecording
    case stopAndCommit
    case cancelRecording
}

/// Pure state machine for Push-to-Talk + Double-Tap Lock + Combo-Key Guard (e.g. Fn+Delete/Arrows).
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
            // Brief tap: cancel accidental single tap, remember timestamp for double-tap lock.
            lastQuickTapReleaseAt = now
            return .cancelRecording
        }

        lastQuickTapReleaseAt = nil
        return .stopAndCommit
    }

    mutating func handleOtherKeyDown(keyCode: Int64) -> HotkeyAction? {
        // Escape (keyCode 53) cancels recording in both hold and locked modes.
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

        // Another key pressed while holding trigger (e.g. Fn + Delete / Fn + F-key):
        // mark combo so the user's keyboard shortcut works normally and dictation aborts.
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

final class HotkeyMonitor: @unchecked Sendable {
    private var eventTap: CFMachPort?
    private var runLoopSource: CFRunLoopSource?
    private var triggerKey: TriggerKey
    private var stateMachine = HotkeyStateMachine()
    private let onAction: @Sendable (HotkeyAction) -> Void
    private let onUserKeyDown: (@Sendable () -> Void)?
    private var isTriggerCurrentlyDown = false

    init(
        triggerKey: TriggerKey,
        onAction: @escaping @Sendable (HotkeyAction) -> Void,
        onUserKeyDown: (@Sendable () -> Void)? = nil
    ) {
        self.triggerKey = triggerKey
        self.onAction = onAction
        self.onUserKeyDown = onUserKeyDown
    }

    deinit {
        stop()
    }

    func updateTriggerKey(_ newKey: TriggerKey) {
        triggerKey = newKey
        isTriggerCurrentlyDown = false
        stateMachine.reset()
    }

    @discardableResult
    func start() -> Bool {
        stop()

        let mask = (1 << CGEventType.flagsChanged.rawValue) | (1 << CGEventType.keyDown.rawValue)
        let refcon = Unmanaged.passUnretained(self).toOpaque()

        guard let tap = CGEvent.tapCreate(
            tap: .cgSessionEventTap,
            place: .headInsertEventTap,
            options: .listenOnly,
            eventsOfInterest: CGEventMask(mask),
            callback: { _, type, event, userInfo in
                guard let userInfo else {
                    return Unmanaged.passUnretained(event)
                }
                let monitor = Unmanaged<HotkeyMonitor>.fromOpaque(userInfo).takeUnretainedValue()
                monitor.process(type: type, event: event)
                return Unmanaged.passUnretained(event)
            },
            userInfo: refcon
        ) else {
            return false
        }

        let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0)
        CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
        CGEvent.tapEnable(tap: tap, enable: true)

        eventTap = tap
        runLoopSource = source
        return true
    }

    func stop() {
        if let tap = eventTap {
            CGEvent.tapEnable(tap: tap, enable: false)
        }
        if let source = runLoopSource {
            CFRunLoopRemoveSource(CFRunLoopGetMain(), source, .commonModes)
        }
        eventTap = nil
        runLoopSource = nil
        isTriggerCurrentlyDown = false
        stateMachine.reset()
    }

    var isRunning: Bool {
        eventTap != nil
    }

    private func process(type: CGEventType, event: CGEvent) {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            if let tap = eventTap {
                CGEvent.tapEnable(tap: tap, enable: true)
            }
            return
        }

        // Ignore synthetic keystrokes injected by Voice More itself while the user holds Left Fn.
        if event.getIntegerValueField(.eventSourceUserData) == LiveDraftSession.syntheticEventMarker {
            return
        }

        let keyCode = event.getIntegerValueField(.keyboardEventKeycode)
        let now = ProcessInfo.processInfo.systemUptime

        if type == .flagsChanged {
            guard keyCode == triggerKey.keyCode else { return }
            let pressed = isTriggerFlagActive(flags: event.flags)
            guard pressed != isTriggerCurrentlyDown else { return }
            isTriggerCurrentlyDown = pressed

            let action = pressed
                ? stateMachine.handleTriggerDown(at: now)
                : stateMachine.handleTriggerUp(at: now)
            if let action {
                onAction(action)
            }
        } else if type == .keyDown {
            if let action = stateMachine.handleOtherKeyDown(keyCode: keyCode) {
                onAction(action)
            } else if stateMachine.phase == .idle {
                onUserKeyDown?()
            }
        }
    }

    private func isTriggerFlagActive(flags: CGEventFlags) -> Bool {
        switch triggerKey {
        case .leftFn:
            return flags.contains(.maskSecondaryFn)
        case .rightOption:
            return flags.contains(.maskAlternate)
        case .rightCommand:
            return flags.contains(.maskCommand)
        }
    }
}
