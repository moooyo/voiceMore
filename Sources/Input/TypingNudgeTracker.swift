import Foundation

/// Privacy-safe typing burst detector that tracks only timestamps of regular keystrokes
/// (never characters or key codes) to suggest switching to voice dictation after sustained typing.
struct TypingNudgeTracker: Sendable {
    static let excludedBundles: Set<String> = [
        "com.apple.Terminal",
        "com.googlecode.iterm2",
        "com.mitchellh.ghostty",
        "dev.warp.Warp-Stable",
        "net.kovidgoyal.kitty",
        "org.alacritty",
        "com.1password.1password",
        "com.bitwarden.desktop"
    ]

    let burstKeystrokeThreshold: Int
    let burstWindowSeconds: TimeInterval
    let maxPauseSeconds: TimeInterval
    let cooldownSeconds: TimeInterval
    let maxNudgesPerDay: Int

    private var recentTimestamps: [TimeInterval] = []
    private var lastKeystrokeAt: TimeInterval?
    private var lastNudgeAt: TimeInterval?
    private var nudgesShownToday: Int = 0
    private var lastNudgeDayStart: Date?

    init(
        burstKeystrokeThreshold: Int = 45,
        burstWindowSeconds: TimeInterval = 25.0,
        maxPauseSeconds: TimeInterval = 3.0,
        cooldownSeconds: TimeInterval = 1800.0,
        maxNudgesPerDay: Int = 3
    ) {
        self.burstKeystrokeThreshold = burstKeystrokeThreshold
        self.burstWindowSeconds = burstWindowSeconds
        self.maxPauseSeconds = maxPauseSeconds
        self.cooldownSeconds = cooldownSeconds
        self.maxNudgesPerDay = maxNudgesPerDay
    }

    mutating func resetBurst() {
        recentTimestamps.removeAll(keepingCapacity: true)
        lastKeystrokeAt = nil
    }

    /// Records a regular non-command keystroke timestamp and returns `true` if a gentle nudge should appear.
    mutating func recordTypingKeystroke(
        at uptime: TimeInterval,
        bundleID: String,
        wallClock: Date = Date(),
        calendar: Calendar = .current
    ) -> Bool {
        guard !Self.excludedBundles.contains(bundleID) else {
            resetBurst()
            return false
        }

        if let last = lastKeystrokeAt, (uptime - last) > maxPauseSeconds {
            recentTimestamps.removeAll(keepingCapacity: true)
        }
        lastKeystrokeAt = uptime
        recentTimestamps.append(uptime)

        let windowCutoff = uptime - burstWindowSeconds
        while let first = recentTimestamps.first, first < windowCutoff {
            recentTimestamps.removeFirst()
        }

        guard recentTimestamps.count >= burstKeystrokeThreshold else {
            return false
        }

        let dayStart = calendar.startOfDay(for: wallClock)
        if lastNudgeDayStart != dayStart {
            lastNudgeDayStart = dayStart
            nudgesShownToday = 0
        }

        guard nudgesShownToday < maxNudgesPerDay else {
            resetBurst()
            return false
        }

        if let lastNudgeAt, (uptime - lastNudgeAt) < cooldownSeconds {
            resetBurst()
            return false
        }

        lastNudgeAt = uptime
        nudgesShownToday += 1
        resetBurst()
        return true
    }
}
