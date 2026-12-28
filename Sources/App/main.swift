import Carbon
import Foundation

if CommandLine.arguments.contains("--register-ime") {
    let url = IMEBridge.installedIMEURL
    if FileManager.default.fileExists(atPath: url.path) {
        let prefsUpdated = InputSourceSwitcher.ensurePaletteEnabledInPreferences()
        _ = TISRegisterInputSource(url as CFURL)
        if prefsUpdated {
            InputSourceSwitcher.postInputSourcesChangedNotifications()
        }
    }
    exit(0)
}

if CommandLine.arguments.contains("--benchmark") {
    // Unbuffer stdout so CLI progress prints immediately when redirected.
    setbuf(stdout, nil)
    setbuf(stderr, nil)

    Task {
        do {
            try await BenchmarkRunner.run()
            exit(0)
        } catch {
            fputs("Benchmark failed: \(error.localizedDescription)\n", stderr)
            exit(1)
        }
    }
    // Keep the main queue / MainActor alive for async callbacks (e.g. Hub download progress).
    dispatchMain()
} else {
    if ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] == nil {
        InputSourceSwitcher.prewarmRegistrationOutOfProcessIfInstalled()
    }
    VoiceMoreApp.main()
}
