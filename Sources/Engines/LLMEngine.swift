import Foundation
import HuggingFace
import MLX
import MLXLLM
import MLXLMCommon
import OSLog
import Tokenizers

private let llmLogger = Logger(subsystem: "com.voicemore.app", category: "LLM")

struct LLMResult: Sendable {
    let text: String
    let elapsedMs: Int
    let promptTokens: Int
    let cachedPromptTokens: Int
    let generationTokens: Int
    let promptMs: Int
    let generateMs: Int

    init(
        text: String,
        elapsedMs: Int,
        promptTokens: Int = 0,
        cachedPromptTokens: Int = 0,
        generationTokens: Int = 0,
        promptMs: Int = 0,
        generateMs: Int = 0
    ) {
        self.text = text
        self.elapsedMs = elapsedMs
        self.promptTokens = promptTokens
        self.cachedPromptTokens = cachedPromptTokens
        self.generationTokens = generationTokens
        self.promptMs = promptMs
        self.generateMs = generateMs
    }
}

private enum HubBridgeError: Error, LocalizedError {
    case invalidRepositoryID(String)

    var errorDescription: String? {
        switch self {
        case .invalidRepositoryID(let id): String(localized: "Invalid Hugging Face repository ID: \(id)")
        }
    }
}

private struct HuggingFaceDownloader: MLXLMCommon.Downloader {
    private let client: HuggingFace.HubClient

    init(client: HuggingFace.HubClient = .default) {
        self.client = client
    }

    func download(
        id: String,
        revision: String?,
        matching patterns: [String],
        useLatest: Bool,
        progressHandler: @Sendable @escaping (Progress) -> Void
    ) async throws -> URL {
        guard let repoID = HuggingFace.Repo.ID(rawValue: id) else {
            throw HubBridgeError.invalidRepositoryID(id)
        }
        return try await client.downloadSnapshot(
            of: repoID,
            revision: revision ?? "main",
            matching: patterns,
            progressHandler: { @MainActor progress in
                progressHandler(progress)
            }
        )
    }
}

private struct TokenizerBridge: MLXLMCommon.Tokenizer {
    private let upstream: any Tokenizers.Tokenizer

    init(_ upstream: any Tokenizers.Tokenizer) {
        self.upstream = upstream
    }

    func encode(text: String, addSpecialTokens: Bool) -> [Int] {
        upstream.encode(text: text, addSpecialTokens: addSpecialTokens)
    }

    func decode(tokenIds: [Int], skipSpecialTokens: Bool) -> String {
        upstream.decode(tokens: tokenIds, skipSpecialTokens: skipSpecialTokens)
    }

    func convertTokenToId(_ token: String) -> Int? {
        upstream.convertTokenToId(token)
    }

    func convertIdToToken(_ id: Int) -> String? {
        upstream.convertIdToToken(id)
    }

    var bosToken: String? { upstream.bosToken }
    var eosToken: String? { upstream.eosToken }
    var unknownToken: String? { upstream.unknownToken }

    func applyChatTemplate(
        messages: [[String: any Sendable]],
        tools: [[String: any Sendable]]?,
        additionalContext: [String: any Sendable]?
    ) throws -> [Int] {
        do {
            return try upstream.applyChatTemplate(
                messages: messages,
                tools: tools,
                additionalContext: additionalContext
            )
        } catch Tokenizers.TokenizerError.missingChatTemplate {
            throw MLXLMCommon.TokenizerError.missingChatTemplate
        }
    }
}

private struct TransformersTokenizerLoader: MLXLMCommon.TokenizerLoader {
    func load(from directory: URL) async throws -> any MLXLMCommon.Tokenizer {
        let upstream = try await Tokenizers.AutoTokenizer.from(modelFolder: directory)
        return TokenizerBridge(upstream)
    }
}

actor LocalLLMEngine {
    private var loadedID: String?
    private var container: ModelContainer?
    private var cachedSession: ChatSession?
    private let downloader = HuggingFaceDownloader()
    private let tokenizerLoader = TransformersTokenizerLoader()

    var currentModelID: String? { loadedID }
    var isLoaded: Bool { container != nil }

    func load(
        modelID: String,
        onProgress: (@Sendable (Double) -> Void)? = nil
    ) async throws {
        if loadedID == modelID, container != nil {
            return
        }

        unload()

        let config = LLMModelFactory.shared.configuration(id: modelID)
        let loaded = try await LLMModelFactory.shared.loadContainer(
            from: downloader,
            using: tokenizerLoader,
            configuration: config,
            progress: .download { progress in
                onProgress?(progress.fractionCompleted)
            }
        )

        self.container = loaded
        self.loadedID = modelID
    }

    func unload() {
        cachedSession = nil
        container = nil
        loadedID = nil
        MLX.Memory.clearCache()
    }

    /// Pre-compiles Metal kernels and populates the system-prompt KV-cache prefix so the
    /// user's very first dictation skips cold-start prefill overhead.
    func warmUpPrefix(systemPrompt: String, modelID: String) async {
        guard loadedID == modelID, let container else { return }
        let genParams = GenerateParameters(maxTokens: 1, temperature: 0.0)
        let session = ChatSession(
            container,
            instructions: systemPrompt,
            generateParameters: genParams,
            additionalContext: ["enable_thinking": false]
        )
        do {
            for try await _ in session.streamDetails(to: "<raw_transcript>\n测试\n</raw_transcript>") {}
            cachedSession = session
            llmLogger.notice("Warmed up LLM Metal kernels and system-prompt KV prefix cache")
        } catch {
            llmLogger.notice("LLM prefix warmup skipped: \(error.localizedDescription, privacy: .public)")
        }
    }

    func rewrite(
        prompts: RewritePrompts,
        modelID: String,
        maxTokens: Int? = nil,
        onProgress: (@Sendable (Double) -> Void)? = nil
    ) async throws -> LLMResult {
        try await load(modelID: modelID, onProgress: onProgress)
        guard let container else {
            return LLMResult(text: "", elapsedMs: 0)
        }

        let start = ContinuousClock.now
        let tokenBudget = maxTokens ?? Self.recommendedMaxTokens(forUserPrompt: prompts.user)
        let genParams = GenerateParameters(
            maxTokens: tokenBudget,
            temperature: 0.0
        )

        // Reuse the shared system-prompt KV-cache prefix across dictations via ChatSession.fork(history: []).
        // Even when switching apps or window titles, MLX retains the matching token prefix (core rules +
        // personal dictionary + global preferences) and only prefills the short uncached suffix.
        let session: ChatSession
        if let existing = cachedSession {
            session = await existing.fork(history: [])
            session.instructions = prompts.system
            session.generateParameters = genParams
            session.additionalContext = ["enable_thinking": false]
        } else {
            session = ChatSession(
                container,
                instructions: prompts.system,
                generateParameters: genParams,
                additionalContext: ["enable_thinking": false]
            )
        }

        var rawOutput = ""
        var completionInfo: GenerateCompletionInfo?
        for try await item in session.streamDetails(to: prompts.user) {
            if let chunk = item.chunk {
                rawOutput += chunk
            }
            if let info = item.info {
                completionInfo = info
            }
        }
        cachedSession = session

        let cleaned = PromptBuilder.sanitizeModelOutput(rawOutput)

        let duration = start.duration(to: .now)
        let ms = Int(duration.components.seconds * 1000) + Int(duration.components.attoseconds / 1_000_000_000_000_000)

        let promptTokens = completionInfo?.promptTokenCount ?? 0
        let cachedTokens = completionInfo?.cachedPromptTokenCount ?? 0
        let genTokens = completionInfo?.generationTokenCount ?? 0
        let promptMs = Int(((completionInfo?.promptTime ?? 0) * 1000).rounded())
        let generateMs = Int(((completionInfo?.generateTime ?? 0) * 1000).rounded())
        let totalPromptTokens = promptTokens + cachedTokens

        llmLogger.notice(
            "LLM rewrite: total=\(ms)ms prefill=\(promptMs)ms (cached=\(cachedTokens)/\(totalPromptTokens)) gen=\(generateMs)ms (\(genTokens) tok)"
        )

        return LLMResult(
            text: cleaned,
            elapsedMs: max(ms, 0),
            promptTokens: promptTokens,
            cachedPromptTokens: cachedTokens,
            generationTokens: genTokens,
            promptMs: promptMs,
            generateMs: generateMs
        )
    }

    private static func recommendedMaxTokens(forUserPrompt userPrompt: String) -> Int {
        // Keep generous room for translation/selection-edit while tightly capping short dictation cleanup.
        if userPrompt.contains("<selected_text>") || userPrompt.contains("<original_selected_text>") {
            return 1024
        }
        let contentChars = max(userPrompt.count - 36, 16)
        return max(96, min(1024, contentChars * 3 + 64))
    }
}
