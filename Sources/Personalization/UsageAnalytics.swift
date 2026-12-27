import Foundation

struct AppUsageSummary: Identifiable, Equatable, Sendable {
    let appName: String
    let bundleID: String
    let count: Int
    var id: String { appName }

    init(appName: String, bundleID: String = "", count: Int) {
        self.appName = appName
        self.bundleID = bundleID
        self.count = count
    }
}

struct DailyWordCount: Identifiable, Equatable, Sendable {
    let date: Date
    let words: Int
    var id: Date { date }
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
    let dailyWords30: [DailyWordCount]

    init(
        totalDictations: Int,
        totalWords: Int,
        todayWords: Int,
        totalAudioSeconds: Double,
        averageWPM: Int,
        estimatedTimeSavedSeconds: Double,
        currentStreakDays: Int,
        topApps: [AppUsageSummary],
        dailyWords30: [DailyWordCount] = []
    ) {
        self.totalDictations = totalDictations
        self.totalWords = totalWords
        self.todayWords = todayWords
        self.totalAudioSeconds = totalAudioSeconds
        self.averageWPM = averageWPM
        self.estimatedTimeSavedSeconds = estimatedTimeSavedSeconds
        self.currentStreakDays = currentStreakDays
        self.topApps = topApps
        self.dailyWords30 = dailyWords30
    }

    static let empty = UsageStatistics(
        totalDictations: 0,
        totalWords: 0,
        todayWords: 0,
        totalAudioSeconds: 0,
        averageWPM: 0,
        estimatedTimeSavedSeconds: 0,
        currentStreakDays: 0,
        topApps: [],
        dailyWords30: []
    )

    static func formatTimeSaved(_ seconds: Double) -> String {
        let totalMinutes = max(0, Int((seconds / 60.0).rounded()))
        if totalMinutes < 60 {
            return String(localized: "overview.minutes", defaultValue: "\(totalMinutes) min")
        }
        let hours = totalMinutes / 60
        let remMin = totalMinutes % 60
        return String(localized: "overview.hoursMinutes", defaultValue: "\(hours) hr \(remMin) min")
    }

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
        let rows = records.filter { !$0.isUnrecognized && !$0.finalText.isEmpty }.map {
            DatabaseStore.AnalyticsHistoryRow(
                createdAt: $0.createdAt,
                finalText: $0.finalText,
                audioDurationSeconds: $0.audioDurationSeconds,
                appName: $0.appName,
                bundleID: $0.bundleID
            )
        }
        return compute(fromRows: rows, now: now, calendar: calendar)
    }

    static func compute(
        fromRows rows: [DatabaseStore.AnalyticsHistoryRow],
        now: Date = Date(),
        calendar: Calendar = .current
    ) -> UsageStatistics {
        let validRows = rows.filter { $0.wordCount >= 0 || !$0.finalText.isEmpty }
        guard !validRows.isEmpty else {
            return UsageStatistics(
                totalDictations: 0,
                totalWords: 0,
                todayWords: 0,
                totalAudioSeconds: 0,
                averageWPM: 0,
                estimatedTimeSavedSeconds: 0,
                currentStreakDays: 0,
                topApps: [],
                dailyWords30: dailyWords(fromRows: [], days: 30, now: now, calendar: calendar)
            )
        }

        var totalWords = 0
        var todayWords = 0
        var totalAudioSeconds = 0.0
        var appCounts: [String: (count: Int, bundleID: String)] = [:]
        var activeDays: Set<Date> = []
        var dailyBucket30: [Date: Int] = [:]

        let startOfToday = calendar.startOfDay(for: now)
        let dailyDays = 30
        let earliest30Day = calendar.date(byAdding: .day, value: -(dailyDays - 1), to: startOfToday)
            .map { calendar.startOfDay(for: $0) }

        for rec in validRows {
            let words = rec.wordCount >= 0 ? rec.wordCount : countWords(in: rec.finalText)
            totalWords += words
            totalAudioSeconds += max(0, rec.audioDurationSeconds)

            let day = calendar.startOfDay(for: rec.createdAt)
            activeDays.insert(day)
            if day == startOfToday {
                todayWords += words
            }
            if let earliest30Day, day >= earliest30Day && day <= startOfToday {
                dailyBucket30[day, default: 0] += words
            }

            if !rec.appName.isEmpty && rec.appName != "Unknown" {
                let prev = appCounts[rec.appName]
                let bundle = !rec.bundleID.isEmpty ? rec.bundleID : (prev?.bundleID ?? "")
                appCounts[rec.appName] = ((prev?.count ?? 0) + 1, bundle)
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
            .map { AppUsageSummary(appName: $0.key, bundleID: $0.value.bundleID, count: $0.value.count) }
            .sorted { lhs, rhs in
                if lhs.count != rhs.count { return lhs.count > rhs.count }
                return lhs.appName < rhs.appName
            }
            .prefix(4)

        let daily30 = buildDailySeries(
            bucket: dailyBucket30,
            earliestDay: earliest30Day,
            days: dailyDays,
            calendar: calendar
        )

        return UsageStatistics(
            totalDictations: validRows.count,
            totalWords: totalWords,
            todayWords: todayWords,
            totalAudioSeconds: totalAudioSeconds,
            averageWPM: averageWPM,
            estimatedTimeSavedSeconds: timeSavedSeconds,
            currentStreakDays: streak,
            topApps: Array(topApps),
            dailyWords30: daily30
        )
    }

    static func dailyWords(
        from records: [DictationRecord],
        days: Int,
        now: Date = Date(),
        calendar: Calendar = .current
    ) -> [DailyWordCount] {
        let rows = records.filter { !$0.isUnrecognized && !$0.finalText.isEmpty }.map {
            DatabaseStore.AnalyticsHistoryRow(
                createdAt: $0.createdAt,
                finalText: $0.finalText,
                audioDurationSeconds: $0.audioDurationSeconds,
                appName: $0.appName,
                bundleID: $0.bundleID
            )
        }
        return dailyWords(fromRows: rows, days: days, now: now, calendar: calendar)
    }

    static func dailyWords(
        fromRows rows: [DatabaseStore.AnalyticsHistoryRow],
        days: Int,
        now: Date = Date(),
        calendar: Calendar = .current
    ) -> [DailyWordCount] {
        guard days > 0 else { return [] }
        let startOfToday = calendar.startOfDay(for: now)
        guard let rawEarliest = calendar.date(byAdding: .day, value: -(days - 1), to: startOfToday) else {
            return []
        }
        let earliestDay = calendar.startOfDay(for: rawEarliest)

        var bucket: [Date: Int] = [:]
        for row in rows where row.wordCount >= 0 || !row.finalText.isEmpty {
            let day = calendar.startOfDay(for: row.createdAt)
            if day >= earliestDay && day <= startOfToday {
                let words = row.wordCount >= 0 ? row.wordCount : countWords(in: row.finalText)
                bucket[day, default: 0] += words
            }
        }

        return buildDailySeries(
            bucket: bucket,
            earliestDay: earliestDay,
            days: days,
            calendar: calendar
        )
    }

    private static func buildDailySeries(
        bucket: [Date: Int],
        earliestDay: Date?,
        days: Int,
        calendar: Calendar
    ) -> [DailyWordCount] {
        guard days > 0, let earliestDay else { return [] }
        var result: [DailyWordCount] = []
        result.reserveCapacity(days)
        for offset in 0..<days {
            guard let rawDay = calendar.date(byAdding: .day, value: offset, to: earliestDay) else { continue }
            let day = calendar.startOfDay(for: rawDay)
            result.append(DailyWordCount(date: day, words: bucket[day] ?? 0))
        }
        return result
    }

    static func estimatedTimeSavedSeconds(words: Int, averageWPM: Int) -> Double {
        guard words > 0 else { return 0 }
        let speakingWPM = max(Double(averageWPM > 0 ? averageWPM : 150), baselineTypingWPM + 1)
        let typingSec = (Double(words) / baselineTypingWPM) * 60.0
        let speakingSec = (Double(words) / speakingWPM) * 60.0
        return max(0, typingSec - speakingSec)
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
        } else if let rawYesterday = calendar.date(byAdding: .day, value: -1, to: startOfToday) {
            let yesterday = calendar.startOfDay(for: rawYesterday)
            guard activeDays.contains(yesterday) else { return 0 }
            cursor = yesterday
        } else {
            return 0
        }

        var streak = 0
        while activeDays.contains(cursor) {
            streak += 1
            guard let rawPrev = calendar.date(byAdding: .day, value: -1, to: cursor) else { break }
            cursor = calendar.startOfDay(for: rawPrev)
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
