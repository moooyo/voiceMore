import Cocoa
import InputMethodKit

MainActor.assumeIsolated {
    // Disable App Nap so palette IMK attachments respond immediately without holding
    // permanent .latencyCritical timer assertions while idle.
    let latencyActivity = ProcessInfo.processInfo.beginActivity(
        options: [.userInitiatedAllowingIdleSystemSleep],
        reason: "VoiceMoreIME low-latency dictation bridge"
    )
    let app = NSApplication.shared
    // Non-keyboard palette helper must never show a Dock icon or steal activation.
    app.setActivationPolicy(.accessory)
    let bundleID = Bundle.main.bundleIdentifier ?? IMEBridge.imeBundleID
    let connectionName = (Bundle.main.object(forInfoDictionaryKey: "InputMethodConnectionName") as? String)
        ?? IMEBridge.connectionName
    let server = IMKServer(name: connectionName, bundleIdentifier: bundleID)
    IMEBridgeCoordinator.shared.start()
    withExtendedLifetime((server, latencyActivity)) {
        app.run()
    }
}
