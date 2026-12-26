import AppKit
import Foundation

struct TranslationLanguage: Identifiable, Hashable, Codable, Sendable {
    let code: String
    /// Invariant English language name passed to the local LLM system prompt.
    let promptName: String
    let nativeName: String
    let shortBadge: String

    var id: String { code }

    var displayName: String {
        switch code {
        case "en": String(localized: "English")
        case "zh-Hans": String(localized: "Chinese (Simplified)")
        case "zh-Hant": String(localized: "Chinese (Traditional)")
        case "ja": String(localized: "Japanese")
        case "ko": String(localized: "Korean")
        case "fr": String(localized: "French")
        case "de": String(localized: "German")
        case "es": String(localized: "Spanish")
        case "pt": String(localized: "Portuguese")
        case "it": String(localized: "Italian")
        case "ru": String(localized: "Russian")
        case "ar": String(localized: "Arabic")
        case "th": String(localized: "Thai")
        case "vi": String(localized: "Vietnamese")
        default: nativeName
        }
    }
}

enum TranslationCatalog {
    static let defaultTargetCodes: [String] = ["en", "zh-Hans", "ja"]
    static let defaultActiveCode: String = "en"

    static let allLanguages: [TranslationLanguage] = [
        TranslationLanguage(code: "en", promptName: "English", nativeName: "English", shortBadge: "EN"),
        TranslationLanguage(code: "zh-Hans", promptName: "Simplified Chinese", nativeName: "简体中文", shortBadge: "简中"),
        TranslationLanguage(code: "zh-Hant", promptName: "Traditional Chinese", nativeName: "繁體中文", shortBadge: "繁中"),
        TranslationLanguage(code: "ja", promptName: "Japanese", nativeName: "日本語", shortBadge: "日本語"),
        TranslationLanguage(code: "ko", promptName: "Korean", nativeName: "한국어", shortBadge: "한국어"),
        TranslationLanguage(code: "fr", promptName: "French", nativeName: "Français", shortBadge: "FR"),
        TranslationLanguage(code: "de", promptName: "German", nativeName: "Deutsch", shortBadge: "DE"),
        TranslationLanguage(code: "es", promptName: "Spanish", nativeName: "Español", shortBadge: "ES"),
        TranslationLanguage(code: "pt", promptName: "Portuguese", nativeName: "Português", shortBadge: "PT"),
        TranslationLanguage(code: "it", promptName: "Italian", nativeName: "Italiano", shortBadge: "IT"),
        TranslationLanguage(code: "ru", promptName: "Russian", nativeName: "Русский", shortBadge: "RU"),
        TranslationLanguage(code: "ar", promptName: "Arabic", nativeName: "العربية", shortBadge: "AR"),
        TranslationLanguage(code: "th", promptName: "Thai", nativeName: "ไทย", shortBadge: "TH"),
        TranslationLanguage(code: "vi", promptName: "Vietnamese", nativeName: "Tiếng Việt", shortBadge: "VI")
    ]

    static func language(forCode code: String) -> TranslationLanguage {
        allLanguages.first(where: { $0.code == code }) ?? allLanguages[0]
    }

    static func languages(forCodes codes: [String]) -> [TranslationLanguage] {
        let resolved = codes.compactMap { code in allLanguages.first(where: { $0.code == code }) }
        return resolved.isEmpty ? [allLanguages[0]] : resolved
    }
}

struct SelectionEditTurn: Identifiable, Equatable, Sendable {
    let id: UUID
    let instruction: String
    let result: String
    let asrMs: Int
    let llmMs: Int
    let audioDurationSeconds: Double

    init(
        id: UUID = UUID(),
        instruction: String,
        result: String,
        asrMs: Int,
        llmMs: Int,
        audioDurationSeconds: Double
    ) {
        self.id = id
        self.instruction = instruction
        self.result = result
        self.asrMs = asrMs
        self.llmMs = llmMs
        self.audioDurationSeconds = audioDurationSeconds
    }
}

struct SelectionEditSession: Equatable, Sendable {
    let targetPID: pid_t
    let context: CapturedContext
    let originalSelection: String
    var turns: [SelectionEditTurn]

    var currentDraft: String {
        turns.last?.result ?? originalSelection
    }

    var latestInstruction: String {
        turns.last?.instruction ?? ""
    }

    var roundCount: Int {
        turns.count
    }

    var canUndo: Bool {
        turns.count > 1
    }

    var totalAsrMs: Int {
        turns.reduce(0) { $0 + $1.asrMs }
    }

    var totalLlmMs: Int {
        turns.reduce(0) { $0 + $1.llmMs }
    }

    var totalAudioDuration: Double {
        turns.reduce(0) { $0 + $1.audioDurationSeconds }
    }

    var combinedInstructions: String {
        turns.map(\.instruction).joined(separator: " → ")
    }
}
