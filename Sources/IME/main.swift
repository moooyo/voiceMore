import Cocoa
import InputMethodKit

MainActor.assumeIsolated {
    let app = NSApplication.shared
    app.setActivationPolicy(.accessory)
    let bundleID = Bundle.main.bundleIdentifier ?? IMEBridge.imeBundleID
    let server = IMKServer(name: IMEBridge.connectionName, bundleIdentifier: bundleID)
    IMEBridgeCoordinator.shared.start()
    withExtendedLifetime(server) {
        app.run()
    }
}
