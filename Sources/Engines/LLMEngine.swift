import Foundation
import HuggingFace
import MLX
import MLXLLM
import MLXLMCommon
import Tokenizers

struct LLMResult: Sendable {
    let text: String
    let elapsedMs: Int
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
        container = nil
        loadedID = nil
        MLX.Memory.clearCache()
    }

    func rewrite(
        prompts: RewritePrompts,
        modelID: String,
        onProgress: (@Sendable (Double) -> Void)? = nil
    ) async throws -> LLMResult {
        try await load(modelID: modelID, onProgress: onProgress)
        guard let container else {
            return LLMResult(text: "", elapsedMs: 0)
        }

        let start = ContinuousClock.now

        let genParams = GenerateParameters(
            maxTokens: 1024,
            temperature: 0.2,
            topP: 0.9
        )

        let session = ChatSession(
            container,
            instructions: prompts.system,
            generateParameters: genParams,
            additionalContext: ["enable_thinking": false]
        )

        let rawOutput = try await session.respond(to: prompts.user)
        let cleaned = PromptBuilder.sanitizeModelOutput(rawOutput)

        let duration = start.duration(to: .now)
        let ms = Int(duration.components.seconds * 1000) + Int(duration.components.attoseconds / 1_000_000_000_000_000)

        return LLMResult(text: cleaned, elapsedMs: max(ms, 0))
    }
}
