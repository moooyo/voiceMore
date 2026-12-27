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
    private var historyClearEpoch: UInt64 = 0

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
            target_language TEXT NOT NULL DEFAULT '',
            word_count INTEGER NOT NULL DEFAULT -1
        );

        CREATE INDEX IF NOT EXISTS idx_history_created_at ON dictation_history(created_at DESC);
        """
        try execute(sql)

        // Additive column migrations for databases created before Wave 3.
        try ensureColumn(table: "dictionary_entries", column: "source", definition: "TEXT NOT NULL DEFAULT 'manual'")
        try ensureColumn(table: "dictionary_entries", column: "category", definition: "TEXT NOT NULL DEFAULT ''")
        try ensureColumn(table: "dictation_history", column: "audio_file", definition: "TEXT NOT NULL DEFAULT ''")
        try ensureColumn(table: "dictation_history", column: "target_language", definition: "TEXT NOT NULL DEFAULT ''")
        try ensureColumn(table: "dictation_history", column: "word_count", definition: "INTEGER NOT NULL DEFAULT -1")

        try execute("CREATE INDEX IF NOT EXISTS idx_history_audio_file ON dictation_history(audio_file) WHERE audio_file != '';")
    }

    private func ensureColumn(table: String, column: String, definition: String) throws {
        let exists: Bool = try queue.sync {
            let sql = "PRAGMA table_info(\(table))"
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }
            while true {
                let rc = sqlite3_step(stmt)
                if rc == SQLITE_ROW {
                    if columnText(stmt, 1) == column {
                        return true
                    }
                } else if rc == SQLITE_DONE {
                    break
                } else {
                    throw DatabaseError.executeFailed(lastErrorMessage())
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
            try executeLocked(sql)
        }
    }

    private func executeLocked(_ sql: String) throws {
        var errMsg: UnsafeMutablePointer<CChar>?
        if sqlite3_exec(db, sql, nil, nil, &errMsg) != SQLITE_OK {
            let message = errMsg.map { String(cString: $0) } ?? lastErrorMessage()
            sqlite3_free(errMsg)
            throw DatabaseError.executeFailed(message)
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
            while true {
                let rc = sqlite3_step(stmt)
                if rc == SQLITE_ROW {
                    results.append(DictionaryEntry(
                        id: sqlite3_column_int64(stmt, 0),
                        spokenForm: columnText(stmt, 1),
                        writtenForm: columnText(stmt, 2),
                        notes: columnText(stmt, 3),
                        createdAt: Date(timeIntervalSince1970: sqlite3_column_double(stmt, 4)),
                        source: DictionaryEntrySource(rawValue: columnText(stmt, 5)) ?? .manual,
                        category: columnText(stmt, 6)
                    ))
                } else if rc == SQLITE_DONE {
                    break
                } else {
                    throw DatabaseError.executeFailed(lastErrorMessage())
                }
            }
            return results
        }
    }

    @discardableResult
    func addDictionaryEntriesBatch(
        _ items: [DictionaryImportItem],
        source: DictionaryEntrySource = .manual
    ) throws -> [DictionaryEntry] {
        guard !items.isEmpty else { return [] }
        return try queue.sync {
            try beginImmediateLocked()
            do {
                let sql = """
                INSERT INTO dictionary_entries (spoken_form, written_form, notes, created_at, source, category)
                VALUES (?, ?, ?, ?, ?, ?)
                """
                var stmt: OpaquePointer?
                guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                    throw DatabaseError.prepareFailed(lastErrorMessage())
                }
                defer { sqlite3_finalize(stmt) }

                let now = Date()
                let nowTimestamp = now.timeIntervalSince1970
                var created: [DictionaryEntry] = []
                created.reserveCapacity(items.count)

                for item in items {
                    let trimmedSpoken = item.spokenForm.trimmingCharacters(in: .whitespacesAndNewlines)
                    let trimmedWritten = item.writtenForm.trimmingCharacters(in: .whitespacesAndNewlines)
                    let trimmedNotes = item.notes.trimmingCharacters(in: .whitespacesAndNewlines)
                    let trimmedCategory = item.category.trimmingCharacters(in: .whitespacesAndNewlines)

                    sqlite3_reset(stmt)
                    sqlite3_clear_bindings(stmt)
                    sqlite3_bind_text(stmt, 1, trimmedSpoken, -1, sqliteTransient)
                    sqlite3_bind_text(stmt, 2, trimmedWritten, -1, sqliteTransient)
                    sqlite3_bind_text(stmt, 3, trimmedNotes, -1, sqliteTransient)
                    sqlite3_bind_double(stmt, 4, nowTimestamp)
                    sqlite3_bind_text(stmt, 5, source.rawValue, -1, sqliteTransient)
                    sqlite3_bind_text(stmt, 6, trimmedCategory, -1, sqliteTransient)

                    guard sqlite3_step(stmt) == SQLITE_DONE else {
                        throw DatabaseError.executeFailed(lastErrorMessage())
                    }
                    let rowID = sqlite3_last_insert_rowid(db)
                    created.append(DictionaryEntry(
                        id: rowID,
                        spokenForm: trimmedSpoken,
                        writtenForm: trimmedWritten,
                        notes: trimmedNotes,
                        createdAt: now,
                        source: source,
                        category: trimmedCategory
                    ))
                }
                try commitLocked()
                return created
            } catch {
                rollbackLocked()
                throw error
            }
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
            while true {
                let rc = sqlite3_step(stmt)
                if rc == SQLITE_ROW {
                    let sceneRaw = columnText(stmt, 2)
                    results.append(AppStyleRule(
                        bundleID: columnText(stmt, 0),
                        appName: columnText(stmt, 1),
                        scene: WritingScene(rawValue: sceneRaw) ?? .general,
                        customInstruction: columnText(stmt, 3)
                    ))
                } else if rc == SQLITE_DONE {
                    break
                } else {
                    throw DatabaseError.executeFailed(lastErrorMessage())
                }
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

    func currentHistoryClearEpoch() -> UInt64 {
        queue.sync { historyClearEpoch }
    }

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
            try appendHistoryLocked(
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
                targetLanguage: targetLanguage,
                createdAt: createdAt
            )
        }
    }

    @discardableResult
    func appendHistoryIfCurrent(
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
        createdAt: Date = Date(),
        expectedClearEpoch: UInt64
    ) throws -> DictationRecord? {
        try queue.sync {
            guard historyClearEpoch == expectedClearEpoch else { return nil }
            return try appendHistoryLocked(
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
                targetLanguage: targetLanguage,
                createdAt: createdAt
            )
        }
    }

    private func appendHistoryLocked(
        appName: String,
        bundleID: String,
        mode: DictationMode,
        rawTranscript: String,
        finalText: String,
        selectedText: String,
        asrMs: Int,
        llmMs: Int,
        audioDurationSeconds: Double,
        audioFile: String,
        targetLanguage: String,
        createdAt: Date
    ) throws -> DictationRecord {
        let sql = """
        INSERT INTO dictation_history (
            created_at, app_name, bundle_id, mode,
            raw_transcript, final_text, selected_text,
            asr_ms, llm_ms, audio_duration_s, audio_file, target_language, word_count
        ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
        """
        var stmt: OpaquePointer?
        guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
            throw DatabaseError.prepareFailed(lastErrorMessage())
        }
        defer { sqlite3_finalize(stmt) }

        let wordCount = UsageAnalytics.countWords(in: finalText)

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
        sqlite3_bind_int(stmt, 13, Int32(wordCount))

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
            SET raw_transcript = ?, final_text = ?, asr_ms = ?, llm_ms = ?, word_count = ?
            WHERE id = ?
            """
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }

            let wordCount = UsageAnalytics.countWords(in: finalText)

            sqlite3_bind_text(stmt, 1, rawTranscript, -1, sqliteTransient)
            sqlite3_bind_text(stmt, 2, finalText, -1, sqliteTransient)
            sqlite3_bind_int(stmt, 3, Int32(asrMs))
            sqlite3_bind_int(stmt, 4, Int32(llmMs))
            sqlite3_bind_int(stmt, 5, Int32(wordCount))
            sqlite3_bind_int64(stmt, 6, id)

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
            while true {
                let rc = sqlite3_step(stmt)
                if rc == SQLITE_ROW {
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
                } else if rc == SQLITE_DONE {
                    break
                } else {
                    throw DatabaseError.executeFailed(lastErrorMessage())
                }
            }
            return results
        }
    }

    func countValidDictations(afterID minID: Int64 = 0) throws -> Int {
        try queue.sync {
            let sql = "SELECT COUNT(*) FROM dictation_history WHERE mode = 'dictation' AND final_text != '' AND id > ?"
            var stmt: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
                throw DatabaseError.prepareFailed(lastErrorMessage())
            }
            defer { sqlite3_finalize(stmt) }
            sqlite3_bind_int64(stmt, 1, minID)
            let rc = sqlite3_step(stmt)
            guard rc == SQLITE_ROW else {
                throw DatabaseError.executeFailed(lastErrorMessage())
            }
            return Int(sqlite3_column_int64(stmt, 0))
        }
    }

    struct AnalyticsHistoryRow: Sendable {
        let createdAt: Date
        let finalText: String
        let wordCount: Int
        let audioDurationSeconds: Double
        let appName: String
        let bundleID: String

        init(
            createdAt: Date,
            finalText: String,
            wordCount: Int = -1,
            audioDurationSeconds: Double,
            appName: String,
            bundleID: String
        ) {
            self.createdAt = createdAt
            self.finalText = finalText
            self.wordCount = wordCount
            self.audioDurationSeconds = audioDurationSeconds
            self.appName = appName
            self.bundleID = bundleID
        }
    }

    /// Lightweight query fetching analytics fields without a 500-row cap, skipping unrecognized empty recordings.
    func listHistoryForAnalytics(since cutoff: Date? = nil) throws -> [AnalyticsHistoryRow] {
        try queue.sync {
            let sql: String
            if cutoff != nil {
                sql = """
                SELECT created_at, CASE WHEN word_count >= 0 THEN '' ELSE final_text END, word_count, audio_duration_s, app_name, bundle_id
                FROM dictation_history
                WHERE created_at >= ? AND final_text != ''
                """
            } else {
                sql = """
                SELECT created_at, CASE WHEN word_count >= 0 THEN '' ELSE final_text END, word_count, audio_duration_s, app_name, bundle_id
                FROM dictation_history
                WHERE final_text != ''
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
            while true {
                let rc = sqlite3_step(stmt)
                if rc == SQLITE_ROW {
                    results.append(AnalyticsHistoryRow(
                        createdAt: Date(timeIntervalSince1970: sqlite3_column_double(stmt, 0)),
                        finalText: columnText(stmt, 1),
                        wordCount: Int(sqlite3_column_int(stmt, 2)),
                        audioDurationSeconds: sqlite3_column_double(stmt, 3),
                        appName: columnText(stmt, 4),
                        bundleID: columnText(stmt, 5)
                    ))
                } else if rc == SQLITE_DONE {
                    break
                } else {
                    throw DatabaseError.executeFailed(lastErrorMessage())
                }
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
                let deleteSQL = "DELETE FROM dictation_history WHERE audio_file = ? AND audio_file != '' AND raw_transcript = '' AND final_text = ''"
                var deleteStmt: OpaquePointer?
                guard sqlite3_prepare_v2(db, deleteSQL, -1, &deleteStmt, nil) == SQLITE_OK else {
                    throw DatabaseError.prepareFailed(lastErrorMessage())
                }
                defer { sqlite3_finalize(deleteStmt) }

                let updateSQL = "UPDATE dictation_history SET audio_file = '' WHERE audio_file = ? AND audio_file != ''"
                var updateStmt: OpaquePointer?
                guard sqlite3_prepare_v2(db, updateSQL, -1, &updateStmt, nil) == SQLITE_OK else {
                    throw DatabaseError.prepareFailed(lastErrorMessage())
                }
                defer { sqlite3_finalize(updateStmt) }

                for name in filenames where !name.isEmpty {
                    sqlite3_reset(deleteStmt)
                    sqlite3_clear_bindings(deleteStmt)
                    sqlite3_bind_text(deleteStmt, 1, name, -1, sqliteTransient)
                    guard sqlite3_step(deleteStmt) == SQLITE_DONE else {
                        throw DatabaseError.executeFailed(lastErrorMessage())
                    }

                    sqlite3_reset(updateStmt)
                    sqlite3_clear_bindings(updateStmt)
                    sqlite3_bind_text(updateStmt, 1, name, -1, sqliteTransient)
                    guard sqlite3_step(updateStmt) == SQLITE_DONE else {
                        throw DatabaseError.executeFailed(lastErrorMessage())
                    }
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
            let audioFiles: [String]
            let deletedRows: Int32
            do {
                var collectedAudioFiles: [String] = []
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
                        if !file.isEmpty { collectedAudioFiles.append(file) }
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
                deletedRows = sqlite3_changes(db)
                audioFiles = collectedAudioFiles
                try commitLocked()
            } catch {
                rollbackLocked()
                throw error
            }
            if !audioFiles.isEmpty || deletedRows > 0 {
                _ = sqlite3_exec(db, "PRAGMA wal_checkpoint(PASSIVE);", nil, nil, nil)
            }
            return audioFiles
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
        try queue.sync {
            historyClearEpoch &+= 1
            try executeLocked("DELETE FROM dictation_history;")
            _ = sqlite3_exec(db, "PRAGMA wal_checkpoint(TRUNCATE);", nil, nil, nil)
            _ = sqlite3_exec(db, "VACUUM;", nil, nil, nil)
            _ = sqlite3_exec(db, "PRAGMA wal_checkpoint(TRUNCATE);", nil, nil, nil)
        }
    }

    private func columnText(_ stmt: OpaquePointer?, _ index: Int32) -> String {
        guard let cStr = sqlite3_column_text(stmt, index) else { return "" }
        return String(cString: cStr)
    }
}
