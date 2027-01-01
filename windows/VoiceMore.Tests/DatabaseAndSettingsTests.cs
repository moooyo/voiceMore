using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VoiceMore.Core.Models;
using VoiceMore.Core.Personalization;
using VoiceMore.Core.Storage;
using Xunit;

namespace VoiceMore.Tests;

/// <summary>
/// Verifies SQLite schema execution, additive pre-Wave-3 migration, CRUD, batch transactions,
/// uncapped word_count analytics, atomic historyClearEpoch anti-resurrection, ClearAudioFileReferences,
/// PruneHistory, and SettingsStore per-field fault tolerance &amp; atomic round-trip persistence.
/// </summary>
public sealed class DatabaseAndSettingsTests : IDisposable
{
    private readonly string _tempRoot;

    public DatabaseAndSettingsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"VoiceMoreCoreTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient lock on Windows test cleanup.
        }
    }

    [Fact]
    public void DatabaseStore_SchemaExecutionCreatesTablesIndexesAndWalMode()
    {
        string dbPath = Path.Combine(_tempRoot, "schema.sqlite");
        using (DatabaseStore store = new(dbPath))
        {
            _ = store.ListDictionaryEntries();
        }

        using SqliteConnection conn = new(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        conn.Open();

        HashSet<string> objects = [];
        using (SqliteCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type IN ('table', 'index');";
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                objects.Add(reader.GetString(0));
            }
        }

        Assert.Contains("dictionary_entries", objects);
        Assert.Contains("app_style_rules", objects);
        Assert.Contains("dictation_history", objects);
        Assert.Contains("idx_history_created_at", objects);
        Assert.Contains("idx_history_audio_file", objects);

        using SqliteCommand journalCmd = conn.CreateCommand();
        journalCmd.CommandText = "PRAGMA journal_mode;";
        string journalMode = Convert.ToString(journalCmd.ExecuteScalar()) ?? string.Empty;
        Assert.Equal("wal", journalMode, ignoreCase: true);
    }

    [Fact]
    public void DatabaseStore_MigratesPreWave3DatabaseAdditively()
    {
        string dbPath = Path.Combine(_tempRoot, "legacy-pre-wave3.sqlite");
        using (SqliteConnection legacy = new(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            legacy.Open();
            using SqliteCommand cmd = legacy.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE dictionary_entries (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    spoken_form TEXT NOT NULL DEFAULT '',
                    written_form TEXT NOT NULL,
                    notes TEXT NOT NULL DEFAULT '',
                    created_at REAL NOT NULL
                );
                CREATE TABLE dictation_history (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    created_at REAL NOT NULL,
                    app_name TEXT NOT NULL,
                    bundle_id TEXT NOT NULL,
                    mode TEXT NOT NULL,
                    raw_transcript TEXT NOT NULL,
                    final_text TEXT NOT NULL,
                    selected_text TEXT NOT NULL DEFAULT '',
                    asr_ms INTEGER NOT NULL,
                    llm_ms INTEGER NOT NULL,
                    audio_duration_s REAL NOT NULL
                );
                INSERT INTO dictation_history (created_at, app_name, bundle_id, mode, raw_transcript, final_text, selected_text, asr_ms, llm_ms, audio_duration_s)
                VALUES (1766750400, 'Notes', 'notepad.exe', 'dictation', 'legacy raw', 'legacy final 测试', '', 100, 100, 2.0);
                """;
            cmd.ExecuteNonQuery();
        }

        using DatabaseStore store = new(dbPath);
        IReadOnlyList<DictationRecord> history = store.ListHistory();
        Assert.Single(history);
        Assert.Equal(-1, history[0].WordCount);
        Assert.Equal(string.Empty, history[0].AudioFile);
        Assert.Equal(string.Empty, history[0].TargetLanguage);

        // Legacy rows with word_count = -1 preserve final_text in analytics projection so UsageAnalytics counts them.
        IReadOnlyList<AnalyticsHistoryRow> rows = store.ListHistoryForAnalytics();
        Assert.Single(rows);
        Assert.Equal(-1, rows[0].WordCount);
        Assert.Equal("legacy final 测试", rows[0].FinalText);

        UsageStatistics stats = UsageAnalytics.Compute(rows, DateTimeOffset.FromUnixTimeSeconds(1766750400), TimeZoneInfo.Utc);
        Assert.Equal(4, stats.TotalWords);
    }

    [Fact]
    public async Task DatabaseStore_CrudAndBatchImportWorkSyncAndAsync()
    {
        using DatabaseStore store = new(":memory:");

        // Dictionary CRUD
        DictionaryEntry added = store.AddDictionaryEntry("  库伯内提斯 ", " Kubernetes ", " K8s ", DictionaryEntrySource.AutoLearned, " Tech ");
        Assert.Equal("库伯内提斯", added.SpokenForm);
        Assert.Equal("Kubernetes", added.WrittenForm);
        Assert.Equal("K8s", added.Notes);
        Assert.Equal(DictionaryEntrySource.AutoLearned, added.Source);
        Assert.Equal("Tech", added.Category);

        DictionaryEntry updated = added with { WrittenForm = "K8sCluster", Notes = "Infra", Source = DictionaryEntrySource.Manual };
        await store.UpdateDictionaryEntryAsync(updated);
        IReadOnlyList<DictionaryEntry> listed = await store.ListDictionaryEntriesAsync();
        Assert.Single(listed);
        Assert.Equal("K8sCluster", listed[0].WrittenForm);
        Assert.Equal(DictionaryEntrySource.Manual, listed[0].Source);

        await store.DeleteDictionaryEntryAsync(added.Id);
        Assert.Empty(store.ListDictionaryEntries());

        // Batch import (empty + populated)
        Assert.Empty(store.AddDictionaryEntriesBatch([]));
        IReadOnlyList<DictionaryEntry> batch = await store.AddDictionaryEntriesBatchAsync(
        [
            new DictionaryImportItem("派森", "Python", "Lang", "Code"),
            new DictionaryImportItem("", "VoiceMore", "", "App"),
        ], DictionaryEntrySource.Manual);
        Assert.Equal(2, batch.Count);
        Assert.Equal(2, store.ListDictionaryEntries().Count);

        // AppStyleRule CRUD
        AppStyleRule rule = new("outlook.exe", "Outlook", WritingScene.Email, "Keep formal");
        await store.UpsertAppStyleRuleAsync(rule);
        Assert.Equal("Keep formal", store.ListAppStyleRules()[0].CustomInstruction);

        await store.UpsertAppStyleRuleAsync(rule with { Scene = WritingScene.Document, CustomInstruction = "Concise bullets" });
        IReadOnlyList<AppStyleRule> rules = await store.ListAppStyleRulesAsync();
        Assert.Single(rules);
        Assert.Equal(WritingScene.Document, rules[0].Scene);
        Assert.Equal("Concise bullets", rules[0].CustomInstruction);

        await store.DeleteAppStyleRuleAsync("outlook.exe");
        Assert.Empty(store.ListAppStyleRules());
    }

    [Fact]
    public void DatabaseStore_WordCountAnalyticsHasNo500RowCapAndSupportsSinceCutoff()
    {
        string dbPath = Path.Combine(_tempRoot, "analytics620.sqlite");
        using DatabaseStore store = new(dbPath);
        DateTimeOffset now = new(2026, 12, 27, 0, 10, 0, TimeSpan.Zero);

        for (int i = 0; i < 620; i++)
        {
            store.AppendHistory(
                appName: "Slack",
                bundleId: "Slack.exe",
                mode: DictationMode.Dictation,
                rawTranscript: "测试",
                finalText: "测试",
                selectedText: string.Empty,
                asrMs: 100,
                llmMs: 100,
                audioDurationSeconds: 1.0,
                createdAt: now.AddMinutes(-i * 30));
        }

        // Default ListHistory caps at 500 while ListHistoryForAnalytics returns all 620 rows.
        Assert.Equal(500, store.ListHistory().Count);
        Assert.Empty(store.ListHistory(limit: 0));

        IReadOnlyList<AnalyticsHistoryRow> rows = store.ListHistoryForAnalytics();
        Assert.Equal(620, rows.Count);
        Assert.All(rows, static r =>
        {
            Assert.Equal(2, r.WordCount);
            Assert.Equal(string.Empty, r.FinalText);
        });

        UsageStatistics stats = UsageAnalytics.Compute(rows, now, TimeZoneInfo.Utc);
        Assert.Equal(620, stats.TotalDictations);
        Assert.Equal(1240, stats.TotalWords);
        Assert.Equal(1240, stats.DailyWords30.Sum(static d => d.Words));

        // Verify `since` cutoff filtering.
        IReadOnlyList<AnalyticsHistoryRow> recentOnly = store.ListHistoryForAnalytics(since: now.AddMinutes(-90));
        Assert.Equal(4, recentOnly.Count);
    }

    [Fact]
    public async Task DatabaseStore_AtomicHistoryClearEpochPreventsStaleResurrection()
    {
        using DatabaseStore store = new(":memory:");

        ulong epochBefore = store.CurrentHistoryClearEpoch();
        await store.ClearHistoryAsync();
        ulong epochAfter = store.CurrentHistoryClearEpoch();
        Assert.NotEqual(epochBefore, epochAfter);

        DictationRecord? rejectedSync = store.AppendHistoryIfCurrent(
            "Notepad", "notepad.exe", DictationMode.Dictation,
            "stale", "stale", string.Empty, 100, 100, 1.0,
            expectedClearEpoch: epochBefore);
        Assert.Null(rejectedSync);

        DictationRecord? rejectedAsync = await store.AppendHistoryIfCurrentAsync(
            "Notepad", "notepad.exe", DictationMode.Dictation,
            "stale", "stale", string.Empty, 100, 100, 1.0,
            expectedClearEpoch: epochBefore);
        Assert.Null(rejectedAsync);
        Assert.Empty(store.ListHistory());

        DictationRecord? rec1 = await store.AppendHistoryIfCurrentAsync(
            "Notepad", "notepad.exe", DictationMode.Dictation,
            "hello world", "hello world 测试", string.Empty, 100, 120, 1.5,
            expectedClearEpoch: epochAfter, audioFile: "a.m4a");
        DictationRecord? rec2 = store.AppendHistoryIfCurrent(
            "Notepad", "notepad.exe", DictationMode.Dictation,
            "second", "second entry", string.Empty, 90, 110, 1.0,
            expectedClearEpoch: epochAfter, audioFile: "b.m4a");
        _ = store.AppendHistory(
            "Slack", "Slack.exe", DictationMode.Translation,
            "你好", "Hello", string.Empty, 80, 100, 1.0, targetLanguage: "en");

        Assert.NotNull(rec1);
        Assert.NotNull(rec2);
        Assert.Equal(4, rec1.WordCount);
        Assert.Equal(2, rec2.WordCount);

        // CountValidDictationsAfterId only counts dictation rows with non-empty final_text.
        Assert.Equal(2, store.CountValidDictationsAfterId(0));
        Assert.Equal(1, store.CountValidDictationsAfterId(rec1.Id));
        Assert.Equal(0, await store.CountValidDictationsAfterIdAsync(rec2.Id));
    }

    [Fact]
    public async Task DatabaseStore_ClearAudioFileReferencesDeletesEmptyTextRowsAndKeepsValidRows()
    {
        using DatabaseStore store = new(":memory:");

        DictationRecord unrecognized = store.AppendHistory(
            "Mail", "OUTLOOK.EXE", DictationMode.Dictation,
            rawTranscript: string.Empty, finalText: string.Empty, selectedText: string.Empty,
            asrMs: 0, llmMs: 0, audioDurationSeconds: 5.0, audioFile: "orphan.m4a");
        DictationRecord validEvicted = store.AppendHistory(
            "Slack", "Slack.exe", DictationMode.Translation,
            rawTranscript: "你好", finalText: "Hello", selectedText: string.Empty,
            asrMs: 120, llmMs: 240, audioDurationSeconds: 2.0, audioFile: "evicted-valid.m4a", targetLanguage: "en");
        DictationRecord validKept = store.AppendHistory(
            "Code", "Code.exe", DictationMode.Dictation,
            rawTranscript: "保留", finalText: "保留。", selectedText: string.Empty,
            asrMs: 100, llmMs: 100, audioDurationSeconds: 1.5, audioFile: "kept.m4a");

        Assert.True(unrecognized.IsUnrecognized);
        Assert.False(validEvicted.IsUnrecognized);

        await store.ClearAudioFileReferencesAsync(["orphan.m4a", "evicted-valid.m4a", ""]);

        IReadOnlyList<DictationRecord> remaining = store.ListHistory();
        Assert.Equal(2, remaining.Count);
        Assert.DoesNotContain(remaining, r => r.Id == unrecognized.Id);
        Assert.Equal(string.Empty, remaining.Single(r => r.Id == validEvicted.Id).AudioFile);
        Assert.Equal("Hello", remaining.Single(r => r.Id == validEvicted.Id).FinalText);
        Assert.Equal("kept.m4a", remaining.Single(r => r.Id == validKept.Id).AudioFile);
    }

    [Fact]
    public async Task DatabaseStore_PruneHistoryAndUpdateResultWorkCorrectly()
    {
        using DatabaseStore store = new(":memory:");
        DateTimeOffset now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

        DictationRecord oldWithAudio = store.AppendHistory(
            "Mail", "OUTLOOK.EXE", DictationMode.Dictation,
            "old raw", "old final", string.Empty, 100, 150, 2.0,
            audioFile: "old.m4a", createdAt: now.AddDays(-10));
        DictationRecord oldNoAudio = store.AppendHistory(
            "Mail", "OUTLOOK.EXE", DictationMode.Dictation,
            "old2", "old2", string.Empty, 100, 150, 1.0,
            audioFile: string.Empty, createdAt: now.AddDays(-9));
        DictationRecord fresh = store.AppendHistory(
            "Notes", "Notepad.exe", DictationMode.Dictation,
            "new raw", "new final", string.Empty, 90, 110, 1.5,
            audioFile: "new.m4a", createdAt: now.AddDays(-1));

        await store.UpdateHistoryResultAsync(fresh.Id, "retried raw", "retried final 测试", 85, 95);
        IReadOnlyList<string> prunedAudio = await store.PruneHistoryAsync(now.AddDays(-7));
        Assert.Equal(["old.m4a"], prunedAudio.ToArray());

        IReadOnlyList<DictationRecord> remaining = store.ListHistory();
        Assert.Single(remaining);
        Assert.Equal(fresh.Id, remaining[0].Id);
        Assert.NotEqual(oldWithAudio.Id, remaining[0].Id);
        Assert.NotEqual(oldNoAudio.Id, remaining[0].Id);
        Assert.Equal("retried raw", remaining[0].RawTranscript);
        Assert.Equal("retried final 测试", remaining[0].FinalText);
        Assert.Equal(4, remaining[0].WordCount);

        store.DeleteHistory(fresh.Id);
        Assert.Empty(store.ListHistory());
    }

    [Fact]
    public async Task SettingsStore_DefaultHasExact30CanonicalKeysAndRoundTripsAtomically()
    {
        AppSettings defaults = new();
        using (JsonDocument doc = JsonDocument.Parse(defaults.ToJson()))
        {
            string[] keys = doc.RootElement.EnumerateObject().Select(static p => p.Name).ToArray();
            Assert.Equal(30, keys.Length);
            Assert.DoesNotContain("hasReceivedRightFn", keys);
        }

        string path = Path.Combine(_tempRoot, "sub", "settings.json");
        SettingsStore store = new(path);
        Assert.Equal(defaults, store.Load());

        int changeEvents = 0;
        store.SettingsChanged += _ => changeEvents++;

        AppSettings custom = defaults with
        {
            KeepRunningOnClose = false,
            Appearance = AppAppearance.Dark,
            IncognitoMode = true,
            HistoryRetention = HistoryRetentionPolicy.OneWeek,
            AudioArchiveMaxMB = 750,
            EnableAutoDictionaryLearning = false,
            EnablePersonalStyleLearning = false,
            SelectedMicrophoneUID = "mic-uid-1",
            EnableWhisperMode = true,
            BackgroundAudioMode = BackgroundAudioProcessingMode.Raw,
            EnableInteractionSounds = false,
            HotkeyActivationMode = HotkeyActivationMode.SingleTapToggle,
            DictationShortcuts = [ShortcutBinding.RightAlt, ShortcutBinding.Copilot],
            TranslationShortcuts = [ShortcutBinding.RightAltShift],
            TranslationTargetLanguages = ["en", "ja", "de"],
            ActiveTranslationLanguageCode = "de",
            EnableLiveCursorDraft = false,
            ImeExcludedBundleIDs = ["devenv.exe", "JetBrains\\*", "custom.exe"],
            EnableStreamingVAD = false,
            EnableSelectionEdit = false,
            LlamaBaseURL = "http://127.0.0.1:9999",
            AsrModelID = "Qwen3-ASR-0.6B-Q8_0",
            ForcedLanguage = "zh",
            EnableLLMRewrite = false,
            LlmModelID = "Qwen3.5-2B-Q4_K_M",
            CustomGlobalInstruction = "Use concise punctuation",
            EnableAutoPreload = false,
            HasCompletedOnboarding = true,
            HideIMENotice = true,
            HideGlobeKeyNotice = true,
            HasReceivedRightFn = true,
        };

        await store.SaveAsync(custom);
        Assert.Equal(1, changeEvents);
        Assert.False(custom.ShouldSaveHistory);

        // Reload in a brand-new SettingsStore instance to verify disk persistence and zero .tmp residue.
        SettingsStore reloaded = new(path);
        AppSettings loaded = await reloaded.LoadAsync();
        Assert.Equal(custom, loaded);
        Assert.Equal(custom.GetHashCode(), loaded.GetHashCode());

        string[] filesInDir = Directory.GetFiles(Path.GetDirectoryName(path)!);
        Assert.Single(filesInDir);
        Assert.Equal(Path.GetFullPath(path), filesInDir[0]);

        // Atomic Update & UpdateAsync
        AppSettings updated = reloaded.Update(s => s with { IncognitoMode = false, HistoryRetention = HistoryRetentionPolicy.Forever });
        Assert.True(updated.ShouldSaveHistory);

        AppSettings updatedAsync = await reloaded.UpdateAsync(s => s with { AudioArchiveMaxMB = 300 });
        Assert.Equal(300, updatedAsync.AudioArchiveMaxMB);
    }

    [Fact]
    public void SettingsStore_PerFieldFaultToleranceRecoversMalformedJsonWithoutLosingValidFields()
    {
        // Includes UTF-8 BOM, comments, trailing commas, malformed enum values, out-of-range int,
        // unknown active translation language, and a partially corrupt shortcut array.
        const string messyJson = """
            // User-edited settings file with partial corruption
            {
              "appearance": "neon-rainbow",
              "backgroundAudioMode": "voiceProcessing",
              "historyRetention": "tenCenturies",
              "hotkeyActivationMode": 12345,
              "audioArchiveMaxMB": 10,
              "enableWhisperMode": true,
              "llamaBaseURL": "http://127.0.0.1:8888",
              "translationTargetLanguages": ["invalid-lang", "ja", "fr", "ja"],
              "activeTranslationLanguageCode": "not-in-targets",
              "dictationShortcuts": [
                { "virtualKey": 0, "modifiers": 0, "isModifierOnly": true },
                "corrupt-entry",
                { "virtualKey": 165, "modifiers": 32, "isModifierOnly": true }
              ],
              "translationShortcuts": [],
              "hasCompletedOnboarding": true,
            }
            """;

        string path = Path.Combine(_tempRoot, "messy-settings.json");
        File.WriteAllText(path, "\uFEFF" + messyJson, Encoding.UTF8);

        SettingsStore store = new(path);
        AppSettings parsed = store.Load();

        // Malformed fields fall back cleanly to defaults:
        Assert.Equal(AppAppearance.System, parsed.Appearance);
        Assert.Equal(BackgroundAudioProcessingMode.HybridAEC, parsed.BackgroundAudioMode);
        Assert.Equal(HistoryRetentionPolicy.Forever, parsed.HistoryRetention);
        Assert.Equal(HotkeyActivationMode.HoldAndDoubleTapLock, parsed.HotkeyActivationMode);
        Assert.Equal(AppSettings.MinAudioArchiveMaxMB, parsed.AudioArchiveMaxMB);

        // Valid fields survive untouched:
        Assert.True(parsed.EnableWhisperMode);
        Assert.Equal("http://127.0.0.1:8888", parsed.LlamaBaseURL);
        Assert.True(parsed.HasCompletedOnboarding);

        // Target languages are filtered + deduplicated and active language falls back to first valid target:
        Assert.Equal(["ja", "fr"], parsed.TranslationTargetLanguages.ToArray());
        Assert.Equal("ja", parsed.ActiveTranslationLanguageCode);
        Assert.Equal("ja", parsed.ActiveTranslationLanguage.Code);

        // Valid shortcut survives while corrupt entries are skipped; empty translationShortcuts stays empty:
        Assert.Single(parsed.DictationShortcuts);
        Assert.Equal(ModifierFlags.RightAlt, parsed.DictationShortcuts[0].Modifiers);
        Assert.Empty(parsed.TranslationShortcuts);

        // Empty dictationShortcuts falls back to default [RightFn]:
        AppSettings emptyDict = SettingsStore.ParseResilient("""{"dictationShortcuts":[]}""");
        Assert.Equal([ShortcutBinding.RightFn], emptyDict.DictationShortcuts.ToArray());

        // Totally broken or non-object JSON returns clean defaults without throwing:
        Assert.Equal(new AppSettings(), SettingsStore.ParseResilient("{ broken json"));
        Assert.Equal(new AppSettings(), SettingsStore.ParseResilient("[1, 2, 3]"));
        Assert.Equal(new AppSettings(), SettingsStore.ParseResilient("   "));
    }
}
