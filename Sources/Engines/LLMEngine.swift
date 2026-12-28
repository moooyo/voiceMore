import Foundation
import OSLog

private let llmLogger = Logger(subsystem: "com.voicemore.app", category: "LLM")

struct LLMResult: Sendable {
    let text: String
    let elapsedMs: Int
    let promptTokens: Int
    let cachedPromptTokens: Int
    let generationTokens: Int
    let promptMs: Int
    let generateMs: Int
    let wasTruncated: Bool

    init(
        text: String,
        elapsedMs: Int,
        promptTokens: Int = 0,
        cachedPromptTokens: Int = 0,
        generationTokens: Int = 0,
        promptMs: Int = 0,
        generateMs: Int = 0,
        wasTruncated: Bool = false
    ) {
        self.text = text
        self.elapsedMs = elapsedMs
        self.promptTokens = promptTokens
        self.cachedPromptTokens = cachedPromptTokens
        self.generationTokens = generationTokens
        self.promptMs = promptMs
        self.generateMs = generateMs
        self.wasTruncated = wasTruncated
    }
}

actor LocalLLMEngine {
    private let omlxClient = OMLXClient()
    private var loadedOMLXBaseURL: String?
    private var loadedID: String?

    var currentModelID: String? { loadedID }
    var isLoaded: Bool { loadedID != nil }

    func load(
        modelID: String,
        omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL
    ) async throws {
        let normalizedURL = omlxBaseURL.trimmingCharacters(in: .whitespacesAndNewlines)
        if loadedID == modelID, loadedOMLXBaseURL == normalizedURL {
            return
        }
        unload()
        try await omlxClient.verifyModelAvailable(baseURL: normalizedURL, modelID: modelID)
        loadedOMLXBaseURL = normalizedURL
        loadedID = modelID
        llmLogger.notice("Connected to oMLX LLM model: \(modelID, privacy: .public) at \(normalizedURL, privacy: .public)")
    }

    func unload() {
        loadedID = nil
        loadedOMLXBaseURL = nil
    }

    func warmUpPrefix(
        systemPrompt: String,
        modelID: String,
        omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL
    ) async {
        await omlxClient.warmUpPrefix(systemPrompt: systemPrompt, baseURL: omlxBaseURL, modelID: modelID)
    }

    func rewrite(
        prompts: RewritePrompts,
        modelID: String,
        omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL,
        maxTokens: Int? = nil
    ) async throws -> LLMResult {
        let tokenBudget = maxTokens ?? Self.recommendedMaxTokens(forUserPrompt: prompts.user)
        let normalizedURL = omlxBaseURL.trimmingCharacters(in: .whitespacesAndNewlines)
        if loadedID != modelID || loadedOMLXBaseURL != normalizedURL {
            loadedOMLXBaseURL = normalizedURL
            loadedID = modelID
        }
        return try await omlxClient.rewrite(
            prompts: prompts,
            baseURL: normalizedURL,
            modelID: modelID,
            maxTokens: tokenBudget
        )
    }

    static func recommendedMaxTokens(forUserPrompt userPrompt: String) -> Int {
        // Measure only the payload after any leading <context>...</context> block so short
        // dictations keep tight generation budgets while long texts scale smoothly to 4096 tokens.
        let payload: Substring
        if let closeContext = userPrompt.range(of: "</context>") {
            payload = userPrompt[closeContext.upperBound...]
        } else {
            payload = userPrompt[...]
        }

        if payload.contains("<selected_text>") || payload.contains("<original_selected_text>") {
            return max(1024, min(4096, payload.count * 2 + 256))
        }
        let contentChars = max(payload.count - 36, 16)
        return max(128, min(4096, contentChars * 3 + 128))
    }
}
