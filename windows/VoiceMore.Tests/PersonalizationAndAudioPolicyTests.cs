using System.Text.Json;
using VoiceMore.Core.Audio;
using VoiceMore.Core.Context;
using VoiceMore.Core.Models;
using VoiceMore.Core.Personalization;
using VoiceMore.Core.Storage;
using Xunit;

namespace VoiceMore.Tests;

/// <summary>
/// Full C# port of macOS <c>VoiceMoreTests.swift</c> personalization, audio policy,
/// scene/focus classification, archive LRU, waveform bar, and VoiceBar truncation tests.
/// </summary>
public sealed class PersonalizationAndAudioPolicyTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    // -------------------------------------------------------------------------
    // AutoLearner & PhoneticSkeleton & ObservationTracker
    // -------------------------------------------------------------------------

    [Fact]
    public void AutoLearner_PhoneticSkeletonMapsEquivalenceClassesAndStripsSilentTrailingE()
    {
        Assert.Equal("nad", CorrectionExtractor.PhoneticSkeleton("math"));
        Assert.Equal("nas", CorrectionExtractor.PhoneticSkeleton("NAS"));
        Assert.Equal("vabkalank", CorrectionExtractor.PhoneticSkeleton("webcalling"));
        Assert.Equal("vabakadank", CorrectionExtractor.PhoneticSkeleton("vibecoding"));
        Assert.Equal("sankl", CorrectionExtractor.PhoneticSkeleton("Jungle"));
        Assert.Equal("ankal", CorrectionExtractor.PhoneticSkeleton("oncall"));
        Assert.Equal("vab", CorrectionExtractor.PhoneticSkeleton("vibe"));
        Assert.Equal(string.Empty, CorrectionExtractor.PhoneticSkeleton(""));
    }

    [Fact]
    public void AutoLearner_ExtractsTightCjkAsciiAndCompoundCorrectionsAndRejectsNoise()
    {
        Assert.Equal(
            [new LearnedCorrection("voice more", "VoiceMore")],
            CorrectionExtractor.ExtractCorrections("明天我们用 voice more 跑一下测试", "明天我们用 VoiceMore 跑一下测试"));

        // Single-char written form filtered out.
        Assert.Empty(CorrectionExtractor.ExtractCorrections("下午找王小名确认方案", "下午找王小明确认方案"));

        // Cross-script CJK -> ASCII.
        Assert.Equal(
            [new LearnedCorrection("库伯内提斯", "Kubernetes")],
            CorrectionExtractor.ExtractCorrections("请部署到库伯内提斯集群。", "请部署到Kubernetes集群。"));

        // Proper-noun right & left capitalized neighbor expansion.
        Assert.Equal(
            [new LearnedCorrection("Key Translator", "Kiss Translator")],
            CorrectionExtractor.ExtractCorrections("Safari 上的那个 Key Translator 现在有点问题。", "Safari 上的那个 Kiss Translator 现在有点问题。"));
        Assert.Equal(
            [new LearnedCorrection("React Naive", "React Native")],
            CorrectionExtractor.ExtractCorrections("请看下 React Naive 的问题。", "请看下 React Native 的问题。"));

        // Sentence-initial capitalized word is NOT expanded as left neighbor.
        Assert.Empty(CorrectionExtractor.ExtractCorrections("The key failed.", "The code failed."));

        // Bare Arabic digits blocked while Chinese numeral homophone is learned.
        Assert.Empty(CorrectionExtractor.ExtractCorrections("为什么我们有这么多 07 的里程？", "为什么我们有这么多临期的里程？"));
        Assert.Equal(
            [new LearnedCorrection("零七", "临期")],
            CorrectionExtractor.ExtractCorrections("为什么我们有这么多零七的里程？", "为什么我们有这么多临期的里程？"));

        // Final checkpoint commits pending correction if still modified; stops if unchanged.
        PostDictationObservationTracker finalTracker = new("请部署到库伯内提斯集群。");
        ObservationAction finalAct = finalTracker.Record("请部署到Kubernetes集群。", isFinalCheckpoint: true);
        Assert.Equal(ObservationActionKind.Commit, finalAct.Kind);
        Assert.Equal([new LearnedCorrection("库伯内提斯", "Kubernetes")], finalAct.Corrections);

        PostDictationObservationTracker unchangedFinal = new("完全没改");
        Assert.Equal(ObservationAction.Stop, unchangedFinal.Record("完全没改", isFinalCheckpoint: true));
    }

    // -------------------------------------------------------------------------
    // DictionaryCSV
    // -------------------------------------------------------------------------

    [Fact]
    public void DictionaryCsv_HandlesBomCrlfHeaderAliasesAndHeaderlessEdgeCases()
    {
        // Header aliases (misheard/spelling/note/tag) + UTF-8 BOM + CRLF
        const string aliased = "\uFEFFmisheard,spelling,note,tag\r\n派森,Python,\"used for AI, ML\",Lang\r\n,VoiceMore,,App\r\n";
        IReadOnlyList<DictionaryImportItem> parsed = DictionaryCSV.Parse(aliased);
        Assert.Equal(2, parsed.Count);
        Assert.Equal(new DictionaryImportItem("派森", "Python", "used for AI, ML", "Lang"), parsed[0]);
        Assert.Equal(new DictionaryImportItem("", "VoiceMore", "", "App"), parsed[1]);

        // 2-column headerless with "Word" in first cell must NOT be treated as header.
        IReadOnlyList<DictionaryImportItem> wordRows = DictionaryCSV.Parse("Word,Microsoft Word\r\nExcel,Microsoft Excel\r\n");
        Assert.Equal(2, wordRows.Count);
        Assert.Equal("Word", wordRows[0].SpokenForm);
        Assert.Equal("Microsoft Word", wordRows[0].WrittenForm);

        // Single-column with header vs single-column without header
        IReadOnlyList<DictionaryImportItem> singleWithHeader = DictionaryCSV.Parse("term\nAnthropic\nSileroVAD");
        Assert.Equal(["Anthropic", "SileroVAD"], singleWithHeader.Select(static i => i.WrittenForm).ToArray());

        IReadOnlyList<DictionaryImportItem> singleWordOnly = DictionaryCSV.Parse("word");
        Assert.Single(singleWordOnly);
        Assert.Equal("word", singleWordOnly[0].WrittenForm);

        // Export quotes embedded commas, quotes, and CRLF and round-trips cleanly.
        DictionaryEntry[] entries =
        [
            new(1, "a\"b", "C,D", "line1\r\nline2", FixedNow, DictionaryEntrySource.Manual, "Cat"),
        ];
        string exported = DictionaryCSV.Export(entries);
        Assert.Contains("\"a\"\"b\"", exported, StringComparison.Ordinal);
        Assert.Contains("\"C,D\"", exported, StringComparison.Ordinal);
        Assert.Contains("\"line1\r\nline2\"", exported, StringComparison.Ordinal);
        IReadOnlyList<DictionaryImportItem> reparsed = DictionaryCSV.Parse(exported);
        Assert.Single(reparsed);
        Assert.Equal("a\"b", reparsed[0].SpokenForm);
        Assert.Equal("C,D", reparsed[0].WrittenForm);
        Assert.Equal("line1\r\nline2", reparsed[0].Notes);
        Assert.Equal("Cat", reparsed[0].Category);
    }

    // -------------------------------------------------------------------------
    // StyleLearner
    // -------------------------------------------------------------------------

    [Fact]
    public void StyleLearner_WordBoundaryInvertedBracesDeltaAndLocalization()
    {
        // Word-boundary guard: "they"/"look"/"book"/"token"/"进行"/"执行"/"银行"/"行业"/"运行" are NOT casual.
        DictationRecord[] formalRecords =
        [
            new(1, FixedNow, "Mail", "OUTLOOK.EXE", DictationMode.Dictation, "", "They look at the token execution book before proceeding.", "", 50, 50, 2.0),
            new(2, FixedNow, "Notes", "Notepad.exe", DictationMode.Dictation, "", "请按计划进行执行与银行行业运行检查。", "", 50, 50, 2.0),
        ];
        PersonalStyleProfile formalProfile = StyleLearner.AnalyzeBaseline(formalRecords);
        Assert.True(formalProfile.FormalityScore > 0.70);

        // Standalone "行。" and ASCII word "ok" ARE casual.
        DictationRecord[] casualRecords =
        [
            new(1, FixedNow, "WeChat", "Weixin.exe", DictationMode.Dictation, "", "行。", "", 50, 50, 1.0),
            new(2, FixedNow, "WeChat", "Weixin.exe", DictationMode.Dictation, "", "ok yeah cool", "", 50, 50, 1.0),
        ];
        PersonalStyleProfile casualProfile = StyleLearner.AnalyzeBaseline(casualRecords);
        Assert.True(casualProfile.FormalityScore <= 0.30);

        // Inverted braces never crash and return null; summary truncates at 220 runes; traits cap at 5.
        Assert.Null(StyleLearner.ParseDistilledJson("} malformed {\"formality\":0.5"));
        Assert.Null(StyleLearner.ParseDistilledJson("}{"));
        Assert.Null(StyleLearner.ParseDistilledJson("not json"));

        string longSummary = new('测', 260);
        string rawJson = $$"""
            <think>thinking</think>
            {"formality": 1.4, "conciseness": -0.5, "summary": "{{longSummary}}", "summary_ui": "自然简洁。", "traits": ["T1", "T2", "T3", "T4", "T5", "T6", "  "]}
            """;
        PersonalStyleProfile? distilled = StyleLearner.ParseDistilledJson(rawJson, formalProfile, now: FixedNow);
        Assert.NotNull(distilled);
        Assert.Equal(1.0, distilled.FormalityScore);
        Assert.Equal(0.0, distilled.ConcisenessScore);
        Assert.Equal(220, distilled.StyleSummary.Length);
        Assert.Equal("自然简洁。", distilled.LocalizedSummary);
        Assert.Equal(["T1", "T2", "T3", "T4", "T5"], distilled.Traits.ToArray());

        // +20 delta trigger & JSON persistence
        Assert.False(StyleLearner.ShouldAutoDistill(totalValidDictations: 4, newValidDictationsSinceLastDistill: 4));
        Assert.True(StyleLearner.ShouldAutoDistill(totalValidDictations: 5, newValidDictationsSinceLastDistill: 5));
        Assert.False(StyleLearner.ShouldAutoDistill(totalValidDictations: 50, newValidDictationsSinceLastDistill: 19, hasDistilledBefore: true));
        Assert.True(StyleLearner.ShouldAutoDistill(totalValidDictations: 50, newValidDictationsSinceLastDistill: 20, hasDistilledBefore: true));

        PersonalStyleProfile persisted = distilled with { LastDistilledRecordCount = 25, LastDistilledHistoryId = 99 };
        PersonalStyleProfile? roundTripped = JsonSerializer.Deserialize<PersonalStyleProfile>(JsonSerializer.Serialize(persisted));
        Assert.NotNull(roundTripped);
        Assert.Equal(25, roundTripped.LastDistilledRecordCount);
        Assert.Equal(99, roundTripped.LastDistilledHistoryId);

        // Localization helpers
        Assert.Equal("简洁直接", StyleLearner.LocalizedTrait("Concise & direct"));
        Assert.Equal("中英技术术语混排", StyleLearner.LocalizedTrait("Natural ZH/EN technical mix"));
        Assert.Equal("CustomTrait", StyleLearner.LocalizedTrait("CustomTrait"));
        Assert.Equal("很随性", StyleLearner.FormatFormalityLabelZh(0.20));
        Assert.Equal("适中", StyleLearner.FormatFormalityLabelZh(0.50));
        Assert.Equal("很正式", StyleLearner.FormatFormalityLabelZh(0.85));
        Assert.Equal("很详尽", StyleLearner.FormatConcisenessLabelZh(0.20));
        Assert.Equal("偏简洁", StyleLearner.FormatConcisenessLabelZh(0.65));
        Assert.Equal("很简洁", StyleLearner.FormatConcisenessLabelZh(0.85));
    }

    // -------------------------------------------------------------------------
    // TranscriptDiff
    // -------------------------------------------------------------------------

    [Fact]
    public void TranscriptDiff_BridgesAffixesNewlinesAndSurrogates()
    {
        // 1-char bridge between edits gets absorbed cleanly (no fragmented 1-char Same between edits)
        IReadOnlyList<DiffPiece> bridged = TranscriptDiff.Compare("甲乙丙", "丁乙戊");
        Assert.Equal([DiffPiece.Removed("甲乙丙"), DiffPiece.Added("丁乙戊")], bridged.ToArray());

        // Common affix trimming never splits ASCII words mid-word
        IReadOnlyList<DiffPiece> wordDiff = TranscriptDiff.Compare("run testing now", "run tested now");
        Assert.Equal(
            [DiffPiece.Same("run "), DiffPiece.Removed("testing"), DiffPiece.Added("tested"), DiffPiece.Same(" now")],
            wordDiff.ToArray());

        // Removed newlines are dropped and added newlines are emitted as Same
        IReadOnlyList<DiffPiece> nlRemoved = TranscriptDiff.Compare("第一行\n第二行", "第一行第二行");
        Assert.Equal([DiffPiece.Same("第一行第二行")], nlRemoved.ToArray());

        IReadOnlyList<DiffPiece> nlAdded = TranscriptDiff.Compare("第一行第二行", "第一行\n第二行");
        Assert.All(nlAdded, static p =>
        {
            if (p.Kind is DiffPieceKind.Added or DiffPieceKind.Removed)
            {
                Assert.DoesNotContain("\n", p.Text, StringComparison.Ordinal);
            }
        });

        // Surrogate pair emoji stays intact
        IReadOnlyList<DiffPiece> emojiDiff = TranscriptDiff.Compare("去 🚀 开会", "去 🚀 评审");
        Assert.Contains(emojiDiff, static p => p.Kind == DiffPieceKind.Same && p.Text.Contains("🚀", StringComparison.Ordinal));
    }

    // -------------------------------------------------------------------------
    // UsageAnalytics
    // -------------------------------------------------------------------------

    [Fact]
    public void UsageAnalytics_MixedCjkDstStreak30DayZeroFillAndChineseTimeFormatting()
    {
        Assert.Equal(9, UsageAnalytics.CountWords("明天用 VoiceMore 和 Python 跑测试"));
        Assert.Equal(8, UsageAnalytics.CountWords("こんにちは世界 123"));
        Assert.Equal(6, UsageAnalytics.CountWords("안녕하세요 Test"));
        Assert.Equal(0, UsageAnalytics.CountWords("   !@#  "));

        // Yesterday-only activity still maintains a 1-day streak; 2-days-ago breaks streak to 0.
        AnalyticsHistoryRow[] yesterdayOnly = [new(FixedNow.AddDays(-1), "昨天测试", 4, 2.0, "Slack", "Slack.exe")];
        Assert.Equal(1, UsageAnalytics.Compute(yesterdayOnly, FixedNow, TimeZoneInfo.Utc).CurrentStreakDays);

        AnalyticsHistoryRow[] twoDaysAgoOnly = [new(FixedNow.AddDays(-2), "前天测试", 4, 2.0, "Unknown", "")];
        UsageStatistics brokenStats = UsageAnalytics.Compute(twoDaysAgoOnly, FixedNow, TimeZoneInfo.Utc);
        Assert.Equal(0, brokenStats.CurrentStreakDays);
        Assert.Empty(brokenStats.TopApps); // "Unknown" excluded

        // 30-day & 7-day zero-filled series
        Assert.Equal(30, brokenStats.DailyWords30.Count);
        IReadOnlyList<DailyWordCount> last7 = UsageAnalytics.GetDailyWords7(brokenStats, FixedNow, TimeZoneInfo.Utc);
        Assert.Equal(7, last7.Count);
        Assert.Equal(4, last7[4].Words);
        Assert.Equal(0, last7[6].Words);

        // Chinese time saved formatting
        Assert.Equal("—", UsageAnalytics.FormatTimeSavedZh(0, totalWords: 0));
        Assert.Equal("不到 1 分钟", UsageAnalytics.FormatTimeSavedZh(20, totalWords: 10));
        Assert.Equal("5 分钟", UsageAnalytics.FormatTimeSavedZh(300, totalWords: 200));
        Assert.Equal("2 小时 15 分", UsageAnalytics.FormatTimeSavedZh(135 * 60, totalWords: 5000));
    }

    // -------------------------------------------------------------------------
    // AudioProcessingPure, AudioArchivePolicy, WaveformBarPolicy, VoiceBarTailTruncator
    // -------------------------------------------------------------------------

    [Fact]
    public void AudioProcessingPure_MatchesMacReferenceBehavior()
    {
        // TrimSilence preserves speech + padMs and returns empty for pure silence
        const int sr = 16_000;
        float[] input = new float[sr + sr / 2 + sr];
        Array.Fill(input, 0.25f, sr, sr / 2);
        float[] trimmed = AudioProcessingPure.TrimSilence(input, sampleRate: sr, threshold: 0.01f, windowMs: 20, padMs: 100);
        Assert.Equal(sr / 2 + (sr / 10) * 2, trimmed.Length);

        float[] quietNoise = new float[sr];
        Array.Fill(quietNoise, 0.0005f);
        Assert.Empty(AudioProcessingPure.TrimSilence(quietNoise));

        // ApplyWhisperGain boosts quiet speech and soft-limits peaks inside [-1, 1]
        float[] whisperSamples = [0.0f, 0.05f, -0.05f, 0.8f, -0.9f];
        AudioProcessingPure.ApplyWhisperGain(whisperSamples, gain: 4.0f);
        Assert.Equal(0.0f, whisperSamples[0], precision: 5);
        Assert.True(whisperSamples[1] > 0.18f);
        Assert.True(whisperSamples[2] < -0.18f);
        Assert.InRange(whisperSamples[3], -1.0f, 1.0f);
        Assert.InRange(whisperSamples[4], -1.0f, 1.0f);

        // NormalizeForAsr
        Assert.Empty(AudioProcessingPure.NormalizeForAsr([]));
        float[] noise = [0.002f, -0.005f, 0.008f];
        Assert.Equal(noise, AudioProcessingPure.NormalizeForAsr(noise));

        float[] quietSpeech = [0.0f, 0.10f, -0.05f];
        float[] boostedQuiet = AudioProcessingPure.NormalizeForAsr(quietSpeech);
        Assert.Equal(0.40f, boostedQuiet[1], precision: 5);
        Assert.Equal(-0.20f, boostedQuiet[2], precision: 5);

        float[] mediumSpeech = [0.25f, -0.125f];
        float[] boostedMedium = AudioProcessingPure.NormalizeForAsr(mediumSpeech);
        Assert.Equal(0.50f, boostedMedium[0], precision: 5);
        Assert.Equal(-0.25f, boostedMedium[1], precision: 5);

        float[] loudSpeech = [0.65f, -0.40f];
        Assert.Equal(loudSpeech, AudioProcessingPure.NormalizeForAsr(loudSpeech));

        // ComputeNormalizedLevel
        Assert.Equal(0.0f, AudioProcessingPure.ComputeNormalizedLevel([]));
        Assert.Equal(0.0f, AudioProcessingPure.ComputeNormalizedLevel(new float[160]));
        Assert.Equal(1.0f, AudioProcessingPure.ComputeNormalizedLevel([1.0f, -1.0f, 1.0f, -1.0f]));

        // EncodeWavPcm16
        byte[] wav = AudioProcessingPure.EncodeWavPcm16([0.0f, 0.5f, -0.5f, 1.5f, -1.5f], 16_000);
        Assert.Equal(44 + 10, wav.Length);
    }

    [Fact]
    public void AudioArchivePolicy_FilenameValidationSafePathAndLruEviction()
    {
        Guid id = new("a1b2c3d4-0000-0000-0000-000000000000");
        string name = AudioArchivePolicy.GenerateFilename(DateTimeOffset.FromUnixTimeSeconds(1700000000), id);
        Assert.Equal("rec-1700000000-A1B2C3D4.m4a", name);
        Assert.Equal(".rec-1700000000-A1B2C3D4.m4a.tmp.m4a", AudioArchivePolicy.GetTempFilename(name));

        // Path traversal guards
        Assert.True(AudioArchivePolicy.IsSafeFilename(name));
        Assert.False(AudioArchivePolicy.IsSafeFilename(""));
        Assert.False(AudioArchivePolicy.IsSafeFilename(".."));
        Assert.False(AudioArchivePolicy.IsSafeFilename("../secret.m4a"));
        Assert.False(AudioArchivePolicy.IsSafeFilename(@"sub\file.m4a"));
        Assert.False(AudioArchivePolicy.IsSafeFilename("C:evil.m4a"));
        Assert.False(AudioArchivePolicy.IsSafeFilename("bad\0name.m4a"));

        string dir = Path.Combine(Path.GetTempPath(), "vm-archive-test");
        Assert.NotNull(AudioArchivePolicy.ResolveSafePath(dir, name));
        Assert.Null(AudioArchivePolicy.ResolveSafePath(dir, @"..\outside.m4a"));

        // LRU eviction: oldest first, skipping protected files, stopping once total <= maxBytes
        ArchivedAudioFileInfo[] files =
        [
            new("oldest-protected.m4a", 100, FixedNow.AddHours(-5)),
            new("old-1.m4a", 100, FixedNow.AddHours(-4)),
            new("old-2.m4a", 100, FixedNow.AddHours(-3)),
            new("newest.m4a", 100, FixedNow.AddHours(-1)),
        ];

        Assert.Empty(AudioArchivePolicy.EvictToBudget(files, maxBytes: 0));
        Assert.Empty(AudioArchivePolicy.EvictToBudget(files, maxBytes: 500));

        IReadOnlyList<string> evicted = AudioArchivePolicy.EvictToBudget(
            files,
            maxBytes: 200,
            protectedNames: new HashSet<string> { "oldest-protected.m4a" });
        Assert.Equal(["old-1.m4a", "old-2.m4a"], evicted.ToArray());
    }

    [Fact]
    public void WaveformBarPolicy_ComputesNormalizedBarsAndDeterministicFallback()
    {
        // Active signal produces 56 bars in [0.18, 1.0]
        float[] signal = new float[16_000];
        for (int i = 0; i < signal.Length; i++)
        {
            double env = i < 8_000 ? 0.1 : 0.6;
            signal[i] = (float)(env * Math.Sin(2.0 * Math.PI * 440.0 * i / 16_000.0));
        }

        float[] bars = WaveformBarPolicy.ComputeBars(signal, barCount: 56);
        Assert.Equal(56, bars.Length);
        Assert.All(bars, static b => Assert.InRange(b, 0.18f, 1.0f));
        Assert.True(bars[^1] > bars[0]);

        // Empty or silent audio falls back deterministically to [0.16, 1.0]
        float[] fb1 = WaveformBarPolicy.ComputeBars([], "rec-1.m4a", 56);
        float[] fb2 = WaveformBarPolicy.ComputeBars(new float[1024], "rec-1.m4a", 56);
        Assert.Equal(fb1, fb2);
        Assert.All(fb1, static b => Assert.InRange(b, 0.16f, 1.0f));
        Assert.Empty(WaveformBarPolicy.ComputeBars(signal, barCount: 0));
    }

    [Fact]
    public void VoiceBarTailTruncator_Applies44UnitBudgetAndPreservesSurrogates()
    {
        Assert.Equal(string.Empty, VoiceBarTailTruncator.TruncateTail(""));
        Assert.Equal("你好世界", VoiceBarTailTruncator.TruncateTail("你好世界"));

        // 22 CJK chars = 44.0 units -> exact fit, no ellipsis
        string exact22 = new('汉', 22);
        Assert.Equal(exact22, VoiceBarTailTruncator.TruncateTail(exact22));
        Assert.Equal(exact22, VoiceBarState.TruncateDraftTail(exact22));

        // 23 CJK chars = 46.0 units -> clipped to trailing 22 chars with leading ellipsis
        string over23 = "首" + exact22;
        Assert.Equal("…" + exact22, VoiceBarTailTruncator.TruncateTail(over23));
        Assert.Equal("…" + exact22, VoiceBarState.TruncateDraftTail(over23));

        // Surrogate-pair emojis are never split in half
        string emojis = string.Concat(Enumerable.Repeat("😀", 25));
        string clippedA = VoiceBarTailTruncator.TruncateTail(emojis);
        string clippedB = VoiceBarState.TruncateDraftTail(emojis);
        Assert.Equal(clippedA, clippedB);
        Assert.StartsWith("…😀", clippedA, StringComparison.Ordinal);
        Assert.False(char.IsSurrogate(clippedA[1]) && !char.IsHighSurrogate(clippedA[1]));
    }

    // -------------------------------------------------------------------------
    // Context: ExeExcludedMatcher & FocusGuardPolicy
    // -------------------------------------------------------------------------

    [Fact]
    public void ContextPolicies_ExeExclusionFloatingOverlayAndTargetStillFocused()
    {
        string[] rules = ["devenv.exe", @"JetBrains\*", "com.jetbrains.*"];
        Assert.True(ExeExcludedMatcher.IsExcluded("DEVENV.EXE", @"C:\VS\devenv.exe", rules));
        Assert.True(ExeExcludedMatcher.IsExcluded("idea64.exe", @"C:\Program Files\JetBrains\IntelliJ IDEA\bin\idea64.exe", rules));
        Assert.True(ExeExcludedMatcher.IsExcluded("com.jetbrains.rider", null, rules));
        Assert.False(ExeExcludedMatcher.IsExcluded("Code.exe", @"C:\Users\me\AppData\Local\Programs\Microsoft VS Code\Code.exe", rules));
        Assert.False(ExeExcludedMatcher.IsExcluded("notepad.exe", null, ["", "*", "   "]));

        // Launchers, terminals, password managers
        Assert.True(FocusGuardPolicy.IsLauncherApp("SearchHost.exe"));
        Assert.True(FocusGuardPolicy.IsLauncherApp("PowerToys.PowerLauncher.exe"));
        Assert.True(FocusGuardPolicy.IsTerminalApp("WindowsTerminal.exe"));
        Assert.True(FocusGuardPolicy.IsPasswordManagerApp("Bitwarden.exe"));
        Assert.True(FocusGuardPolicy.ShouldSkipAutoDictionaryLearning("WindowsTerminal.exe", isPasswordField: false));
        Assert.True(FocusGuardPolicy.ShouldSkipAutoDictionaryLearning("Bitwarden.exe", isPasswordField: false));
        Assert.True(FocusGuardPolicy.ShouldSkipAutoDictionaryLearning("Notepad.exe", isPasswordField: true));
        Assert.False(FocusGuardPolicy.ShouldSkipAutoDictionaryLearning("Notepad.exe", isPasswordField: false));

        // Embedded helper bundle detection
        Assert.True(FocusGuardPolicy.IsEmbeddedHelperBundle(
            "/System/Library/Frameworks/WebKit.framework/Versions/A/XPCServices/com.apple.WebKit.WebContent.xpc",
            "/Applications/Safari.app"));
        Assert.True(FocusGuardPolicy.IsEmbeddedHelperBundle(
            "/Applications/QQ.app/Contents/Frameworks/QQ Helper.app",
            "/Applications/QQ.app"));
        Assert.False(FocusGuardPolicy.IsEmbeddedHelperBundle("/Applications/QQExtra.app", "/Applications/QQ.app"));

        // Floating overlay classification & EvaluateTargetStillFocused (9 macOS parity cases + Windows HWND switch)
        Assert.True(FocusGuardPolicy.ClassifyFloatingOverlay(100, 100, "com.apple.Spotlight"));
        Assert.True(FocusGuardPolicy.ClassifyFloatingOverlay(100, 200, "com.example.Tool"));
        Assert.False(FocusGuardPolicy.ClassifyFloatingOverlay(100, 200, "com.apple.Notes", isFocusedProcessHelper: true));
        Assert.True(FocusGuardPolicy.ClassifyFloatingOverlay(100, 100, "com.apple.Safari", hasPopoverAncestor: true));
        Assert.False(FocusGuardPolicy.ClassifyFloatingOverlay(100, 100, "com.apple.Notes", windowRole: "AXWindow", windowSubrole: "AXStandardWindow"));

        Assert.True(FocusGuardPolicy.EvaluateTargetStillFocused(100, 200, true, true, 100, 200, true));
        Assert.False(FocusGuardPolicy.EvaluateTargetStillFocused(100, 200, true, true, 100, 100, false));
        Assert.True(FocusGuardPolicy.EvaluateTargetStillFocused(150, 150, true, false, 150, 150, true));
        Assert.False(FocusGuardPolicy.EvaluateTargetStillFocused(150, 150, true, false, 150, 150, false));
        Assert.True(FocusGuardPolicy.EvaluateTargetStillFocused(100, 100, false, false, 100, null, false));
        Assert.False(FocusGuardPolicy.EvaluateTargetStillFocused(100, 100, false, false, 100, 200, true));
        // Same PID switched top-level HWND -> false
        Assert.False(FocusGuardPolicy.EvaluateTargetStillFocused(100, 100, false, false, 100, 100, false, targetWindowHandle: 1001, currentFrontWindowHandle: 2002));
    }
}
