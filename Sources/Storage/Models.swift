import Foundation

enum WritingScene: String, CaseIterable, Codable, Identifiable, Sendable {
    case general
    case chat
    case email
    case code
    case document

    var id: String { rawValue }

    var displayName: String {
        switch self {
        case .general: String(localized: "General")
        case .chat: String(localized: "Chat & Messaging")
        case .email: String(localized: "Email")
        case .code: String(localized: "Code & Technical")
        case .document: String(localized: "Docs & Notes")
        }
    }

    /// Short label used in Writing Style tabs, scene pickers, and Voice Bar.
    var shortName: String {
        switch self {
        case .general: String(localized: "General")
        case .chat: String(localized: "Chat")
        case .email: String(localized: "Email")
        case .code: String(localized: "Code")
        case .document: String(localized: "Documents")
        }
    }

    /// Short badge label displayed inside the compact Voice Bar.
    var badgeName: String {
        shortName
    }

    /// Invariant English scene name sent to the local LLM system prompt.
    var promptName: String {
        switch self {
        case .general: "General"
        case .chat: "Chat & Messaging"
        case .email: "Email"
        case .code: "Code & Technical"
        case .document: "Docs & Notes"
        }
    }

    var symbolName: String {
        switch self {
        case .general: "text.alignleft"
        case .chat: "bubble.left"
        case .email: "envelope"
        case .code: "chevron.left.forwardslash.chevron.right"
        case .document: "doc.text"
        }
    }

    static var exampleSpokenText: String {
        String(
            localized: "style.example.spoken",
            defaultValue: "Um I looked at the API changes, and I think there’s still an issue with the user id part, could you take another look"
        )
    }

    var exampleWrittenText: String {
        switch self {
        case .general:
            String(
                localized: "style.example.general",
                defaultValue: "I reviewed the API changes. There still seems to be an issue with the user id part—please take another look."
            )
        case .chat:
            String(
                localized: "style.example.chat",
                defaultValue: "Looked at the API changes—still seeing an issue with the user id part, mind taking another look?"
            )
        case .email:
            String(
                localized: "style.example.email",
                defaultValue: "Hi,\n\nI’ve reviewed the API changes, and there still appears to be an issue with the user id handling. Could you please double-check it when you have a moment?\n\nThanks!"
            )
        case .code:
            String(
                localized: "style.example.code",
                defaultValue: "Reviewed the API changes; userID still appears to have an issue—please check."
            )
        case .document:
            String(
                localized: "style.example.document",
                defaultValue: "API changes reviewed. The user id handling still has an open issue and requires another check."
            )
        }
    }

    /// Localized scene description displayed in the App Styles UI.
    var localizedDescription: String {
        switch self {
        case .general:
            String(localized: "Natural, clear, and concise written style matching the speaker's original language.")
        case .chat:
            String(localized: "Casual, conversational, concise messaging style. Keep it direct; omit trailing period for a single short sentence.")
        case .email:
            String(localized: "Polite, structured, professional email prose with clean paragraph breaks and proper punctuation.")
        case .code:
            String(localized: "Precise technical style. Preserve identifiers, API names, CLI flags, filenames, camelCase/snake_case, and mixed Chinese-English engineering terminology faithfully.")
        case .document:
            String(localized: "Well-structured written prose suitable for notes or documentation. Format spoken enumerations into clean lists when helpful.")
        }
    }

    /// Invariant English style guideline sent to the local LLM system prompt.
    var defaultStyleInstruction: String {
        switch self {
        case .general:
            "Natural, clear, and concise written style matching the speaker's original language."
        case .chat:
            "Casual, conversational, concise messaging style. Keep it direct; omit trailing period for a single short sentence."
        case .email:
            "Polite, structured, professional email prose with clean paragraph breaks and proper punctuation."
        case .code:
            "Precise technical style. Preserve identifiers, API names, CLI flags, filenames, camelCase/snake_case, and mixed Chinese-English engineering terminology faithfully."
        case .document:
            "Well-structured written prose suitable for notes or documentation. Format spoken enumerations into clean lists when helpful."
        }
    }
}

enum TriggerKey: String, CaseIterable, Codable, Identifiable, Sendable {
    case leftFn
    case rightOption
    case rightCommand

    var id: String { rawValue }

    var displayName: String {
        switch self {
        case .leftFn: String(localized: "Left Fn (Globe)")
        case .rightOption: String(localized: "Right Option (⌥)")
        case .rightCommand: String(localized: "Right Command (⌘)")
        }
    }

    var keyCode: Int64 {
        switch self {
        case .leftFn: 63       // kVK_Function
        case .rightOption: 61  // kVK_RightOption
        case .rightCommand: 54 // kVK_RightCommand
        }
    }
}

enum ModelCatalog {
    static let defaultOMLXBaseURL = OMLXClient.defaultBaseURL
    static let defaultOMLXASRID = "Qwen3-ASR-1.7B-8bit"
    static let defaultOMLXLLMID = "Qwen3.5-4B-8bit"
}

enum DictationMode: String, Codable, Sendable {
    case dictation
    case selectionEdit
    case translation
}

enum DictionaryEntrySource: String, CaseIterable, Codable, Sendable {
    case manual
    case autoLearned

    var displayName: String {
        switch self {
        case .manual: String(localized: "Manual")
        case .autoLearned: String(localized: "Auto-added")
        }
    }
}

enum HistoryRetentionPolicy: String, CaseIterable, Codable, Identifiable, Sendable {
    case forever
    case oneYear
    case oneMonth
    case oneWeek
    case oneDay
    case never

    var id: String { rawValue }

    var displayName: String {
        switch self {
        case .forever: String(localized: "Forever")
        case .oneYear: String(localized: "1 Year")
        case .oneMonth: String(localized: "1 Month")
        case .oneWeek: String(localized: "1 Week")
        case .oneDay: String(localized: "24 Hours")
        case .never: String(localized: "Never (Do Not Save)")
        }
    }

    func cutoffDate(relativeTo now: Date = Date()) -> Date? {
        switch self {
        case .forever, .never:
            return nil
        case .oneYear:
            return now.addingTimeInterval(-365 * 86_400)
        case .oneMonth:
            return now.addingTimeInterval(-30 * 86_400)
        case .oneWeek:
            return now.addingTimeInterval(-7 * 86_400)
        case .oneDay:
            return now.addingTimeInterval(-86_400)
        }
    }
}

struct DictionaryEntry: Identifiable, Hashable, Codable, Sendable {
    var id: Int64
    var spokenForm: String
    var writtenForm: String
    var notes: String
    var createdAt: Date
    var source: DictionaryEntrySource = .manual
    var category: String = ""

    var isReplacementRule: Bool {
        !spokenForm.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }
}

struct AppStyleRule: Identifiable, Hashable, Codable, Sendable {
    var bundleID: String
    var appName: String
    var scene: WritingScene
    var customInstruction: String

    var id: String { bundleID }
}

struct DictationRecord: Identifiable, Hashable, Codable, Sendable {
    var id: Int64
    var createdAt: Date
    var appName: String
    var bundleID: String
    var mode: DictationMode
    var rawTranscript: String
    var finalText: String
    var selectedText: String
    var asrMs: Int
    var llmMs: Int
    var audioDurationSeconds: Double
    var audioFile: String = ""
    var targetLanguage: String = ""

    var isUnrecognized: Bool {
        rawTranscript.isEmpty && finalText.isEmpty && !audioFile.isEmpty
    }
}

enum BackgroundAudioProcessingMode: String, CaseIterable, Codable, Identifiable, Sendable {
    case auto
    case voiceProcessing
    case raw

    var id: String { rawValue }

    var displayName: String {
        switch self {
        case .auto:
            String(localized: "Automatic (When Speakers Play)")
        case .voiceProcessing:
            String(localized: "Always Remove Echo and Noise")
        case .raw:
            String(localized: "Leave As Is")
        }
    }

    var shortDescription: String {
        switch self {
        case .auto:
            String(localized: "Automatically cancels MacBook speaker audio without muting videos, and stays raw when quiet or using headphones")
        case .voiceProcessing:
            String(localized: "Always cancels speaker playback and room noise without muting or pausing media")
        case .raw:
            String(localized: "Lowest latency. Best with wired headsets or audio interfaces")
        }
    }
}

struct AppSettings: Codable, Equatable, Sendable {
    var triggerKey: TriggerKey = .leftFn
    var hotkeyActivationMode: HotkeyActivationMode = .holdAndDoubleTapLock
    var dictationShortcuts: [ShortcutBinding] = [.leftFn]
    var translationShortcuts: [ShortcutBinding] = [.fnLeftShift]
    var translationTargetLanguages: [String] = TranslationCatalog.defaultTargetCodes
    var activeTranslationLanguageCode: String = TranslationCatalog.defaultActiveCode
    var omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL
    var omlxASRModelID: String = ModelCatalog.defaultOMLXASRID
    var omlxLLMModelID: String = ModelCatalog.defaultOMLXLLMID
    var enableStreamingVAD: Bool = true
    var enableLiveCursorDraft: Bool = true
    var imeExcludedBundleIDs: [String] = []
    var enableLLMRewrite: Bool = true
    var enableSelectionEdit: Bool = true
    var enableAutoPreload: Bool = true
    var forcedLanguage: String = "" // Empty means automatic language detection
    var customGlobalInstruction: String = ""
    // Audio & feedback
    var selectedMicrophoneUID: String = "" // Empty means macOS system default input
    var backgroundAudioMode: BackgroundAudioProcessingMode = .auto
    var enableWhisperMode: Bool = false
    var enableInteractionSounds: Bool = true
    // Desktop preferences
    var showInDock: Bool = false
    var appearance: AppAppearance = .system
    // History, privacy & personalization
    var historyRetention: HistoryRetentionPolicy = .forever
    var incognitoMode: Bool = false
    var audioArchiveMaxMB: Int = 500
    var enableAutoDictionaryLearning: Bool = true
    var enablePersonalStyleLearning: Bool = true
    // Onboarding & Notices
    var hasCompletedOnboarding: Bool = false
    var hideIMENotice: Bool = false
    var hideGlobeKeyNotice: Bool = false

    var shouldSaveHistory: Bool {
        !incognitoMode && historyRetention != .never
    }

    var primaryDictationShortcutDisplay: String {
        dictationShortcuts.first?.displayName ?? triggerKey.displayName
    }

    var primaryTranslationShortcutDisplay: String {
        translationShortcuts.first?.displayName ?? ShortcutBinding.fnLeftShift.displayName
    }

    var activeTranslationLanguage: TranslationLanguage {
        let configured = TranslationCatalog.languages(forCodes: translationTargetLanguages)
        return configured.first(where: { $0.code == activeTranslationLanguageCode }) ?? configured[0]
    }

    private static let defaultsKey = "VoiceMore.AppSettings.v1"

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        triggerKey = try c.decodeIfPresent(TriggerKey.self, forKey: .triggerKey) ?? .leftFn
        hotkeyActivationMode = try c.decodeIfPresent(HotkeyActivationMode.self, forKey: .hotkeyActivationMode) ?? .holdAndDoubleTapLock
        if let decodedDictation = try c.decodeIfPresent([ShortcutBinding].self, forKey: .dictationShortcuts),
           !decodedDictation.isEmpty {
            dictationShortcuts = decodedDictation
        } else {
            dictationShortcuts = [ShortcutBinding.fromLegacyTriggerKey(triggerKey)]
        }
        if let decodedTranslation = try c.decodeIfPresent([ShortcutBinding].self, forKey: .translationShortcuts) {
            translationShortcuts = decodedTranslation
        } else {
            translationShortcuts = [.fnLeftShift]
        }
        let decodedTargets = try c.decodeIfPresent([String].self, forKey: .translationTargetLanguages) ?? TranslationCatalog.defaultTargetCodes
        translationTargetLanguages = decodedTargets.isEmpty ? TranslationCatalog.defaultTargetCodes : decodedTargets
        activeTranslationLanguageCode = try c.decodeIfPresent(String.self, forKey: .activeTranslationLanguageCode)
            ?? translationTargetLanguages.first
            ?? TranslationCatalog.defaultActiveCode
        hasCompletedOnboarding = try c.decodeIfPresent(Bool.self, forKey: .hasCompletedOnboarding) ?? false
        hideIMENotice = try c.decodeIfPresent(Bool.self, forKey: .hideIMENotice) ?? false
        hideGlobeKeyNotice = try c.decodeIfPresent(Bool.self, forKey: .hideGlobeKeyNotice) ?? false
        omlxBaseURL = try c.decodeIfPresent(String.self, forKey: .omlxBaseURL) ?? ModelCatalog.defaultOMLXBaseURL
        omlxASRModelID = try c.decodeIfPresent(String.self, forKey: .omlxASRModelID) ?? ModelCatalog.defaultOMLXASRID
        omlxLLMModelID = try c.decodeIfPresent(String.self, forKey: .omlxLLMModelID) ?? ModelCatalog.defaultOMLXLLMID
        enableStreamingVAD = try c.decodeIfPresent(Bool.self, forKey: .enableStreamingVAD) ?? true
        enableLiveCursorDraft = try c.decodeIfPresent(Bool.self, forKey: .enableLiveCursorDraft) ?? true
        imeExcludedBundleIDs = try c.decodeIfPresent([String].self, forKey: .imeExcludedBundleIDs) ?? []
        enableLLMRewrite = try c.decodeIfPresent(Bool.self, forKey: .enableLLMRewrite) ?? true
        enableSelectionEdit = try c.decodeIfPresent(Bool.self, forKey: .enableSelectionEdit) ?? true
        enableAutoPreload = try c.decodeIfPresent(Bool.self, forKey: .enableAutoPreload) ?? true
        forcedLanguage = try c.decodeIfPresent(String.self, forKey: .forcedLanguage) ?? ""
        customGlobalInstruction = try c.decodeIfPresent(String.self, forKey: .customGlobalInstruction) ?? ""
        selectedMicrophoneUID = try c.decodeIfPresent(String.self, forKey: .selectedMicrophoneUID) ?? ""
        backgroundAudioMode = try c.decodeIfPresent(BackgroundAudioProcessingMode.self, forKey: .backgroundAudioMode) ?? .auto
        enableWhisperMode = try c.decodeIfPresent(Bool.self, forKey: .enableWhisperMode) ?? false
        enableInteractionSounds = try c.decodeIfPresent(Bool.self, forKey: .enableInteractionSounds) ?? true
        showInDock = try c.decodeIfPresent(Bool.self, forKey: .showInDock) ?? false
        appearance = try c.decodeIfPresent(AppAppearance.self, forKey: .appearance) ?? .system
        historyRetention = try c.decodeIfPresent(HistoryRetentionPolicy.self, forKey: .historyRetention) ?? .forever
        incognitoMode = try c.decodeIfPresent(Bool.self, forKey: .incognitoMode) ?? false
        audioArchiveMaxMB = max(50, try c.decodeIfPresent(Int.self, forKey: .audioArchiveMaxMB) ?? 500)
        enableAutoDictionaryLearning = try c.decodeIfPresent(Bool.self, forKey: .enableAutoDictionaryLearning) ?? true
        enablePersonalStyleLearning = try c.decodeIfPresent(Bool.self, forKey: .enablePersonalStyleLearning) ?? true
    }

    static func load() -> AppSettings {
        guard let data = UserDefaults.standard.data(forKey: defaultsKey),
              let decoded = try? JSONDecoder().decode(AppSettings.self, from: data) else {
            return AppSettings()
        }
        return decoded
    }

    func save() {
        if let data = try? JSONEncoder().encode(self) {
            UserDefaults.standard.set(data, forKey: Self.defaultsKey)
        }
    }
}
