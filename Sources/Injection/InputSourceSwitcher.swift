import AppKit
import Carbon
import Foundation
import IOKit
import OSLog

private let tisLogger = Logger(subsystem: "com.voicemore.app", category: "InputSource")

enum IMEInstallStatus: Equatable, Sendable {
    case notInstalled
    case installedDisabled
    case enabled

    var isReady: Bool {
        self == .enabled
    }
}

struct SecureInputOwner: Equatable, Sendable {
    let pid: pid_t
    let appName: String
    let bundleID: String
}

@MainActor
enum InputSourceSwitcher {
    private nonisolated static let thirdPartyInputSourcesDomain = "com.apple.inputsources"
    private nonisolated static let thirdPartyInputSourcesKey = "AppleEnabledThirdPartyInputSources"
    private nonisolated static let nonKeyboardKind = "Non Keyboard Input Method"
    private nonisolated static let paletteEnabledAtDefaultsKey = "VoiceMore.PaletteEnabledAt"
    private nonisolated static let installedInputSourcesChangedNotification = Notification.Name("AppleInstalledInputSourcesChangedNotification")
    private nonisolated static let enabledInputSourcesChangedNotification = Notification.Name("AppleEnabledInputSourcesChangedNotification")

    /// Refreshes com.apple.inputsources and HIToolbox's on-disk IntlDataCache in a short-lived
    /// child process before the host app makes its first TIS call. Calling TISRegisterInputSource
    /// in-process against a stale IntlDataCache freezes this process's enabled input source list.
    nonisolated static func prewarmRegistrationOutOfProcessIfInstalled() {
        let imeURL = IMEBridge.installedIMEURL
        guard FileManager.default.fileExists(atPath: imeURL.path),
              let executableURL = Bundle.main.executableURL else {
            return
        }
        let process = Process()
        process.executableURL = executableURL
        process.arguments = ["--register-ime"]
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        do {
            try process.run()
            process.waitUntilExit()
        } catch {
            tisLogger.notice("Out-of-process IME registration failed: \(error.localizedDescription, privacy: .public)")
        }
    }

    /// Ensures VoiceMoreIME is enabled as a Non-Keyboard Palette Input Method in
    /// `com.apple.inputsources` (`AppleEnabledThirdPartyInputSources`), removing any stale
    /// keyboard/mode entries for our bundle ID while preserving all other third-party input sources.
    /// Returns `true` if preferences were modified.
    @discardableResult
    nonisolated static func ensurePaletteEnabledInPreferences(
        domain: CFString = thirdPartyInputSourcesDomain as CFString,
        defaults: UserDefaults = .standard,
        now: Date = Date()
    ) -> Bool {
        let key = thirdPartyInputSourcesKey as CFString
        let isSystemDomain = (domain as String) == thirdPartyInputSourcesDomain
        CFPreferencesSynchronize(domain, kCFPreferencesCurrentUser, kCFPreferencesAnyHost)
        let existing = (CFPreferencesCopyValue(
            key,
            domain,
            kCFPreferencesCurrentUser,
            kCFPreferencesAnyHost
        ) as? [[String: Any]]) ?? []

        let ownEntries = existing.filter { ($0["Bundle ID"] as? String) == IMEBridge.imeBundleID }
        let alreadyCanonical = ownEntries.count == 1
            && (ownEntries[0]["InputSourceKind"] as? String) == nonKeyboardKind
            && ownEntries[0]["Input Mode"] == nil
        if alreadyCanonical {
            if isSystemDomain {
                recordPaletteEnabledTimestampIfMissing(defaults: defaults, now: now)
            }
            return false
        }

        var updated = existing.filter { ($0["Bundle ID"] as? String) != IMEBridge.imeBundleID }
        updated.append([
            "Bundle ID": IMEBridge.imeBundleID,
            "InputSourceKind": nonKeyboardKind
        ])
        CFPreferencesSetValue(
            key,
            updated as CFArray,
            domain,
            kCFPreferencesCurrentUser,
            kCFPreferencesAnyHost
        )
        CFPreferencesSynchronize(domain, kCFPreferencesCurrentUser, kCFPreferencesAnyHost)
        if isSystemDomain {
            defaults.set(now.timeIntervalSince1970, forKey: paletteEnabledAtDefaultsKey)
        }
        return true
    }

    nonisolated static func postInputSourcesChangedNotifications() {
        let center = DistributedNotificationCenter.default()
        center.postNotificationName(
            installedInputSourcesChangedNotification,
            object: nil,
            userInfo: nil,
            deliverImmediately: true
        )
        center.postNotificationName(
            enabledInputSourcesChangedNotification,
            object: nil,
            userInfo: nil,
            deliverImmediately: true
        )
    }

    nonisolated static func paletteEnabledAt(defaults: UserDefaults = .standard) -> Date? {
        guard let timestamp = defaults.object(forKey: paletteEnabledAtDefaultsKey) as? Double,
              timestamp > 0 else {
            return nil
        }
        return Date(timeIntervalSince1970: timestamp)
    }

    nonisolated static func recordPaletteEnabledTimestampIfMissing(
        defaults: UserDefaults = .standard,
        now: Date = Date()
    ) {
        if defaults.object(forKey: paletteEnabledAtDefaultsKey) == nil {
            defaults.set(now.timeIntervalSince1970, forKey: paletteEnabledAtDefaultsKey)
        }
    }

    nonisolated static func doesProcessLaunchPredatePalette(
        launchDate: Date?,
        paletteEnabledAt: Date?
    ) -> Bool {
        guard let launchDate, let paletteEnabledAt else { return false }
        return launchDate < paletteEnabledAt
    }

    static func doesProcessPredatePaletteRegistration(
        pid: pid_t,
        defaults: UserDefaults = .standard
    ) -> Bool {
        guard pid > 0,
              let launchDate = NSRunningApplication(processIdentifier: pid)?.launchDate else {
            return false
        }
        return doesProcessLaunchPredatePalette(
            launchDate: launchDate,
            paletteEnabledAt: paletteEnabledAt(defaults: defaults)
        )
    }

    static func isSecureInputActive() -> Bool {
        IsSecureEventInputEnabled()
    }

    nonisolated static func parseSecureInputPID(from consoleUsers: [[String: Any]]) -> pid_t? {
        for user in consoleUsers {
            if let onConsole = user["kCGSSessionOnConsoleKey"] as? Bool, !onConsole {
                continue
            }
            if let pidNum = user["kCGSSessionSecureInputPID"] as? NSNumber {
                let pid = pid_t(pidNum.int32Value)
                if pid > 0 { return pid }
            }
        }
        for user in consoleUsers {
            if let pidNum = user["kCGSSessionSecureInputPID"] as? NSNumber {
                let pid = pid_t(pidNum.int32Value)
                if pid > 0 { return pid }
            }
        }
        return nil
    }

    /// Identifies the process holding macOS Secure Event Input via IORegistry `IOConsoleUsers`.
    static func secureInputOwner() -> SecureInputOwner? {
        guard IsSecureEventInputEnabled() else { return nil }
        let root = IORegistryGetRootEntry(kIOMainPortDefault)
        guard root != 0 else { return nil }
        defer { IOObjectRelease(root) }
        guard let consoleUsers = IORegistryEntryCreateCFProperty(
            root,
            "IOConsoleUsers" as CFString,
            kCFAllocatorDefault,
            0
        )?.takeRetainedValue() as? [[String: Any]],
              let pid = parseSecureInputPID(from: consoleUsers) else {
            return nil
        }
        let app = NSRunningApplication(processIdentifier: pid)
        let bundleID = app?.bundleIdentifier ?? ""
        let appName = app?.localizedName ?? (bundleID.isEmpty ? "PID \(pid)" : bundleID)
        return SecureInputOwner(pid: pid, appName: appName, bundleID: bundleID)
    }

    static func status() -> IMEInstallStatus {
        guard FileManager.default.fileExists(atPath: IMEBridge.installedIMEURL.path) else {
            return .notInstalled
        }
        return isPaletteInputSourceEnabled() ? .enabled : .installedDisabled
    }

    static func isPaletteInputSourceEnabled() -> Bool {
        guard let source = findInputSource(id: IMEBridge.imeInputSourceID, includeAllInstalled: false) else {
            return false
        }
        return boolProperty(source, kTISPropertyInputSourceIsEnabled)
            && boolProperty(source, kTISPropertyInputSourceIsSelectCapable)
            && stringProperty(source, kTISPropertyInputSourceType) == (kTISTypeCharacterPalette as String)
    }

    /// Ensures VoiceMoreIME is deselected from any prior crashed session and running in the background.
    static func warmUpIMEIfInstalled() {
        let currentStatus = status()
        if !currentStatus.isReady {
            let enabledIDs = allEnabledInputSourceIDs().joined(separator: ", ")
            tisLogger.notice("VoiceMoreIME palette status at startup: \(String(describing: currentStatus), privacy: .public); enabled=[\(enabledIDs, privacy: .public)]")
            return
        }
        tisLogger.notice("VoiceMoreIME palette enabled in TIS at startup")
        recordPaletteEnabledTimestampIfMissing()

        // Ensure palette is not left selected if Voice More previously crashed mid-dictation.
        deselectPaletteInputSource()

        guard NSRunningApplication.runningApplications(withBundleIdentifier: IMEBridge.imeBundleID).isEmpty else {
            return
        }
        let imeURL = IMEBridge.installedIMEURL
        let config = NSWorkspace.OpenConfiguration()
        config.activates = false
        config.hides = true
        NSWorkspace.shared.openApplication(at: imeURL, configuration: config) { _, _ in }
    }

    /// Stages a bundle outside the destination folder (on the same volume) and swaps it into
    /// place atomically so imklaunchagent's FSEvents watcher never observes a missing or
    /// half-copied bundle inside ~/Library/Input Methods/.
    static func installBundleAtomically(
        from sourceURL: URL,
        to destURL: URL,
        stagingParent: URL? = nil,
        fileManager fm: FileManager = .default
    ) throws {
        let parentDir = destURL.deletingLastPathComponent()
        try fm.createDirectory(at: parentDir, withIntermediateDirectories: true)

        let baseStagingParent = stagingParent
            ?? fm.urls(for: .cachesDirectory, in: .userDomainMask).first
            ?? fm.temporaryDirectory
        try fm.createDirectory(at: baseStagingParent, withIntermediateDirectories: true)

        let stageDir = baseStagingParent.appendingPathComponent("com.voicemore.ime-stage-\(UUID().uuidString)", isDirectory: true)
        try fm.createDirectory(at: stageDir, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: stageDir) }

        let stagedURL = stageDir.appendingPathComponent(destURL.lastPathComponent, isDirectory: true)
        try fm.copyItem(at: sourceURL, to: stagedURL)

        if fm.fileExists(atPath: destURL.path) {
            _ = try fm.replaceItemAt(destURL, withItemAt: stagedURL)
        } else {
            try fm.moveItem(at: stagedURL, to: destURL)
        }
    }

    /// Copies the bundled VoiceMoreIME.app into ~/Library/Input Methods/, enables it as a
    /// non-keyboard palette input source, and registers it with TIS.
    @discardableResult
    static func installAndEnableBundledIME() -> IMEInstallStatus {
        let destURL = IMEBridge.installedIMEURL
        let fm = FileManager.default

        if let bundledURL = Bundle.main.resourceURL?.appendingPathComponent(IMEBridge.imeAppName),
           fm.fileExists(atPath: bundledURL.path) {
            do {
                try installBundleAtomically(from: bundledURL, to: destURL, fileManager: fm)
            } catch {
                tisLogger.error("Failed to copy bundled IME: \(error.localizedDescription, privacy: .public)")
            }
        }

        guard fm.fileExists(atPath: destURL.path) else {
            return .notInstalled
        }

        let prefsUpdated = ensurePaletteEnabledInPreferences()
        prewarmRegistrationOutOfProcessIfInstalled()

        if !isPaletteInputSourceEnabled() {
            let regStatus = TISRegisterInputSource(destURL as CFURL)
            if regStatus != noErr {
                tisLogger.warning("TISRegisterInputSource returned \(regStatus)")
            }
            if let source = findInputSource(id: IMEBridge.imeInputSourceID, includeAllInstalled: true) {
                let enableStatus = TISEnableInputSource(source)
                tisLogger.info("TISEnableInputSource(\(IMEBridge.imeInputSourceID, privacy: .public)) -> \(enableStatus)")
            }
            postInputSourcesChangedNotifications()
        } else if prefsUpdated {
            postInputSourcesChangedNotifications()
        }

        let updated = status()
        if updated.isReady {
            warmUpIMEIfInstalled()
        }
        return updated
    }

    /// Selects VoiceMoreIME as a non-keyboard palette without changing the user's keyboard input source.
    @discardableResult
    static func selectPaletteInputSource() -> Bool {
        var source = findInputSource(id: IMEBridge.imeInputSourceID, includeAllInstalled: false)
        if source == nil {
            _ = TISRegisterInputSource(IMEBridge.installedIMEURL as CFURL)
            source = findInputSource(id: IMEBridge.imeInputSourceID, includeAllInstalled: false)
        }
        guard let source,
              stringProperty(source, kTISPropertyInputSourceType) == (kTISTypeCharacterPalette as String) else {
            tisLogger.notice("VoiceMoreIME palette not found or not enabled")
            return false
        }
        let err = TISSelectInputSource(source)
        if err != noErr {
            tisLogger.notice("TISSelectInputSource(palette) returned \(err)")
            return false
        }
        return true
    }

    /// Deselects the VoiceMoreIME palette cleanly, leaving the active keyboard input source untouched.
    static func deselectPaletteInputSource() {
        guard let source = findInputSource(id: IMEBridge.imeInputSourceID, includeAllInstalled: false) else {
            return
        }
        _ = TISDeselectInputSource(source)
    }

    static func openInputSourcesSettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.Keyboard-Settings.extension") {
            NSWorkspace.shared.open(url)
        }
    }

    // MARK: - Helpers

    private static func allEnabledInputSourceIDs() -> [String] {
        guard let list = TISCreateInputSourceList(nil, false)?.takeRetainedValue() as? [TISInputSource] else {
            return []
        }
        return list.compactMap { stringProperty($0, kTISPropertyInputSourceID) }
    }

    private static func findInputSource(id: String, includeAllInstalled: Bool) -> TISInputSource? {
        let filter = [kTISPropertyInputSourceID: id] as CFDictionary
        guard let list = TISCreateInputSourceList(filter, includeAllInstalled)?.takeRetainedValue() as? [TISInputSource] else {
            return nil
        }
        return list.first
    }

    private static func stringProperty(_ source: TISInputSource, _ key: CFString) -> String? {
        guard let ptr = TISGetInputSourceProperty(source, key) else { return nil }
        return Unmanaged<CFString>.fromOpaque(ptr).takeUnretainedValue() as String
    }

    private static func boolProperty(_ source: TISInputSource, _ key: CFString) -> Bool {
        guard let ptr = TISGetInputSourceProperty(source, key) else { return false }
        return Unmanaged<CFBoolean>.fromOpaque(ptr).takeUnretainedValue() == kCFBooleanTrue
    }
}
