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

struct ModelPreset: Identifiable, Hashable, Sendable {
    let id: String
    let displayName: String
    let subtitle: String
    let sizeLabel: String
    let estimatedBytes: Int64
}

enum ModelCatalog {
    static let defaultASRID = "mlx-community/Qwen3-ASR-1.7B-8bit"
    static let defaultLLMID = "mlx-community/Qwen3-8B-4bit"
    static let defaultDraftLLMID = "mlx-community/Qwen3-0.6B-4bit"
    static let defaultVADID = "mlx-community/silero-vad"
    static let defaultOMLXBaseURL = OMLXClient.defaultBaseURL
    static let defaultOMLXASRID = "mlx-community--Qwen3-ASR-1.7B-8bit"
    static let defaultOMLXLLMID = "Qwen3.5-4B-8bit"

    /// Returns a matching same-family lightweight draft model for speculative decoding
    /// when running larger Qwen3 rewrite models (8B+), or nil when unsupported/unnecessary.
    static func draftModelID(for llmModelID: String) -> String? {
        let lower = llmModelID.lowercased()
        // Qwen3.5 uses a different architecture/tokenizer than Qwen3-0.6B.
        guard lower.contains("qwen3-"), !lower.contains("qwen3.5") else {
            return nil
        }
        if lower.contains("8b") || lower.contains("14b") || lower.contains("32b") {
            return defaultDraftLLMID
        }
        return nil
    }

    static var asrPresets: [ModelPreset] {
        [
            ModelPreset(
                id: "mlx-community/Qwen3-ASR-1.7B-8bit",
                displayName: String(localized: "model.qwen3asr17b8", defaultValue: "Qwen3-ASR 1.7B · 8-bit"),
                subtitle: String(localized: "model.qwen3asr17b8.note", defaultValue: "Most accurate, Chinese/English & 22 dialects"),
                sizeLabel: "2.2 GB",
                estimatedBytes: 2_200_000_000
            ),
            ModelPreset(
                id: "mlx-community/Qwen3-ASR-1.7B-4bit",
                displayName: String(localized: "model.qwen3asr17b4", defaultValue: "Qwen3-ASR 1.7B · 4-bit"),
                subtitle: String(localized: "model.qwen3asr17b4.note", defaultValue: "Balanced"),
                sizeLabel: "1.2 GB",
                estimatedBytes: 1_200_000_000
            ),
            ModelPreset(
                id: "mlx-community/Qwen3-ASR-0.6B-8bit",
                displayName: String(localized: "model.qwen3asr06b8", defaultValue: "Qwen3-ASR 0.6B · 8-bit"),
                subtitle: String(localized: "model.qwen3asr06b8.note", defaultValue: "Fastest"),
                sizeLabel: "0.9 GB",
                estimatedBytes: 900_000_000
            ),
            ModelPreset(
                id: "mlx-community/GLM-ASR-Nano-2512-4bit",
                displayName: "GLM-ASR Nano",
                subtitle: String(localized: "model.glmasr.note", defaultValue: "Great for quiet speech, supports Cantonese"),
                sizeLabel: "1.1 GB",
                estimatedBytes: 1_100_000_000
            )
        ]
    }

    static var llmPresets: [ModelPreset] {
        [
            ModelPreset(
                id: "mlx-community/Qwen3-8B-4bit",
                displayName: String(localized: "model.qwen38b4", defaultValue: "Qwen3 8B · 4-bit"),
                subtitle: String(localized: "model.qwen38b4.note", defaultValue: "Recommended"),
                sizeLabel: "4.8 GB",
                estimatedBytes: 4_800_000_000
            ),
            ModelPreset(
                id: "mlx-community/Qwen3-8B-6bit",
                displayName: String(localized: "model.qwen38b6", defaultValue: "Qwen3 8B · 6-bit"),
                subtitle: String(localized: "model.qwen38b6.note", defaultValue: "Highest quality, 48 GB+ RAM recommended"),
                sizeLabel: "6.8 GB",
                estimatedBytes: 6_800_000_000
            ),
            ModelPreset(
                id: "mlx-community/Qwen3-4B-4bit",
                displayName: String(localized: "model.qwen34b4", defaultValue: "Qwen3 4B · 4-bit"),
                subtitle: String(localized: "model.qwen34b4.note", defaultValue: "Lowest latency"),
                sizeLabel: "2.5 GB",
                estimatedBytes: 2_500_000_000
            )
        ]
    }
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
    case voiceProcessing
    case raw

    var id: String { rawValue }

    var displayName: String {
        switch self {
        case .voiceProcessing:
            String(localized: "Echo Cancel & Denoise (Keep Media)")
        case .raw:
            String(localized: "Off (Raw Microphone Audio)")
        }
    }

    var shortDescription: String {
        switch self {
        case .voiceProcessing:
            String(localized: "Uses macOS Voice Processing IO to suppress speaker playback and background noise without pausing music or videos.")
        case .raw:
            String(localized: "Captures unprocessed microphone audio with minimum latency. Best for wired headphones or external audio interfaces.")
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
    var asrModelID: String = ModelCatalog.defaultASRID
    var llmModelID: String = ModelCatalog.defaultLLMID
    var vadModelID: String = ModelCatalog.defaultVADID
    var omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL
    var asrBackend: InferenceBackend = .omlx
    var llmBackend: InferenceBackend = .omlx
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
    var backgroundAudioMode: BackgroundAudioProcessingMode = .raw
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

    var shouldSaveHistory: Bool {
        !incognitoMode && historyRetention != .never
    }

    var effectiveASRModelID: String {
        asrBackend == .omlx ? omlxASRModelID : asrModelID
    }

    var effectiveLLMModelID: String {
        llmBackend == .omlx ? omlxLLMModelID : llmModelID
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
        asrModelID = try c.decodeIfPresent(String.self, forKey: .asrModelID) ?? ModelCatalog.defaultASRID
        llmModelID = try c.decodeIfPresent(String.self, forKey: .llmModelID) ?? ModelCatalog.defaultLLMID
        vadModelID = try c.decodeIfPresent(String.self, forKey: .vadModelID) ?? ModelCatalog.defaultVADID
        let completedOnboarding = try c.decodeIfPresent(Bool.self, forKey: .hasCompletedOnboarding) ?? false
        hasCompletedOnboarding = completedOnboarding
        hideIMENotice = try c.decodeIfPresent(Bool.self, forKey: .hideIMENotice) ?? false
        omlxBaseURL = try c.decodeIfPresent(String.self, forKey: .omlxBaseURL) ?? ModelCatalog.defaultOMLXBaseURL
        let legacyFallbackBackend: InferenceBackend = completedOnboarding ? .localMLX : .omlx
        asrBackend = try c.decodeIfPresent(InferenceBackend.self, forKey: .asrBackend) ?? legacyFallbackBackend
        llmBackend = try c.decodeIfPresent(InferenceBackend.self, forKey: .llmBackend) ?? legacyFallbackBackend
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
        backgroundAudioMode = try c.decodeIfPresent(BackgroundAudioProcessingMode.self, forKey: .backgroundAudioMode) ?? .raw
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
