import Cocoa
import InputMethodKit

MainActor.assumeIsolated {
    // Disable App Nap and RunningBoard background throttling so first-ever activation
    // nudges from newly launched apps execute in ~15ms instead of stalling 400ms+ waking up.
    let latencyActivity = ProcessInfo.processInfo.beginActivity(
        options: [.userInitiatedAllowingIdleSystemSleep, .latencyCritical],
        reason: "VoiceMoreIME low-latency dictation bridge"
    )
    let app = NSApplication.shared
    app.setActivationPolicy(.accessory)
    let bundleID = Bundle.main.bundleIdentifier ?? IMEBridge.imeBundleID
    let server = IMKServer(name: IMEBridge.connectionName, bundleIdentifier: bundleID)
    IMEBridgeCoordinator.shared.start()
    withExtendedLifetime((server, latencyActivity)) {
        app.run()
    }
}
