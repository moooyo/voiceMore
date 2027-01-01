-- Voice More Canonical SQLite Schema (Single Source of Truth)
-- Source of truth matching D:/Code/voiceMore/Sources/Storage/DatabaseStore.swift.
--
-- Cross-platform storage conventions:
--   - macOS path:   ~/Library/Application Support/VoiceMore/voicemore.sqlite
--   - Windows path: %LOCALAPPDATA%\VoiceMore\voicemore.sqlite
--   - Timestamps (`created_at`): Unix epoch seconds (REAL / IEEE-754 double).
--   - `bundle_id`: macOS bundle identifier (e.g. 'com.apple.mail') on macOS, or
--     normalized lowercase executable filename / AUMID (e.g. 'outlook.exe') on Windows.
--   - `mode`: 'dictation' | 'selectionEdit' | 'translation'.
--   - `source`: 'manual' | 'autoLearned'.
--   - `busy_timeout`: 5000 ms.
--
-- Additive column migrations (for databases created before Wave 3):
--   Before creating `idx_history_audio_file` on an existing database, inspect
--   `PRAGMA table_info(<table>)` and execute the following `ALTER TABLE` statements
--   if any column is missing:
--     1. ALTER TABLE dictionary_entries ADD COLUMN source TEXT NOT NULL DEFAULT 'manual';
--     2. ALTER TABLE dictionary_entries ADD COLUMN category TEXT NOT NULL DEFAULT '';
--     3. ALTER TABLE dictation_history ADD COLUMN audio_file TEXT NOT NULL DEFAULT '';
--     4. ALTER TABLE dictation_history ADD COLUMN target_language TEXT NOT NULL DEFAULT '';
--     5. ALTER TABLE dictation_history ADD COLUMN word_count INTEGER NOT NULL DEFAULT -1;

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

CREATE INDEX IF NOT EXISTS idx_history_audio_file ON dictation_history(audio_file) WHERE audio_file != '';
