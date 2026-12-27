import AppKit
import Carbon
import Foundation
import ServiceManagement

enum GlobeKeyUsage: Int, Equatable, Sendable {
    case doNothing = 0
    case changeInputSource = 1
    case showEmojiAndSymbols = 2
    case startDictation = 3

    var isConflictWithFnShortcut: Bool {
        self != .doNothing
    }

    var displayName: String {
        switch self {
        case .doNothing:
            String(localized: "Do Nothing")
        case .changeInputSource:
            String(localized: "Change Input Source")
        case .showEmojiAndSymbols:
            String(localized: "Show Emoji & Symbols")
        case .startDictation:
            String(localized: "Start Dictation")
        }
    }
}

enum AppAppearance: String, CaseIterable, Codable, Identifiable, Sendable {
    case system
    case light
    case dark

    var id: String { rawValue }

    var displayName: String {
        switch self {
        case .system: String(localized: "System")
        case .light: String(localized: "Light")
        case .dark: String(localized: "Dark")
        }
    }

    var nsAppearance: NSAppearance? {
        switch self {
        case .system: nil
        case .light: NSAppearance(named: .aqua)
        case .dark: NSAppearance(named: .darkAqua)
        }
    }
}

enum LaunchAtLoginStatus: Equatable, Sendable {
    case enabled
    case disabled
    case requiresApproval

    var isEnabled: Bool {
        self == .enabled
    }

    /// True when registered (either active or awaiting user approval in Login Items) so the
    /// Settings toggle can also be turned OFF to unregister a pending item.
    var isRegisteredOrPending: Bool {
        self == .enabled || self == .requiresApproval
    }
}

enum DesktopPreferences {
    private static let languageIndicatorKey = "TSMLanguageIndicatorEnabled"
    private static let hitoolboxDomain = "com.apple.HIToolbox"
    private static let fnUsageKey = "AppleFnUsageType"

    static func globeKeyUsage(
        domain: CFString = hitoolboxDomain as CFString,
        hasMultipleKeyboardInputSources: Bool? = nil
    ) -> GlobeKeyUsage {
        CFPreferencesSynchronize(domain, kCFPreferencesCurrentUser, kCFPreferencesAnyHost)
        if let raw = CFPreferencesCopyValue(
            fnUsageKey as CFString,
            domain,
            kCFPreferencesCurrentUser,
            kCFPreferencesAnyHost
        ) {
            let intValue: Int? = (raw as? Int) ?? (raw as? NSNumber)?.intValue
            if let intValue, let parsed = GlobeKeyUsage(rawValue: intValue) {
                return parsed
            }
        }
        // When AppleFnUsageType is unset, macOS defaults the Globe/Fn key to "Change Input Source"
        // whenever multiple keyboard input sources are enabled, and "Show Emoji & Symbols" otherwise.
        let multiple = hasMultipleKeyboardInputSources ?? hasMultipleEnabledKeyboardInputSources()
        return multiple ? .changeInputSource : .showEmojiAndSymbols
    }

    private static func hasMultipleEnabledKeyboardInputSources() -> Bool {
        let filter = [kTISPropertyInputSourceCategory: kTISCategoryKeyboardInputSource] as CFDictionary
        guard let list = TISCreateInputSourceList(filter, false)?.takeRetainedValue() as? [TISInputSource] else {
            return false
        }
        var count = 0
        for source in list {
            guard let selPtr = TISGetInputSourceProperty(source, kTISPropertyInputSourceIsSelectCapable),
                  Unmanaged<CFBoolean>.fromOpaque(selPtr).takeUnretainedValue() == kCFBooleanTrue,
                  let idPtr = TISGetInputSourceProperty(source, kTISPropertyInputSourceID) else {
                continue
            }
            let id = Unmanaged<CFString>.fromOpaque(idPtr).takeUnretainedValue() as String
            if id == IMEBridge.imeInputSourceID || id == IMEBridge.imeBundleID {
                continue
            }
            count += 1
            if count >= 2 {
                return true
            }
        }
        return false
    }

    static func launchAtLoginStatus() -> LaunchAtLoginStatus {
        switch SMAppService.mainApp.status {
        case .enabled:
            return .enabled
        case .requiresApproval:
            return .requiresApproval
        case .notRegistered, .notFound:
            return .disabled
        @unknown default:
            return .disabled
        }
    }

    @discardableResult
    static func setLaunchAtLogin(_ enabled: Bool) throws -> LaunchAtLoginStatus {
        if enabled {
            if SMAppService.mainApp.status != .enabled {
                try SMAppService.mainApp.register()
            }
        } else {
            if SMAppService.mainApp.status == .enabled || SMAppService.mainApp.status == .requiresApproval {
                try SMAppService.mainApp.unregister()
            }
        }
        return launchAtLoginStatus()
    }

    static func openLoginItemsSettings() {
        SMAppService.openSystemSettingsLoginItems()
    }

    @MainActor
    static func applyAppearance(_ appearance: AppAppearance) {
        NSApp?.appearance = appearance.nsAppearance
    }

    @MainActor
    static func applyDockPolicy(showInDock: Bool, isDashboardVisible: Bool) {
        let policy: NSApplication.ActivationPolicy = (showInDock || isDashboardVisible) ? .regular : .accessory
        if NSApp?.activationPolicy() != policy {
            NSApp?.setActivationPolicy(policy)
        }
    }

    /// Returns true when macOS's floating cursor input-source indicator is disabled (`TSMLanguageIndicatorEnabled == false`).
    static func isCursorInputIndicatorHidden(domain: CFString = kCFPreferencesAnyApplication) -> Bool {
        guard let raw = CFPreferencesCopyValue(
            languageIndicatorKey as CFString,
            domain,
            kCFPreferencesCurrentUser,
            kCFPreferencesAnyHost
        ) else {
            return false
        }
        if let boolValue = raw as? Bool {
            return !boolValue
        }
        if let numValue = raw as? NSNumber {
            return !numValue.boolValue
        }
        return false
    }

    /// Hides or restores macOS's floating cursor input-source indicator via `TSMLanguageIndicatorEnabled`.
    /// Passing `false` removes the preference key so macOS returns cleanly to its system default.
    @discardableResult
    static func setCursorInputIndicatorHidden(_ hidden: Bool, domain: CFString = kCFPreferencesAnyApplication) -> Bool {
        let value: CFPropertyList? = hidden ? kCFBooleanFalse : nil
        CFPreferencesSetValue(
            languageIndicatorKey as CFString,
            value,
            domain,
            kCFPreferencesCurrentUser,
            kCFPreferencesAnyHost
        )
        CFPreferencesSynchronize(domain, kCFPreferencesCurrentUser, kCFPreferencesAnyHost)
        return isCursorInputIndicatorHidden(domain: domain)
    }
}
