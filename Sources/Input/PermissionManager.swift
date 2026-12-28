import AppKit
import ApplicationServices
import AVFoundation
import Darwin
import Foundation

enum SystemAudioCaptureStatus: Equatable, Sendable {
    case granted
    case denied
    case notDetermined
}

struct PermissionStatus: Equatable, Sendable {
    var microphone: Bool
    var accessibility: Bool
    var inputMonitoring: Bool
    var systemAudioCapture: Bool = false

    /// Core permissions required for dictation & global shortcuts (system audio reference is optional).
    var allGranted: Bool {
        microphone && accessibility && inputMonitoring
    }
}

@MainActor
enum PermissionManager {
    private nonisolated static let tccFrameworkPath = "/System/Library/PrivateFrameworks/TCC.framework/Versions/A/TCC"
    private nonisolated static let audioCaptureServiceName = "kTCCServiceAudioCapture"

    static func currentStatus() -> PermissionStatus {
        let mic = AVCaptureDevice.authorizationStatus(for: .audio) == .authorized
        let ax = AXIsProcessTrusted()
        let input = CGPreflightListenEventAccess()
        let sysAudio = systemAudioCaptureStatus() == .granted
        return PermissionStatus(
            microphone: mic,
            accessibility: ax,
            inputMonitoring: input,
            systemAudioCapture: sysAudio
        )
    }

    /// Non-prompting preflight check for macOS "System Audio Recording Only" (`kTCCServiceAudioCapture`).
    nonisolated static func systemAudioCaptureStatus() -> SystemAudioCaptureStatus {
        typealias PreflightFn = @convention(c) (CFString, CFDictionary?) -> Int32
        guard let handle = dlopen(tccFrameworkPath, RTLD_LAZY),
              let sym = dlsym(handle, "TCCAccessPreflight") else {
            return .notDetermined
        }
        let preflight = unsafeBitCast(sym, to: PreflightFn.self)
        switch preflight(audioCaptureServiceName as CFString, nil) {
        case 0: return .granted
        case 1: return .denied
        default: return .notDetermined
        }
    }

    /// Requests macOS "System Audio Recording Only" permission if not yet determined, or opens
    /// System Settings when previously denied. Invokes `completion` with the updated grant state.
    static func requestSystemAudioCapture(completion: @escaping @Sendable (Bool) -> Void) {
        switch systemAudioCaptureStatus() {
        case .granted:
            completion(true)
            return
        case .denied:
            openSystemSettings("x-apple.systempreferences:com.apple.preference.security?Privacy_AudioCapture")
            completion(false)
            return
        case .notDetermined:
            break
        }

        typealias RequestFn = @convention(c) (CFString, CFDictionary?, @escaping @convention(block) (Bool) -> Void) -> Void
        if let handle = dlopen(tccFrameworkPath, RTLD_LAZY),
           let sym = dlsym(handle, "TCCAccessRequest") {
            let request = unsafeBitCast(sym, to: RequestFn.self)
            request(audioCaptureServiceName as CFString, nil) { granted in
                completion(granted)
            }
            return
        }

        // Fallback if TCCAccessRequest symbol is unavailable
        let ok = SystemAudioTap.requestOrVerifyAccess()
        completion(ok)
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
