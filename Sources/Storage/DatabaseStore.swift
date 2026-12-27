import Foundation
import SQLite3

private let sqliteTransient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)

enum DatabaseError: Error, LocalizedError {
    case openFailed(String)
    case executeFailed(String)
    case prepareFailed(String)

    var errorDescription: String? {
        switch self {
        case .openFailed(let msg): String(localized: "Failed to open database: \(msg)")
        case .executeFailed(let msg): String(localized: "Database execute failed: \(msg)")
        case .prepareFailed(let msg): String(localized: "Database prepare failed: \(msg)")
        }
    }
}

final class DatabaseStore: @unchecked Sendable {
    private let queue = DispatchQueue(label: "com.voicemore.database")
    private var db: OpaquePointer?

    static func defaultDatabaseURL() throws -> URL {
        let appSupport = try FileManager.default.url(
            for: .applicationSupportDirectory,
            in: .userDomainMask,
            appropriateFor: nil,
            create: true
        )
        let dir = appSupport.appendingPathComponent("VoiceMore", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir.appendingPathComponent("voicemore.sqlite")
    }

    init(path: String) throws {
        if sqlite3_open(path, &db) != SQLITE_OK {
            let msg = db.flatMap { String(cString: sqlite3_errmsg($0)) } ?? String(localized: "Unknown error")
            sqlite3_close(db)
            db = nil
            throw DatabaseError.openFailed(msg)
        }
        sqlite3_busy_timeout(db, 5_000)
        try migrate()
    }

    convenience init() throws {
        let url = try Self.defaultDatabaseURL()
        try self.init(path: url.path)
    }

    deinit {
        if let db {
            sqlite3_close(db)
        }
    }

    private func migrate() throws {
        let sql = """
        PRAGMA journal_mode = WAL;

        CREATE TABLE IF NOT EXISTS dictionary_entries (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            spoken_form TEXT NOT NULL DEFAULT '',
            written_form TEXT NOT NULL,
            notes TEXT NOT NULL DEFAULT '',
            created_at REAL NOT NULL,
            source TEXT NOT NULL DEFAULT 'manual',
            category TEXT NOT NULL DEFAULT ''
        );

        CREATE TABLE IF NOT EXISTS app_style_rules (
            bundle_id TEXT PRIMARY KEY,
            app_name TEXT NOT NULL,
            scene TEXT NOT NULL,
            custom_instruction TEXT NOT NULL DEFAULT ''
        );

        CREATE TABLE IF NOT EXISTS dictation_history (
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
            audio_duration_s REAL NOT NULL,
            audio_file TEXT NOT NULL DEFAULT '',
            target_language TEXT NOT NULL DEFAULT ''
        );

        CREATE INDEX IF NOT EXISTS idx_history_created_at ON dictation_history(created_at DESC);
        """
        try execute(sql)

        // Additive column migrations for databases created before Wave 3.
        try ensureColumn(table: "dictionary_entries", column: "source", definition: "TEXT NOT NULL DEFAULT 'manual'")
        try ensureColumn(table: "dictionary_entries", column: "category", definition: "TEXT NOT NULL DEFAULT ''")
        try ensureColumn(table: "dictation_history", column: "audio_file", definition: "TEXT NOT NULL DEFAULT ''")
        try ensureColumn(table: "dictation_history", column: "target_language", definition: "TEXT NOT NULL DEFAULT ''")
    }

    private func ensureColumn(table: String, column: String, definition: String) throws {
        let exists: Bool = try queue.sync {
            let sql = "PRAGMA table_info(\(table))"
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }
            while sqlite3_step(stmt) == SQLITE_ROW {
                if columnText(stmt, 1) == column {
                    return true
                }
            }
            return false
        }
        if !exists {
            try execute("ALTER TABLE \(table) ADD COLUMN \(column) \(definition)")
        }
    }

    private func execute(_ sql: String) throws {
        try queue.sync {
            var errMsg: UnsafeMutablePointer<CChar>?
            if sqlite3_exec(db, sql, nil, nil, &errMsg) != SQLITE_OK {
                let message = errMsg.map { String(cString: $0) } ?? lastErrorMessage()
                sqlite3_free(errMsg)
                throw DatabaseError.executeFailed(message)
            }
        }
    }

    private func lastErrorMessage() -> String {
        db.flatMap { String(cString: sqlite3_errmsg($0)) } ?? String(localized: "Unknown SQLite error")
    }

    // MARK: - Dictionary

    func listDictionaryEntries() throws -> [DictionaryEntry] {
        try queue.sync {
            let sql = """
            SELECT id, spoken_form, written_form, notes, created_at, source, category
            FROM dictionary_entries
            ORDER BY created_at DESC, id DESC
            """
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }

            var results: [DictionaryEntry] = []
            while sqlite3_step(stmt) == SQLITE_ROW {
                results.append(DictionaryEntry(
                    id: sqlite3_column_int64(stmt, 0),
                    spokenForm: columnText(stmt, 1),
                    writtenForm: columnText(stmt, 2),
                    notes: columnText(stmt, 3),
                    createdAt: Date(timeIntervalSince1970: sqlite3_column_double(stmt, 4)),
                    source: DictionaryEntrySource(rawValue: columnText(stmt, 5)) ?? .manual,
                    category: columnText(stmt, 6)
                ))
            }
            return results
        }
    }

    @discardableResult
    func addDictionaryEntry(
        spokenForm: String,
        writtenForm: String,
        notes: String = "",
        source: DictionaryEntrySource = .manual,
        category: String = ""
    ) throws -> DictionaryEntry {
        try queue.sync {
            let now = Date()
            let sql = """
            INSERT INTO dictionary_entries (spoken_form, written_form, notes, created_at, source, category)
            VALUES (?, ?, ?, ?, ?, ?)
            """
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }

            let trimmedSpoken = spokenForm.trimmingCharacters(in: .whitespacesAndNewlines)
            let trimmedWritten = writtenForm.trimmingCharacters(in: .whitespacesAndNewlines)
            let trimmedNotes = notes.trimmingCharacters(in: .whitespacesAndNewlines)
            let trimmedCategory = category.trimmingCharacters(in: .whitespacesAndNewlines)

            sqlite3_bind_text(stmt, 1, trimmedSpoken, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 2, trimmedWritten, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 3, trimmedNotes, -1, sqliteTransient)
            sqlite3_bind_double(stmt, 4, now.timeIntervalSince1970)
            sqlite3_bind_text(stmt, 5, source.rawValue, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 6, trimmedCategory, -1, sqliteTransient)

            guard sqlite3_step(stmt) == SQLITE_DONE else {
                throw DatabaseError.executeFailed(lastErrorMessage())
            }
            let rowID = sqlite3_last_insert_rowid(db)
            return DictionaryEntry(
                id: rowID,
                spokenForm: trimmedSpoken,
                writtenForm: trimmedWritten,
                notes: trimmedNotes,
                createdAt: now,
                source: source,
                category: trimmedCategory
            )
        }
    }

    func updateDictionaryEntry(_ entry: DictionaryEntry) throws {
        try queue.sync {
            let sql = """
            UPDATE dictionary_entries
            SET spoken_form = ?, written_form = ?, notes = ?, source = ?, category = ?
            WHERE id = ?
            """
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }

            sqlite3_bind_text(stmt, 1, entry.spokenForm.trimmingCharacters(in: .whitespacesAndNewlines), -1, sqliteTransient)
            sqlite3_bind_text(stmt, 2, entry.writtenForm.trimmingCharacters(in: .whitespacesAndNewlines), -1, sqliteTransient)
            sqlite3_bind_text(stmt, 3, entry.notes.trimmingCharacters(in: .whitespacesAndNewlines), -1, sqliteTransient)
            sqlite3_bind_text(stmt, 4, entry.source.rawValue, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 5, entry.category.trimmingCharacters(in: .whitespacesAndNewlines), -1, sqliteTransient)
            sqlite3_bind_int64(stmt, 6, entry.id)

            guard sqlite3_step(stmt) == SQLITE_DONE else {
                throw DatabaseError.executeFailed(lastErrorMessage())
            }
        }
    }

    func deleteDictionaryEntry(id: Int64) throws {
        try queue.sync {
            let sql = "DELETE FROM dictionary_entries WHERE id = ?"
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }
            sqlite3_bind_int64(stmt, 1, id)
            guard sqlite3_step(stmt) == SQLITE_DONE else {
                throw DatabaseError.executeFailed(lastErrorMessage())
            }
        }
    }

    // MARK: - App Style Rules

    func listAppStyleRules() throws -> [AppStyleRule] {
        try queue.sync {
            let sql = """
            SELECT bundle_id, app_name, scene, custom_instruction
            FROM app_style_rules
            ORDER BY app_name ASC
            """
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }

            var results: [AppStyleRule] = []
            while sqlite3_step(stmt) == SQLITE_ROW {
                let sceneRaw = columnText(stmt, 2)
                results.append(AppStyleRule(
                    bundleID: columnText(stmt, 0),
                    appName: columnText(stmt, 1),
                    scene: WritingScene(rawValue: sceneRaw) ?? .general,
                    customInstruction: columnText(stmt, 3)
                ))
            }
            return results
        }
    }

    func upsertAppStyleRule(_ rule: AppStyleRule) throws {
        try queue.sync {
            let sql = """
            INSERT INTO app_style_rules (bundle_id, app_name, scene, custom_instruction)
            VALUES (?, ?, ?, ?)
            ON CONFLICT(bundle_id) DO UPDATE SET
                app_name = excluded.app_name,
                scene = excluded.scene,
                custom_instruction = excluded.custom_instruction
            """
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }

            sqlite3_bind_text(stmt, 1, rule.bundleID, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 2, rule.appName, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 3, rule.scene.rawValue, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 4, rule.customInstruction, -1, sqliteTransient)

            guard sqlite3_step(stmt) == SQLITE_DONE else {
                throw DatabaseError.executeFailed(lastErrorMessage())
            }
        }
    }

    func deleteAppStyleRule(bundleID: String) throws {
        try queue.sync {
            let sql = "DELETE FROM app_style_rules WHERE bundle_id = ?"
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }
            sqlite3_bind_text(stmt, 1, bundleID, -1, sqliteTransient)
            guard sqlite3_step(stmt) == SQLITE_DONE else {
                throw DatabaseError.executeFailed(lastErrorMessage())
            }
        }
    }

    // MARK: - History

    @discardableResult
    func appendHistory(
        appName: String,
        bundleID: String,
        mode: DictationMode,
        rawTranscript: String,
        finalText: String,
        selectedText: String,
        asrMs: Int,
        llmMs: Int,
        audioDurationSeconds: Double,
        audioFile: String = "",
        targetLanguage: String = "",
        createdAt: Date = Date()
    ) throws -> DictationRecord {
        try queue.sync {
            let sql = """
            INSERT INTO dictation_history (
                created_at, app_name, bundle_id, mode,
                raw_transcript, final_text, selected_text,
                asr_ms, llm_ms, audio_duration_s, audio_file, target_language
            ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            """
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }

            sqlite3_bind_double(stmt, 1, createdAt.timeIntervalSince1970)
            sqlite3_bind_text(stmt, 2, appName, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 3, bundleID, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 4, mode.rawValue, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 5, rawTranscript, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 6, finalText, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 7, selectedText, -1, sqliteTransient)
            sqlite3_bind_int(stmt, 8, Int32(asrMs))
            sqlite3_bind_int(stmt, 9, Int32(llmMs))
            sqlite3_bind_double(stmt, 10, audioDurationSeconds)
            sqlite3_bind_text(stmt, 11, audioFile, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 12, targetLanguage, -1, sqliteTransient)

            guard sqlite3_step(stmt) == SQLITE_DONE else {
                throw DatabaseError.executeFailed(lastErrorMessage())
            }
            let rowID = sqlite3_last_insert_rowid(db)
            return DictationRecord(
                id: rowID,
                createdAt: createdAt,
                appName: appName,
                bundleID: bundleID,
                mode: mode,
                rawTranscript: rawTranscript,
                finalText: finalText,
                selectedText: selectedText,
                asrMs: asrMs,
                llmMs: llmMs,
                audioDurationSeconds: audioDurationSeconds,
                audioFile: audioFile,
                targetLanguage: targetLanguage
            )
        }
    }

    func updateHistoryResult(
        id: Int64,
        rawTranscript: String,
        finalText: String,
        asrMs: Int,
        llmMs: Int
    ) throws {
        try queue.sync {
            let sql = """
            UPDATE dictation_history
            SET raw_transcript = ?, final_text = ?, asr_ms = ?, llm_ms = ?
            WHERE id = ?
            """
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }

            sqlite3_bind_text(stmt, 1, rawTranscript, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 2, finalText, -1, sqliteTransient)
            sqlite3_bind_int(stmt, 3, Int32(asrMs))
            sqlite3_bind_int(stmt, 4, Int32(llmMs))
            sqlite3_bind_int64(stmt, 5, id)

            guard sqlite3_step(stmt) == SQLITE_DONE else {
                throw DatabaseError.executeFailed(lastErrorMessage())
            }
        }
    }

    func listHistory(limit: Int = 500) throws -> [DictationRecord] {
        try queue.sync {
            let sql = """
            SELECT id, created_at, app_name, bundle_id, mode,
                   raw_transcript, final_text, selected_text,
                   asr_ms, llm_ms, audio_duration_s, audio_file, target_language
            FROM dictation_history
            ORDER BY created_at DESC, id DESC
            LIMIT ?
            """
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }
            sqlite3_bind_int(stmt, 1, Int32(limit))

            var results: [DictationRecord] = []
            while sqlite3_step(stmt) == SQLITE_ROW {
                results.append(DictationRecord(
                    id: sqlite3_column_int64(stmt, 0),
                    createdAt: Date(timeIntervalSince1970: sqlite3_column_double(stmt, 1)),
                    appName: columnText(stmt, 2),
                    bundleID: columnText(stmt, 3),
                    mode: DictationMode(rawValue: columnText(stmt, 4)) ?? .dictation,
                    rawTranscript: columnText(stmt, 5),
                    finalText: columnText(stmt, 6),
                    selectedText: columnText(stmt, 7),
                    asrMs: Int(sqlite3_column_int(stmt, 8)),
                    llmMs: Int(sqlite3_column_int(stmt, 9)),
                    audioDurationSeconds: sqlite3_column_double(stmt, 10),
                    audioFile: columnText(stmt, 11),
                    targetLanguage: columnText(stmt, 12)
                ))
            }
            return results
        }
    }

    struct AnalyticsHistoryRow: Sendable {
        let createdAt: Date
        let finalText: String
        let audioDurationSeconds: Double
        let appName: String
        let bundleID: String
    }

    /// Lightweight query fetching analytics fields without a 500-row cap, skipping unrecognized empty recordings.
    func listHistoryForAnalytics(since cutoff: Date? = nil) throws -> [AnalyticsHistoryRow] {
        try queue.sync {
            let sql: String
            if cutoff != nil {
                sql = """
                SELECT created_at, final_text, audio_duration_s, app_name, bundle_id
                FROM dictation_history
                WHERE created_at >= ? AND final_text != ''
                ORDER BY created_at DESC
                """
            } else {
                sql = """
                SELECT created_at, final_text, audio_duration_s, app_name, bundle_id
                FROM dictation_history
                WHERE final_text != ''
                ORDER BY created_at DESC
                """
            }
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }
            if let cutoff {
                sqlite3_bind_double(stmt, 1, cutoff.timeIntervalSince1970)
            }

            var results: [AnalyticsHistoryRow] = []
            while sqlite3_step(stmt) == SQLITE_ROW {
                results.append(AnalyticsHistoryRow(
                    createdAt: Date(timeIntervalSince1970: sqlite3_column_double(stmt, 0)),
                    finalText: columnText(stmt, 1),
                    audioDurationSeconds: sqlite3_column_double(stmt, 2),
                    appName: columnText(stmt, 3),
                    bundleID: columnText(stmt, 4)
                ))
            }
            return results
        }
    }

    func deleteHistory(id: Int64) throws {
        try queue.sync {
            let sql = "DELETE FROM dictation_history WHERE id = ?"
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }
            sqlite3_bind_int64(stmt, 1, id)
            guard sqlite3_step(stmt) == SQLITE_DONE else {
                throw DatabaseError.executeFailed(lastErrorMessage())
            }
        }
    }

    /// Clears `audio_file` references in `dictation_history` after rolling disk budget eviction
    /// so UI rows never show stale Play/Retry controls for evicted `.m4a` files.
    func clearAudioFileReferences(_ filenames: [String]) throws {
        guard !filenames.isEmpty else { return }
        try queue.sync {
            try beginImmediateLocked()
            do {
                let sql = "UPDATE dictation_history SET audio_file = '' WHERE audio_file = ?"
                var stmt: OpaquePointer?
                guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                    throw DatabaseError.prepareFailed(lastErrorMessage())
                }
                defer { sqlite3_finalize(stmt) }
                for name in filenames {
                    sqlite3_reset(stmt)
                    sqlite3_clear_bindings(stmt)
                    sqlite3_bind_text(stmt, 1, name, -1, sqliteTransient)
                    guard sqlite3_step(stmt) == SQLITE_DONE else {
                        throw DatabaseError.executeFailed(lastErrorMessage())
                    }
                }
                // Drop unrecognized recordings whose audio file has been evicted (neither text nor audio remains).
                guard sqlite3_exec(
                    db,
                    "DELETE FROM dictation_history WHERE raw_transcript = '' AND final_text = '' AND audio_file = '';",
                    nil,
                    nil,
                    nil
                ) == SQLITE_OK else {
                    throw DatabaseError.executeFailed(lastErrorMessage())
                }
                try commitLocked()
            } catch {
                rollbackLocked()
                throw error
            }
        }
    }

    /// Deletes records older than `cutoff` inside a transaction and returns their associated `audio_file` names for disk cleanup.
    @discardableResult
    func pruneHistory(olderThan cutoff: Date) throws -> [String] {
        try queue.sync {
            try beginImmediateLocked()
            do {
                var audioFiles: [String] = []
                let selectSQL = "SELECT audio_file FROM dictation_history WHERE created_at < ? AND audio_file != ''"
                var selectStmt: OpaquePointer?
                guard sqlite3_prepare_v2(db, selectSQL, -1, &selectStmt, nil) == SQLITE_OK else {
                    throw DatabaseError.prepareFailed(lastErrorMessage())
                }
                defer { sqlite3_finalize(selectStmt) }
                sqlite3_bind_double(selectStmt, 1, cutoff.timeIntervalSince1970)
                while true {
                    let rc = sqlite3_step(selectStmt)
                    if rc == SQLITE_ROW {
                        let file = columnText(selectStmt, 0)
                        if !file.isEmpty { audioFiles.append(file) }
                    } else if rc == SQLITE_DONE {
                        break
                    } else {
                        throw DatabaseError.executeFailed(lastErrorMessage())
                    }
                }

                let deleteSQL = "DELETE FROM dictation_history WHERE created_at < ?"
                var deleteStmt: OpaquePointer?
                guard sqlite3_prepare_v2(db, deleteSQL, -1, &deleteStmt, nil) == SQLITE_OK else {
                    throw DatabaseError.prepareFailed(lastErrorMessage())
                }
                defer { sqlite3_finalize(deleteStmt) }
                sqlite3_bind_double(deleteStmt, 1, cutoff.timeIntervalSince1970)
                guard sqlite3_step(deleteStmt) == SQLITE_DONE else {
                    throw DatabaseError.executeFailed(lastErrorMessage())
                }
                try commitLocked()
                return audioFiles
            } catch {
                rollbackLocked()
                throw error
            }
        }
    }

    private func beginImmediateLocked() throws {
        guard sqlite3_exec(db, "BEGIN IMMEDIATE;", nil, nil, nil) == SQLITE_OK else {
            throw DatabaseError.executeFailed(lastErrorMessage())
        }
    }

    private func commitLocked() throws {
        guard sqlite3_exec(db, "COMMIT;", nil, nil, nil) == SQLITE_OK else {
            throw DatabaseError.executeFailed(lastErrorMessage())
        }
    }

    private func rollbackLocked() {
        _ = sqlite3_exec(db, "ROLLBACK;", nil, nil, nil)
    }

    func clearHistory() throws {
        try execute("DELETE FROM dictation_history")
    }

    private func columnText(_ stmt: OpaquePointer?, _ index: Int32) -> String {
        guard let cStr = sqlite3_column_text(stmt, index) else { return "" }
        return String(cString: cStr)
    }
}
