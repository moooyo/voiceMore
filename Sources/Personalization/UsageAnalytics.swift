import Foundation

struct AppUsageSummary: Identifiable, Equatable, Sendable {
    let appName: String
    let count: Int
    var id: String { appName }
}

struct UsageStatistics: Equatable, Sendable {
    let totalDictations: Int
    let totalWords: Int
    let todayWords: Int
    let totalAudioSeconds: Double
    let averageWPM: Int
    let estimatedTimeSavedSeconds: Double
    let currentStreakDays: Int
    let topApps: [AppUsageSummary]

    static let empty = UsageStatistics(
        totalDictations: 0,
        totalWords: 0,
        todayWords: 0,
        totalAudioSeconds: 0,
        averageWPM: 0,
        estimatedTimeSavedSeconds: 0,
        currentStreakDays: 0,
        topApps: []
    )

    var formattedTimeSaved: String {
        let totalMinutes = Int((estimatedTimeSavedSeconds / 60.0).rounded())
        if totalMinutes < 1 {
            let secs = Int(estimatedTimeSavedSeconds.rounded())
            return String(localized: "\(secs)s")
        }
        if totalMinutes < 60 {
            return String(localized: "\(totalMinutes)m")
        }
        let hours = totalMinutes / 60
        let remMin = totalMinutes % 60
        if remMin == 0 {
            return String(localized: "\(hours)h")
        }
        return String(localized: "\(hours)h \(remMin)m")
    }
}

/// Computes local productivity analytics from SQLite dictation history with CJK-aware word counting.
enum UsageAnalytics {
    /// Conservative baseline QWERTY typing speed used for time-saved estimation.
    static let baselineTypingWPM: Double = 45.0

    static func compute(
        from records: [DictationRecord],
        now: Date = Date(),
        calendar: Calendar = .current
    ) -> UsageStatistics {
        guard !records.isEmpty else { return .empty }

        var totalWords = 0
        var todayWords = 0
        var totalAudioSeconds = 0.0
        var appCounts: [String: Int] = [:]
        var activeDays: Set<Date> = []

        let startOfToday = calendar.startOfDay(for: now)

        for rec in records {
            let words = countWords(in: rec.finalText)
            totalWords += words
            totalAudioSeconds += max(0, rec.audioDurationSeconds)

            let day = calendar.startOfDay(for: rec.createdAt)
            activeDays.insert(day)
            if day == startOfToday {
                todayWords += words
            }

            if !rec.appName.isEmpty && rec.appName != "Unknown" {
                appCounts[rec.appName, default: 0] += 1
            }
        }

        let speakingMinutes = totalAudioSeconds / 60.0
        let averageWPM: Int
        if speakingMinutes > 0.01 && totalWords > 0 {
            averageWPM = min(450, max(1, Int((Double(totalWords) / speakingMinutes).rounded())))
        } else {
            averageWPM = 0
        }

        let estimatedTypingSeconds = (Double(totalWords) / baselineTypingWPM) * 60.0
        let timeSavedSeconds = max(0, estimatedTypingSeconds - totalAudioSeconds)

        let streak = computeStreak(activeDays: activeDays, startOfToday: startOfToday, calendar: calendar)
        let topApps = appCounts
            .map { AppUsageSummary(appName: $0.key, count: $0.value) }
            .sorted { lhs, rhs in
                if lhs.count != rhs.count { return lhs.count > rhs.count }
                return lhs.appName < rhs.appName
            }
            .prefix(3)

        return UsageStatistics(
            totalDictations: records.count,
            totalWords: totalWords,
            todayWords: todayWords,
            totalAudioSeconds: totalAudioSeconds,
            averageWPM: averageWPM,
            estimatedTimeSavedSeconds: timeSavedSeconds,
            currentStreakDays: streak,
            topApps: Array(topApps)
        )
    }

    /// Counts CJK ideographs individually and contiguous Latin/numeric tokens as words.
    static func countWords(in text: String) -> Int {
        var count = 0
        var inLatinToken = false

        for scalar in text.unicodeScalars {
            if isCJK(scalar) {
                if inLatinToken {
                    count += 1
                    inLatinToken = false
                }
                count += 1
            } else if CharacterSet.alphanumerics.contains(scalar) {
                inLatinToken = true
            } else {
                if inLatinToken {
                    count += 1
                    inLatinToken = false
                }
            }
        }
        if inLatinToken {
            count += 1
        }
        return count
    }

    private static func computeStreak(
        activeDays: Set<Date>,
        startOfToday: Date,
        calendar: Calendar
    ) -> Int {
        guard !activeDays.isEmpty else { return 0 }
        var cursor: Date
        if activeDays.contains(startOfToday) {
            cursor = startOfToday
        } else if let yesterday = calendar.date(byAdding: .day, value: -1, to: startOfToday),
                  activeDays.contains(yesterday) {
            cursor = yesterday
        } else {
            return 0
        }

        var streak = 0
        while activeDays.contains(cursor) {
            streak += 1
            guard let prev = calendar.date(byAdding: .day, value: -1, to: cursor) else { break }
            cursor = prev
        }
        return streak
    }

    private static func isCJK(_ scalar: Unicode.Scalar) -> Bool {
        switch scalar.value {
        case 0x3400...0x4DBF,
             0x4E00...0x9FFF,
             0xF900...0xFAFF,
             0x3040...0x30FF,
             0xAC00...0xD7AF:
            return true
        default:
            return false
        }
    }
}
