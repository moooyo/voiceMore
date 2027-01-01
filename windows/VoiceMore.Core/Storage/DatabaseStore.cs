using System.Text;
using Microsoft.Data.Sqlite;
using VoiceMore.Core.Models;
using VoiceMore.Core.Personalization;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Storage;

/// <summary>
/// Lightweight projection returned by <see cref="DatabaseStore.ListHistoryForAnalytics"/>
/// so analytics queries avoid loading full transcript text when <c>word_count</c> is already precomputed.
/// </summary>
public sealed record AnalyticsHistoryRow(
    DateTimeOffset CreatedAt,
    string FinalText,
    int WordCount,
    double AudioDurationSeconds,
    string AppName,
    string BundleId)
{
    public AnalyticsHistoryRow(
        DateTimeOffset createdAt,
        string finalText,
        double audioDurationSeconds,
        string appName,
        string bundleId)
        : this(createdAt, finalText, -1, audioDurationSeconds, appName, bundleId)
    {
    }
}

/// <summary>
/// Thread-safe SQLite store managing <c>dictionary_entries</c>, <c>app_style_rules</c>,
/// and <c>dictation_history</c> using the canonical cross-platform <c>shared/sql/schema.sql</c>.
/// </summary>
public sealed class DatabaseStore : IDisposable
{
    private const int BusyTimeoutMs = 5_000;

    private static readonly HashSet<string> AllowedMigrationTables = new(StringComparer.Ordinal)
    {
        "dictionary_entries",
        "dictation_history",
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SqliteConnection _connection;
    private readonly Func<string, int> _wordCounter;
    private ulong _historyClearEpoch;
    private bool _disposed;

    public string DatabasePath { get; }

    public static string GetDefaultDatabasePath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string dir = Path.Combine(localAppData, "VoiceMore");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "voicemore.sqlite");
    }

    public DatabaseStore(Func<string, int>? wordCounter = null)
        : this(GetDefaultDatabasePath(), wordCounter)
    {
    }

    public DatabaseStore(string path, Func<string, int>? wordCounter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        DatabasePath = path;
        _wordCounter = wordCounter ?? UsageAnalytics.CountWords;

        bool isInMemory = string.Equals(path, ":memory:", StringComparison.OrdinalIgnoreCase);
        if (!isInMemory && !path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            string fullPath = Path.GetFullPath(path);
            string? parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }
        }

        string connectionString = isInMemory
            ? "Data Source=:memory:"
            : new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            }.ToString();

        _connection = new SqliteConnection(connectionString);
        try
        {
            _connection.Open();
            ExecuteNonQueryLocked($"PRAGMA busy_timeout = {BusyTimeoutMs};");
            MigrateLocked();
        }
        catch
        {
            _connection.Dispose();
            _gate.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _gate.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _connection.Close();
            _connection.Dispose();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    // MARK: - Migration

    private void MigrateLocked()
    {
        // Execute the embedded canonical schema.sql, deferring the partial audio_file index
        // until after additive column migrations have verified pre-Wave-3 databases.
        List<string> deferredAudioIndexStatements = [];

        foreach (string statement in SplitSqlStatements(SharedSpecLoader.SchemaSql))
        {
            if (statement.Contains("idx_history_audio_file", StringComparison.OrdinalIgnoreCase))
            {
                deferredAudioIndexStatements.Add(statement);
                continue;
            }

            ExecuteNonQueryLocked(statement);
        }

        // Additive column migrations for databases created before Wave 3.
        EnsureColumnLocked("dictionary_entries", "source", "TEXT NOT NULL DEFAULT 'manual'");
        EnsureColumnLocked("dictionary_entries", "category", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnLocked("dictation_history", "audio_file", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnLocked("dictation_history", "target_language", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnLocked("dictation_history", "word_count", "INTEGER NOT NULL DEFAULT -1");

        if (deferredAudioIndexStatements.Count > 0)
        {
            foreach (string statement in deferredAudioIndexStatements)
            {
                ExecuteNonQueryLocked(statement);
            }
        }
        else
        {
            ExecuteNonQueryLocked(
                "CREATE INDEX IF NOT EXISTS idx_history_audio_file ON dictation_history(audio_file) WHERE audio_file != '';");
        }
    }

    private void EnsureColumnLocked(string table, string column, string definition)
    {
        if (!AllowedMigrationTables.Contains(table))
        {
            throw new ArgumentException($"Unsupported migration table '{table}'.", nameof(table));
        }

        bool exists = false;
        using (SqliteCommand cmd = _connection.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA table_info({table});";
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(1) && string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (!exists)
        {
            ExecuteNonQueryLocked($"ALTER TABLE {table} ADD COLUMN {column} {definition};");
        }
    }

    // MARK: - Dictionary CRUD

    public IReadOnlyList<DictionaryEntry> ListDictionaryEntries() =>
        ExecuteSerialized(ListDictionaryEntriesLocked);

    public Task<IReadOnlyList<DictionaryEntry>> ListDictionaryEntriesAsync(CancellationToken cancellationToken = default) =>
        ExecuteSerializedAsync(ListDictionaryEntriesLocked, cancellationToken);

    private IReadOnlyList<DictionaryEntry> ListDictionaryEntriesLocked()
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, spoken_form, written_form, notes, created_at, source, category
            FROM dictionary_entries
            ORDER BY created_at DESC, id DESC;
            """;

        List<DictionaryEntry> results = [];
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new DictionaryEntry(
                Id: reader.GetInt64(0),
                SpokenForm: ReadText(reader, 1),
                WrittenForm: ReadText(reader, 2),
                Notes: ReadText(reader, 3),
                CreatedAt: FromUnixEpochSeconds(reader.GetDouble(4)),
                Source: DictionaryEntrySourceExtensions.ParseWireOrDefault(ReadText(reader, 5)),
                Category: ReadText(reader, 6)));
        }

        return results;
    }

    public DictionaryEntry AddDictionaryEntry(
        string spokenForm,
        string writtenForm,
        string notes = "",
        DictionaryEntrySource source = DictionaryEntrySource.Manual,
        string category = "",
        DateTimeOffset? createdAt = null)
    {
        ArgumentNullException.ThrowIfNull(spokenForm);
        ArgumentNullException.ThrowIfNull(writtenForm);
        ArgumentNullException.ThrowIfNull(notes);
        ArgumentNullException.ThrowIfNull(category);

        return ExecuteSerialized(() =>
            AddDictionaryEntryLocked(spokenForm, writtenForm, notes, source, category, createdAt ?? DateTimeOffset.UtcNow));
    }

    public Task<DictionaryEntry> AddDictionaryEntryAsync(
        string spokenForm,
        string writtenForm,
        string notes = "",
        DictionaryEntrySource source = DictionaryEntrySource.Manual,
        string category = "",
        DateTimeOffset? createdAt = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spokenForm);
        ArgumentNullException.ThrowIfNull(writtenForm);
        ArgumentNullException.ThrowIfNull(notes);
        ArgumentNullException.ThrowIfNull(category);

        return ExecuteSerializedAsync(
            () => AddDictionaryEntryLocked(spokenForm, writtenForm, notes, source, category, createdAt ?? DateTimeOffset.UtcNow),
            cancellationToken);
    }

    private DictionaryEntry AddDictionaryEntryLocked(
        string spokenForm,
        string writtenForm,
        string notes,
        DictionaryEntrySource source,
        string category,
        DateTimeOffset now)
    {
        string trimmedSpoken = spokenForm.Trim();
        string trimmedWritten = writtenForm.Trim();
        string trimmedNotes = notes.Trim();
        string trimmedCategory = category.Trim();

        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO dictionary_entries (spoken_form, written_form, notes, created_at, source, category)
            VALUES ($spoken, $written, $notes, $createdAt, $source, $category);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$spoken", trimmedSpoken);
        cmd.Parameters.AddWithValue("$written", trimmedWritten);
        cmd.Parameters.AddWithValue("$notes", trimmedNotes);
        cmd.Parameters.AddWithValue("$createdAt", ToUnixEpochSeconds(now));
        cmd.Parameters.AddWithValue("$source", source.ToWireValue());
        cmd.Parameters.AddWithValue("$category", trimmedCategory);

        long rowId = Convert.ToInt64(cmd.ExecuteScalar());
        return new DictionaryEntry(
            Id: rowId,
            SpokenForm: trimmedSpoken,
            WrittenForm: trimmedWritten,
            Notes: trimmedNotes,
            CreatedAt: now,
            Source: source,
            Category: trimmedCategory);
    }

    public IReadOnlyList<DictionaryEntry> AddDictionaryEntriesBatch(
        IEnumerable<DictionaryImportItem> items,
        DictionaryEntrySource source = DictionaryEntrySource.Manual,
        DateTimeOffset? createdAt = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        IReadOnlyList<DictionaryImportItem> materialized = items as IReadOnlyList<DictionaryImportItem> ?? items.ToList();
        if (materialized.Count == 0)
        {
            return [];
        }

        return ExecuteSerialized(() =>
            AddDictionaryEntriesBatchLocked(materialized, source, createdAt ?? DateTimeOffset.UtcNow));
    }

    public Task<IReadOnlyList<DictionaryEntry>> AddDictionaryEntriesBatchAsync(
        IEnumerable<DictionaryImportItem> items,
        DictionaryEntrySource source = DictionaryEntrySource.Manual,
        DateTimeOffset? createdAt = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        IReadOnlyList<DictionaryImportItem> materialized = items as IReadOnlyList<DictionaryImportItem> ?? items.ToList();
        if (materialized.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<DictionaryEntry>>([]);
        }

        return ExecuteSerializedAsync(
            () => AddDictionaryEntriesBatchLocked(materialized, source, createdAt ?? DateTimeOffset.UtcNow),
            cancellationToken);
    }

    private IReadOnlyList<DictionaryEntry> AddDictionaryEntriesBatchLocked(
        IReadOnlyList<DictionaryImportItem> items,
        DictionaryEntrySource source,
        DateTimeOffset now)
    {
        BeginImmediateLocked();
        try
        {
            double nowTimestamp = ToUnixEpochSeconds(now);
            string sourceWire = source.ToWireValue();

            using SqliteCommand insertCmd = _connection.CreateCommand();
            insertCmd.CommandText = """
                INSERT INTO dictionary_entries (spoken_form, written_form, notes, created_at, source, category)
                VALUES ($spoken, $written, $notes, $createdAt, $source, $category);
                """;
            SqliteParameter pSpoken = insertCmd.Parameters.Add("$spoken", SqliteType.Text);
            SqliteParameter pWritten = insertCmd.Parameters.Add("$written", SqliteType.Text);
            SqliteParameter pNotes = insertCmd.Parameters.Add("$notes", SqliteType.Text);
            SqliteParameter pCreatedAt = insertCmd.Parameters.Add("$createdAt", SqliteType.Real);
            SqliteParameter pSource = insertCmd.Parameters.Add("$source", SqliteType.Text);
            SqliteParameter pCategory = insertCmd.Parameters.Add("$category", SqliteType.Text);
            insertCmd.Prepare();

            using SqliteCommand rowIdCmd = _connection.CreateCommand();
            rowIdCmd.CommandText = "SELECT last_insert_rowid();";
            rowIdCmd.Prepare();

            pCreatedAt.Value = nowTimestamp;
            pSource.Value = sourceWire;

            List<DictionaryEntry> created = new(items.Count);
            foreach (DictionaryImportItem item in items)
            {
                string trimmedSpoken = (item.SpokenForm ?? string.Empty).Trim();
                string trimmedWritten = (item.WrittenForm ?? string.Empty).Trim();
                string trimmedNotes = (item.Notes ?? string.Empty).Trim();
                string trimmedCategory = (item.Category ?? string.Empty).Trim();

                pSpoken.Value = trimmedSpoken;
                pWritten.Value = trimmedWritten;
                pNotes.Value = trimmedNotes;
                pCategory.Value = trimmedCategory;

                insertCmd.ExecuteNonQuery();
                long rowId = Convert.ToInt64(rowIdCmd.ExecuteScalar());

                created.Add(new DictionaryEntry(
                    Id: rowId,
                    SpokenForm: trimmedSpoken,
                    WrittenForm: trimmedWritten,
                    Notes: trimmedNotes,
                    CreatedAt: now,
                    Source: source,
                    Category: trimmedCategory));
            }

            CommitLocked();
            return created;
        }
        catch
        {
            RollbackLocked();
            throw;
        }
    }

    public void UpdateDictionaryEntry(DictionaryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ExecuteSerialized(() => UpdateDictionaryEntryLocked(entry));
    }

    public Task UpdateDictionaryEntryAsync(DictionaryEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return ExecuteSerializedAsync(() => UpdateDictionaryEntryLocked(entry), cancellationToken);
    }

    private void UpdateDictionaryEntryLocked(DictionaryEntry entry)
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            UPDATE dictionary_entries
            SET spoken_form = $spoken,
                written_form = $written,
                notes = $notes,
                source = $source,
                category = $category
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$spoken", (entry.SpokenForm ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$written", (entry.WrittenForm ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$notes", (entry.Notes ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$source", entry.Source.ToWireValue());
        cmd.Parameters.AddWithValue("$category", (entry.Category ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$id", entry.Id);
        cmd.ExecuteNonQuery();
    }

    public void DeleteDictionaryEntry(long id) =>
        ExecuteSerialized(() => DeleteDictionaryEntryLocked(id));

    public Task DeleteDictionaryEntryAsync(long id, CancellationToken cancellationToken = default) =>
        ExecuteSerializedAsync(() => DeleteDictionaryEntryLocked(id), cancellationToken);

    private void DeleteDictionaryEntryLocked(long id)
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = "DELETE FROM dictionary_entries WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    // MARK: - App Style Rules CRUD

    public IReadOnlyList<AppStyleRule> ListAppStyleRules() =>
        ExecuteSerialized(ListAppStyleRulesLocked);

    public Task<IReadOnlyList<AppStyleRule>> ListAppStyleRulesAsync(CancellationToken cancellationToken = default) =>
        ExecuteSerializedAsync(ListAppStyleRulesLocked, cancellationToken);

    private IReadOnlyList<AppStyleRule> ListAppStyleRulesLocked()
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT bundle_id, app_name, scene, custom_instruction
            FROM app_style_rules
            ORDER BY app_name ASC;
            """;

        List<AppStyleRule> results = [];
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new AppStyleRule(
                BundleId: ReadText(reader, 0),
                AppName: ReadText(reader, 1),
                Scene: WritingSceneExtensions.ParseWireOrDefault(ReadText(reader, 2)),
                CustomInstruction: ReadText(reader, 3)));
        }

        return results;
    }

    public void UpsertAppStyleRule(AppStyleRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ExecuteSerialized(() => UpsertAppStyleRuleLocked(rule));
    }

    public Task UpsertAppStyleRuleAsync(AppStyleRule rule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return ExecuteSerializedAsync(() => UpsertAppStyleRuleLocked(rule), cancellationToken);
    }

    private static string NormalizeBundleIdForRule(string bundleId)
    {
        string trimmed = bundleId.Trim();
        // Per schema.sql, Windows executable bundle IDs (e.g., "outlook.exe") are stored lowercase.
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed.ToLowerInvariant()
            : trimmed;
    }

    private void UpsertAppStyleRuleLocked(AppStyleRule rule)
    {
        string canonicalBundleId = NormalizeBundleIdForRule(rule.BundleId);

        // Remove any prior case-variant row (e.g. "Code.exe" vs "code.exe") so conflicting rules
        // cannot coexist or survive a subsequent delete.
        using (SqliteCommand dedupCmd = _connection.CreateCommand())
        {
            dedupCmd.CommandText = "DELETE FROM app_style_rules WHERE LOWER(bundle_id) = LOWER($bundleId) AND bundle_id <> $bundleId;";
            dedupCmd.Parameters.AddWithValue("$bundleId", canonicalBundleId);
            dedupCmd.ExecuteNonQuery();
        }

        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_style_rules (bundle_id, app_name, scene, custom_instruction)
            VALUES ($bundleId, $appName, $scene, $customInstruction)
            ON CONFLICT(bundle_id) DO UPDATE SET
                app_name = excluded.app_name,
                scene = excluded.scene,
                custom_instruction = excluded.custom_instruction;
            """;
        cmd.Parameters.AddWithValue("$bundleId", canonicalBundleId);
        cmd.Parameters.AddWithValue("$appName", rule.AppName);
        cmd.Parameters.AddWithValue("$scene", rule.Scene.ToWireValue());
        cmd.Parameters.AddWithValue("$customInstruction", rule.CustomInstruction ?? string.Empty);
        cmd.ExecuteNonQuery();
    }

    public void DeleteAppStyleRule(string bundleId)
    {
        ArgumentNullException.ThrowIfNull(bundleId);
        ExecuteSerialized(() => DeleteAppStyleRuleLocked(bundleId));
    }

    public Task DeleteAppStyleRuleAsync(string bundleId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bundleId);
        return ExecuteSerializedAsync(() => DeleteAppStyleRuleLocked(bundleId), cancellationToken);
    }

    private void DeleteAppStyleRuleLocked(string bundleId)
    {
        string canonicalBundleId = NormalizeBundleIdForRule(bundleId);
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = "DELETE FROM app_style_rules WHERE LOWER(bundle_id) = LOWER($bundleId);";
        cmd.Parameters.AddWithValue("$bundleId", canonicalBundleId);
        cmd.ExecuteNonQuery();
    }

    // MARK: - Dictation History CRUD & Atomic Clear Epoch

    public ulong CurrentHistoryClearEpoch() =>
        ExecuteSerialized(() => _historyClearEpoch);

    public DictationRecord AppendHistory(
        string appName,
        string bundleId,
        DictationMode mode,
        string rawTranscript,
        string finalText,
        string selectedText,
        int asrMs,
        int llmMs,
        double audioDurationSeconds,
        string audioFile = "",
        string targetLanguage = "",
        DateTimeOffset? createdAt = null)
    {
        ArgumentNullException.ThrowIfNull(appName);
        ArgumentNullException.ThrowIfNull(bundleId);
        ArgumentNullException.ThrowIfNull(rawTranscript);
        ArgumentNullException.ThrowIfNull(finalText);
        ArgumentNullException.ThrowIfNull(selectedText);
        ArgumentNullException.ThrowIfNull(audioFile);
        ArgumentNullException.ThrowIfNull(targetLanguage);

        return ExecuteSerialized(() => AppendHistoryLocked(
            appName, bundleId, mode, rawTranscript, finalText, selectedText,
            asrMs, llmMs, audioDurationSeconds, audioFile, targetLanguage,
            createdAt ?? DateTimeOffset.UtcNow));
    }

    public Task<DictationRecord> AppendHistoryAsync(
        string appName,
        string bundleId,
        DictationMode mode,
        string rawTranscript,
        string finalText,
        string selectedText,
        int asrMs,
        int llmMs,
        double audioDurationSeconds,
        string audioFile = "",
        string targetLanguage = "",
        DateTimeOffset? createdAt = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appName);
        ArgumentNullException.ThrowIfNull(bundleId);
        ArgumentNullException.ThrowIfNull(rawTranscript);
        ArgumentNullException.ThrowIfNull(finalText);
        ArgumentNullException.ThrowIfNull(selectedText);
        ArgumentNullException.ThrowIfNull(audioFile);
        ArgumentNullException.ThrowIfNull(targetLanguage);

        return ExecuteSerializedAsync(
            () => AppendHistoryLocked(
                appName, bundleId, mode, rawTranscript, finalText, selectedText,
                asrMs, llmMs, audioDurationSeconds, audioFile, targetLanguage,
                createdAt ?? DateTimeOffset.UtcNow),
            cancellationToken);
    }

    public DictationRecord? AppendHistoryIfCurrent(
        string appName,
        string bundleId,
        DictationMode mode,
        string rawTranscript,
        string finalText,
        string selectedText,
        int asrMs,
        int llmMs,
        double audioDurationSeconds,
        ulong expectedClearEpoch,
        string audioFile = "",
        string targetLanguage = "",
        DateTimeOffset? createdAt = null)
    {
        ArgumentNullException.ThrowIfNull(appName);
        ArgumentNullException.ThrowIfNull(bundleId);
        ArgumentNullException.ThrowIfNull(rawTranscript);
        ArgumentNullException.ThrowIfNull(finalText);
        ArgumentNullException.ThrowIfNull(selectedText);
        ArgumentNullException.ThrowIfNull(audioFile);
        ArgumentNullException.ThrowIfNull(targetLanguage);

        return ExecuteSerialized(() =>
        {
            if (_historyClearEpoch != expectedClearEpoch)
            {
                return null;
            }

            return AppendHistoryLocked(
                appName, bundleId, mode, rawTranscript, finalText, selectedText,
                asrMs, llmMs, audioDurationSeconds, audioFile, targetLanguage,
                createdAt ?? DateTimeOffset.UtcNow);
        });
    }

    public Task<DictationRecord?> AppendHistoryIfCurrentAsync(
        string appName,
        string bundleId,
        DictationMode mode,
        string rawTranscript,
        string finalText,
        string selectedText,
        int asrMs,
        int llmMs,
        double audioDurationSeconds,
        ulong expectedClearEpoch,
        string audioFile = "",
        string targetLanguage = "",
        DateTimeOffset? createdAt = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appName);
        ArgumentNullException.ThrowIfNull(bundleId);
        ArgumentNullException.ThrowIfNull(rawTranscript);
        ArgumentNullException.ThrowIfNull(finalText);
        ArgumentNullException.ThrowIfNull(selectedText);
        ArgumentNullException.ThrowIfNull(audioFile);
        ArgumentNullException.ThrowIfNull(targetLanguage);

        return ExecuteSerializedAsync(
            () =>
            {
                if (_historyClearEpoch != expectedClearEpoch)
                {
                    return null;
                }

                return AppendHistoryLocked(
                    appName, bundleId, mode, rawTranscript, finalText, selectedText,
                    asrMs, llmMs, audioDurationSeconds, audioFile, targetLanguage,
                    createdAt ?? DateTimeOffset.UtcNow);
            },
            cancellationToken);
    }

    private DictationRecord AppendHistoryLocked(
        string appName,
        string bundleId,
        DictationMode mode,
        string rawTranscript,
        string finalText,
        string selectedText,
        int asrMs,
        int llmMs,
        double audioDurationSeconds,
        string audioFile,
        string targetLanguage,
        DateTimeOffset createdAt)
    {
        int wordCount = _wordCounter(finalText);

        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO dictation_history (
                created_at, app_name, bundle_id, mode,
                raw_transcript, final_text, selected_text,
                asr_ms, llm_ms, audio_duration_s, audio_file, target_language, word_count
            ) VALUES (
                $createdAt, $appName, $bundleId, $mode,
                $rawTranscript, $finalText, $selectedText,
                $asrMs, $llmMs, $audioDurationS, $audioFile, $targetLanguage, $wordCount
            );
            SELECT last_insert_rowid();
            """;

        cmd.Parameters.AddWithValue("$createdAt", ToUnixEpochSeconds(createdAt));
        cmd.Parameters.AddWithValue("$appName", appName);
        cmd.Parameters.AddWithValue("$bundleId", bundleId);
        cmd.Parameters.AddWithValue("$mode", mode.ToWireValue());
        cmd.Parameters.AddWithValue("$rawTranscript", rawTranscript);
        cmd.Parameters.AddWithValue("$finalText", finalText);
        cmd.Parameters.AddWithValue("$selectedText", selectedText);
        cmd.Parameters.AddWithValue("$asrMs", asrMs);
        cmd.Parameters.AddWithValue("$llmMs", llmMs);
        cmd.Parameters.AddWithValue("$audioDurationS", audioDurationSeconds);
        cmd.Parameters.AddWithValue("$audioFile", audioFile);
        cmd.Parameters.AddWithValue("$targetLanguage", targetLanguage);
        cmd.Parameters.AddWithValue("$wordCount", wordCount);

        long rowId = Convert.ToInt64(cmd.ExecuteScalar());
        return new DictationRecord(
            Id: rowId,
            CreatedAt: createdAt,
            AppName: appName,
            BundleId: bundleId,
            Mode: mode,
            RawTranscript: rawTranscript,
            FinalText: finalText,
            SelectedText: selectedText,
            AsrMs: asrMs,
            LlmMs: llmMs,
            AudioDurationSeconds: audioDurationSeconds,
            AudioFile: audioFile,
            TargetLanguage: targetLanguage,
            WordCount: wordCount);
    }

    public void UpdateHistoryResult(long id, string rawTranscript, string finalText, int asrMs, int llmMs)
    {
        ArgumentNullException.ThrowIfNull(rawTranscript);
        ArgumentNullException.ThrowIfNull(finalText);
        ExecuteSerialized(() => UpdateHistoryResultLocked(id, rawTranscript, finalText, asrMs, llmMs));
    }

    public Task UpdateHistoryResultAsync(
        long id,
        string rawTranscript,
        string finalText,
        int asrMs,
        int llmMs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rawTranscript);
        ArgumentNullException.ThrowIfNull(finalText);
        return ExecuteSerializedAsync(() => UpdateHistoryResultLocked(id, rawTranscript, finalText, asrMs, llmMs), cancellationToken);
    }

    private void UpdateHistoryResultLocked(long id, string rawTranscript, string finalText, int asrMs, int llmMs)
    {
        int wordCount = _wordCounter(finalText);

        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            UPDATE dictation_history
            SET raw_transcript = $rawTranscript,
                final_text = $finalText,
                asr_ms = $asrMs,
                llm_ms = $llmMs,
                word_count = $wordCount
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$rawTranscript", rawTranscript);
        cmd.Parameters.AddWithValue("$finalText", finalText);
        cmd.Parameters.AddWithValue("$asrMs", asrMs);
        cmd.Parameters.AddWithValue("$llmMs", llmMs);
        cmd.Parameters.AddWithValue("$wordCount", wordCount);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<DictationRecord> ListHistory(int limit = 500) =>
        ExecuteSerialized(() => ListHistoryLocked(limit));

    public Task<IReadOnlyList<DictationRecord>> ListHistoryAsync(int limit = 500, CancellationToken cancellationToken = default) =>
        ExecuteSerializedAsync(() => ListHistoryLocked(limit), cancellationToken);

    private IReadOnlyList<DictationRecord> ListHistoryLocked(int limit)
    {
        if (limit <= 0)
        {
            return [];
        }

        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, created_at, app_name, bundle_id, mode,
                   raw_transcript, final_text, selected_text,
                   asr_ms, llm_ms, audio_duration_s, audio_file, target_language, word_count
            FROM dictation_history
            ORDER BY created_at DESC, id DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        List<DictationRecord> results = [];
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new DictationRecord(
                Id: reader.GetInt64(0),
                CreatedAt: FromUnixEpochSeconds(reader.GetDouble(1)),
                AppName: ReadText(reader, 2),
                BundleId: ReadText(reader, 3),
                Mode: DictationModeExtensions.ParseWireOrDefault(ReadText(reader, 4)),
                RawTranscript: ReadText(reader, 5),
                FinalText: ReadText(reader, 6),
                SelectedText: ReadText(reader, 7),
                AsrMs: reader.GetInt32(8),
                LlmMs: reader.GetInt32(9),
                AudioDurationSeconds: reader.GetDouble(10),
                AudioFile: ReadText(reader, 11),
                TargetLanguage: ReadText(reader, 12),
                WordCount: reader.GetInt32(13)));
        }

        return results;
    }

    public int CountValidDictationsAfterId(long minId = 0) =>
        ExecuteSerialized(() => CountValidDictationsAfterIdLocked(minId));

    public Task<int> CountValidDictationsAfterIdAsync(long minId = 0, CancellationToken cancellationToken = default) =>
        ExecuteSerializedAsync(() => CountValidDictationsAfterIdLocked(minId), cancellationToken);

    private int CountValidDictationsAfterIdLocked(long minId)
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*)
            FROM dictation_history
            WHERE mode = 'dictation' AND final_text != '' AND id > $minId;
            """;
        cmd.Parameters.AddWithValue("$minId", minId);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>
    /// Lightweight query fetching analytics fields without a 500-row cap, skipping unrecognized empty recordings.
    /// Rows with precomputed <c>word_count &gt;= 0</c> omit <c>final_text</c> to minimize memory overhead.
    /// </summary>
    public IReadOnlyList<AnalyticsHistoryRow> ListHistoryForAnalytics(DateTimeOffset? since = null) =>
        ExecuteSerialized(() => ListHistoryForAnalyticsLocked(since));

    public Task<IReadOnlyList<AnalyticsHistoryRow>> ListHistoryForAnalyticsAsync(
        DateTimeOffset? since = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSerializedAsync(() => ListHistoryForAnalyticsLocked(since), cancellationToken);

    private IReadOnlyList<AnalyticsHistoryRow> ListHistoryForAnalyticsLocked(DateTimeOffset? since)
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        if (since.HasValue)
        {
            cmd.CommandText = """
                SELECT created_at,
                       CASE WHEN word_count >= 0 THEN '' ELSE final_text END,
                       word_count,
                       audio_duration_s,
                       app_name,
                       bundle_id
                FROM dictation_history
                WHERE created_at >= $since AND final_text != '';
                """;
            cmd.Parameters.AddWithValue("$since", ToUnixEpochSeconds(since.Value));
        }
        else
        {
            cmd.CommandText = """
                SELECT created_at,
                       CASE WHEN word_count >= 0 THEN '' ELSE final_text END,
                       word_count,
                       audio_duration_s,
                       app_name,
                       bundle_id
                FROM dictation_history
                WHERE final_text != '';
                """;
        }

        List<AnalyticsHistoryRow> results = [];
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new AnalyticsHistoryRow(
                CreatedAt: FromUnixEpochSeconds(reader.GetDouble(0)),
                FinalText: ReadText(reader, 1),
                WordCount: reader.GetInt32(2),
                AudioDurationSeconds: reader.GetDouble(3),
                AppName: ReadText(reader, 4),
                BundleId: ReadText(reader, 5)));
        }

        return results;
    }

    public void DeleteHistory(long id) =>
        ExecuteSerialized(() => DeleteHistoryLocked(id));

    public Task DeleteHistoryAsync(long id, CancellationToken cancellationToken = default) =>
        ExecuteSerializedAsync(() => DeleteHistoryLocked(id), cancellationToken);

    private void DeleteHistoryLocked(long id)
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = "DELETE FROM dictation_history WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Clears <c>audio_file</c> references after rolling disk budget eviction: deletes empty unrecognized
    /// rows first, then clears <c>audio_file</c> on valid text records so text history remains intact.
    /// </summary>
    public void ClearAudioFileReferences(IEnumerable<string> filenames)
    {
        ArgumentNullException.ThrowIfNull(filenames);
        List<string> nonEmpty = filenames.Where(static n => !string.IsNullOrEmpty(n)).ToList();
        if (nonEmpty.Count == 0)
        {
            return;
        }

        ExecuteSerialized(() => ClearAudioFileReferencesLocked(nonEmpty));
    }

    public Task ClearAudioFileReferencesAsync(IEnumerable<string> filenames, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filenames);
        List<string> nonEmpty = filenames.Where(static n => !string.IsNullOrEmpty(n)).ToList();
        if (nonEmpty.Count == 0)
        {
            return Task.CompletedTask;
        }

        return ExecuteSerializedAsync(() => ClearAudioFileReferencesLocked(nonEmpty), cancellationToken);
    }

    private void ClearAudioFileReferencesLocked(IReadOnlyList<string> filenames)
    {
        BeginImmediateLocked();
        try
        {
            using SqliteCommand deleteCmd = _connection.CreateCommand();
            deleteCmd.CommandText = """
                DELETE FROM dictation_history
                WHERE audio_file = $name AND audio_file != '' AND raw_transcript = '' AND final_text = '';
                """;
            SqliteParameter pDeleteName = deleteCmd.Parameters.Add("$name", SqliteType.Text);
            deleteCmd.Prepare();

            using SqliteCommand updateCmd = _connection.CreateCommand();
            updateCmd.CommandText = """
                UPDATE dictation_history
                SET audio_file = ''
                WHERE audio_file = $name AND audio_file != '';
                """;
            SqliteParameter pUpdateName = updateCmd.Parameters.Add("$name", SqliteType.Text);
            updateCmd.Prepare();

            foreach (string name in filenames)
            {
                pDeleteName.Value = name;
                deleteCmd.ExecuteNonQuery();

                pUpdateName.Value = name;
                updateCmd.ExecuteNonQuery();
            }

            CommitLocked();
        }
        catch
        {
            RollbackLocked();
            throw;
        }
    }

    /// <summary>
    /// Deletes history records older than <paramref name="cutoff"/> inside an immediate transaction
    /// and returns their associated <c>audio_file</c> names for disk cleanup.
    /// </summary>
    public IReadOnlyList<string> PruneHistory(DateTimeOffset cutoff) =>
        ExecuteSerialized(() => PruneHistoryLocked(cutoff));

    public Task<IReadOnlyList<string>> PruneHistoryAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) =>
        ExecuteSerializedAsync(() => PruneHistoryLocked(cutoff), cancellationToken);

    private IReadOnlyList<string> PruneHistoryLocked(DateTimeOffset cutoff)
    {
        double cutoffSeconds = ToUnixEpochSeconds(cutoff);
        List<string> audioFiles = [];
        int deletedRows;

        BeginImmediateLocked();
        try
        {
            using (SqliteCommand selectCmd = _connection.CreateCommand())
            {
                selectCmd.CommandText = """
                    SELECT audio_file
                    FROM dictation_history
                    WHERE created_at < $cutoff AND audio_file != '';
                    """;
                selectCmd.Parameters.AddWithValue("$cutoff", cutoffSeconds);
                using SqliteDataReader reader = selectCmd.ExecuteReader();
                while (reader.Read())
                {
                    string file = ReadText(reader, 0);
                    if (!string.IsNullOrEmpty(file))
                    {
                        audioFiles.Add(file);
                    }
                }
            }

            using (SqliteCommand deleteCmd = _connection.CreateCommand())
            {
                deleteCmd.CommandText = "DELETE FROM dictation_history WHERE created_at < $cutoff;";
                deleteCmd.Parameters.AddWithValue("$cutoff", cutoffSeconds);
                deletedRows = deleteCmd.ExecuteNonQuery();
            }

            CommitLocked();
        }
        catch
        {
            RollbackLocked();
            throw;
        }

        if (audioFiles.Count > 0 || deletedRows > 0)
        {
            TryExecuteBestEffortLocked("PRAGMA wal_checkpoint(PASSIVE);");
        }

        return audioFiles;
    }

    public void ClearHistory() =>
        ExecuteSerialized(ClearHistoryLocked);

    public Task ClearHistoryAsync(CancellationToken cancellationToken = default) =>
        ExecuteSerializedAsync(ClearHistoryLocked, cancellationToken);

    private void ClearHistoryLocked()
    {
        unchecked
        {
            _historyClearEpoch++;
        }

        ExecuteNonQueryLocked("DELETE FROM dictation_history;");
        TryExecuteBestEffortLocked("PRAGMA wal_checkpoint(TRUNCATE);");
        TryExecuteBestEffortLocked("VACUUM;");
        TryExecuteBestEffortLocked("PRAGMA wal_checkpoint(TRUNCATE);");
    }

    // MARK: - Serialization & SQLite Helpers

    private T ExecuteSerialized<T>(Func<T> action)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _gate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return action();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ExecuteSerialized(Action action)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _gate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            action();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T> ExecuteSerializedAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return action();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ExecuteSerializedAsync(Action action, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            action();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void BeginImmediateLocked() => ExecuteNonQueryLocked("BEGIN IMMEDIATE;");

    private void CommitLocked() => ExecuteNonQueryLocked("COMMIT;");

    private void RollbackLocked() => TryExecuteBestEffortLocked("ROLLBACK;");

    private void ExecuteNonQueryLocked(string sql)
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void TryExecuteBestEffortLocked(string sql)
    {
        try
        {
            ExecuteNonQueryLocked(sql);
        }
        catch (SqliteException)
        {
            // Best-effort WAL checkpoint / VACUUM / rollback matching macOS sqlite3_exec semantics.
        }
    }

    private static string ReadText(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);

    private static double ToUnixEpochSeconds(DateTimeOffset timestamp) =>
        (timestamp.ToUniversalTime() - DateTimeOffset.UnixEpoch).TotalSeconds;

    private static DateTimeOffset FromUnixEpochSeconds(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return DateTimeOffset.UnixEpoch;
        }

        long wholeSeconds = (long)Math.Truncate(seconds);
        double fractionalSeconds = seconds - wholeSeconds;
        long fractionalTicks = (long)Math.Round(fractionalSeconds * TimeSpan.TicksPerSecond);
        return DateTimeOffset.UnixEpoch.AddSeconds(wholeSeconds).AddTicks(fractionalTicks);
    }

    private static IEnumerable<string> SplitSqlStatements(string script)
    {
        StringBuilder current = new();
        bool inSingleQuote = false;
        bool inLineComment = false;

        for (int i = 0; i < script.Length; i++)
        {
            char c = script[i];

            if (inLineComment)
            {
                if (c == '\n')
                {
                    inLineComment = false;
                    current.Append('\n');
                }

                continue;
            }

            if (!inSingleQuote && c == '-' && i + 1 < script.Length && script[i + 1] == '-')
            {
                inLineComment = true;
                i++;
                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = !inSingleQuote;
                current.Append(c);
                continue;
            }

            if (!inSingleQuote && c == ';')
            {
                string stmt = current.ToString().Trim();
                current.Clear();
                if (!string.IsNullOrEmpty(stmt))
                {
                    yield return stmt + ";";
                }

                continue;
            }

            current.Append(c);
        }

        string tail = current.ToString().Trim();
        if (!string.IsNullOrEmpty(tail))
        {
            yield return tail + ";";
        }
    }
}
