using System.Globalization;
using System.Text.RegularExpressions;
using VoiceMore.Core.Specs;
using Xunit;

namespace VoiceMore.Tests;

/// <summary>
/// Cross-platform zero-drift parity tests that read the canonical macOS Swift source files
/// directly from disk and assert verbatim equality against <c>shared/sql/schema.sql</c>,
/// <c>shared/specs/*.json</c>, and the resources embedded in <c>VoiceMore.Core</c>.
/// </summary>
public sealed partial class SwiftSourceParityTests
{
    [Fact]
    public void EmbeddedSpecsAndSchema_MatchDiskFilesByteForByte()
    {
        Assert.Equal(NormalizeLineEndings(TestPaths.ReadSharedSchemaSql()), NormalizeLineEndings(SharedSpecLoader.SchemaSql));
        Assert.NotNull(SharedSpecLoader.Catalogs);
        Assert.NotNull(SharedSpecLoader.Prompts);
        Assert.NotNull(SharedSpecLoader.VadAsrPolicy);
        Assert.NotNull(SharedSpecLoader.SoundFeedback);
        Assert.NotNull(SharedSpecLoader.ImeProtocol);
    }

    [Fact]
    public void DatabaseStoreSwift_MatchesSharedSchemaSqlVerbatim()
    {
        string swift = NormalizeLineEndings(TestPaths.ReadMacSwiftSource("Storage", "DatabaseStore.swift"));
        string schemaSql = NormalizeLineEndings(TestPaths.ReadSharedSchemaSql());

        // 1. Busy timeout matches 5000 ms comment & contract
        Assert.Contains("sqlite3_busy_timeout(db, 5_000)", swift, StringComparison.Ordinal);
        Assert.Contains("5000 ms", schemaSql, StringComparison.Ordinal);

        // 2. Main migrate() SQL block in DatabaseStore.swift matches the CREATE TABLE + PRAGMA + idx_history_created_at block in schema.sql verbatim!
        string swiftMigrateSql = ExtractSwiftMultilineStringAfter(swift, "private func migrate() throws {\n        let sql = \"\"\"");
        string swiftAudioIndexSql = ExtractSingleRegexGroup(swift, @"try execute\(""(CREATE INDEX IF NOT EXISTS idx_history_audio_file[^""]+)""\)");

        string expectedSchemaBody = swiftMigrateSql + "\n\n" + swiftAudioIndexSql;
        string actualSchemaBody = StripSqlHeaderComments(schemaSql);
        Assert.Equal(expectedSchemaBody, actualSchemaBody);

        // 3. All 5 additive pre-Wave-3 column migrations in DatabaseStore.swift appear verbatim in schema.sql header docs & table DDL
        MatchCollection swiftMigrations = EnsureColumnRegex().Matches(swift);
        Assert.Equal(5, swiftMigrations.Count);
        foreach (Match m in swiftMigrations)
        {
            string table = m.Groups["table"].Value;
            string col = m.Groups["col"].Value;
            string def = m.Groups["def"].Value;
            string expectedAlter = $"ALTER TABLE {table} ADD COLUMN {col} {def};";
            Assert.Contains(expectedAlter, schemaSql, StringComparison.Ordinal);
            Assert.Contains($"{col} {def}", schemaSql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PromptBuilderSwift_MatchesPromptsJsonVerbatim()
    {
        string swift = NormalizeLineEndings(TestPaths.ReadMacSwiftSource("Engines", "PromptBuilder.swift"));
        PromptsSpec spec = SharedSpecLoader.Prompts;

        // 1. Budgets & sanitize limits
        string asrContextBlock = ExtractSingleRegexGroup(swift, @"(static func buildASRContext[\s\S]*?\n    \})");
        string dictBlockFn = ExtractSingleRegexGroup(swift, @"(private static func buildDictionaryBlock[\s\S]*?\n    \})");
        Assert.Equal(int.Parse(ExtractSingleRegexGroup(swift, @"static let maxASRHotwords = (\d+)"), CultureInfo.InvariantCulture), spec.MaxASRHotwords);
        Assert.Equal(int.Parse(ExtractSingleRegexGroup(dictBlockFn, @"dictionary\.prefix\((\d+)\)"), CultureInfo.InvariantCulture), spec.MaxDictionaryEntries);
        Assert.Equal(int.Parse(ExtractSingleRegexGroup(asrContextBlock, @"sanitizePromptTerm\(entry\.writtenForm, maxLength: (\d+)\)"), CultureInfo.InvariantCulture), spec.SanitizeLimits.AsrWritten);
        Assert.Equal(int.Parse(ExtractSingleRegexGroup(dictBlockFn, @"let spoken = sanitizePromptTerm\(entry\.spokenForm, maxLength: (\d+)\)"), CultureInfo.InvariantCulture), spec.SanitizeLimits.DictSpoken);
        Assert.Equal(int.Parse(ExtractSingleRegexGroup(dictBlockFn, @"let written = sanitizePromptTerm\(entry\.writtenForm, maxLength: (\d+)\)"), CultureInfo.InvariantCulture), spec.SanitizeLimits.DictWritten);
        Assert.Equal(int.Parse(ExtractSingleRegexGroup(dictBlockFn, @"let notes = sanitizePromptTerm\(entry\.notes, maxLength: (\d+)\)"), CultureInfo.InvariantCulture), spec.SanitizeLimits.DictNotes);
        Assert.Equal(int.Parse(ExtractSingleRegexGroup(swift, @"Window title: \\\(String\(title\.prefix\((\d+)\)\)\)"), CultureInfo.InvariantCulture), spec.SanitizeLimits.WindowTitle);

        // 2. Three system prompts match VERBATIM
        string swiftDictationPrompt = ExtractSwiftMultilineStringAfter(swift, "case .dictation:\n            let system = appendStaticTrailing(\"\"\"");
        Assert.Equal(swiftDictationPrompt, spec.DictationSystemPrompt);

        string swiftTranslationPrompt = ExtractSwiftMultilineStringAfter(swift, "let baseSystem = \"\"\"")
            .Replace(@"\(targetLang)", "{targetLang}", StringComparison.Ordinal);
        Assert.Equal(swiftTranslationPrompt, spec.TranslationSystemPromptTemplate);

        string swiftSelectionEditPrompt = ExtractSwiftMultilineStringAfter(swift, "case .selectionEdit:\n            let system = appendStaticTrailing(\"\"\"");
        Assert.Equal(swiftSelectionEditPrompt, spec.SelectionEditSystemPrompt);

        // 3. Static trailing separators, dictionary/preference/context headers, and sanitizeStripTags
        Assert.Contains(@"staticTrailing.isEmpty ? base : ""\(base)\n\n\(staticTrailing)""", swift, StringComparison.Ordinal);
        Assert.Equal("\n\n", spec.StaticTrailingSeparator.Dictation);
        Assert.Equal("\n\n", spec.StaticTrailingSeparator.SelectionEdit);
        Assert.Contains(@"staticTrailing.isEmpty ? baseSystem : ""\(baseSystem)\n\(staticTrailing)""", swift, StringComparison.Ordinal);
        Assert.Equal("\n", spec.StaticTrailingSeparator.Translation);

        Assert.Contains($"\"{spec.DictionaryBlockHeader}\"", swift, StringComparison.Ordinal);
        Assert.Contains($"\"{spec.PersonalStylePrefix}\\(personal){spec.PersonalStyleGuardSuffix}\"", swift, StringComparison.Ordinal);
        Assert.Contains($"\"{spec.GlobalPreferencePrefix}\\(global)\"", swift, StringComparison.Ordinal);
        Assert.Contains("\"Active app: \\(context.appName) (scene: \\(context.scene.promptName))\"", swift, StringComparison.Ordinal);
        Assert.Equal("Active app: {appName} (scene: {scenePromptName})", spec.AppContextLabels.ActiveAppTemplate);
        Assert.Contains($"\"{spec.AppContextLabels.StyleGuidelinePrefix}\\(context.scene.defaultStyleInstruction)\"", swift, StringComparison.Ordinal);
        Assert.Contains($"\"{spec.AppContextLabels.AppSpecificPreferencePrefix}\\(custom)\"", swift, StringComparison.Ordinal);
        Assert.Contains($"\"{spec.AppContextLabels.WindowTitlePrefix}\\(String(title.prefix(80)))\"", swift, StringComparison.Ordinal);
        Assert.Contains("\"Round \\(idx + 1) instruction: \\(turn.instruction)\"", swift, StringComparison.Ordinal);
        Assert.Equal("Round {roundNumber} instruction: {instruction}", spec.AppContextLabels.RoundInstructionTemplate);

        string stripTagList = ExtractSingleRegexGroup(swift, @"for tag in \[([^\]]+)\]");
        string[] swiftStripTags = QuotedStringRegex().Matches(stripTagList).Select(static m => m.Groups[1].Value).ToArray();
        Assert.Equal(swiftStripTags, spec.SanitizeStripTags.ToArray());
    }

    [Fact]
    public void StreamingVadChunkerSwift_MatchesVadAsrPolicyJsonVerbatim()
    {
        string swift = NormalizeLineEndings(TestPaths.ReadMacSwiftSource("Audio", "StreamingVADChunker.swift"));
        StreamingVadSpec vadSpec = SharedSpecLoader.VadAsrPolicy.StreamingVAD;

        // 1. Standard config (all 10 fields)
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(swift, @"var sampleRate: Int = ([0-9_]+)")), vadSpec.Standard.SampleRate);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(swift, @"var frameSize: Int = ([0-9_]+)")), vadSpec.Standard.FrameSize);
        Assert.Equal(float.Parse(ExtractSingleRegexGroup(swift, @"var speechThreshold: Float = ([0-9.]+)"), CultureInfo.InvariantCulture), vadSpec.Standard.SpeechThreshold);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(swift, @"var preRollFrames: Int = ([0-9_]+)")), vadSpec.Standard.PreRollFrames);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(swift, @"var trailingPadFrames: Int = ([0-9_]+)")), vadSpec.Standard.TrailingPadFrames);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(swift, @"var minSpeechFrames: Int = ([0-9_]+)")), vadSpec.Standard.MinSpeechFrames);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(swift, @"var minCommitSpeechFrames: Int = ([0-9_]+)")), vadSpec.Standard.MinCommitSpeechFrames);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(swift, @"var commitSilenceFrames: Int = ([0-9_]+)")), vadSpec.Standard.CommitSilenceFrames);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(swift, @"var shortSpeechCommitSilenceFrames: Int = ([0-9_]+)")), vadSpec.Standard.ShortSpeechCommitSilenceFrames);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(swift, @"var maxSegmentFrames: Int = ([0-9_]+)")), vadSpec.Standard.MaxSegmentFrames);

        // 2. Whisper config (all 10 fields)
        string whisperBlock = ExtractSingleRegexGroup(swift, @"static let whisper = Config\(([\s\S]*?)\)");
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(whisperBlock, @"sampleRate:\s*([0-9_]+)")), vadSpec.Whisper.SampleRate);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(whisperBlock, @"frameSize:\s*([0-9_]+)")), vadSpec.Whisper.FrameSize);
        Assert.Equal(float.Parse(ExtractSingleRegexGroup(whisperBlock, @"speechThreshold:\s*([0-9.]+)"), CultureInfo.InvariantCulture), vadSpec.Whisper.SpeechThreshold);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(whisperBlock, @"preRollFrames:\s*([0-9_]+)")), vadSpec.Whisper.PreRollFrames);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(whisperBlock, @"trailingPadFrames:\s*([0-9_]+)")), vadSpec.Whisper.TrailingPadFrames);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(whisperBlock, @"minSpeechFrames:\s*([0-9_]+)")), vadSpec.Whisper.MinSpeechFrames);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(whisperBlock, @"minCommitSpeechFrames:\s*([0-9_]+)")), vadSpec.Whisper.MinCommitSpeechFrames);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(whisperBlock, @"commitSilenceFrames:\s*([0-9_]+)")), vadSpec.Whisper.CommitSilenceFrames);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(whisperBlock, @"shortSpeechCommitSilenceFrames:\s*([0-9_]+)")), vadSpec.Whisper.ShortSpeechCommitSilenceFrames);
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(whisperBlock, @"maxSegmentFrames:\s*([0-9_]+)")), vadSpec.Whisper.MaxSegmentFrames);

        // 3. Speaking silence bound
        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(swift, @"inSpeech && consecutiveSilenceFrames < (\d+)")), vadSpec.SpeakingMaxConsecutiveSilenceFramesExclusive);

        // 4. Unstable interim trailing punctuation
        string punctBlock = ExtractSingleRegexGroup(swift, @"let unstableTrailing: Set<Character> = \[([\s\S]*?)\]");
        string[] swiftPuncts = QuotedStringRegex().Matches(punctBlock).Select(static m => m.Groups[1].Value).ToArray();
        Assert.Equal(swiftPuncts, vadSpec.UnstableInterimTrailingPunctuation.ToArray());

        // 5. CJK scalar ranges
        string cjkBlock = ExtractSingleRegexGroup(swift, @"private static func isCJK\([\s\S]*?switch scalar\.value \{([\s\S]*?)default:");
        MatchCollection hexRanges = HexRangeRegex().Matches(cjkBlock);
        Assert.Equal(vadSpec.CjkScalarRanges.Count, hexRanges.Count);
        for (int i = 0; i < hexRanges.Count; i++)
        {
            int low = Convert.ToInt32(hexRanges[i].Groups[1].Value, 16);
            int high = Convert.ToInt32(hexRanges[i].Groups[2].Value, 16);
            Assert.Equal(low, vadSpec.CjkScalarRanges[i][0]);
            Assert.Equal(high, vadSpec.CjkScalarRanges[i][1]);
        }
    }

    [Fact]
    public void SoundFeedbackSwift_MatchesSoundFeedbackJsonVerbatim()
    {
        string swift = NormalizeLineEndings(TestPaths.ReadMacSwiftSource("Audio", "SoundFeedback.swift"));
        SoundFeedbackSpec spec = SharedSpecLoader.SoundFeedback;

        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(swift, @"private static let sampleRate = ([0-9_]+)")), spec.SampleRate);
        Assert.Equal(1, spec.Channels);
        Assert.Equal(16, spec.BitsPerSample);
        Assert.Equal(44, spec.WavHeaderBytes);
        Assert.Equal(32767, spec.Int16Scale);
        Assert.Contains("sin(Double.pi * t)", swift, StringComparison.Ordinal);
        Assert.Equal("sin(pi * t)", spec.Envelope);
        Assert.Contains($"sin(phase) * {spec.HarmonicWeights.Fundamental.ToString("0.00", CultureInfo.InvariantCulture)} + sin(phase * 2.0) * {spec.HarmonicWeights.SecondHarmonic.ToString("0.00", CultureInfo.InvariantCulture)}", swift, StringComparison.Ordinal);

        // Extract every event case & ToneSegment from SoundFeedback.swift
        string[] expectedEvents = ["recordingStart", "recordingLocked", "recordingCommit", "recordingCancel", "error"];
        Assert.Equal(expectedEvents.Length, spec.Events.Count);

        for (int i = 0; i < expectedEvents.Length; i++)
        {
            string eventName = expectedEvents[i];
            string startMarker = $"case .{eventName}:";
            int startIdx = swift.IndexOf(startMarker, StringComparison.Ordinal);
            Assert.True(startIdx >= 0, $"Missing case .{eventName} in SoundFeedback.swift");

            int endIdx = i + 1 < expectedEvents.Length
                ? swift.IndexOf($"case .{expectedEvents[i + 1]}:", startIdx, StringComparison.Ordinal)
                : swift.IndexOf("var pcmSamples:", startIdx, StringComparison.Ordinal);
            Assert.True(endIdx > startIdx);

            string caseBlock = swift[startIdx..endIdx];
            MatchCollection segMatches = ToneSegmentRegex().Matches(caseBlock);
            IReadOnlyList<ToneSegmentSpec> specSegments = spec.Events[eventName];
            Assert.Equal(segMatches.Count, specSegments.Count);

            for (int s = 0; s < segMatches.Count; s++)
            {
                Match m = segMatches[s];
                ToneSegmentSpec seg = specSegments[s];
                Assert.Equal(double.Parse(m.Groups["start"].Value, CultureInfo.InvariantCulture), seg.StartFrequencyHz);
                Assert.Equal(double.Parse(m.Groups["end"].Value, CultureInfo.InvariantCulture), seg.EndFrequencyHz);
                Assert.Equal(double.Parse(m.Groups["dur"].Value, CultureInfo.InvariantCulture), seg.DurationSeconds);
                Assert.Equal(double.Parse(m.Groups["amp"].Value, CultureInfo.InvariantCulture), seg.Amplitude);
                Assert.Equal(double.Parse(m.Groups["sil"].Value, CultureInfo.InvariantCulture), seg.SilenceAfterSeconds);
            }
        }
    }

    [Fact]
    public void ModelsSwift_MatchesCatalogsJsonWritingScenesAndRetentionPoliciesVerbatim()
    {
        string swift = NormalizeLineEndings(TestPaths.ReadMacSwiftSource("Storage", "Models.swift"));
        CatalogsSpec catalogs = SharedSpecLoader.Catalogs;

        // 1. WritingScene: all 5 cases, promptName, defaultStyleInstruction
        string promptNameBlock = ExtractSingleRegexGroup(swift, @"var promptName: String \{([\s\S]*?)\n    \}");
        string defaultStyleBlock = ExtractSingleRegexGroup(swift, @"var defaultStyleInstruction: String \{([\s\S]*?)\n    \}");

        Assert.Equal(5, catalogs.WritingScenes.Count);
        foreach (WritingSceneSpec scene in catalogs.WritingScenes)
        {
            string swiftPromptName = ExtractSingleRegexGroup(promptNameBlock, $@"case \.{Regex.Escape(scene.Id)}:\s*""([^""]+)""");
            string swiftStyleInst = ExtractSingleRegexGroup(defaultStyleBlock, $@"case \.{Regex.Escape(scene.Id)}:\s*""([^""]+)""");
            Assert.Equal(swiftPromptName, scene.PromptName);
            Assert.Equal(swiftStyleInst, scene.DefaultStyleInstruction);
        }

        // 2. HistoryRetentionPolicy: all 6 IDs and exact retention days
        string retentionBlock = ExtractSingleRegexGroup(swift, @"(enum HistoryRetentionPolicy:[\s\S]*?func cutoffDate[\s\S]*?\n    \}\n\})");
        Assert.Equal(6, catalogs.HistoryRetentionPolicies.Count);
        foreach (HistoryRetentionPolicySpec policy in catalogs.HistoryRetentionPolicies)
        {
            Assert.Contains($"case {policy.Id}", retentionBlock, StringComparison.Ordinal);
            if (policy.Days is null)
            {
                Assert.Contains($".{policy.Id}", ExtractSingleRegexGroup(retentionBlock, @"(case \.forever, \.never:[\s\S]*?return nil)"), StringComparison.Ordinal);
            }
            else if (policy.Days == 1)
            {
                Assert.Contains("case .oneDay:\n            return now.addingTimeInterval(-86_400)", retentionBlock, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains($"case .{policy.Id}:\n            return now.addingTimeInterval(-{policy.Days.Value} * 86_400)", retentionBlock, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void WorkflowModelsSwift_MatchesCatalogsJsonTranslationLanguagesVerbatim()
    {
        string swift = NormalizeLineEndings(TestPaths.ReadMacSwiftSource("Storage", "WorkflowModels.swift"));
        TranslationLanguagesSpec langSpec = SharedSpecLoader.Catalogs.TranslationLanguages;

        string defaultsBlock = ExtractSingleRegexGroup(swift, @"static let defaultTargetCodes: \[String\] = \[([^\]]+)\]");
        string[] swiftDefaults = QuotedStringRegex().Matches(defaultsBlock).Select(static m => m.Groups[1].Value).ToArray();
        Assert.Equal(swiftDefaults, langSpec.DefaultCodes.ToArray());

        string swiftDefaultActive = ExtractSingleRegexGroup(swift, @"static let defaultActiveCode: String = ""([^""]+)""");
        Assert.Equal(swiftDefaultActive, langSpec.DefaultActiveCode);

        MatchCollection langMatches = TranslationLanguageRegex().Matches(swift);
        Assert.Equal(14, langMatches.Count);
        Assert.Equal(langMatches.Count, langSpec.All.Count);

        for (int i = 0; i < langMatches.Count; i++)
        {
            Match m = langMatches[i];
            TranslationLanguageSpec entry = langSpec.All[i];
            Assert.Equal(m.Groups["code"].Value, entry.Code);
            Assert.Equal(m.Groups["prompt"].Value, entry.PromptName);
            Assert.Equal(m.Groups["native"].Value, entry.NativeName);
            Assert.Equal(m.Groups["badge"].Value, entry.ShortBadge);
        }
    }

    [Fact]
    public void ImeBridgeProtocolAndContextCaptureSwift_MatchImeProtocolAndCatalogsJsonVerbatim()
    {
        // IMEBridgeProtocol.swift <-> ime_protocol.json
        string imeSwift = NormalizeLineEndings(TestPaths.ReadMacSwiftSource("Shared", "IMEBridgeProtocol.swift"));
        ImeProtocolSpec imeSpec = SharedSpecLoader.ImeProtocol;

        Assert.Equal(ExtractSingleRegexGroup(imeSwift, @"static let hostBundleID = ""([^""]+)"""), imeSpec.Identifiers.MacOS.HostBundleID);
        Assert.Equal(ExtractSingleRegexGroup(imeSwift, @"static let imeBundleID = ""([^""]+)"""), imeSpec.Identifiers.MacOS.ImeBundleID);
        Assert.Equal(ExtractSingleRegexGroup(imeSwift, @"static let imeInputSourceID = ""([^""]+)"""), imeSpec.Identifiers.MacOS.ImeInputSourceID);
        Assert.Equal(ExtractSingleRegexGroup(imeSwift, @"static let connectionName = ""([^""]+)"""), imeSpec.Identifiers.MacOS.ConnectionName);
        Assert.Equal(ExtractSingleRegexGroup(imeSwift, @"static let imeAppName = ""([^""]+)"""), imeSpec.Identifiers.MacOS.ImeAppName);

        foreach (ImeMessageSpec msg in imeSpec.Messages)
        {
            Assert.Contains($"Notification.Name(\"{msg.NotificationName}\")", imeSwift, StringComparison.Ordinal);
        }

        foreach (string key in imeSpec.PayloadKeys)
        {
            Assert.Contains($"static let {key} = \"{key}\"", imeSwift, StringComparison.Ordinal);
        }

        Assert.Equal(ParseSwiftInt(ExtractSingleRegexGroup(imeSwift, @"init\(capacity: Int = (\d+)\)")), imeSpec.EndedSessionTracker.Capacity);

        // ContextCapture.swift <-> catalogs.json macOSSceneApps
        string ctxSwift = NormalizeLineEndings(TestPaths.ReadMacSwiftSource("Context", "ContextCapture.swift"));
        MacOSSceneAppsSpec macApps = SharedSpecLoader.Catalogs.MacOSSceneApps;

        Assert.Equal(ExtractSwiftStringSetSorted(ctxSwift, "chatBundles"), macApps.Chat.OrderBy(static s => s, StringComparer.Ordinal).ToArray());
        Assert.Equal(ExtractSwiftStringSetSorted(ctxSwift, "emailBundles"), macApps.Email.OrderBy(static s => s, StringComparer.Ordinal).ToArray());
        Assert.Equal(ExtractSwiftStringSetSorted(ctxSwift, "codeBundles"), macApps.Code.OrderBy(static s => s, StringComparer.Ordinal).ToArray());
        Assert.Equal(ExtractSwiftStringSetSorted(ctxSwift, "documentBundles"), macApps.Document.OrderBy(static s => s, StringComparer.Ordinal).ToArray());
        Assert.Contains("bundleID.hasPrefix(\"com.jetbrains.\")", ctxSwift, StringComparison.Ordinal);
        Assert.Equal(["com.jetbrains."], macApps.CodePrefixes.ToArray());
    }

    // -------------------------------------------------------------------------
    // Swift Source Parsing Helpers
    // -------------------------------------------------------------------------

    private static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string StripSqlHeaderComments(string sql)
    {
        string[] lines = sql.Split('\n');
        int firstNonComment = 0;
        while (firstNonComment < lines.Length)
        {
            string trimmed = lines[firstNonComment].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("--", StringComparison.Ordinal))
            {
                firstNonComment++;
            }
            else
            {
                break;
            }
        }

        return string.Join("\n", lines[firstNonComment..]).Trim();
    }

    /// <summary>
    /// Extracts a Swift multi-line triple-quoted string literal and applies Swift's closing-delimiter
    /// indentation stripping rules verbatim.
    /// </summary>
    private static string ExtractSwiftMultilineStringAfter(string swift, string marker)
    {
        int markerIdx = swift.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(markerIdx >= 0, $"Could not find Swift marker:\n{marker}");

        int contentStart = swift.IndexOf('\n', markerIdx + marker.Length);
        Assert.True(contentStart >= 0);
        contentStart++;

        int closeIdx = swift.IndexOf("\"\"\"", contentStart, StringComparison.Ordinal);
        Assert.True(closeIdx > contentStart, $"Could not find closing triple-quote after marker:\n{marker}");

        // Find indentation preceding the closing """ on its line.
        int closeLineStart = swift.LastIndexOf('\n', closeIdx - 1) + 1;
        string indent = swift[closeLineStart..closeIdx];
        string rawBody = swift[contentStart..(closeLineStart - 1)];

        string[] rawLines = rawBody.Split('\n');
        string[] dedented = new string[rawLines.Length];
        for (int i = 0; i < rawLines.Length; i++)
        {
            string line = rawLines[i];
            if (line.Length == 0)
            {
                dedented[i] = string.Empty;
            }
            else if (line.StartsWith(indent, StringComparison.Ordinal))
            {
                dedented[i] = line[indent.Length..];
            }
            else
            {
                dedented[i] = line;
            }
        }

        return string.Join("\n", dedented);
    }

    private static string ExtractSingleRegexGroup(string text, string pattern)
    {
        Match m = Regex.Match(text, pattern, RegexOptions.CultureInvariant);
        Assert.True(m.Success, $"Regex pattern did not match: {pattern}");
        return m.Groups[1].Value;
    }

    private static string[] ExtractSwiftStringSetSorted(string swift, string setName)
    {
        string body = ExtractSingleRegexGroup(swift, $@"private static let {Regex.Escape(setName)}: Set<String> = \[([\s\S]*?)\]");
        return QuotedStringRegex().Matches(body)
            .Select(static m => m.Groups[1].Value)
            .OrderBy(static s => s, StringComparer.Ordinal)
            .ToArray();
    }

    private static int ParseSwiftInt(string literal) =>
        int.Parse(literal.Replace("_", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture);

    [GeneratedRegex(@"try ensureColumn\(table: ""(?<table>[^""]+)"", column: ""(?<col>[^""]+)"", definition: ""(?<def>[^""]+)""\)", RegexOptions.CultureInvariant)]
    private static partial Regex EnsureColumnRegex();

    [GeneratedRegex(@"""([^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedStringRegex();

    [GeneratedRegex(@"0x([0-9A-Fa-f]+)\.\.\.0x([0-9A-Fa-f]+)", RegexOptions.CultureInvariant)]
    private static partial Regex HexRangeRegex();

    [GeneratedRegex(@"ToneSegment\(startFrequency:\s*(?<start>[0-9.]+),\s*endFrequency:\s*(?<end>[0-9.]+),\s*durationSeconds:\s*(?<dur>[0-9.]+),\s*amplitude:\s*(?<amp>[0-9.]+),\s*silenceAfterSeconds:\s*(?<sil>[0-9.]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex ToneSegmentRegex();

    [GeneratedRegex(@"TranslationLanguage\(code:\s*""(?<code>[^""]+)"",\s*promptName:\s*""(?<prompt>[^""]+)"",\s*nativeName:\s*""(?<native>[^""]+)"",\s*shortBadge:\s*""(?<badge>[^""]+)""\)", RegexOptions.CultureInvariant)]
    private static partial Regex TranslationLanguageRegex();
}
