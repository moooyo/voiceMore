using System.Text;
using VoiceMore.Core.Models;
using VoiceMore.Core.Storage;

namespace VoiceMore.Core.Personalization;

/// <summary>
/// Computes local productivity analytics from dictation history with CJK-aware word counting
/// and DST-safe local calendar streak calculation.
/// </summary>
public static class UsageAnalytics
{
    /// <summary>Conservative baseline QWERTY typing speed used for time-saved estimation.</summary>
    public const double BaselineTypingWpm = 45.0;

    /// <summary>
    /// Counts CJK ideographs/kana/hangul individually and contiguous alphanumeric tokens as single words.
    /// Called by <c>Storage/DatabaseStore.cs</c> when persisting <c>word_count</c>.
    /// </summary>
    public static int CountWords(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        int count = 0;
        bool inLatinToken = false;

        foreach (Rune scalar in text.EnumerateRunes())
        {
            if (IsCjk(scalar))
            {
                if (inLatinToken)
                {
                    count++;
                    inLatinToken = false;
                }

                count++;
            }
            else if (Rune.IsLetterOrDigit(scalar))
            {
                inLatinToken = true;
            }
            else if (inLatinToken)
            {
                count++;
                inLatinToken = false;
            }
        }

        if (inLatinToken)
        {
            count++;
        }

        return count;
    }

    public static UsageStatistics Compute(
        IEnumerable<DictationRecord> records,
        DateTimeOffset? now = null,
        TimeZoneInfo? timeZone = null,
        int rangeDays = 30)
    {
        ArgumentNullException.ThrowIfNull(records);

        List<AnalyticsHistoryRow> rows = [];
        foreach (DictationRecord rec in records)
        {
            if (!rec.IsUnrecognized && (rec.WordCount >= 0 || !string.IsNullOrEmpty(rec.FinalText)))
            {
                rows.Add(new AnalyticsHistoryRow(
                    rec.CreatedAt,
                    rec.FinalText,
                    rec.WordCount,
                    rec.AudioDurationSeconds,
                    rec.AppName,
                    rec.BundleId));
            }
        }

        return Compute(rows, now, timeZone, rangeDays);
    }

    public static UsageStatistics Compute(
        IEnumerable<AnalyticsHistoryRow> rows,
        DateTimeOffset? now = null,
        TimeZoneInfo? timeZone = null,
        int rangeDays = 30)
    {
        ArgumentNullException.ThrowIfNull(rows);

        DateTimeOffset referenceNow = now ?? DateTimeOffset.UtcNow;
        TimeZoneInfo tz = timeZone ?? TimeZoneInfo.Local;
        int effectiveDays = rangeDays > 0 ? rangeDays : 30;
        DateOnly today = ToLocalDate(referenceNow, tz);
        DateOnly earliestDay = today.AddDays(-(effectiveDays - 1));

        List<AnalyticsHistoryRow> validRows = [];
        foreach (AnalyticsHistoryRow row in rows)
        {
            if (row.WordCount >= 0 || !string.IsNullOrEmpty(row.FinalText))
            {
                validRows.Add(row);
            }
        }

        if (validRows.Count == 0)
        {
            return new UsageStatistics(
                TotalDictations: 0,
                TotalWords: 0,
                TodayWords: 0,
                TotalAudioSeconds: 0.0,
                AverageWpm: 0,
                EstimatedTimeSavedSeconds: 0.0,
                CurrentStreakDays: 0,
                TopApps: [],
                DailyWords30: BuildDailySeries([], earliestDay, effectiveDays));
        }

        int totalWords = 0;
        int todayWords = 0;
        double totalAudioSeconds = 0.0;
        Dictionary<string, (int Count, string BundleId)> appCounts = new(StringComparer.Ordinal);
        HashSet<DateOnly> activeDays = [];
        Dictionary<DateOnly, int> dailyBucket = [];

        foreach (AnalyticsHistoryRow rec in validRows)
        {
            int words = rec.WordCount >= 0 ? rec.WordCount : CountWords(rec.FinalText);
            totalWords += words;
            totalAudioSeconds += Math.Max(0.0, rec.AudioDurationSeconds);

            DateOnly day = ToLocalDate(rec.CreatedAt, tz);
            activeDays.Add(day);
            if (day == today)
            {
                todayWords += words;
            }

            if (day >= earliestDay && day <= today)
            {
                dailyBucket[day] = dailyBucket.TryGetValue(day, out int prev) ? prev + words : words;
            }

            if (!string.IsNullOrEmpty(rec.AppName) && !string.Equals(rec.AppName, "Unknown", StringComparison.Ordinal))
            {
                if (appCounts.TryGetValue(rec.AppName, out (int Count, string BundleId) existing))
                {
                    string bundle = !string.IsNullOrEmpty(rec.BundleId) ? rec.BundleId : existing.BundleId;
                    appCounts[rec.AppName] = (existing.Count + 1, bundle);
                }
                else
                {
                    appCounts[rec.AppName] = (1, rec.BundleId ?? string.Empty);
                }
            }
        }

        double speakingMinutes = totalAudioSeconds / 60.0;
        int averageWpm = speakingMinutes > 0.01 && totalWords > 0
            ? Math.Clamp((int)Math.Round(totalWords / speakingMinutes, MidpointRounding.AwayFromZero), 1, 450)
            : 0;

        double estimatedTypingSeconds = (totalWords / BaselineTypingWpm) * 60.0;
        double timeSavedSeconds = Math.Max(0.0, estimatedTypingSeconds - totalAudioSeconds);

        int streak = ComputeStreak(activeDays, today);
        AppUsageSummary[] topApps = appCounts
            .Select(static kvp => new AppUsageSummary(kvp.Key, kvp.Value.BundleId, kvp.Value.Count))
            .OrderByDescending(static a => a.Count)
            .ThenBy(static a => a.AppName, StringComparer.Ordinal)
            .Take(4)
            .ToArray();

        IReadOnlyList<DailyWordCount> dailySeries = BuildDailySeries(dailyBucket, earliestDay, effectiveDays);

        return new UsageStatistics(
            TotalDictations: validRows.Count,
            TotalWords: totalWords,
            TodayWords: todayWords,
            TotalAudioSeconds: totalAudioSeconds,
            AverageWpm: averageWpm,
            EstimatedTimeSavedSeconds: timeSavedSeconds,
            CurrentStreakDays: streak,
            TopApps: topApps,
            DailyWords30: dailySeries);
    }

    public static IReadOnlyList<DailyWordCount> DailyWords(
        IEnumerable<DictationRecord> records,
        int days,
        DateTimeOffset? now = null,
        TimeZoneInfo? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(records);

        List<AnalyticsHistoryRow> rows = [];
        foreach (DictationRecord rec in records)
        {
            if (!rec.IsUnrecognized && (rec.WordCount >= 0 || !string.IsNullOrEmpty(rec.FinalText)))
            {
                rows.Add(new AnalyticsHistoryRow(
                    rec.CreatedAt,
                    rec.FinalText,
                    rec.WordCount,
                    rec.AudioDurationSeconds,
                    rec.AppName,
                    rec.BundleId));
            }
        }

        return DailyWords(rows, days, now, timeZone);
    }

    public static IReadOnlyList<DailyWordCount> DailyWords(
        IEnumerable<AnalyticsHistoryRow> rows,
        int days,
        DateTimeOffset? now = null,
        TimeZoneInfo? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (days <= 0)
        {
            return [];
        }

        DateTimeOffset referenceNow = now ?? DateTimeOffset.UtcNow;
        TimeZoneInfo tz = timeZone ?? TimeZoneInfo.Local;
        DateOnly today = ToLocalDate(referenceNow, tz);
        DateOnly earliestDay = today.AddDays(-(days - 1));

        Dictionary<DateOnly, int> bucket = [];
        foreach (AnalyticsHistoryRow row in rows)
        {
            if (row.WordCount < 0 && string.IsNullOrEmpty(row.FinalText))
            {
                continue;
            }

            DateOnly day = ToLocalDate(row.CreatedAt, tz);
            if (day >= earliestDay && day <= today)
            {
                int words = row.WordCount >= 0 ? row.WordCount : CountWords(row.FinalText);
                bucket[day] = bucket.TryGetValue(day, out int prev) ? prev + words : words;
            }
        }

        return BuildDailySeries(bucket, earliestDay, days);
    }

    public static IReadOnlyList<DailyWordCount> DailyWords30(
        IEnumerable<DictationRecord> records,
        DateTimeOffset? now = null,
        TimeZoneInfo? timeZone = null) =>
        DailyWords(records, days: 30, now: now, timeZone: timeZone);

    public static IReadOnlyList<DailyWordCount> DailyWords7(
        IEnumerable<DictationRecord> records,
        DateTimeOffset? now = null,
        TimeZoneInfo? timeZone = null) =>
        DailyWords(records, days: 7, now: now, timeZone: timeZone);

    /// <summary>
    /// Extracts the trailing 7-day zero-filled series from <paramref name="stats"/>.
    /// </summary>
    public static IReadOnlyList<DailyWordCount> GetDailyWords7(
        UsageStatistics stats,
        DateTimeOffset? now = null,
        TimeZoneInfo? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(stats);
        if (stats.DailyWords30.Count >= 7)
        {
            DailyWordCount[] slice = new DailyWordCount[7];
            int offset = stats.DailyWords30.Count - 7;
            for (int i = 0; i < 7; i++)
            {
                slice[i] = stats.DailyWords30[offset + i];
            }

            return slice;
        }

        return DailyWords(Array.Empty<AnalyticsHistoryRow>(), days: 7, now: now, timeZone: timeZone);
    }

    public static double EstimatedTimeSavedSeconds(int words, int averageWpm)
    {
        if (words <= 0)
        {
            return 0.0;
        }

        double speakingWpm = Math.Max(averageWpm > 0 ? averageWpm : 150.0, BaselineTypingWpm + 1.0);
        double typingSec = (words / BaselineTypingWpm) * 60.0;
        double speakingSec = (words / speakingWpm) * 60.0;
        return Math.Max(0.0, typingSec - speakingSec);
    }

    /// <summary>
    /// Formats estimated time saved for the Windows Overview KPI card:
    /// <c>—</c> (no words), <c>不到 1 分钟</c>, <c>{M} 分钟</c>, or <c>{H} 小时 {M} 分</c>.
    /// </summary>
    public static string FormatTimeSavedZh(double seconds, int totalWords) =>
        UsageStatistics.FormatTimeSavedZh(seconds, hasWords: totalWords > 0);

    private static DateOnly ToLocalDate(DateTimeOffset timestamp, TimeZoneInfo timeZone)
    {
        DateTimeOffset local = TimeZoneInfo.ConvertTime(timestamp, timeZone);
        return DateOnly.FromDateTime(local.DateTime);
    }

    private static IReadOnlyList<DailyWordCount> BuildDailySeries(
        Dictionary<DateOnly, int> bucket,
        DateOnly earliestDay,
        int days)
    {
        if (days <= 0)
        {
            return [];
        }

        DailyWordCount[] result = new DailyWordCount[days];
        for (int offset = 0; offset < days; offset++)
        {
            DateOnly day = earliestDay.AddDays(offset);
            int words = bucket.TryGetValue(day, out int count) ? count : 0;
            result[offset] = new DailyWordCount(day, words);
        }

        return result;
    }

    private static int ComputeStreak(HashSet<DateOnly> activeDays, DateOnly today)
    {
        if (activeDays.Count == 0)
        {
            return 0;
        }

        DateOnly cursor;
        if (activeDays.Contains(today))
        {
            cursor = today;
        }
        else
        {
            DateOnly yesterday = today.AddDays(-1);
            if (!activeDays.Contains(yesterday))
            {
                return 0;
            }

            cursor = yesterday;
        }

        int streak = 0;
        while (activeDays.Contains(cursor))
        {
            streak++;
            cursor = cursor.AddDays(-1);
        }

        return streak;
    }

    private static bool IsCjk(Rune scalar) => scalar.Value is
        (>= 0x3400 and <= 0x4DBF) or
        (>= 0x4E00 and <= 0x9FFF) or
        (>= 0xF900 and <= 0xFAFF) or
        (>= 0x3040 and <= 0x30FF) or
        (>= 0xAC00 and <= 0xD7AF);
}
