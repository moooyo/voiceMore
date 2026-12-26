import AppKit
import Carbon
import Foundation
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

@MainActor
enum InputSourceSwitcher {
    private static var pendingRestoreID: String?

    static func currentInputSourceID() -> String? {
        guard let source = TISCopyCurrentKeyboardInputSource()?.takeRetainedValue() else {
            return nil
        }
        return stringProperty(source, kTISPropertyInputSourceID)
    }

    static func recordRestoreTargetIfNeeded(_ id: String?) {
        guard let id, id != IMEBridge.imeInputSourceID, id != IMEBridge.imeBundleID else {
            return
        }
        pendingRestoreID = id
    }

    static func clearRestoreTarget() {
        pendingRestoreID = nil
    }

    static func restoreIfNeededSynchronously() {
        guard let id = pendingRestoreID else { return }
        pendingRestoreID = nil
        selectInputSourceSynchronously(id: id)
    }

    /// Returns the first enabled selectable keyboard input source other than VoiceMoreIME.
    static func fallbackNonVoiceMoreInputSourceID() -> String? {
        let filter = [kTISPropertyInputSourceCategory: kTISCategoryKeyboardInputSource] as CFDictionary
        guard let list = TISCreateInputSourceList(filter, false)?.takeRetainedValue() as? [TISInputSource] else {
            return nil
        }
        for source in list {
            guard boolProperty(source, kTISPropertyInputSourceIsSelectCapable),
                  let id = stringProperty(source, kTISPropertyInputSourceID),
                  id != IMEBridge.imeInputSourceID,
                  id != IMEBridge.imeBundleID else {
                continue
            }
            return id
        }
        return nil
    }

    static func isSecureInputActive() -> Bool {
        IsSecureEventInputEnabled()
    }

    static func status() -> IMEInstallStatus {
        guard FileManager.default.fileExists(atPath: IMEBridge.installedIMEURL.path) else {
            return .notInstalled
        }
        if isInputSourceEnabled(id: IMEBridge.imeInputSourceID) {
            return .enabled
        }
        _ = TISRegisterInputSource(IMEBridge.installedIMEURL as CFURL)
        if isInputSourceEnabled(id: IMEBridge.imeInputSourceID) {
            return .enabled
        }
        return .installedDisabled
    }

    /// Re-registers and re-enables VoiceMoreIME.app in TIS if macOS cleared its ephemeral
    /// in-session enabled state (for example after rebuilding or replacing the bundle on disk).
    @discardableResult
    static func ensureRegisteredAndEnabled() -> IMEInstallStatus {
        let url = IMEBridge.installedIMEURL
        guard FileManager.default.fileExists(atPath: url.path) else {
            return .notInstalled
        }
        if isInputSourceEnabled(id: IMEBridge.imeInputSourceID) {
            return .enabled
        }

        let regStatus = TISRegisterInputSource(url as CFURL)
        if regStatus != noErr {
            tisLogger.notice("TISRegisterInputSource returned \(regStatus)")
        }

        var enabledNow = isInputSourceEnabled(id: IMEBridge.imeInputSourceID)
        if !enabledNow, let source = findInputSource(id: IMEBridge.imeInputSourceID, includeAllInstalled: true) {
            let enableStatus = TISEnableInputSource(source)
            tisLogger.notice("TISEnableInputSource(\(IMEBridge.imeInputSourceID, privacy: .public)) -> \(enableStatus)")
            enabledNow = isInputSourceEnabled(id: IMEBridge.imeInputSourceID)
                || (enableStatus == noErr && boolProperty(source, kTISPropertyInputSourceIsSelectCapable))
        }
        return enabledNow ? .enabled : .installedDisabled
    }

    /// Ensures VoiceMoreIME is registered, enabled, and running in the background so the first dictation has zero cold-start delay.
    static func warmUpIMEIfInstalled() {
        guard ensureRegisteredAndEnabled().isReady else { return }
        guard NSRunningApplication.runningApplications(withBundleIdentifier: IMEBridge.imeBundleID).isEmpty else {
            return
        }
        let imeURL = IMEBridge.installedIMEURL
        let config = NSWorkspace.OpenConfiguration()
        config.activates = false
        config.hides = true
        NSWorkspace.shared.openApplication(at: imeURL, configuration: config) { _, _ in }
    }

    static func isInputSourceEnabled(id: String) -> Bool {
        guard let source = findInputSource(id: id, includeAllInstalled: false) else {
            return false
        }
        return boolProperty(source, kTISPropertyInputSourceIsEnabled)
            && boolProperty(source, kTISPropertyInputSourceIsSelectCapable)
    }

    /// Copies the bundled VoiceMoreIME.app into ~/Library/Input Methods/, registers it with TIS,
    /// and attempts to enable it immediately.
    @discardableResult
    static func installAndEnableBundledIME() -> IMEInstallStatus {
        let destURL = IMEBridge.installedIMEURL
        let fm = FileManager.default

        if let bundledURL = Bundle.main.resourceURL?.appendingPathComponent(IMEBridge.imeAppName),
           fm.fileExists(atPath: bundledURL.path) {
            do {
                let parentDir = destURL.deletingLastPathComponent()
                try fm.createDirectory(at: parentDir, withIntermediateDirectories: true)
                if fm.fileExists(atPath: destURL.path) {
                    try fm.removeItem(at: destURL)
                }
                try fm.copyItem(at: bundledURL, to: destURL)
            } catch {
                tisLogger.error("Failed to copy bundled IME: \(error.localizedDescription, privacy: .public)")
            }
        }

        guard fm.fileExists(atPath: destURL.path) else {
            return .notInstalled
        }

        let regStatus = TISRegisterInputSource(destURL as CFURL)
        if regStatus != noErr {
            tisLogger.warning("TISRegisterInputSource returned \(regStatus)")
        }

        // Enable both parent bundle input source (if present) and the dictation mode.
        for candidateID in [IMEBridge.imeBundleID, IMEBridge.imeInputSourceID] {
            if let source = findInputSource(id: candidateID, includeAllInstalled: true) {
                let enableStatus = TISEnableInputSource(source)
                tisLogger.info("TISEnableInputSource(\(candidateID, privacy: .public)) -> \(enableStatus)")
            }
        }

        return status()
    }

    /// Selects a keyboard input source by ID, retrying briefly for CJK input methods that switch asynchronously.
    @discardableResult
    static func selectInputSource(id: String) async -> Bool {
        if currentInputSourceID() == id {
            return true
        }

        var source = findInputSource(id: id, includeAllInstalled: false)
        if source == nil && id == IMEBridge.imeInputSourceID {
            if ensureRegisteredAndEnabled().isReady {
                source = findInputSource(id: id, includeAllInstalled: false)
                    ?? findInputSource(id: id, includeAllInstalled: true)
            }
        }
        guard let source else {
            tisLogger.notice("Input source not found or not enabled: \(id, privacy: .public)")
            return false
        }

        for attempt in 0..<3 {
            let err = TISSelectInputSource(source)
            if err != noErr {
                tisLogger.notice("TISSelectInputSource(\(id, privacy: .public)) attempt \(attempt) returned \(err)")
            }
            if currentInputSourceID() == id {
                return true
            }
            let delayMs = attempt == 0 ? 45 : 75
            try? await Task.sleep(for: .milliseconds(delayMs))
            if currentInputSourceID() == id {
                return true
            }
        }
        let finalID = currentInputSourceID() ?? "<nil>"
        tisLogger.notice("Input source switch check mismatch: wanted=\(id, privacy: .public) got=\(finalID, privacy: .public)")
        return finalID == id
    }

    /// Synchronous best-effort restore used on app termination.
    static func selectInputSourceSynchronously(id: String) {
        guard currentInputSourceID() != id,
              let source = findInputSource(id: id, includeAllInstalled: false) else {
            return
        }
        _ = TISSelectInputSource(source)
    }

    static func openInputSourcesSettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.Keyboard-Settings.extension") {
            NSWorkspace.shared.open(url)
        }
    }

    // MARK: - Helpers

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
