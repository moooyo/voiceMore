import ApplicationServices
import Carbon.HIToolbox
import Foundation

enum HotkeyMode: String, CaseIterable, Codable, Hashable, Sendable {
    case dictation
    case translation
}

enum HotkeyActivationMode: String, CaseIterable, Codable, Identifiable, Sendable {
    case holdAndDoubleTapLock
    case singleTapToggle

    var id: String { rawValue }

    var displayName: String {
        switch self {
        case .holdAndDoubleTapLock:
            String(localized: "Hold to Talk (Double-Tap to Lock)")
        case .singleTapToggle:
            String(localized: "Single Tap to Start / Stop (Toggle)")
        }
    }

    var shortDescription: String {
        switch self {
        case .holdAndDoubleTapLock:
            String(localized: "Hold shortcut while speaking and release to insert. Double-tap to lock hands-free.")
        case .singleTapToggle:
            String(localized: "Press once to start recording and press again to finish. Press Esc to cancel.")
        }
    }
}

struct ShortcutBinding: Identifiable, Hashable, Codable, Sendable {
    static let relevantModifierMask: CGEventFlags = [
        .maskSecondaryFn,
        .maskControl,
        .maskAlternate,
        .maskShift,
        .maskCommand
    ]

    static let modifierKeyCodes: Set<Int64> = [
        63, // Left Fn (Globe)
        56, // Left Shift
        60, // Right Shift
        59, // Left Control
        62, // Right Control
        58, // Left Option
        61, // Right Option
        55, // Left Command
        54, // Right Command
        57  // Caps Lock
    ]

    var id: UUID
    var keyCode: Int64
    var modifierMask: UInt64
    var isModifierOnly: Bool

    init(
        id: UUID = UUID(),
        keyCode: Int64,
        modifierMask: UInt64,
        isModifierOnly: Bool
    ) {
        self.id = id
        self.keyCode = keyCode
        self.modifierMask = CGEventFlags(rawValue: modifierMask)
            .intersection(Self.relevantModifierMask).rawValue
        self.isModifierOnly = isModifierOnly
    }

    static let leftFn = ShortcutBinding(
        keyCode: 63,
        modifierMask: CGEventFlags.maskSecondaryFn.rawValue,
        isModifierOnly: true
    )

    static let rightOption = ShortcutBinding(
        keyCode: 61,
        modifierMask: CGEventFlags.maskAlternate.rawValue,
        isModifierOnly: true
    )

    static let rightCommand = ShortcutBinding(
        keyCode: 54,
        modifierMask: CGEventFlags.maskCommand.rawValue,
        isModifierOnly: true
    )

    static let fnLeftShift = ShortcutBinding(
        keyCode: 56,
        modifierMask: CGEventFlags.maskSecondaryFn.rawValue | CGEventFlags.maskShift.rawValue,
        isModifierOnly: true
    )

    static func fromLegacyTriggerKey(_ key: TriggerKey) -> ShortcutBinding {
        switch key {
        case .leftFn: .leftFn
        case .rightOption: .rightOption
        case .rightCommand: .rightCommand
        }
    }

    var requiredFlags: CGEventFlags {
        CGEventFlags(rawValue: modifierMask).intersection(Self.relevantModifierMask)
    }

    var modifierCount: Int {
        var count = 0
        let f = requiredFlags
        if f.contains(.maskSecondaryFn) { count += 1 }
        if f.contains(.maskControl) { count += 1 }
        if f.contains(.maskAlternate) { count += 1 }
        if f.contains(.maskShift) { count += 1 }
        if f.contains(.maskCommand) { count += 1 }
        return count
    }

    /// True when the shortcut is a single standalone modifier key (e.g., Left Fn, Right Option).
    var isSingleModifier: Bool {
        isModifierOnly && modifierCount == 1
    }

    /// True when the shortcut uses the Globe / Fn key (standalone or as a modifier).
    var usesFnKey: Bool {
        keyCode == 63 || requiredFlags.contains(.maskSecondaryFn)
    }

    /// Logical identity ignoring random UUID so duplicate shortcuts are cleanly detected.
    func isEquivalent(to other: ShortcutBinding) -> Bool {
        keyCode == other.keyCode && modifierMask == other.modifierMask && isModifierOnly == other.isModifierOnly
    }

    func matchesFlagsChanged(keyCode: Int64, flags: CGEventFlags) -> Bool {
        guard isModifierOnly else { return false }
        let normalized = flags.intersection(Self.relevantModifierMask)
        guard normalized == requiredFlags else { return false }
        if isSingleModifier {
            return keyCode == self.keyCode
        }
        // For multi-modifier combos like Fn + Left Shift, allow pressing either modifier second
        // as long as the keyCode belongs to one of the modifiers in the chord.
        return Self.modifierFlag(forKeyCode: keyCode).map { requiredFlags.contains($0) } ?? false
    }

    func matchesKeyDown(keyCode: Int64, flags: CGEventFlags) -> Bool {
        guard !isModifierOnly else { return false }
        let normalized = flags.intersection(Self.relevantModifierMask)
        return keyCode == self.keyCode && normalized == requiredFlags
    }

    func isHeld(in flags: CGEventFlags) -> Bool {
        guard isModifierOnly else { return false }
        let normalized = flags.intersection(Self.relevantModifierMask)
        return normalized.isSuperset(of: requiredFlags) && !requiredFlags.isEmpty
    }

    /// Compact keycap symbols for visual keycap rendering (e.g. `["fn"]`, `["fn", "⇧"]`, `["⌘", "⇧", "L"]`).
    var keycapParts: [String] {
        if isSingleModifier {
            return [Self.compactModifierSymbol(for: keyCode)]
        }

        var parts: [String] = []
        let f = requiredFlags
        if isModifierOnly {
            if f.contains(.maskSecondaryFn) { parts.append("fn") }
            if f.contains(.maskControl) { parts.append("⌃") }
            if f.contains(.maskAlternate) { parts.append("⌥") }
            if f.contains(.maskShift) { parts.append("⇧") }
            if f.contains(.maskCommand) { parts.append("⌘") }
            return parts.isEmpty ? [Self.compactModifierSymbol(for: keyCode)] : parts
        } else {
            if f.contains(.maskSecondaryFn) { parts.append("fn") }
            if f.contains(.maskControl) { parts.append("⌃") }
            if f.contains(.maskAlternate) { parts.append("⌥") }
            if f.contains(.maskShift) { parts.append("⇧") }
            if f.contains(.maskCommand) { parts.append("⌘") }
            parts.append(Self.keyDisplayName(for: keyCode))
            return parts
        }
    }

    var compactDisplayName: String {
        keycapParts.joined(separator: " ")
    }

    private static func compactModifierSymbol(for keyCode: Int64) -> String {
        switch keyCode {
        case 63: "fn"
        case 61: "R⌥"
        case 58: "L⌥"
        case 54: "R⌘"
        case 55: "L⌘"
        case 56: "L⇧"
        case 60: "R⇧"
        case 59: "L⌃"
        case 62: "R⌃"
        case 57: "⇪"
        default: keyDisplayName(for: keyCode)
        }
    }

    var displayName: String {
        if isSingleModifier {
            return Self.singleModifierDisplayName(for: keyCode)
        }

        var parts: [String] = []
        let f = requiredFlags
        if isModifierOnly {
            // Modifier chord (e.g., Fn + Left Shift)
            let primaryFlag = Self.modifierFlag(forKeyCode: keyCode)
            if f.contains(.maskSecondaryFn) && primaryFlag != .maskSecondaryFn { parts.append("Fn") }
            if f.contains(.maskControl) && primaryFlag != .maskControl { parts.append("⌃") }
            if f.contains(.maskAlternate) && primaryFlag != .maskAlternate { parts.append("⌥") }
            if f.contains(.maskShift) && primaryFlag != .maskShift { parts.append("⇧") }
            if f.contains(.maskCommand) && primaryFlag != .maskCommand { parts.append("⌘") }
            parts.append(Self.singleModifierDisplayName(for: keyCode))
            return parts.joined(separator: " + ")
        } else {
            if f.contains(.maskSecondaryFn) { parts.append("Fn") }
            if f.contains(.maskControl) { parts.append("⌃") }
            if f.contains(.maskAlternate) { parts.append("⌥") }
            if f.contains(.maskShift) { parts.append("⇧") }
            if f.contains(.maskCommand) { parts.append("⌘") }
            parts.append(Self.keyDisplayName(for: keyCode))
            return parts.joined(separator: " + ")
        }
    }

    static func modifierFlag(forKeyCode keyCode: Int64) -> CGEventFlags? {
        switch keyCode {
        case 63: .maskSecondaryFn
        case 56, 60: .maskShift
        case 59, 62: .maskControl
        case 58, 61: .maskAlternate
        case 55, 54: .maskCommand
        default: nil
        }
    }

    private static func singleModifierDisplayName(for keyCode: Int64) -> String {
        switch keyCode {
        case 63: String(localized: "Left Fn (Globe)")
        case 61: String(localized: "Right Option (⌥)")
        case 58: String(localized: "Left Option (⌥)")
        case 54: String(localized: "Right Command (⌘)")
        case 55: String(localized: "Left Command (⌘)")
        case 56: String(localized: "Left Shift (⇧)")
        case 60: String(localized: "Right Shift (⇧)")
        case 59: String(localized: "Left Control (⌃)")
        case 62: String(localized: "Right Control (⌃)")
        case 57: String(localized: "Caps Lock")
        default: keyDisplayName(for: keyCode)
        }
    }

    static func keyDisplayName(for keyCode: Int64) -> String {
        switch Int(keyCode) {
        case kVK_ANSI_A: "A"
        case kVK_ANSI_B: "B"
        case kVK_ANSI_C: "C"
        case kVK_ANSI_D: "D"
        case kVK_ANSI_E: "E"
        case kVK_ANSI_F: "F"
        case kVK_ANSI_G: "G"
        case kVK_ANSI_H: "H"
        case kVK_ANSI_I: "I"
        case kVK_ANSI_J: "J"
        case kVK_ANSI_K: "K"
        case kVK_ANSI_L: "L"
        case kVK_ANSI_M: "M"
        case kVK_ANSI_N: "N"
        case kVK_ANSI_O: "O"
        case kVK_ANSI_P: "P"
        case kVK_ANSI_Q: "Q"
        case kVK_ANSI_R: "R"
        case kVK_ANSI_S: "S"
        case kVK_ANSI_T: "T"
        case kVK_ANSI_U: "U"
        case kVK_ANSI_V: "V"
        case kVK_ANSI_W: "W"
        case kVK_ANSI_X: "X"
        case kVK_ANSI_Y: "Y"
        case kVK_ANSI_Z: "Z"
        case kVK_ANSI_0: "0"
        case kVK_ANSI_1: "1"
        case kVK_ANSI_2: "2"
        case kVK_ANSI_3: "3"
        case kVK_ANSI_4: "4"
        case kVK_ANSI_5: "5"
        case kVK_ANSI_6: "6"
        case kVK_ANSI_7: "7"
        case kVK_ANSI_8: "8"
        case kVK_ANSI_9: "9"
        case kVK_Space: String(localized: "Space")
        case kVK_Return: "↩"
        case kVK_Tab: "⇥"
        case kVK_Delete: "⌫"
        case kVK_ForwardDelete: "⌦"
        case kVK_Escape: "Esc"
        case kVK_LeftArrow: "←"
        case kVK_RightArrow: "→"
        case kVK_UpArrow: "↑"
        case kVK_DownArrow: "↓"
        case kVK_F1: "F1"
        case kVK_F2: "F2"
        case kVK_F3: "F3"
        case kVK_F4: "F4"
        case kVK_F5: "F5"
        case kVK_F6: "F6"
        case kVK_F7: "F7"
        case kVK_F8: "F8"
        case kVK_F9: "F9"
        case kVK_F10: "F10"
        case kVK_F11: "F11"
        case kVK_F12: "F12"
        case kVK_ANSI_Minus: "-"
        case kVK_ANSI_Equal: "="
        case kVK_ANSI_LeftBracket: "["
        case kVK_ANSI_RightBracket: "]"
        case kVK_ANSI_Backslash: "\\"
        case kVK_ANSI_Semicolon: ";"
        case kVK_ANSI_Quote: "'"
        case kVK_ANSI_Comma: ","
        case kVK_ANSI_Period: "."
        case kVK_ANSI_Slash: "/"
        case kVK_ANSI_Grave: "`"
        default: "Key(\(keyCode))"
        }
    }
}
