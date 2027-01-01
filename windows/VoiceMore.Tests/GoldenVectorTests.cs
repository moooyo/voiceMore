using System.Globalization;
using System.Text.Json;
using VoiceMore.Core.Audio;
using VoiceMore.Core.Context;
using VoiceMore.Core.Engines;
using VoiceMore.Core.Injection;
using VoiceMore.Core.Input;
using VoiceMore.Core.Models;
using VoiceMore.Core.Personalization;
using VoiceMore.Core.Specs;
using VoiceMore.Core.Storage;
using VoiceMore.Core.Workflow;
using Xunit;

namespace VoiceMore.Tests;

/// <summary>
/// Loads and asserts all 8 canonical cross-platform Core golden test vector JSON files
/// from <c>shared/test-vectors/</c> to guarantee byte-level parity with macOS.
/// </summary>
public sealed class GoldenVectorTests
{
    private static readonly DateTimeOffset FixedTimestamp = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);

    // -------------------------------------------------------------------------
    // 1. prompt_builder.json
    // -------------------------------------------------------------------------

    [Fact]
    public void PromptBuilder_AllGoldenVectorsPass()
    {
        using JsonDocument doc = JsonDocument.Parse(TestPaths.ReadTestVectorJson("prompt_builder.json"));
        JsonElement root = doc.RootElement;

        // 1a. asrContextCases
        int asrCaseCount = 0;
        foreach (JsonElement testCase in root.GetProperty("asrContextCases").EnumerateArray())
        {
            asrCaseCount++;
            if (testCase.TryGetProperty("dictionary", out JsonElement dictEl))
            {
                IReadOnlyList<DictionaryEntry> entries = ParseDictionaryEntries(dictEl);
                string actual = PromptBuilder.BuildAsrContext(entries);
                string expected = testCase.GetProperty("expected").GetString()!;
                Assert.Equal(expected, actual);
            }
            else
            {
                string prefix = testCase.GetProperty("autoTermPrefix").GetString()!;
                int autoCount = testCase.GetProperty("autoTermCount").GetInt32();
                List<DictionaryEntry> entries = [];
                for (int i = 1; i <= autoCount; i++)
                {
                    entries.Add(new DictionaryEntry(i, string.Empty, $"{prefix}{i}", string.Empty, FixedTimestamp, DictionaryEntrySource.AutoLearned));
                }

                long nextId = 100;
                foreach (DictionaryEntry extra in ParseDictionaryEntries(testCase.GetProperty("extraEntries")))
                {
                    entries.Add(extra with { Id = ++nextId });
                }

                string actual = PromptBuilder.BuildAsrContext(entries);
                string[] terms = actual.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(testCase.GetProperty("expectedTermCount").GetInt32(), terms.Length);

                string[] expectedPrefix = testCase.GetProperty("expectedPrefix").EnumerateArray().Select(static e => e.GetString()!).ToArray();
                Assert.Equal(expectedPrefix, terms.Take(expectedPrefix.Length).ToArray());

                foreach (JsonElement forbidden in testCase.GetProperty("expectedNotContaining").EnumerateArray())
                {
                    Assert.DoesNotContain(forbidden.GetString()!, terms);
                }
            }
        }

        Assert.Equal(4, asrCaseCount);

        // 1b. sceneClassificationCases
        int sceneCaseCount = 0;
        foreach (JsonElement testCase in root.GetProperty("sceneClassificationCases").EnumerateArray())
        {
            sceneCaseCount++;
            string bundleId = testCase.GetProperty("bundleID").GetString()!;
            string windowTitle = testCase.GetProperty("windowTitle").GetString()!;
            List<AppStyleRule> overrides = [];
            foreach (JsonElement ov in testCase.GetProperty("overrides").EnumerateArray())
            {
                overrides.Add(new AppStyleRule(
                    ov.GetProperty("bundleID").GetString()!,
                    ov.GetProperty("appName").GetString()!,
                    WritingSceneExtensions.ParseWireOrDefault(ov.GetProperty("scene").GetString()),
                    ov.GetProperty("customInstruction").GetString()!));
            }

            SceneClassificationResult result = SceneClassifier.Classify(bundleId, windowTitle, overrides);
            WritingScene expectedScene = WritingSceneExtensions.ParseWireOrDefault(testCase.GetProperty("expectedScene").GetString());
            Assert.Equal(expectedScene, result.Scene);
            Assert.Equal(testCase.GetProperty("expectedCustomInstruction").GetString()!, result.CustomInstruction);
        }

        Assert.Equal(11, sceneCaseCount);

        // 1c. rewritePromptCases
        int rewriteCaseCount = 0;
        foreach (JsonElement testCase in root.GetProperty("rewritePromptCases").EnumerateArray())
        {
            rewriteCaseCount++;
            string rawTranscript = testCase.GetProperty("rawTranscript").GetString()!;
            CapturedContext ctx = ParseCapturedContext(testCase.GetProperty("context"));
            IReadOnlyList<DictionaryEntry> dict = ParseDictionaryEntries(testCase.GetProperty("dictionary"));
            string globalInstruction = testCase.GetProperty("globalInstruction").GetString()!;
            string personalStyleSummary = testCase.GetProperty("personalStyleSummary").GetString()!;
            List<SelectionEditTurn> priorTurns = [];
            foreach (JsonElement turnEl in testCase.GetProperty("selectionPriorTurns").EnumerateArray())
            {
                priorTurns.Add(SelectionEditTurn.Create(
                    turnEl.GetProperty("instruction").GetString()!,
                    turnEl.GetProperty("result").GetString()!,
                    100,
                    100,
                    1.0));
            }

            RewritePrompts prompts = PromptBuilder.BuildRewritePrompts(
                rawTranscript,
                ctx,
                dict,
                globalInstruction,
                priorTurns,
                personalStyleSummary);

            foreach (JsonElement token in testCase.GetProperty("systemMustContain").EnumerateArray())
            {
                Assert.Contains(token.GetString()!, prompts.System, StringComparison.Ordinal);
            }

            foreach (JsonElement token in testCase.GetProperty("systemMustNotContain").EnumerateArray())
            {
                Assert.DoesNotContain(token.GetString()!, prompts.System, StringComparison.Ordinal);
            }

            foreach (JsonElement token in testCase.GetProperty("userMustContain").EnumerateArray())
            {
                Assert.Contains(token.GetString()!, prompts.User, StringComparison.Ordinal);
            }

            if (testCase.TryGetProperty("expectedDictionaryBulletCount", out JsonElement bulletCountEl))
            {
                int bullets = prompts.System.Split('\n').Count(static line => line.StartsWith("- ", StringComparison.Ordinal));
                Assert.Equal(bulletCountEl.GetInt32(), bullets);
            }
        }

        Assert.Equal(7, rewriteCaseCount);

        // 1d. prefixCacheInvarianceCase
        JsonElement invariance = root.GetProperty("prefixCacheInvarianceCase");
        string invRaw = invariance.GetProperty("rawTranscript").GetString()!;
        IReadOnlyList<DictionaryEntry> invDict = ParseDictionaryEntries(invariance.GetProperty("dictionary"));
        string invGlobal = invariance.GetProperty("globalInstruction").GetString()!;
        string invStyle = invariance.GetProperty("personalStyleSummary").GetString()!;
        CapturedContext ctxA = ParseCapturedContext(invariance.GetProperty("contextA"));
        CapturedContext ctxB = ParseCapturedContext(invariance.GetProperty("contextB"));

        RewritePrompts promptsA = PromptBuilder.BuildRewritePrompts(invRaw, ctxA, invDict, invGlobal, personalStyleSummary: invStyle);
        RewritePrompts promptsB = PromptBuilder.BuildRewritePrompts(invRaw, ctxB, invDict, invGlobal, personalStyleSummary: invStyle);

        Assert.Equal(promptsA.System, promptsB.System);
        AssertOrderingTokens(promptsA.System, invariance.GetProperty("systemOrderingTokens"));
        AssertOrderingTokens(promptsB.User, invariance.GetProperty("userBOrderingTokens"));

        // 1e. sanitizeModelOutputCases
        int sanitizeCount = 0;
        foreach (JsonElement testCase in root.GetProperty("sanitizeModelOutputCases").EnumerateArray())
        {
            sanitizeCount++;
            string input = testCase.GetProperty("input").GetString()!;
            string expected = testCase.GetProperty("expected").GetString()!;
            Assert.Equal(expected, PromptBuilder.SanitizeModelOutput(input));
        }

        Assert.Equal(7, sanitizeCount);
    }

    // -------------------------------------------------------------------------
    // 2. auto_learner.json
    // -------------------------------------------------------------------------

    [Fact]
    public void AutoLearner_AllGoldenVectorsPass()
    {
        using JsonDocument doc = JsonDocument.Parse(TestPaths.ReadTestVectorJson("auto_learner.json"));
        JsonElement root = doc.RootElement;

        double[] expectedCheckpoints = root.GetProperty("defaultCheckpointsSeconds")
            .EnumerateArray()
            .Select(static e => e.GetDouble())
            .ToArray();
        Assert.Equal(expectedCheckpoints, PostDictationObservationTracker.DefaultCheckpointsSeconds.ToArray());

        int extractCount = 0;
        foreach (JsonElement testCase in root.GetProperty("correctionExtractionCases").EnumerateArray())
        {
            extractCount++;
            string name = testCase.GetProperty("name").GetString()!;
            string inserted = testCase.GetProperty("inserted").GetString()!;
            string after = testCase.GetProperty("fieldValueAfterEdit").GetString()!;
            LearnedCorrection[] expected = ParseLearnedCorrections(testCase.GetProperty("expected"));

            IReadOnlyList<LearnedCorrection> actual = CorrectionExtractor.ExtractCorrections(inserted, after);
            Assert.True(
                expected.SequenceEqual(actual),
                $"Case '{name}' failed: expected [{string.Join(", ", expected)}], actual [{string.Join(", ", actual)}]");
        }

        Assert.Equal(30, extractCount);

        int trackerCount = 0;
        foreach (JsonElement testCase in root.GetProperty("observationTrackerCases").EnumerateArray())
        {
            trackerCount++;
            string insertedText = testCase.GetProperty("insertedText").GetString()!;
            PostDictationObservationTracker tracker = new(insertedText);

            foreach (JsonElement step in testCase.GetProperty("steps").EnumerateArray())
            {
                string? fieldVal = step.GetProperty("fieldValue").ValueKind == JsonValueKind.Null
                    ? null
                    : step.GetProperty("fieldValue").GetString();
                bool isFinal = step.GetProperty("isFinalCheckpoint").GetBoolean();
                ObservationAction actual = tracker.Record(fieldVal, isFinal);

                ObservationActionKind expectedKind = step.GetProperty("expectedAction").GetString() switch
                {
                    "continueWaiting" => ObservationActionKind.ContinueWaiting,
                    "commit" => ObservationActionKind.Commit,
                    "stop" => ObservationActionKind.Stop,
                    string other => throw new InvalidOperationException($"Unknown action: {other}"),
                    null => throw new InvalidOperationException("Missing expectedAction"),
                };
                LearnedCorrection[] expectedCorrections = ParseLearnedCorrections(step.GetProperty("expectedCorrections"));

                Assert.Equal(expectedKind, actual.Kind);
                Assert.Equal(expectedCorrections, actual.Corrections.ToArray());
            }
        }

        Assert.Equal(4, trackerCount);
    }

    // -------------------------------------------------------------------------
    // 3. dictionary_csv.json
    // -------------------------------------------------------------------------

    [Fact]
    public void DictionaryCsv_AllGoldenVectorsPass()
    {
        using JsonDocument doc = JsonDocument.Parse(TestPaths.ReadTestVectorJson("dictionary_csv.json"));
        JsonElement root = doc.RootElement;

        Assert.Equal(DictionaryCSV.ExportHeader, root.GetProperty("exportHeader").GetString());

        int exportCount = 0;
        foreach (JsonElement testCase in root.GetProperty("exportAndRoundTripCases").EnumerateArray())
        {
            exportCount++;
            List<DictionaryEntry> entries = [];
            long id = 0;
            foreach (JsonElement item in testCase.GetProperty("entries").EnumerateArray())
            {
                entries.Add(new DictionaryEntry(
                    ++id,
                    item.GetProperty("spokenForm").GetString()!,
                    item.GetProperty("writtenForm").GetString()!,
                    item.GetProperty("notes").GetString()!,
                    FixedTimestamp,
                    DictionaryEntrySource.Manual,
                    item.GetProperty("category").GetString()!));
            }

            string exported = DictionaryCSV.Export(entries);
            Assert.Equal(testCase.GetProperty("expectedCsv").GetString()!, exported);

            IReadOnlyList<DictionaryImportItem> reparsed = DictionaryCSV.Parse(exported);
            Assert.Equal(entries.Count, reparsed.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                Assert.Equal(entries[i].SpokenForm, reparsed[i].SpokenForm);
                Assert.Equal(entries[i].WrittenForm, reparsed[i].WrittenForm);
                Assert.Equal(entries[i].Notes, reparsed[i].Notes);
                Assert.Equal(entries[i].Category, reparsed[i].Category);
            }
        }

        Assert.Equal(3, exportCount);

        int parseCount = 0;
        foreach (JsonElement testCase in root.GetProperty("parseCases").EnumerateArray())
        {
            parseCount++;
            string csv = testCase.GetProperty("csv").GetString()!;
            IReadOnlyList<DictionaryImportItem> actual = DictionaryCSV.Parse(csv);
            DictionaryImportItem[] expected = testCase.GetProperty("expected")
                .EnumerateArray()
                .Select(static e => new DictionaryImportItem(
                    e.GetProperty("spokenForm").GetString()!,
                    e.GetProperty("writtenForm").GetString()!,
                    e.GetProperty("notes").GetString()!,
                    e.GetProperty("category").GetString()!))
                .ToArray();

            Assert.Equal(expected, actual.ToArray());
        }

        Assert.Equal(6, parseCount);
    }

    // -------------------------------------------------------------------------
    // 4. style_learner.json
    // -------------------------------------------------------------------------

    [Fact]
    public void StyleLearner_AllGoldenVectorsPass()
    {
        using JsonDocument doc = JsonDocument.Parse(TestPaths.ReadTestVectorJson("style_learner.json"));
        JsonElement root = doc.RootElement;

        // 4a. baselineCases
        int baselineCount = 0;
        foreach (JsonElement testCase in root.GetProperty("baselineCases").EnumerateArray())
        {
            baselineCount++;
            List<DictationRecord> records = [];
            if (testCase.TryGetProperty("recordTemplate", out JsonElement template))
            {
                int repeat = testCase.GetProperty("repeatCount").GetInt32();
                for (int i = 0; i < repeat; i++)
                {
                    records.Add(ParseMinimalDictationRecord(i + 1, template));
                }
            }
            else
            {
                int id = 0;
                foreach (JsonElement recEl in testCase.GetProperty("records").EnumerateArray())
                {
                    records.Add(ParseMinimalDictationRecord(++id, recEl));
                }
            }

            PersonalStyleProfile profile = StyleLearner.AnalyzeBaseline(records, new PersonalStyleProfile(), []);
            JsonElement expected = testCase.GetProperty("expected");
            double tol = expected.GetProperty("tolerance").GetDouble();

            Assert.Equal(expected.GetProperty("analyzedRecordCount").GetInt32(), profile.AnalyzedRecordCount);
            Assert.InRange(profile.FormalityScore, expected.GetProperty("formalityScore").GetDouble() - tol, expected.GetProperty("formalityScore").GetDouble() + tol);

            if (expected.TryGetProperty("minFormalityScore", out JsonElement minFormal))
            {
                Assert.True(profile.FormalityScore > minFormal.GetDouble());
            }

            if (expected.TryGetProperty("concisenessScore", out JsonElement concise))
            {
                Assert.InRange(profile.ConcisenessScore, concise.GetDouble() - tol, concise.GetDouble() + tol);
            }

            if (expected.TryGetProperty("matchProgress", out JsonElement prog))
            {
                Assert.InRange(profile.MatchProgress, prog.GetDouble() - tol, prog.GetDouble() + tol);
            }

            if (expected.TryGetProperty("traits", out JsonElement traitsEl))
            {
                string[] expectedTraits = traitsEl.EnumerateArray().Select(static e => e.GetString()!).ToArray();
                Assert.Equal(expectedTraits, profile.Traits.ToArray());
            }
        }

        Assert.Equal(2, baselineCount);

        // 4b. autoDistillationTriggerCases
        JsonElement triggers = root.GetProperty("autoDistillationTriggerCases");
        foreach (JsonElement item in triggers.GetProperty("legacySignature").EnumerateArray())
        {
            Assert.Equal(
                item.GetProperty("expected").GetBoolean(),
                StyleLearner.ShouldTriggerAutoDistillation(
                    item.GetProperty("totalDictations").GetInt32(),
                    item.GetProperty("lastAnalyzedCount").GetInt32()));
        }

        foreach (JsonElement item in triggers.GetProperty("deltaSignature").EnumerateArray())
        {
            Assert.Equal(
                item.GetProperty("expected").GetBoolean(),
                StyleLearner.ShouldTriggerAutoDistillation(
                    item.GetProperty("newDictationsSinceLastDistill").GetInt32(),
                    item.GetProperty("totalAvailableDictations").GetInt32(),
                    item.GetProperty("hasDistilledBefore").GetBoolean()));
        }

        // 4c. parseDistilledJsonCases
        int distilledCount = 0;
        foreach (JsonElement testCase in root.GetProperty("parseDistilledJsonCases").EnumerateArray())
        {
            distilledCount++;
            PersonalStyleProfile existing = new()
            {
                AnalyzedRecordCount = testCase.GetProperty("existingAnalyzedRecordCount").GetInt32(),
            };
            PersonalStyleProfile? parsed = StyleLearner.ParseDistilledJson(
                testCase.GetProperty("rawOutput").GetString()!,
                existing,
                PromptBuilder.SanitizeModelOutput,
                FixedTimestamp);

            if (!testCase.GetProperty("expectedValid").GetBoolean())
            {
                Assert.Null(parsed);
                continue;
            }

            Assert.NotNull(parsed);
            double tol = testCase.GetProperty("tolerance").GetDouble();
            Assert.InRange(parsed.FormalityScore, testCase.GetProperty("expectedFormalityScore").GetDouble() - tol, testCase.GetProperty("expectedFormalityScore").GetDouble() + tol);
            Assert.InRange(parsed.ConcisenessScore, testCase.GetProperty("expectedConcisenessScore").GetDouble() - tol, testCase.GetProperty("expectedConcisenessScore").GetDouble() + tol);

            if (testCase.TryGetProperty("expectedStyleSummary", out JsonElement summaryEl))
            {
                Assert.Equal(summaryEl.GetString()!, parsed.StyleSummary);
            }

            if (testCase.TryGetProperty("expectedTraits", out JsonElement traitsEl))
            {
                Assert.Equal(
                    traitsEl.EnumerateArray().Select(static e => e.GetString()!).ToArray(),
                    parsed.Traits.ToArray());
            }

            if (testCase.TryGetProperty("expectedMatchProgress", out JsonElement mpEl))
            {
                Assert.InRange(parsed.MatchProgress, mpEl.GetDouble() - tol, mpEl.GetDouble() + tol);
            }
        }

        Assert.Equal(6, distilledCount);

        // 4d. distillationPromptCases
        foreach (JsonElement testCase in root.GetProperty("distillationPromptCases").EnumerateArray())
        {
            string[] samples = testCase.GetProperty("samples").EnumerateArray().Select(static e => e.GetString()!).ToArray();
            StyleDistillationPrompts prompts = StyleLearner.BuildDistillationPrompts(samples);
            foreach (JsonElement token in testCase.GetProperty("systemMustContain").EnumerateArray())
            {
                Assert.Contains(token.GetString()!, prompts.System, StringComparison.Ordinal);
            }

            foreach (JsonElement token in testCase.GetProperty("userMustContain").EnumerateArray())
            {
                Assert.Contains(token.GetString()!, prompts.User, StringComparison.Ordinal);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 5. transcript_diff.json
    // -------------------------------------------------------------------------

    [Fact]
    public void TranscriptDiff_AllGoldenVectorsPass()
    {
        using JsonDocument doc = JsonDocument.Parse(TestPaths.ReadTestVectorJson("transcript_diff.json"));
        JsonElement root = doc.RootElement;

        Assert.Equal(TranscriptDiff.MaxTokenLimit, root.GetProperty("maxTokenLimit").GetInt32());

        foreach (JsonElement tokCase in root.GetProperty("tokenizeCases").EnumerateArray())
        {
            string input = tokCase.GetProperty("input").GetString()!;
            string[] expected = tokCase.GetProperty("expectedTokens").EnumerateArray().Select(static e => e.GetString()!).ToArray();
            Assert.Equal(expected, TranscriptDiff.Tokenize(input).ToArray());
        }

        int compareCount = 0;
        foreach (JsonElement testCase in root.GetProperty("compareCases").EnumerateArray())
        {
            compareCount++;
            if (testCase.TryGetProperty("rawRepeatToken", out JsonElement repeatTok))
            {
                string raw = string.Concat(Enumerable.Repeat(repeatTok.GetString()!, testCase.GetProperty("rawRepeatCount").GetInt32()));
                string final = string.Concat(Enumerable.Repeat(testCase.GetProperty("finalRepeatToken").GetString()!, testCase.GetProperty("finalRepeatCount").GetInt32()));
                Assert.Equal(testCase.GetProperty("expectedCanCompare").GetBoolean(), TranscriptDiff.CanCompare(raw, final));
                IReadOnlyList<DiffPiece> fallback = TranscriptDiff.Compare(raw, final);
                Assert.Single(fallback);
                Assert.Equal(DiffPiece.Same(final), fallback[0]);
                continue;
            }

            string rawText = testCase.GetProperty("raw").GetString()!;
            string finalText = testCase.GetProperty("final").GetString()!;
            IReadOnlyList<DiffPiece> actual = TranscriptDiff.Compare(rawText, finalText);

            if (testCase.TryGetProperty("expectedExactPieces", out JsonElement exactEl))
            {
                DiffPiece[] expected = exactEl.EnumerateArray().Select(ParseDiffPiece).ToArray();
                Assert.Equal(expected, actual.ToArray());
            }

            if (testCase.TryGetProperty("assertions", out JsonElement assertions))
            {
                if (assertions.TryGetProperty("hasRemovedContaining", out JsonElement remSub))
                {
                    Assert.Contains(actual, p => p.Kind == DiffPieceKind.Removed && p.Text.Contains(remSub.GetString()!, StringComparison.Ordinal));
                }

                if (assertions.TryGetProperty("hasSameContaining", out JsonElement sameSub))
                {
                    Assert.Contains(actual, p => p.Kind == DiffPieceKind.Same && p.Text.Contains(sameSub.GetString()!, StringComparison.Ordinal));
                }

                if (assertions.TryGetProperty("hasAddedContaining", out JsonElement addSub))
                {
                    Assert.Contains(actual, p => p.Kind == DiffPieceKind.Added && p.Text.Contains(addSub.GetString()!, StringComparison.Ordinal));
                }

                if (assertions.TryGetProperty("hasExactAdded", out JsonElement exactAdd))
                {
                    Assert.Contains(DiffPiece.Added(exactAdd.GetString()!), actual);
                }

                if (assertions.TryGetProperty("noAddedOrRemovedContainsNewline", out JsonElement noNl) && noNl.GetBoolean())
                {
                    foreach (DiffPiece piece in actual)
                    {
                        if (piece.Kind is DiffPieceKind.Added or DiffPieceKind.Removed)
                        {
                            Assert.DoesNotContain("\n", piece.Text, StringComparison.Ordinal);
                            Assert.DoesNotContain("\r", piece.Text, StringComparison.Ordinal);
                        }
                    }
                }
            }
        }

        Assert.Equal(9, compareCount);
    }

    // -------------------------------------------------------------------------
    // 6. usage_analytics.json
    // -------------------------------------------------------------------------

    [Fact]
    public void UsageAnalytics_AllGoldenVectorsPass()
    {
        using JsonDocument doc = JsonDocument.Parse(TestPaths.ReadTestVectorJson("usage_analytics.json"));
        JsonElement root = doc.RootElement;

        Assert.Equal(UsageAnalytics.BaselineTypingWpm, root.GetProperty("baselineTypingWPM").GetDouble());

        int wordCaseCount = 0;
        foreach (JsonElement wc in root.GetProperty("wordCountCases").EnumerateArray())
        {
            wordCaseCount++;
            Assert.Equal(wc.GetProperty("expected").GetInt32(), UsageAnalytics.CountWords(wc.GetProperty("text").GetString()!));
        }

        Assert.Equal(9, wordCaseCount);

        int computeCount = 0;
        foreach (JsonElement testCase in root.GetProperty("computeCases").EnumerateArray())
        {
            computeCount++;
            string name = testCase.GetProperty("name").GetString()!;
            TimeZoneInfo tz = ResolveTimeZone(
                testCase.GetProperty("timeZone").GetString()!,
                testCase.TryGetProperty("windowsTimeZone", out JsonElement winTz) ? winTz.GetString() : null);

            if (name == "mixedCjkEnglishStreakAndTimeSaved")
            {
                DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(testCase.GetProperty("nowUnixSeconds").GetInt64());
                List<DictationRecord> records = [];
                long id = 0;
                foreach (JsonElement recEl in testCase.GetProperty("records").EnumerateArray())
                {
                    int dayOffset = recEl.GetProperty("dayOffset").GetInt32();
                    string finalText = recEl.TryGetProperty("finalTextRepeat", out JsonElement rep)
                        ? string.Concat(Enumerable.Repeat(rep.GetString()!, recEl.GetProperty("finalTextRepeatCount").GetInt32()))
                        : recEl.GetProperty("finalText").GetString()!;
                    records.Add(new DictationRecord(
                        ++id,
                        now.AddDays(dayOffset),
                        recEl.GetProperty("appName").GetString()!,
                        recEl.GetProperty("bundleID").GetString()!,
                        DictationMode.Dictation,
                        string.Empty,
                        finalText,
                        string.Empty,
                        100,
                        100,
                        recEl.GetProperty("audioDurationSeconds").GetDouble()));
                }

                UsageStatistics stats = UsageAnalytics.Compute(records, now, tz);
                JsonElement exp = testCase.GetProperty("expected");
                Assert.Equal(exp.GetProperty("totalDictations").GetInt32(), stats.TotalDictations);
                Assert.Equal(exp.GetProperty("totalWords").GetInt32(), stats.TotalWords);
                Assert.Equal(exp.GetProperty("todayWords").GetInt32(), stats.TodayWords);
                Assert.Equal(exp.GetProperty("currentStreakDays").GetInt32(), stats.CurrentStreakDays);
                Assert.Equal(exp.GetProperty("averageWPM").GetInt32(), stats.AverageWpm);
                double savedExp = exp.GetProperty("estimatedTimeSavedSeconds").GetDouble();
                double savedTol = exp.GetProperty("timeSavedToleranceSeconds").GetDouble();
                Assert.InRange(stats.EstimatedTimeSavedSeconds, savedExp - savedTol, savedExp + savedTol);

                JsonElement[] expApps = exp.GetProperty("topApps").EnumerateArray().ToArray();
                Assert.Equal(expApps.Length, stats.TopApps.Count);
                for (int i = 0; i < expApps.Length; i++)
                {
                    Assert.Equal(expApps[i].GetProperty("appName").GetString()!, stats.TopApps[i].AppName);
                    Assert.Equal(expApps[i].GetProperty("count").GetInt32(), stats.TopApps[i].Count);
                }
            }
            else if (name == "dailyWordsEmptyCrossMidnightMissingDaysAndSkipUnrecognized")
            {
                DateTimeOffset now = DateTimeOffset.Parse(testCase.GetProperty("nowIso").GetString()!, CultureInfo.InvariantCulture);
                int days = testCase.GetProperty("days").GetInt32();

                int[] emptyExp = testCase.GetProperty("expectedEmptyDailyCounts").EnumerateArray().Select(static e => e.GetInt32()).ToArray();
                IReadOnlyList<DailyWordCount> emptyActual = UsageAnalytics.DailyWords(Array.Empty<DictationRecord>(), days, now, tz);
                Assert.Equal(emptyExp, emptyActual.Select(static d => d.Words).ToArray());

                List<DictationRecord> records = [];
                long id = 0;
                foreach (JsonElement recEl in testCase.GetProperty("records").EnumerateArray())
                {
                    records.Add(new DictationRecord(
                        ++id,
                        DateTimeOffset.Parse(recEl.GetProperty("createdAtIso").GetString()!, CultureInfo.InvariantCulture),
                        recEl.GetProperty("appName").GetString()!,
                        recEl.GetProperty("bundleID").GetString()!,
                        DictationMode.Dictation,
                        string.Empty,
                        recEl.GetProperty("finalText").GetString()!,
                        string.Empty,
                        0,
                        0,
                        recEl.GetProperty("audioDurationSeconds").GetDouble(),
                        AudioFile: recEl.GetProperty("audioFile").GetString()!));
                }

                int[] expectedDaily = testCase.GetProperty("expectedDailyCounts").EnumerateArray().Select(static e => e.GetInt32()).ToArray();
                IReadOnlyList<DailyWordCount> dailyActual = UsageAnalytics.DailyWords(records, days, now, tz);
                Assert.Equal(expectedDaily, dailyActual.Select(static d => d.Words).ToArray());
            }
            else if (name == "midnightDstAmericaSantiagoPrecomputedWordCounts")
            {
                DateTimeOffset now = ParseLocalDateInTimeZone(testCase.GetProperty("nowLocal"), tz);
                List<AnalyticsHistoryRow> rows = [];
                foreach (JsonElement rowEl in testCase.GetProperty("rows").EnumerateArray())
                {
                    rows.Add(new AnalyticsHistoryRow(
                        ParseLocalDateInTimeZone(rowEl.GetProperty("localDate"), tz),
                        rowEl.GetProperty("finalText").GetString()!,
                        rowEl.GetProperty("wordCount").GetInt32(),
                        rowEl.GetProperty("audioDurationSeconds").GetDouble(),
                        rowEl.GetProperty("appName").GetString()!,
                        rowEl.GetProperty("bundleID").GetString()!));
                }

                UsageStatistics stats = UsageAnalytics.Compute(rows, now, tz);
                JsonElement exp = testCase.GetProperty("expected");
                Assert.Equal(exp.GetProperty("totalWords").GetInt32(), stats.TotalWords);
                Assert.Equal(exp.GetProperty("currentStreakDays").GetInt32(), stats.CurrentStreakDays);
                Assert.Equal(exp.GetProperty("daily30Length").GetInt32(), stats.DailyWords30.Count);
                Assert.Equal(exp.GetProperty("daily30Sum").GetInt32(), stats.DailyWords30.Sum(static d => d.Words));
                Assert.Equal(exp.GetProperty("daily30LastDayWords").GetInt32(), stats.DailyWords30[^1].Words);
                Assert.Equal(exp.GetProperty("daily30SecondToLastDayWords").GetInt32(), stats.DailyWords30[^2].Words);
            }
            else
            {
                Assert.Fail($"Unhandled usage_analytics computeCase: {name}");
            }
        }

        Assert.Equal(3, computeCount);
    }

    // -------------------------------------------------------------------------
    // 7. vad_and_asr_policy.json
    // -------------------------------------------------------------------------

    [Fact]
    public void VadAndAsrPolicy_AllGoldenVectorsPass()
    {
        using JsonDocument doc = JsonDocument.Parse(TestPaths.ReadTestVectorJson("vad_and_asr_policy.json"));
        JsonElement root = doc.RootElement;

        // 7a. chunkerCases
        int chunkerCount = 0;
        foreach (JsonElement testCase in root.GetProperty("chunkerCases").EnumerateArray())
        {
            chunkerCount++;
            string name = testCase.GetProperty("name").GetString()!;

            if (testCase.TryGetProperty("presetStandard", out _))
            {
                int frameCount = testCase.GetProperty("frameCount").GetInt32();
                float prob = testCase.GetProperty("prob").GetSingle();
                float[] frame = CreateConstantFrame(512, 0.05f);
                StreamingVADChunker standard = new(StreamingVadConfig.Standard);
                StreamingVADChunker whisper = new(StreamingVadConfig.Whisper);
                for (int i = 0; i < frameCount; i++)
                {
                    _ = standard.Push(frame, prob);
                    _ = whisper.Push(frame, prob);
                }

                Assert.Null(standard.Flush());
                float[]? whisperFlushed = whisper.Flush();
                Assert.NotNull(whisperFlushed);
                Assert.Equal(testCase.GetProperty("expectedWhisperFlushSamples").GetInt32(), whisperFlushed.Length);
            }
            else if (testCase.TryGetProperty("steps", out JsonElement stepsEl))
            {
                StreamingVadConfig cfg = ParseVadConfig(testCase.GetProperty("config"));
                StreamingVADChunker chunker = new(cfg);
                float[] frame = CreateConstantFrame(cfg.FrameSize, 0.2f);
                foreach (JsonElement step in stepsEl.EnumerateArray())
                {
                    if (step.GetProperty("pushProb").ValueKind != JsonValueKind.Null)
                    {
                        _ = chunker.Push(frame, step.GetProperty("pushProb").GetSingle());
                    }

                    Assert.Equal(step.GetProperty("expectedCurrentSamples").GetInt32(), chunker.CurrentSpeechSamples().Length);
                }
            }
            else if (testCase.TryGetProperty("expectedPlateauAfterSilenceFrames", out JsonElement plateauFramesEl))
            {
                StreamingVadConfig cfg = ParseVadConfig(testCase.GetProperty("config"));
                StreamingVADChunker chunker = new(cfg);
                float[] speechFrame = CreateConstantFrame(cfg.FrameSize, 0.25f);
                float[] silentFrame = new float[cfg.FrameSize];
                int speechCount = testCase.GetProperty("speechFrames").GetInt32();
                float speechProb = testCase.GetProperty("speechProb").GetSingle();
                float silenceProb = testCase.GetProperty("silenceProb").GetSingle();

                for (int i = 0; i < speechCount; i++)
                {
                    Assert.Null(chunker.Push(speechFrame, speechProb));
                }

                int plateauAfter = plateauFramesEl.GetInt32();
                for (int i = 0; i < plateauAfter; i++)
                {
                    Assert.Null(chunker.Push(silentFrame, silenceProb));
                }

                int expectedPlateau = testCase.GetProperty("expectedPlateauSamples").GetInt32();
                Assert.Equal(expectedPlateau, chunker.CurrentSpeechSamples().Length);

                int extraChecks = testCase.GetProperty("additionalPlateauCheckSilenceFrames").GetInt32();
                for (int i = 0; i < extraChecks; i++)
                {
                    Assert.Null(chunker.Push(silentFrame, silenceProb));
                    Assert.Equal(expectedPlateau, chunker.CurrentSpeechSamples().Length);
                }

                int commitOnFrame = testCase.GetProperty("expectedCommitOnSilenceFrame").GetInt32();
                int pushedSilence = plateauAfter + extraChecks;
                while (pushedSilence < commitOnFrame - 1)
                {
                    Assert.Null(chunker.Push(silentFrame, silenceProb));
                    pushedSilence++;
                }

                float[]? committed = chunker.Push(silentFrame, silenceProb);
                Assert.NotNull(committed);
                Assert.Equal(testCase.GetProperty("expectedCommitSamples").GetInt32(), committed.Length);
                Assert.Empty(chunker.CurrentSpeechSamples());
            }
            else if (testCase.TryGetProperty("preset", out _))
            {
                StreamingVADChunker chunker = new(StreamingVadConfig.Standard);
                float[] frame = CreateConstantFrame(512, 0.15f);
                int speechCount = testCase.GetProperty("speechFrames").GetInt32();
                float speechProb = testCase.GetProperty("speechProb").GetSingle();
                int silenceBefore = testCase.GetProperty("silenceFramesBeforeCommit").GetInt32();
                float silenceProb = testCase.GetProperty("silenceProb").GetSingle();

                for (int i = 0; i < speechCount; i++)
                {
                    Assert.Null(chunker.Push(frame, speechProb));
                }

                Assert.Equal(speechCount, chunker.BufferedSpeechFrameCount);
                Assert.Equal(0, chunker.TrailingSilenceFrames);

                for (int i = 1; i <= silenceBefore; i++)
                {
                    Assert.Null(chunker.Push(frame, silenceProb));
                    Assert.Equal(i, chunker.TrailingSilenceFrames);
                }

                Assert.NotNull(chunker.Push(frame, silenceProb));
                Assert.Equal(testCase.GetProperty("expectedPostCommitTrailingSilenceFrames").GetInt32(), chunker.TrailingSilenceFrames);
                Assert.Equal(testCase.GetProperty("expectedPostCommitSpeechFrames").GetInt32(), chunker.BufferedSpeechFrameCount);
            }
            else if (testCase.TryGetProperty("runs", out JsonElement runsEl))
            {
                StreamingVadConfig cfg = ParseVadConfig(testCase.GetProperty("config"));
                StreamingVADChunker chunker = new(cfg);
                float[] frame = CreateConstantFrame(cfg.FrameSize, 0.2f);

                foreach (JsonElement run in runsEl.EnumerateArray())
                {
                    int count = run.GetProperty("count").GetInt32();
                    float prob = run.GetProperty("prob").GetSingle();
                    bool expectEmit = run.GetProperty("expectEmit").GetBoolean();

                    float[]? last = null;
                    for (int i = 0; i < count; i++)
                    {
                        last = chunker.Push(frame, prob);
                        if (!expectEmit)
                        {
                            Assert.Null(last);
                        }
                    }

                    if (expectEmit)
                    {
                        Assert.NotNull(last);
                        Assert.Equal(run.GetProperty("expectedSamples").GetInt32(), last.Length);
                    }
                }

                if (testCase.TryGetProperty("expectedFlushSamples", out JsonElement flushEl))
                {
                    float[]? flushed = chunker.Flush();
                    if (flushEl.ValueKind == JsonValueKind.Null)
                    {
                        Assert.Null(flushed);
                    }
                    else
                    {
                        Assert.NotNull(flushed);
                        Assert.Equal(flushEl.GetInt32(), flushed.Length);
                    }
                }

                if (testCase.TryGetProperty("expectedSecondFlushSamples", out JsonElement secondFlushEl))
                {
                    float[]? flushed2 = chunker.Flush();
                    Assert.True(secondFlushEl.ValueKind == JsonValueKind.Null && flushed2 is null, $"Case '{name}' expected null second flush");
                }
            }
            else
            {
                Assert.Fail($"Unhandled chunker case: {name}");
            }
        }

        Assert.Equal(8, chunkerCount);

        // 7b. joinTranscriptsCases
        foreach (JsonElement tc in root.GetProperty("joinTranscriptsCases").EnumerateArray())
        {
            string[] segs = tc.GetProperty("segments").EnumerateArray().Select(static e => e.GetString()!).ToArray();
            string expected = tc.GetProperty("expected").GetString()!;
            Assert.Equal(expected, StreamingVADChunker.JoinTranscripts(segs));
            Assert.Equal(expected, StreamingASREngine.JoinTranscripts(segs));
        }

        // 7c. stripUnstableInterimTrailingPunctuationCases
        foreach (JsonElement tc in root.GetProperty("stripUnstableInterimTrailingPunctuationCases").EnumerateArray())
        {
            string input = tc.GetProperty("input").GetString()!;
            string expected = tc.GetProperty("expected").GetString()!;
            Assert.Equal(expected, StreamingVADChunker.StripUnstableInterimTrailingPunctuation(input));
            Assert.Equal(expected, StreamingASREngine.StripUnstableInterimTrailingPunctuation(input));
        }

        // 7d. silenceVerifiedInterimReuseCases
        foreach (JsonElement tc in root.GetProperty("silenceVerifiedInterimReuseCases").EnumerateArray())
        {
            bool actual = StreamingASREngine.CanReuseSilenceVerifiedInterim(
                tc.GetProperty("rawInterimText").GetString()!,
                tc.GetProperty("currentTrailingSilenceFrames").GetInt32(),
                tc.GetProperty("currentSpeechFrames").GetInt32(),
                tc.GetProperty("lastInterimSpeechFrames").GetInt32(),
                tc.GetProperty("lastInterimTrailingSilenceFrames").GetInt32());
            Assert.Equal(tc.GetProperty("expected").GetBoolean(), actual);
        }

        // 7e. cancelInFlightInterimOnReleaseCases
        foreach (JsonElement tc in root.GetProperty("cancelInFlightInterimOnReleaseCases").EnumerateArray())
        {
            Assert.Equal(
                tc.GetProperty("expectedCancel").GetBoolean(),
                StreamingASREngine.ShouldCancelInFlightInterimOnRelease(tc.GetProperty("trailingSilenceFramesAtStart").GetInt32()));
        }

        // 7f. shouldUseFullRecordingForFinalPassCases
        foreach (JsonElement tc in root.GetProperty("shouldUseFullRecordingForFinalPassCases").EnumerateArray())
        {
            Assert.Equal(
                tc.GetProperty("expected").GetBoolean(),
                StreamingASREngine.ShouldUseFullRecordingForFinalPass(
                    tc.GetProperty("completedSegmentCount").GetInt32(),
                    tc.GetProperty("fullRecordingSampleCount").GetInt32(),
                    tc.GetProperty("tailSegmentSampleCount").GetInt32()));
        }

        // 7g. shouldReconcileSplitRecordingWithFullPassCases
        foreach (JsonElement tc in root.GetProperty("shouldReconcileSplitRecordingWithFullPassCases").EnumerateArray())
        {
            Assert.Equal(
                tc.GetProperty("expected").GetBoolean(),
                StreamingASREngine.ShouldReconcileSplitRecordingWithFullPass(
                    tc.GetProperty("completedSegmentCount").GetInt32(),
                    tc.GetProperty("fullRecordingSampleCount").GetInt32()));
        }

        // 7h. recommendedMaxTokensCases
        foreach (JsonElement tc in root.GetProperty("recommendedMaxTokensCases").EnumerateArray())
        {
            string userPrompt = tc.TryGetProperty("userPrompt", out JsonElement up)
                ? up.GetString()!
                : tc.GetProperty("prefix").GetString()!
                  + string.Concat(Enumerable.Repeat(tc.GetProperty("repeatToken").GetString()!, tc.GetProperty("repeatCount").GetInt32()))
                  + tc.GetProperty("suffix").GetString()!;

            int actual = PromptBuilder.RecommendedMaxTokens(userPrompt);
            Assert.Equal(tc.GetProperty("expectedExact").GetInt32(), actual);
            Assert.Equal(actual, RewriteLLMEngine.RecommendedMaxTokens(userPrompt));
            if (tc.TryGetProperty("expectedMin", out JsonElement minEl))
            {
                Assert.True(actual >= minEl.GetInt32());
            }

            if (tc.TryGetProperty("expectedMaxExclusive", out JsonElement maxEl))
            {
                Assert.True(actual < maxEl.GetInt32());
            }
        }

        // 7i. urlNormalizationCases & isLocalhostCases
        foreach (JsonElement tc in root.GetProperty("urlNormalizationCases").EnumerateArray())
        {
            string? expected = tc.GetProperty("expected").ValueKind == JsonValueKind.Null
                ? null
                : tc.GetProperty("expected").GetString();
            Assert.Equal(expected, LlamaCppClient.NormalizedRootUrl(tc.GetProperty("input").GetString()));
        }

        foreach (JsonElement tc in root.GetProperty("isLocalhostCases").EnumerateArray())
        {
            string input = tc.GetProperty("input").GetString()!;
            bool expected = tc.GetProperty("expected").GetBoolean();
            Assert.Equal(expected, LlamaCppClient.IsLocalhostUrl(input));
            Assert.Equal(expected, AppStatusEvaluator.IsLocalAddress(input));
        }
    }

    // -------------------------------------------------------------------------
    // 8. hotkey_and_queue.json (+ ime_protocol.json resolveCommitOutcome table)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HotkeyAndQueue_AllGoldenVectorsPass()
    {
        using JsonDocument doc = JsonDocument.Parse(TestPaths.ReadTestVectorJson("hotkey_and_queue.json"));
        JsonElement root = doc.RootElement;

        // 8a. timingConstants
        JsonElement timing = root.GetProperty("timingConstants");
        Assert.Equal(MultiModeHotkeyStateMachine.DefaultDoubleTapWindowSeconds, timing.GetProperty("doubleTapWindowSeconds").GetDouble());
        Assert.Equal(MultiModeHotkeyStateMachine.DefaultQuickTapMaxDurationSeconds, timing.GetProperty("quickTapMaxDurationSeconds").GetDouble());
        Assert.Equal(MultiModeHotkeyStateMachine.DefaultChordUpgradeWindowSeconds, timing.GetProperty("chordUpgradeWindowSeconds").GetDouble());
        Assert.Equal(MultiModeHotkeyStateMachine.DefaultTapToggleStopDebounceSeconds, timing.GetProperty("tapToggleStopDebounceSeconds").GetDouble());

        // 8b. legacyHotkeyStateMachineCases
        int legacyCount = 0;
        foreach (JsonElement tc in root.GetProperty("legacyHotkeyStateMachineCases").EnumerateArray())
        {
            legacyCount++;
            HotkeyStateMachine sm = new(
                doubleTapWindow: tc.GetProperty("doubleTapWindow").GetDouble(),
                quickTapMaxDuration: tc.GetProperty("quickTapMaxDuration").GetDouble(),
                escapeKeyCode: 53);

            foreach (JsonElement step in tc.GetProperty("steps").EnumerateArray())
            {
                HotkeyAction? actual = step.GetProperty("op").GetString() switch
                {
                    "triggerDown" => sm.HandleTriggerDown(step.GetProperty("at").GetDouble()),
                    "triggerUp" => sm.HandleTriggerUp(step.GetProperty("at").GetDouble()),
                    "otherKeyDown" => sm.HandleOtherKeyDown(step.GetProperty("keyCode").GetInt32()),
                    string op => throw new InvalidOperationException($"Unknown op: {op}"),
                    null => throw new InvalidOperationException("Missing op"),
                };

                HotkeyAction? expected = ParseNullableHotkeyAction(step.GetProperty("expectedAction"));
                Assert.Equal(expected, actual);

                if (step.TryGetProperty("expectedPhase", out JsonElement phaseEl))
                {
                    HotkeyStateMachine.PhaseKind expectedPhase = phaseEl.GetString() switch
                    {
                        "idle" => HotkeyStateMachine.PhaseKind.Idle,
                        "locked" => HotkeyStateMachine.PhaseKind.Locked,
                        "holding" => HotkeyStateMachine.PhaseKind.Holding,
                        string p => throw new InvalidOperationException($"Unknown phase: {p}"),
                        null => throw new InvalidOperationException("Missing phase"),
                    };
                    Assert.Equal(expectedPhase, sm.Phase.Kind);
                }
            }
        }

        Assert.Equal(5, legacyCount);

        // 8c. multiModeHotkeyCases
        int multiCount = 0;
        foreach (JsonElement tc in root.GetProperty("multiModeHotkeyCases").EnumerateArray())
        {
            multiCount++;
            string name = tc.GetProperty("name").GetString()!;

            if (name == "windowsTapToggle250msStopDebounce")
            {
                MultiModeHotkeyStateMachine sm = new(
                    activationMode: HotkeyActivationMode.SingleTapToggle,
                    dictationShortcuts: [ShortcutBinding.RightAlt],
                    translationShortcuts: [ShortcutBinding.RightAltShift],
                    tapToggleStopDebounce: tc.GetProperty("stopDebounceSeconds").GetDouble());

                foreach (JsonElement step in tc.GetProperty("steps").EnumerateArray())
                {
                    double at = step.GetProperty("at").GetDouble();
                    HotkeyEvent? ev = sm.HandleFlagsChanged(ShortcutBinding.VkRMenu, ModifierFlags.RightAlt, at);
                    // Release key immediately after press so next tap starts cleanly.
                    _ = sm.HandleFlagsChanged(ShortcutBinding.VkRMenu, ModifierFlags.None, at + 0.02);

                    if (step.GetProperty("expectedEvent").ValueKind == JsonValueKind.Null)
                    {
                        Assert.Null(ev);
                    }
                    else
                    {
                        Assert.NotNull(ev);
                        Assert.Equal(ParseHotkeyEventKind(step.GetProperty("expectedEvent").GetString()!), ev.Kind);
                    }
                }
            }
            else if (name == "windowsTranslationStandaloneShiftLanguageCycle")
            {
                string[] targets = tc.GetProperty("targetLanguages").EnumerateArray().Select(static e => e.GetString()!).ToArray();
                string activeCode = tc.GetProperty("initialActive").GetString()!;
                MultiModeHotkeyStateMachine sm = new(
                    activationMode: HotkeyActivationMode.SingleTapToggle,
                    dictationShortcuts: [ShortcutBinding.RightFn],
                    translationShortcuts: [ShortcutBinding.RightFnShift])
                {
                    CanCycleTranslationLanguage = targets.Length > 1,
                };

                double t = 1.0;
                foreach (JsonElement step in tc.GetProperty("steps").EnumerateArray())
                {
                    string op = step.GetProperty("op").GetString()!;
                    string expectedActive = step.GetProperty("expectedActive").GetString()!;

                    switch (op)
                    {
                        case "startTranslationWithChordShift":
                        {
                            HotkeyDispatchAction act = sm.ProcessFlagsChanged(0, ModifierFlags.RightFn | ModifierFlags.LeftShift, t);
                            Assert.Equal(HotkeyDispatchActionKind.StartRecording, act.Kind);
                            Assert.Equal(HotkeyMode.Translation, act.Mode);
                            break;
                        }
                        case "releaseChordShift":
                        {
                            HotkeyDispatchAction relFn = sm.ProcessFlagsChanged(0, ModifierFlags.LeftShift, t + 0.05);
                            Assert.Equal(HotkeyDispatchActionKind.None, relFn.Kind);
                            HotkeyDispatchAction relShift = sm.ProcessFlagsChanged(ShortcutBinding.VkLShift, ModifierFlags.None, t + 0.08);
                            Assert.Equal(HotkeyDispatchActionKind.None, relShift.Kind);
                            break;
                        }
                        case "standaloneShiftTap":
                        {
                            HotkeyDispatchAction down = sm.ProcessFlagsChanged(ShortcutBinding.VkLShift, ModifierFlags.LeftShift, t + 0.5);
                            Assert.Equal(HotkeyDispatchActionKind.None, down.Kind);
                            HotkeyDispatchAction up = sm.ProcessFlagsChanged(ShortcutBinding.VkLShift, ModifierFlags.None, t + 0.6);
                            Assert.Equal(HotkeyDispatchActionKind.CycleTranslationLanguage, up.Kind);
                            int idx = Array.IndexOf(targets, activeCode);
                            activeCode = targets[(idx + 1) % targets.Length];
                            break;
                        }
                        default:
                            Assert.Fail($"Unknown op '{op}'");
                            break;
                    }

                    Assert.Equal(expectedActive, activeCode);
                    t += 1.0;
                }
            }
            else
            {
                HotkeyActivationModeExtensions.TryParseWire(tc.GetProperty("activationMode").GetString(), out HotkeyActivationMode activationMode);
                ShortcutBinding[] dictation = tc.GetProperty("dictationShortcuts").EnumerateArray().Select(ParseMacShortcutSpec).ToArray();
                ShortcutBinding[] translation = tc.GetProperty("translationShortcuts").EnumerateArray().Select(ParseMacShortcutSpec).ToArray();

                MultiModeHotkeyStateMachine sm = new(
                    activationMode: activationMode,
                    dictationShortcuts: dictation,
                    translationShortcuts: translation,
                    escapeKeyCode: 53);

                foreach (JsonElement step in tc.GetProperty("steps").EnumerateArray())
                {
                    string op = step.GetProperty("op").GetString()!;
                    if (op == "forceLocked")
                    {
                        HotkeyMode m = ParseHotkeyMode(step.GetProperty("mode").GetString()!);
                        sm.ForceLocked(m);
                    }
                    else
                    {
                        int keyCode = step.GetProperty("keyCode").GetInt32();
                        ModifierFlags flags = ParseMacModifierFlags(step.GetProperty("flags"));
                        double at = step.GetProperty("at").GetDouble();
                        HotkeyEvent? actual = op switch
                        {
                            "flagsChanged" => sm.HandleFlagsChanged(keyCode, flags, at),
                            "keyDown" => sm.HandleKeyDown(keyCode, flags, at),
                            _ => throw new InvalidOperationException($"Unknown op: {op}"),
                        };

                        JsonElement expEl = step.GetProperty("expectedEvent");
                        if (expEl.ValueKind == JsonValueKind.Null)
                        {
                            Assert.Null(actual);
                        }
                        else
                        {
                            Assert.NotNull(actual);
                            Assert.Equal(ParseHotkeyEventKind(expEl.GetProperty("kind").GetString()!), actual.Kind);
                            if (expEl.TryGetProperty("mode", out JsonElement modeEl))
                            {
                                Assert.Equal(ParseHotkeyMode(modeEl.GetString()!), actual.Mode);
                            }

                            if (expEl.TryGetProperty("locked", out JsonElement lockedEl))
                            {
                                Assert.Equal(lockedEl.GetBoolean(), actual.Locked);
                            }
                        }
                    }

                    if (step.TryGetProperty("expectedPhase", out JsonElement expPhase))
                    {
                        string phaseText = expPhase.GetString()!;
                        if (phaseText == "idle")
                        {
                            Assert.Equal(MultiModeHotkeyStateMachine.PhaseKind.Idle, sm.Phase.Kind);
                        }
                        else if (phaseText.StartsWith("locked:", StringComparison.Ordinal))
                        {
                            Assert.Equal(MultiModeHotkeyStateMachine.PhaseKind.Locked, sm.Phase.Kind);
                            Assert.Equal(ParseHotkeyMode(phaseText["locked:".Length..]), sm.Phase.Mode);
                        }
                    }
                }
            }
        }

        Assert.Equal(6, multiCount);

        // 8d. shouldConsumeKeyDownCases
        foreach (JsonElement tc in root.GetProperty("shouldConsumeKeyDownCases").EnumerateArray())
        {
            HotkeyEvent ev = new(ParseHotkeyEventKind(tc.GetProperty("event").GetString()!));
            Assert.Equal(
                tc.GetProperty("expected").GetBoolean(),
                MultiModeHotkeyStateMachine.ShouldConsumeKeyDown(ev, tc.GetProperty("keyCode").GetInt32(), escapeKeyCode: 53));
        }

        // 8e. windowsHotkeyRecorderValidationCases
        int validatorCount = 0;
        foreach (JsonElement tc in root.GetProperty("windowsHotkeyRecorderValidationCases").EnumerateArray())
        {
            validatorCount++;
            HotkeyMode targetAction = ParseHotkeyMode(tc.GetProperty("targetAction").GetString()!);
            ShortcutBinding[] dictBindings = tc.GetProperty("dictationBindings")
                .EnumerateArray()
                .Select(static e =>
                {
                    Assert.True(HotkeyRecorderValidator.TryParseDisplayInput(e.GetString()!, out ShortcutBinding? b));
                    return b!;
                })
                .ToArray();
            ShortcutBinding[] transBindings = tc.GetProperty("translationBindings")
                .EnumerateArray()
                .Select(static e =>
                {
                    Assert.True(HotkeyRecorderValidator.TryParseDisplayInput(e.GetString()!, out ShortcutBinding? b));
                    return b!;
                })
                .ToArray();

            HotkeyValidationResult result = HotkeyRecorderValidator.ValidateDisplayInput(
                tc.GetProperty("input").GetString()!,
                targetAction,
                dictBindings,
                transBindings);

            Assert.Equal(tc.GetProperty("expectedAccepted").GetBoolean(), result.IsAccepted);
            if (tc.TryGetProperty("expectedDisplay", out JsonElement dispEl))
            {
                Assert.Equal(dispEl.GetString()!, result.DisplayName);
            }

            if (tc.TryGetProperty("expectedError", out JsonElement errEl))
            {
                Assert.Equal(errEl.GetString()!, result.ErrorMessage);
            }

            if (tc.TryGetProperty("expectedNoOp", out JsonElement noopEl))
            {
                Assert.Equal(noopEl.GetBoolean(), result.IsNoOp);
            }
        }

        Assert.Equal(10, validatorCount);

        // 8f. markedDraftKeyGateCases
        JsonElement gateCases = root.GetProperty("markedDraftKeyGateCases");
        Assert.Equal(MarkedDraftKeyGate<string>.MaxBufferedEvents, gateCases.GetProperty("maxBufferedEvents").GetInt32());

        foreach (JsonElement tc in gateCases.GetProperty("shouldBufferKeyDownCases").EnumerateArray())
        {
            Assert.Equal(
                tc.GetProperty("expected").GetBoolean(),
                MarkedDraftKeyGate<string>.ShouldBufferMacKeyDown(
                    tc.GetProperty("keyCode").GetInt32(),
                    ParseMacModifierFlags(tc.GetProperty("flags"))));
        }

        MarkedDraftKeyGate<string> gate = new(MarkedDraftKeyGate<string>.ShouldBufferMacKeyDown);
        RunKeyGateSteps(gate, gateCases.GetProperty("fifoOrderingSequence").GetProperty("steps"));
        RunKeyGateSteps(gate, gateCases.GetProperty("fifoOrderingSequence").GetProperty("consumeWithoutReplaySteps"));

        // 8g. idleEscapeAndInterruptCases
        JsonElement idleCases = root.GetProperty("idleEscapeAndInterruptCases");
        foreach (JsonElement tc in idleCases.GetProperty("shouldConsumeIdleEscape").EnumerateArray())
        {
            Assert.Equal(
                tc.GetProperty("expected").GetBoolean(),
                MultiModeHotkeyStateMachine.ShouldConsumeIdleEscape(ParsePipelinePhase(tc.GetProperty("phase").GetString()!)));
        }

        foreach (JsonElement tc in idleCases.GetProperty("resolveIdleEscapeAction").EnumerateArray())
        {
            IdleEscapeAction expected = tc.GetProperty("expected").GetString() switch
            {
                "ignore" => IdleEscapeAction.Ignore,
                "cancelSelectionPreview" => IdleEscapeAction.CancelSelectionPreview,
                "commitExistingDraft" => IdleEscapeAction.CommitExistingDraft,
                "cancelPendingCommit" => IdleEscapeAction.CancelPendingCommit,
                string other => throw new InvalidOperationException($"Unknown idle escape action: {other}"),
                null => throw new InvalidOperationException("Missing expected"),
            };
            Assert.Equal(
                expected,
                MultiModeHotkeyStateMachine.ResolveIdleEscapeAction(
                    ParsePipelinePhase(tc.GetProperty("phase").GetString()!),
                    tc.GetProperty("hasPendingDraftWithText").GetBoolean()));
        }

        foreach (JsonElement tc in idleCases.GetProperty("canInterruptPhaseForNewRecording").EnumerateArray())
        {
            Assert.Equal(
                tc.GetProperty("expected").GetBoolean(),
                MultiModeHotkeyStateMachine.CanInterruptPhaseForNewRecording(
                    ParsePipelinePhase(tc.GetProperty("phase").GetString()!),
                    tc.GetProperty("hasUserIntervenedOnPendingDraft").GetBoolean()));
        }

        // 8h. sentenceQueueCases
        int queueCaseCount = 0;
        foreach (JsonElement tc in root.GetProperty("sentenceQueueCases").EnumerateArray())
        {
            queueCaseCount++;
            await RunSentenceQueueGoldenCaseAsync(tc);
        }

        Assert.Equal(6, queueCaseCount);

        // 8i. imeProtocolGuardCases
        JsonElement imeCases = root.GetProperty("imeProtocolGuardCases");
        foreach (JsonElement tc in imeCases.GetProperty("hasLiveMarkedRange").EnumerateArray())
        {
            Assert.Equal(
                tc.GetProperty("expected").GetBoolean(),
                IMEBridgeProtocol.HasLiveMarkedRange(tc.GetProperty("location").GetInt32(), tc.GetProperty("length").GetInt32()));
        }

        foreach (JsonElement tc in imeCases.GetProperty("matchesClientMarkedSubstring").EnumerateArray())
        {
            Assert.Equal(
                tc.GetProperty("result").GetBoolean(),
                IMEBridgeProtocol.MatchesClientMarkedSubstring(tc.GetProperty("expected").GetString(), tc.GetProperty("actual").GetString()));
        }

        foreach (JsonElement tc in imeCases.GetProperty("isClientMarkedDraftSafeToCommit").EnumerateArray())
        {
            bool actual = IMEBridgeProtocol.IsClientMarkedDraftSafeToCommit(
                expectedMarkedText: tc.GetProperty("expectedMarkedText").GetString()!,
                markedRange: new TextSpanRange(tc.GetProperty("markedLocation").GetInt32(), tc.GetProperty("markedLength").GetInt32()),
                clientVerifiedLiveSubstring: tc.GetProperty("clientVerifiedLiveSubstring").GetBoolean(),
                substringAtMarkedRange: ReadNullableString(tc, "substringAtMarkedRange"),
                substringBeforeCaret: ReadNullableString(tc, "substringBeforeCaret"),
                tailSubstringBeforeCaret: ReadNullableString(tc, "tailSubstringBeforeCaret"));
            Assert.Equal(tc.GetProperty("expected").GetBoolean(), actual);
        }

        foreach (JsonElement tc in imeCases.GetProperty("matchesClientBundle").EnumerateArray())
        {
            Assert.Equal(
                tc.GetProperty("expected").GetBoolean(),
                IMEBridgeProtocol.MatchesClientBundle(
                    tc.GetProperty("expectedTargetBundleID").GetString(),
                    tc.GetProperty("clientBundleID").GetString()));
        }

        foreach (JsonElement tc in imeCases.GetProperty("shouldInsertCommit").EnumerateArray())
        {
            Assert.Equal(
                tc.GetProperty("expected").GetBoolean(),
                IMEBridgeProtocol.ShouldInsertCommit(
                    tc.GetProperty("hadLocalMarkedText").GetBoolean(),
                    new TextSpanRange(tc.GetProperty("markedLocation").GetInt32(), tc.GetProperty("markedLength").GetInt32())));
        }

        JsonElement trackerSpec = imeCases.GetProperty("endedSessionTrackerFifo");
        EndedSessionTracker endedTracker = new(trackerSpec.GetProperty("capacity").GetInt32());
        foreach (JsonElement opEl in trackerSpec.GetProperty("operations").EnumerateArray())
        {
            string sid = opEl.GetProperty("sessionID").GetString()!;
            if (opEl.GetProperty("op").GetString() == "markEnded")
            {
                endedTracker.MarkEnded(sid);
            }
            else
            {
                Assert.Equal(opEl.GetProperty("expected").GetBoolean(), endedTracker.IsEnded(sid));
            }
        }

        // 8j. Verify ime_protocol.json resolveCommitOutcome truth table
        foreach (CommitOutcomeTruthRowSpec row in SharedSpecLoader.ImeProtocol.ResolveCommitOutcome.TruthTable)
        {
            LiveDraftCommitOutcome expectedOutcome = row.Outcome switch
            {
                "committedInPlace" => LiveDraftCommitOutcome.CommittedInPlace,
                "skippedByUser" => LiveDraftCommitOutcome.SkippedByUser,
                "fallbackToPaste" => LiveDraftCommitOutcome.FallbackToPaste,
                "fallbackToClipboard" => LiveDraftCommitOutcome.FallbackToClipboard,
                _ => throw new InvalidOperationException($"Unknown outcome: {row.Outcome}"),
            };

            Assert.Equal(
                expectedOutcome,
                LiveDraftSession.ResolveCommitOutcome(
                    row.CommittedInPlace,
                    row.HasUserIntervened,
                    row.HadInsertedDraft,
                    row.IsTargetFrontmost));
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static async Task RunSentenceQueueGoldenCaseAsync(JsonElement tc)
    {
        string name = tc.GetProperty("name").GetString()!;
        CapturedContext dummyCtx = new() { BundleId = "notepad.exe", AppName = "Notepad" };

        if (tc.TryGetProperty("action", out JsonElement actionEl) && actionEl.GetString() == "escape")
        {
            using SentenceQueueCoordinator queue = new();
            foreach (JsonElement qid in tc.GetProperty("queuedProcessingIds").EnumerateArray())
            {
                queue.EnqueueProcessingSentence(dummyCtx, customId: qid.GetString()!);
            }

            if (tc.GetProperty("activeRecordingId").ValueKind != JsonValueKind.Null)
            {
                queue.BeginRecordingSentence(dummyCtx, customId: tc.GetProperty("activeRecordingId").GetString()!);
            }

            SentenceQueueEscapeResult esc = queue.HandleEscape();
            Assert.Equal(
                tc.GetProperty("expectedCancelledIds").EnumerateArray().Select(static e => e.GetString()!).ToArray(),
                esc.CancelledIds.ToArray());
            Assert.Equal(
                tc.GetProperty("expectedSurvivingIds").EnumerateArray().Select(static e => e.GetString()!).ToArray(),
                esc.SurvivingIds.ToArray());
            return;
        }

        if (tc.TryGetProperty("queuedSentenceCount", out JsonElement offlineCountEl))
        {
            using SentenceQueueCoordinator queue = new();
            int count = offlineCountEl.GetInt32();
            bool shouldSave = !tc.GetProperty("incognitoMode").GetBoolean();
            List<QueuedSentence> items = [];
            for (int i = 0; i < count; i++)
            {
                items.Add(queue.EnqueueProcessingSentence(dummyCtx, audioSamples: new float[8000], audioDurationSeconds: 0.5));
            }

            int savedAudioCounter = 0;
            SentenceQueueBatchSummary? lastSummary = null;
            foreach (QueuedSentence item in items)
            {
                lastSummary = await queue.MarkSentenceOfflineFailureAsync(
                    item.SequenceId,
                    shouldPreserveAudio: shouldSave,
                    preserveAudioAsync: (_, _) =>
                    {
                        savedAudioCounter++;
                        return Task.FromResult(true);
                    });
            }

            Assert.NotNull(lastSummary);
            int expectedSaved = tc.GetProperty("expectedSavedAudioCount").GetInt32();
            Assert.Equal(expectedSaved, savedAudioCounter);
            Assert.Equal(expectedSaved, lastSummary.OfflineSavedAudioCount);
            return;
        }

        List<string> writtenClipboard = [];
        using SentenceQueueCoordinator coordinator = new(text => writtenClipboard.Add(text));
        List<(QueuedSentence Sentence, string Text, int CompletionOrder, bool TargetFocused)> entries = [];
        int idx = 0;
        foreach (JsonElement sEl in tc.GetProperty("sentences").EnumerateArray())
        {
            idx++;
            string sid = sEl.GetProperty("id").GetString()!;
            string text = sEl.GetProperty("text").GetString()!;
            int compOrder = sEl.TryGetProperty("completionOrder", out JsonElement co) ? co.GetInt32() : idx;
            bool focused = sEl.GetProperty("targetFocusedAtCommit").GetBoolean();
            QueuedSentence queued = coordinator.EnqueueProcessingSentence(dummyCtx, customId: sid);
            entries.Add((queued, text, compOrder, focused));
        }

        List<string> actualCommitOrder = [];
        SentenceQueueBatchSummary? batchSummary = null;
        foreach ((QueuedSentence sentence, string text, int _, bool targetFocused) in entries.OrderBy(static e => e.CompletionOrder))
        {
            SentenceQueueBatchSummary? maybeSummary = await coordinator.CompleteSentenceProcessingAsync(
                sentence.SequenceId,
                rawTranscript: text,
                finalText: text,
                deliverAsync: (s, _) =>
                {
                    actualCommitOrder.Add(s.Id);
                    return Task.FromResult(targetFocused
                        ? SentenceDeliveryOutcome.Pasted
                        : SentenceDeliveryOutcome.FocusLostCopiedToClipboard);
                });
            if (maybeSummary is not null)
            {
                batchSummary = maybeSummary;
            }
        }

        Assert.NotNull(batchSummary);

        if (tc.TryGetProperty("expectedCommitOrder", out JsonElement orderEl))
        {
            string[] expectedOrder = orderEl.EnumerateArray().Select(static e => e.GetString()!).ToArray();
            Assert.Equal(expectedOrder, actualCommitOrder.ToArray());
            Assert.Equal(expectedOrder, batchSummary.CommittedOrderIds.ToArray());
        }

        if (tc.TryGetProperty("expectedClipboardTexts", out JsonElement clipEl))
        {
            string[] expectedClips = clipEl.EnumerateArray().Select(static e => e.GetString()!).ToArray();
            Assert.Equal(expectedClips, batchSummary.ClipboardFallbackTexts.ToArray());
            Assert.NotEmpty(writtenClipboard);
            Assert.Equal(SentenceQueueCoordinator.JoinSentencesForClipboard(expectedClips), writtenClipboard[^1]);
        }

        if (tc.TryGetProperty("expectedVoiceBarToast", out JsonElement toastEl))
        {
            string? expectedToast = toastEl.ValueKind == JsonValueKind.Null ? null : toastEl.GetString();
            Assert.True(
                string.Equals(expectedToast, batchSummary.VoiceBarToast, StringComparison.Ordinal),
                $"Case '{name}' toast mismatch: expected '{expectedToast}', actual '{batchSummary.VoiceBarToast}'");
        }
    }

    private static void RunKeyGateSteps(MarkedDraftKeyGate<string> gate, JsonElement steps)
    {
        foreach (JsonElement step in steps.EnumerateArray())
        {
            string op = step.GetProperty("op").GetString()!;
            switch (op)
            {
                case "setArmed":
                    gate.SetArmed(step.GetProperty("armed").GetBoolean());
                    if (step.TryGetProperty("expectedArmed", out JsonElement expArmed))
                    {
                        Assert.Equal(expArmed.GetBoolean(), gate.IsArmed);
                    }

                    break;

                case "keyDown":
                {
                    bool consumeWithoutReplay = step.TryGetProperty("consumeWithoutReplay", out JsonElement cwr) && cwr.GetBoolean();
                    string label = step.GetProperty("label").GetString()!;
                    MarkedDraftKeyDownDecision decision = gate.HandleKeyDown(
                        step.GetProperty("keyCode").GetInt32(),
                        ParseMacModifierFlags(step.GetProperty("flags")),
                        step.GetProperty("isActiveTap").GetBoolean(),
                        step.GetProperty("isAutorepeat").GetBoolean(),
                        () => label,
                        consumeWithoutReplay);

                    MarkedDraftKeyDownDecision expected = step.GetProperty("expectedDecision").GetString() switch
                    {
                        "passThrough" => MarkedDraftKeyDownDecision.PassThrough,
                        "notifyWithoutBuffering" => MarkedDraftKeyDownDecision.NotifyWithoutBuffering,
                        "bufferAndTriggerCommit" => MarkedDraftKeyDownDecision.BufferAndTriggerCommit,
                        "bufferWhileDraining" => MarkedDraftKeyDownDecision.BufferWhileDraining,
                        string d => throw new InvalidOperationException($"Unknown decision: {d}"),
                        null => throw new InvalidOperationException("Missing expectedDecision"),
                    };
                    Assert.Equal(expected, decision);

                    if (step.TryGetProperty("expectedArmed", out JsonElement expArmed2))
                    {
                        Assert.Equal(expArmed2.GetBoolean(), gate.IsArmed);
                    }

                    if (step.TryGetProperty("expectedDraining", out JsonElement expDraining))
                    {
                        Assert.Equal(expDraining.GetBoolean(), gate.IsDraining);
                    }

                    break;
                }

                case "shouldDropAutorepeat":
                    Assert.Equal(
                        step.GetProperty("expected").GetBoolean(),
                        gate.ShouldDropAutorepeat(step.GetProperty("keyCode").GetInt32()));
                    break;

                case "keyUp":
                {
                    string label = step.GetProperty("label").GetString()!;
                    bool buffered = gate.HandleKeyUp(
                        step.GetProperty("keyCode").GetInt32(),
                        step.GetProperty("isActiveTap").GetBoolean(),
                        () => label);
                    Assert.Equal(step.GetProperty("expectedBuffered").GetBoolean(), buffered);
                    break;
                }

                case "drain":
                {
                    IReadOnlyList<string> drained = gate.DrainBufferedEvents();
                    string[] expected = step.GetProperty("expectedEvents").EnumerateArray().Select(static e => e.GetString()!).ToArray();
                    Assert.Equal(expected, drained.ToArray());
                    if (step.TryGetProperty("expectedDraining", out JsonElement expDrain))
                    {
                        Assert.Equal(expDrain.GetBoolean(), gate.IsDraining);
                    }

                    break;
                }

                default:
                    Assert.Fail($"Unknown keyGate op: {op}");
                    break;
            }
        }
    }

    private static IReadOnlyList<DictionaryEntry> ParseDictionaryEntries(JsonElement arrayEl)
    {
        List<DictionaryEntry> list = [];
        long id = 0;
        foreach (JsonElement item in arrayEl.EnumerateArray())
        {
            list.Add(new DictionaryEntry(
                ++id,
                item.GetProperty("spokenForm").GetString()!,
                item.GetProperty("writtenForm").GetString()!,
                item.GetProperty("notes").GetString()!,
                FixedTimestamp,
                DictionaryEntrySourceExtensions.ParseWireOrDefault(item.GetProperty("source").GetString())));
        }

        return list;
    }

    private static CapturedContext ParseCapturedContext(JsonElement el)
    {
        DictationMode? requestedMode = null;
        if (el.TryGetProperty("requestedMode", out JsonElement rmEl) && rmEl.ValueKind == JsonValueKind.String)
        {
            requestedMode = DictationModeExtensions.ParseWireOrDefault(rmEl.GetString());
        }

        TranslationLanguage? targetLang = null;
        if (el.TryGetProperty("translationTargetLanguageCode", out JsonElement langEl) && langEl.ValueKind == JsonValueKind.String)
        {
            targetLang = TranslationCatalog.LanguageForCode(langEl.GetString());
        }

        return new CapturedContext
        {
            BundleId = el.GetProperty("bundleID").GetString()!,
            AppName = el.GetProperty("appName").GetString()!,
            WindowTitle = el.GetProperty("windowTitle").GetString()!,
            Scene = WritingSceneExtensions.ParseWireOrDefault(el.GetProperty("scene").GetString()),
            CustomInstruction = el.GetProperty("customInstruction").GetString()!,
            SelectedText = el.GetProperty("selectedText").GetString()!,
            RequestedMode = requestedMode,
            TranslationTargetLanguage = targetLang,
        };
    }

    private static LearnedCorrection[] ParseLearnedCorrections(JsonElement arrayEl) =>
        arrayEl.EnumerateArray()
            .Select(static e => new LearnedCorrection(
                e.GetProperty("spokenForm").GetString()!,
                e.GetProperty("writtenForm").GetString()!))
            .ToArray();

    private static DictationRecord ParseMinimalDictationRecord(long id, JsonElement el) => new(
        id,
        FixedTimestamp,
        el.GetProperty("appName").GetString()!,
        el.GetProperty("bundleID").GetString()!,
        DictationModeExtensions.ParseWireOrDefault(el.GetProperty("mode").GetString()),
        el.GetProperty("rawTranscript").GetString()!,
        el.GetProperty("finalText").GetString()!,
        string.Empty,
        100,
        100,
        2.0);

    private static DiffPiece ParseDiffPiece(JsonElement el)
    {
        string text = el.GetProperty("text").GetString()!;
        return el.GetProperty("kind").GetString() switch
        {
            "same" => DiffPiece.Same(text),
            "removed" => DiffPiece.Removed(text),
            "added" => DiffPiece.Added(text),
            string k => throw new InvalidOperationException($"Unknown diff kind: {k}"),
            null => throw new InvalidOperationException("Missing diff kind"),
        };
    }

    private static StreamingVadConfig ParseVadConfig(JsonElement el)
    {
        StreamingVadConfig cfg = new();
        if (el.TryGetProperty("frameSize", out JsonElement v)) cfg = cfg with { FrameSize = v.GetInt32() };
        if (el.TryGetProperty("speechThreshold", out v)) cfg = cfg with { SpeechThreshold = v.GetSingle() };
        if (el.TryGetProperty("preRollFrames", out v)) cfg = cfg with { PreRollFrames = v.GetInt32() };
        if (el.TryGetProperty("trailingPadFrames", out v)) cfg = cfg with { TrailingPadFrames = v.GetInt32() };
        if (el.TryGetProperty("minSpeechFrames", out v)) cfg = cfg with { MinSpeechFrames = v.GetInt32() };
        if (el.TryGetProperty("minCommitSpeechFrames", out v)) cfg = cfg with { MinCommitSpeechFrames = v.GetInt32() };
        if (el.TryGetProperty("commitSilenceFrames", out v)) cfg = cfg with { CommitSilenceFrames = v.GetInt32() };
        if (el.TryGetProperty("shortSpeechCommitSilenceFrames", out v)) cfg = cfg with { ShortSpeechCommitSilenceFrames = v.GetInt32() };
        if (el.TryGetProperty("maxSegmentFrames", out v)) cfg = cfg with { MaxSegmentFrames = v.GetInt32() };
        return cfg;
    }

    private static float[] CreateConstantFrame(int length, float value)
    {
        float[] frame = new float[length];
        Array.Fill(frame, value);
        return frame;
    }

    private static void AssertOrderingTokens(string text, JsonElement tokensEl)
    {
        int prevIndex = -1;
        foreach (JsonElement tokenEl in tokensEl.EnumerateArray())
        {
            string token = tokenEl.GetString()!;
            int idx = text.IndexOf(token, StringComparison.Ordinal);
            Assert.True(idx > prevIndex, $"Expected token '{token}' after index {prevIndex}, found {idx}.");
            prevIndex = idx;
        }
    }

    private static TimeZoneInfo ResolveTimeZone(string ianaOrId, string? windowsId)
    {
        if (string.Equals(ianaOrId, "UTC", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Utc;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(ianaOrId, out TimeZoneInfo? tz))
        {
            return tz;
        }

        if (!string.IsNullOrEmpty(windowsId) && TimeZoneInfo.TryFindSystemTimeZoneById(windowsId, out TimeZoneInfo? winTz))
        {
            return winTz;
        }

        throw new TimeZoneNotFoundException($"Could not resolve timezone '{ianaOrId}' / '{windowsId}'.");
    }

    private static DateTimeOffset ParseLocalDateInTimeZone(JsonElement el, TimeZoneInfo tz)
    {
        DateTime local = new(
            el.GetProperty("year").GetInt32(),
            el.GetProperty("month").GetInt32(),
            el.GetProperty("day").GetInt32(),
            el.GetProperty("hour").GetInt32(),
            el.GetProperty("minute").GetInt32(),
            0,
            DateTimeKind.Unspecified);
        TimeSpan offset = tz.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    private static HotkeyAction? ParseNullableHotkeyAction(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return el.GetString() switch
        {
            "startRecording" => HotkeyAction.StartRecording,
            "lockRecording" => HotkeyAction.LockRecording,
            "stopAndCommit" => HotkeyAction.StopAndCommit,
            "cancelRecording" => HotkeyAction.CancelRecording,
            string other => throw new InvalidOperationException($"Unknown HotkeyAction: {other}"),
            null => null,
        };
    }

    private static HotkeyEventKind ParseHotkeyEventKind(string raw) => raw switch
    {
        "startRecording" => HotkeyEventKind.StartRecording,
        "switchMode" => HotkeyEventKind.SwitchMode,
        "lockRecording" => HotkeyEventKind.LockRecording,
        "stopAndCommit" => HotkeyEventKind.StopAndCommit,
        "cancelRecording" => HotkeyEventKind.CancelRecording,
        "escapePressed" => HotkeyEventKind.EscapePressed,
        _ => throw new InvalidOperationException($"Unknown HotkeyEventKind: {raw}"),
    };

    private static HotkeyMode ParseHotkeyMode(string raw) => raw switch
    {
        "dictation" => HotkeyMode.Dictation,
        "translation" => HotkeyMode.Translation,
        _ => throw new InvalidOperationException($"Unknown HotkeyMode: {raw}"),
    };

    private static ModifierFlags ParseMacModifierFlags(JsonElement arrayEl)
    {
        ModifierFlags flags = ModifierFlags.None;
        foreach (JsonElement item in arrayEl.EnumerateArray())
        {
            flags |= item.GetString() switch
            {
                "secondaryFn" => ModifierFlags.RightFn,
                "shift" => ModifierFlags.Shift,
                "alternate" => ModifierFlags.Alt,
                "control" => ModifierFlags.Ctrl,
                "command" => ModifierFlags.Win,
                string other => throw new InvalidOperationException($"Unknown mac modifier flag: {other}"),
                null => ModifierFlags.None,
            };
        }

        return flags;
    }

    private static ShortcutBinding ParseMacShortcutSpec(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.String)
        {
            return el.GetString() switch
            {
                "leftFn" => new ShortcutBinding { VirtualKey = 63, Modifiers = ModifierFlags.RightFn, IsModifierOnly = true },
                "rightOption" => new ShortcutBinding { VirtualKey = 61, Modifiers = ModifierFlags.Alt, IsModifierOnly = true },
                "fnLeftShift" => new ShortcutBinding { VirtualKey = 56, Modifiers = ModifierFlags.RightFn | ModifierFlags.Shift, IsModifierOnly = true },
                string preset => throw new InvalidOperationException($"Unknown shortcut preset: {preset}"),
                null => throw new InvalidOperationException("Null shortcut preset"),
            };
        }

        return new ShortcutBinding
        {
            VirtualKey = el.GetProperty("keyCode").GetInt32(),
            Modifiers = ParseMacModifierFlags(el.GetProperty("flags")),
            IsModifierOnly = el.GetProperty("isModifierOnly").GetBoolean(),
        };
    }

    private static PipelinePhase ParsePipelinePhase(string raw) => raw switch
    {
        "idle" => PipelinePhase.Idle,
        "recording" or "recordingHolding" => PipelinePhase.Recording(locked: false),
        "recordingLocked" => PipelinePhase.Recording(locked: true),
        "transcribing" => PipelinePhase.Transcribing,
        "rewriting" => PipelinePhase.Rewriting,
        "selectionPreview" => PipelinePhase.SelectionPreview,
        "completed" => PipelinePhase.Completed("done"),
        "keptRaw" => PipelinePhase.KeptRaw("polished"),
        _ => throw new InvalidOperationException($"Unknown PipelinePhase: {raw}"),
    };

    private static string? ReadNullableString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;
}
