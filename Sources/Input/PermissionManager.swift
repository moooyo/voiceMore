import AppKit
import ApplicationServices
import AVFoundation
import Foundation

struct PermissionStatus: Equatable, Sendable {
    var microphone: Bool
    var accessibility: Bool
    var inputMonitoring: Bool

    var allGranted: Bool {
        microphone && accessibility && inputMonitoring
    }
}

@MainActor
enum PermissionManager {
    static func currentStatus() -> PermissionStatus {
        let mic = AVCaptureDevice.authorizationStatus(for: .audio) == .authorized
        let ax = AXIsProcessTrusted()
        let input = CGPreflightListenEventAccess()
        return PermissionStatus(microphone: mic, accessibility: ax, inputMonitoring: input)
    }

    static func requestMicrophone() async -> Bool {
        let status = AVCaptureDevice.authorizationStatus(for: .audio)
        switch status {
        case .authorized:
            return true
        case .notDetermined:
            return await AVCaptureDevice.requestAccess(for: .audio)
        default:
            openSystemSettings("x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone")
            return false
        }
    }

    static func requestAccessibility() {
        let options = ["AXTrustedCheckOptionPrompt": true] as CFDictionary
        _ = AXIsProcessTrustedWithOptions(options)
        openSystemSettings("x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility")
    }

    static func requestInputMonitoring() {
        _ = CGRequestListenEventAccess()
        openSystemSettings("x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent")
    }

    static func openKeyboardGlobeSettings() {
        openSystemSettings("x-apple.systempreferences:com.apple.Keyboard-Settings.extension")
    }

    private static func openSystemSettings(_ urlString: String) {
        if let url = URL(string: urlString) {
            NSWorkspace.shared.open(url)
        }
    }
}
