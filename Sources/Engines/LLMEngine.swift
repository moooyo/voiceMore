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
    let proposedDraftTokens: Int
    let acceptedDraftTokens: Int

    init(
        text: String,
        elapsedMs: Int,
        promptTokens: Int = 0,
        cachedPromptTokens: Int = 0,
        generationTokens: Int = 0,
        promptMs: Int = 0,
        generateMs: Int = 0,
        proposedDraftTokens: Int = 0,
        acceptedDraftTokens: Int = 0
    ) {
        self.text = text
        self.elapsedMs = elapsedMs
        self.promptTokens = promptTokens
        self.cachedPromptTokens = cachedPromptTokens
        self.generationTokens = generationTokens
        self.promptMs = promptMs
        self.generateMs = generateMs
        self.proposedDraftTokens = proposedDraftTokens
        self.acceptedDraftTokens = acceptedDraftTokens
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
    private static let minSpeculativeMemoryBytes: UInt64 = 16 * 1024 * 1024 * 1024
    private static let defaultSpeculativeDraftTokens = 5

    private let omlxClient = OMLXClient()
    private var loadedBackend: InferenceBackend?
    private var loadedOMLXBaseURL: String?
    private var loadedID: String?
    private var container: ModelContainer?
    private var loadedDraftID: String?
    private var draftContainer: ModelContainer?
    private var speculativeConfig: SpeculativeDecodingConfig?
    private var cachedSession: ChatSession?
    private let downloader = HuggingFaceDownloader()
    private let tokenizerLoader = TransformersTokenizerLoader()

    var currentModelID: String? { loadedID }
    var currentDraftModelID: String? { loadedDraftID }
    var isLoaded: Bool {
        switch loadedBackend {
        case .localMLX: container != nil
        case .omlx: loadedID != nil
        case nil: false
        }
    }

    func load(
        modelID: String,
        backend: InferenceBackend = .localMLX,
        omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL,
        onProgress: (@Sendable (Double) -> Void)? = nil
    ) async throws {
        switch backend {
        case .omlx:
            let normalizedURL = omlxBaseURL.trimmingCharacters(in: .whitespacesAndNewlines)
            if loadedBackend == .omlx, loadedID == modelID, loadedOMLXBaseURL == normalizedURL {
                onProgress?(1.0)
                return
            }
            unload()
            try await omlxClient.verifyModelAvailable(baseURL: normalizedURL, modelID: modelID)
            loadedBackend = .omlx
            loadedOMLXBaseURL = normalizedURL
            loadedID = modelID
            onProgress?(1.0)
            llmLogger.notice("Connected to oMLX LLM model: \(modelID, privacy: .public) at \(normalizedURL, privacy: .public)")

        case .localMLX:
            if loadedBackend == .localMLX, loadedID == modelID, container != nil {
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
            self.loadedBackend = .localMLX
            self.loadedID = modelID

            // Best-effort load of same-family lightweight draft model for lossless speculative decoding.
            if let draftID = ModelCatalog.draftModelID(for: modelID),
               ProcessInfo.processInfo.physicalMemory >= Self.minSpeculativeMemoryBytes {
                do {
                    let draftModelConfig = LLMModelFactory.shared.configuration(id: draftID)
                    let loadedDraft = try await LLMModelFactory.shared.loadContainer(
                        from: downloader,
                        using: tokenizerLoader,
                        configuration: draftModelConfig
                    )
                    self.draftContainer = loadedDraft
                    self.loadedDraftID = draftID
                    self.speculativeConfig = SpeculativeDecodingConfig(
                        draftModel: loadedDraft,
                        numDraftTokens: Self.defaultSpeculativeDraftTokens,
                        memoryPolicy: .recommendedWorkingSet
                    )
                    llmLogger.notice("Loaded speculative draft model: \(draftID, privacy: .public)")
                } catch {
                    self.draftContainer = nil
                    self.loadedDraftID = nil
                    self.speculativeConfig = nil
                    llmLogger.notice("Speculative draft model unavailable (\(draftID, privacy: .public)); using standard decoding: \(error.localizedDescription, privacy: .public)")
                }
            }
        }
    }

    /// Downloads an LLM model snapshot into the local Hugging Face cache without loading it into memory.
    @discardableResult
    static func downloadModelSnapshot(
        modelID: String,
        onProgress: (@Sendable (Double) -> Void)? = nil
    ) async throws -> URL {
        guard let repoID = HuggingFace.Repo.ID(rawValue: modelID) else {
            throw HubBridgeError.invalidRepositoryID(modelID)
        }
        return try await HuggingFace.HubClient.default.downloadSnapshot(
            of: repoID,
            revision: "main",
            matching: ["*.safetensors", "*.json", "tokenizer*", "*.model", "*.txt"],
            progressHandler: { @MainActor progress in
                onProgress?(progress.fractionCompleted)
            }
        )
    }

    func unload() {
        cachedSession = nil
        speculativeConfig = nil
        draftContainer = nil
        loadedDraftID = nil
        container = nil
        loadedID = nil
        loadedBackend = nil
        loadedOMLXBaseURL = nil
        MLX.Memory.clearCache()
    }

    /// Pre-compiles Metal kernels and populates the system-prompt KV-cache prefix (for both main
    /// and draft models when speculative decoding is active) so the very first dictation is warm.
    func warmUpPrefix(
        systemPrompt: String,
        modelID: String,
        backend: InferenceBackend = .localMLX,
        omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL
    ) async {
        if backend == .omlx {
            await omlxClient.warmUpPrefix(systemPrompt: systemPrompt, baseURL: omlxBaseURL, modelID: modelID)
            return
        }
        guard loadedID == modelID, let container else { return }
        let genParams = GenerateParameters(maxTokens: 1, temperature: 0.0)
        let session = ChatSession(
            container,
            instructions: systemPrompt,
            speculativeDecoding: speculativeConfig,
            generateParameters: genParams,
            additionalContext: ["enable_thinking": false]
        )
        do {
            for try await _ in session.streamDetails(to: "<raw_transcript>\n测试\n</raw_transcript>") {}
            cachedSession = session
            llmLogger.notice("Warmed up LLM Metal kernels and system-prompt KV prefix cache (speculative=\(self.speculativeConfig != nil))")
        } catch {
            llmLogger.notice("LLM prefix warmup skipped: \(error.localizedDescription, privacy: .public)")
        }
    }

    func rewrite(
        prompts: RewritePrompts,
        modelID: String,
        backend: InferenceBackend = .localMLX,
        omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL,
        maxTokens: Int? = nil,
        onProgress: (@Sendable (Double) -> Void)? = nil
    ) async throws -> LLMResult {
        let tokenBudget = maxTokens ?? Self.recommendedMaxTokens(forUserPrompt: prompts.user)

        if backend == .omlx {
            let normalizedURL = omlxBaseURL.trimmingCharacters(in: .whitespacesAndNewlines)
            if loadedBackend != .omlx || loadedID != modelID || loadedOMLXBaseURL != normalizedURL {
                unload()
                loadedBackend = .omlx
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

        try await load(modelID: modelID, backend: .localMLX, onProgress: onProgress)
        guard let container else {
            return LLMResult(text: "", elapsedMs: 0)
        }

        let start = ContinuousClock.now
        let genParams = GenerateParameters(
            maxTokens: tokenBudget,
            temperature: 0.0
        )

        // Reuse the shared system-prompt KV-cache prefix (and draft KV-cache when speculating)
        // across dictations via ChatSession.fork(history: []).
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
                speculativeDecoding: speculativeConfig,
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
        let telemetry = completionInfo?.speculativeDecodingTelemetry
        let proposedDraft = telemetry?.draftTokenCount ?? completionInfo?.proposedDraftTokens ?? 0
        let acceptedDraft = telemetry?.acceptedDraftTokenCount ?? completionInfo?.acceptedDraftTokens ?? 0
        let totalPromptTokens = promptTokens + cachedTokens

        llmLogger.notice(
            "LLM rewrite: total=\(ms)ms prefill=\(promptMs)ms (cached=\(cachedTokens)/\(totalPromptTokens)) gen=\(generateMs)ms (\(genTokens) tok, spec=\(acceptedDraft)/\(proposedDraft))"
        )

        return LLMResult(
            text: cleaned,
            elapsedMs: max(ms, 0),
            promptTokens: promptTokens,
            cachedPromptTokens: cachedTokens,
            generationTokens: genTokens,
            promptMs: promptMs,
            generateMs: generateMs,
            proposedDraftTokens: proposedDraft,
            acceptedDraftTokens: acceptedDraft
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
