import Foundation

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
    VoiceMoreApp.main()
}
