import Cocoa
import InputMethodKit

MainActor.assumeIsolated {
    // Disable App Nap and RunningBoard background throttling so palette IMK attachments
    // execute immediately without waking from background suspension.
    let latencyActivity = ProcessInfo.processInfo.beginActivity(
        options: [.userInitiatedAllowingIdleSystemSleep, .latencyCritical],
        reason: "VoiceMoreIME low-latency dictation bridge"
    )
    let app = NSApplication.shared
    // Non-keyboard palette helper must never steal activation or show UI chrome.
    app.setActivationPolicy(.prohibited)
    let bundleID = Bundle.main.bundleIdentifier ?? IMEBridge.imeBundleID
    let connectionName = (Bundle.main.object(forInfoDictionaryKey: "InputMethodConnectionName") as? String)
        ?? IMEBridge.connectionName
    let server = IMKServer(name: connectionName, bundleIdentifier: bundleID)
    IMEBridgeCoordinator.shared.start()
    withExtendedLifetime((server, latencyActivity)) {
        app.run()
    }
}
