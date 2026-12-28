import Accelerate
import Foundation
import OSLog

private let omlxLogger = Logger(subsystem: "com.voicemore.app", category: "oMLX")

struct OMLXModelInfo: Identifiable, Hashable, Sendable {
    let id: String
    let modelType: String

    var isVAD: Bool {
        id.lowercased().contains("vad")
    }

    var isASR: Bool {
        guard !isVAD else { return false }
        let type = modelType.lowercased()
        if type == "audio_stt" || type == "stt" || type == "asr" {
            return true
        }
        let lower = id.lowercased()
        return lower.contains("-asr")
            || lower.contains("whisper")
            || lower.contains("parakeet")
            || lower.contains("transcribe")
            || lower.contains("sensevoice")
            || lower.contains("voxtral")
    }

    var isChatLLM: Bool {
        guard !isASR && !isVAD else { return false }
        let excluded: Set<String> = ["decision", "embedding", "rerank", "audio_tts", "audio_stt", "stt", "asr", "tts"]
        return !excluded.contains(modelType.lowercased())
    }
}

enum OMLXError: Error, LocalizedError, Sendable {
    case invalidBaseURL(String)
    case serverUnreachable(String)
    case modelNotFound(modelID: String, baseURL: String)
    case httpError(statusCode: Int, message: String)
    case invalidResponse(String)

    var errorDescription: String? {
        switch self {
        case .invalidBaseURL(let url):
            String(localized: "Invalid oMLX server URL: \(url)")
        case .serverUnreachable(let url):
            String(localized: "Cannot reach local oMLX server at \(url). Make sure oMLX is running.")
        case .modelNotFound(let modelID, let url):
            String(localized: "Model \"\(modelID)\" was not found on oMLX (\(url)).")
        case .httpError(let code, let message):
            String(localized: "oMLX returned HTTP \(code): \(message)")
        case .invalidResponse(let detail):
            String(localized: "Unexpected oMLX response: \(detail)")
        }
    }
}

/// Lightweight local HTTP client for reusing models served by oMLX (OpenAI-compatible `/v1` API).
struct OMLXClient: Sendable {
    static let defaultBaseURL = "http://127.0.0.1:8000"

    /// Shared URLSession reused across AppState, ASR, and LLM engines so keep-alive connections
    /// are pooled and short-lived OMLXClient values never leak URLSession resources.
    private static let sharedSession: URLSession = {
        let config = URLSessionConfiguration.default
        config.timeoutIntervalForRequest = 60
        config.timeoutIntervalForResource = 120
        config.waitsForConnectivity = false
        config.requestCachePolicy = .reloadIgnoringLocalCacheData
        return URLSession(configuration: config)
    }()

    private let session: URLSession

    init(session: URLSession? = nil) {
        self.session = session ?? Self.sharedSession
    }

    /// Normalizes a user-supplied base URL (e.g. `http://127.0.0.1:8000` or `http://127.0.0.1:8000/v1/`)
    /// to its server root without trailing `/v1` or `/`.
    static func normalizedRootURL(_ raw: String) -> URL? {
        var trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        while trimmed.hasSuffix("/") {
            trimmed.removeLast()
        }
        if trimmed.lowercased().hasSuffix("/v1") {
            trimmed.removeLast(3)
            while trimmed.hasSuffix("/") {
                trimmed.removeLast()
            }
        }
        guard let url = URL(string: trimmed),
              let scheme = url.scheme?.lowercased(),
              (scheme == "http" || scheme == "https"),
              let host = url.host, !host.isEmpty else {
            return nil
        }
        return url
    }

    /// Returns true when the URL targets the local machine (`127.0.0.1`, `localhost`, or `::1`).
    static func isLocal(_ raw: String) -> Bool {
        guard let host = normalizedRootURL(raw)?.host?.lowercased() else {
            return true
        }
        return host == "127.0.0.1" || host == "localhost" || host == "::1" || host == "[::1]"
    }

    /// Encodes 16 kHz mono Float32 samples (`[-1, 1]`) as a standard 44-byte RIFF/WAVE Int16 buffer.
    static func encodePCM16WAV(samples: [Float], sampleRate: Int = 16_000) -> Data {
        let numChannels: UInt16 = 1
        let bitsPerSample: UInt16 = 16
        let byteRate = UInt32(sampleRate) * UInt32(numChannels) * UInt32(bitsPerSample / 8)
        let blockAlign = numChannels * (bitsPerSample / 8)
        let dataSize = UInt32(samples.count * 2)
        let chunkSize = 36 + dataSize

        var data = Data(capacity: 44 + Int(dataSize))
        func appendLE<T: FixedWidthInteger>(_ value: T) {
            var le = value.littleEndian
            withUnsafeBytes(of: &le) { data.append(contentsOf: $0) }
        }

        data.append(contentsOf: [0x52, 0x49, 0x46, 0x46]) // "RIFF"
        appendLE(chunkSize)
        data.append(contentsOf: [0x57, 0x41, 0x56, 0x45]) // "WAVE"
        data.append(contentsOf: [0x66, 0x6D, 0x74, 0x20]) // "fmt "
        appendLE(UInt32(16))                              // PCM subchunk size
        appendLE(UInt16(1))                               // AudioFormat = 1 (PCM)
        appendLE(numChannels)
        appendLE(UInt32(sampleRate))
        appendLE(byteRate)
        appendLE(blockAlign)
        appendLE(bitsPerSample)
        data.append(contentsOf: [0x64, 0x61, 0x74, 0x61]) // "data"
        appendLE(dataSize)

        guard !samples.isEmpty else { return data }

        let count = samples.count
        var clamped = [Float](repeating: 0, count: count)
        var low: Float = -1.0
        var high: Float = 1.0
        vDSP_vclip(samples, 1, &low, &high, &clamped, 1, vDSP_Length(count))

        var scale: Float = 32767.0
        var scaled = [Float](repeating: 0, count: count)
        vDSP_vsmul(clamped, 1, &scale, &scaled, 1, vDSP_Length(count))

        var pcm = [Int16](repeating: 0, count: count)
        vDSP_vfixr16(scaled, 1, &pcm, 1, vDSP_Length(count))

        pcm.withUnsafeBytes { rawBuf in
            if let base = rawBuf.baseAddress {
                data.append(base.assumingMemoryBound(to: UInt8.self), count: rawBuf.count)
            }
        }
        return data
    }

    func checkHealth(baseURL: String) async -> Bool {
        guard let root = Self.normalizedRootURL(baseURL) else { return false }
        var req = URLRequest(url: root.appendingPathComponent("health"))
        req.timeoutInterval = 3.0
        do {
            let (_, resp) = try await session.data(for: req)
            return (resp as? HTTPURLResponse)?.statusCode == 200
        } catch {
            return false
        }
    }

    func listModels(baseURL: String) async throws -> [OMLXModelInfo] {
        guard let root = Self.normalizedRootURL(baseURL) else {
            throw OMLXError.invalidBaseURL(baseURL)
        }
        var req = URLRequest(url: root.appendingPathComponent("v1/models"))
        req.timeoutInterval = 5.0
        let data: Data
        let resp: URLResponse
        do {
            (data, resp) = try await session.data(for: req)
        } catch {
            throw OMLXError.serverUnreachable(root.absoluteString)
        }
        guard let http = resp as? HTTPURLResponse else {
            throw OMLXError.invalidResponse("Non-HTTP response")
        }
        guard (200...299).contains(http.statusCode) else {
            throw OMLXError.httpError(statusCode: http.statusCode, message: errorSnippet(from: data))
        }
        let decoded = try JSONDecoder().decode(ModelsResponse.self, from: data)
        return decoded.data.map { OMLXModelInfo(id: $0.id, modelType: $0.modelType ?? "") }
    }

    func verifyModelAvailable(baseURL: String, modelID: String) async throws {
        let models = try await listModels(baseURL: baseURL)
        let trimmed = modelID.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, models.contains(where: { $0.id == trimmed }) else {
            throw OMLXError.modelNotFound(modelID: trimmed, baseURL: baseURL)
        }
    }

    func transcribe(
        samples: [Float],
        baseURL: String,
        modelID: String,
        context: String,
        forcedLanguage: String?
    ) async throws -> (text: String, language: String?, elapsedMs: Int) {
        guard !samples.isEmpty else {
            return ("", nil, 0)
        }
        guard let root = Self.normalizedRootURL(baseURL) else {
            throw OMLXError.invalidBaseURL(baseURL)
        }

        let start = ContinuousClock.now
        let wavData = Self.encodePCM16WAV(samples: samples, sampleRate: 16_000)
        let boundary = "----VoiceMoreOMLX\(UUID().uuidString.replacingOccurrences(of: "-", with: ""))"

        var body = Data(capacity: wavData.count + 1024)
        func appendField(_ name: String, _ value: String) {
            body.append("--\(boundary)\r\n".data(using: .utf8)!)
            body.append("Content-Disposition: form-data; name=\"\(name)\"\r\n\r\n".data(using: .utf8)!)
            body.append("\(value)\r\n".data(using: .utf8)!)
        }

        appendField("model", modelID)
        appendField("response_format", "json")
        appendField("temperature", "0.0")
        let trimmedLang = forcedLanguage?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        if !trimmedLang.isEmpty {
            appendField("language", trimmedLang)
        }
        let trimmedCtx = context.trimmingCharacters(in: .whitespacesAndNewlines)
        if !trimmedCtx.isEmpty {
            appendField("prompt", trimmedCtx)
        }

        body.append("--\(boundary)\r\n".data(using: .utf8)!)
        body.append("Content-Disposition: form-data; name=\"file\"; filename=\"audio.wav\"\r\n".data(using: .utf8)!)
        body.append("Content-Type: audio/wav\r\n\r\n".data(using: .utf8)!)
        body.append(wavData)
        body.append("\r\n--\(boundary)--\r\n".data(using: .utf8)!)

        var req = URLRequest(url: root.appendingPathComponent("v1/audio/transcriptions"))
        req.httpMethod = "POST"
        req.setValue("multipart/form-data; boundary=\(boundary)", forHTTPHeaderField: "Content-Type")
        req.httpBody = body
        req.timeoutInterval = 60

        let data: Data
        let resp: URLResponse
        do {
            (data, resp) = try await session.data(for: req)
        } catch let err as CancellationError {
            throw err
        } catch let err as URLError where err.code == .cancelled {
            throw CancellationError()
        } catch {
            throw OMLXError.serverUnreachable(root.absoluteString)
        }

        guard let http = resp as? HTTPURLResponse else {
            throw OMLXError.invalidResponse("Non-HTTP response")
        }
        guard (200...299).contains(http.statusCode) else {
            throw OMLXError.httpError(statusCode: http.statusCode, message: errorSnippet(from: data))
        }

        let decoded = try JSONDecoder().decode(TranscriptionResponse.self, from: data)
        let text = decoded.text.trimmingCharacters(in: .whitespacesAndNewlines)
        let ms = elapsedMs(since: start)
        return (text, decoded.language, ms)
    }

    func rewrite(
        prompts: RewritePrompts,
        baseURL: String,
        modelID: String,
        maxTokens: Int
    ) async throws -> LLMResult {
        guard let root = Self.normalizedRootURL(baseURL) else {
            throw OMLXError.invalidBaseURL(baseURL)
        }

        let start = ContinuousClock.now
        let payload: [String: Any] = [
            "model": modelID,
            "messages": [
                ["role": "system", "content": prompts.system],
                ["role": "user", "content": prompts.user]
            ],
            "temperature": 0.0,
            "max_tokens": maxTokens,
            "chat_template_kwargs": ["enable_thinking": false]
        ]

        var req = URLRequest(url: root.appendingPathComponent("v1/chat/completions"))
        req.httpMethod = "POST"
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.httpBody = try JSONSerialization.data(withJSONObject: payload)
        req.timeoutInterval = 60

        let data: Data
        let resp: URLResponse
        do {
            (data, resp) = try await session.data(for: req)
        } catch let err as CancellationError {
            throw err
        } catch let err as URLError where err.code == .cancelled {
            throw CancellationError()
        } catch {
            throw OMLXError.serverUnreachable(root.absoluteString)
        }

        guard let http = resp as? HTTPURLResponse else {
            throw OMLXError.invalidResponse("Non-HTTP response")
        }
        guard (200...299).contains(http.statusCode) else {
            throw OMLXError.httpError(statusCode: http.statusCode, message: errorSnippet(from: data))
        }

        let decoded = try JSONDecoder().decode(ChatCompletionResponse.self, from: data)
        guard let firstChoice = decoded.choices.first,
              let content = firstChoice.message.content else {
            throw OMLXError.invalidResponse("Empty choices in chat completion")
        }
        let wasTruncated = (firstChoice.finishReason == "length")
        let cleaned = PromptBuilder.sanitizeModelOutput(content)
        let ms = elapsedMs(since: start)

        let totalPrompt = decoded.usage?.promptTokens ?? 0
        let cachedTokens = decoded.usage?.promptTokensDetails?.cachedTokens ?? 0
        let uncachedPrompt = max(0, totalPrompt - cachedTokens)
        let genTokens = decoded.usage?.completionTokens ?? 0

        if wasTruncated {
            omlxLogger.warning(
                "oMLX rewrite truncated at max_tokens=\(maxTokens) [\(modelID, privacy: .public)]: gen=\(genTokens) tok"
            )
        } else {
            omlxLogger.notice(
                "oMLX rewrite [\(modelID, privacy: .public)]: total=\(ms)ms prompt=\(totalPrompt) (cached=\(cachedTokens)/\(totalPrompt)) gen=\(genTokens) tok"
            )
        }

        return LLMResult(
            text: cleaned,
            elapsedMs: ms,
            promptTokens: uncachedPrompt,
            cachedPromptTokens: cachedTokens,
            generationTokens: genTokens,
            promptMs: 0,
            generateMs: ms,
            wasTruncated: wasTruncated
        )
    }

    func warmUpPrefix(systemPrompt: String, baseURL: String, modelID: String) async {
        do {
            // Probe once: if SSD/paged cache already holds the shared system_prefix_end snapshot,
            // cachedPromptTokens > 0 and we skip the second probe with zero redundant work.
            let first = try await rewrite(
                prompts: RewritePrompts(
                    system: systemPrompt,
                    user: "<raw_transcript>\n测试\n</raw_transcript>"
                ),
                baseURL: baseURL,
                modelID: modelID,
                maxTokens: 1
            )
            // oMLX creates a shared system_prefix_end tail snapshot for hybrid GDN models only
            // on the second observation of a system prompt with a distinct user suffix.
            if first.cachedPromptTokens == 0 && !Task.isCancelled {
                _ = try await rewrite(
                    prompts: RewritePrompts(
                        system: systemPrompt,
                        user: "<raw_transcript>\n你好\n</raw_transcript>"
                    ),
                    baseURL: baseURL,
                    modelID: modelID,
                    maxTokens: 1
                )
            }
            omlxLogger.notice("Warmed up oMLX LLM prefix cache for \(modelID, privacy: .public) (firstCached=\(first.cachedPromptTokens))")
        } catch {
            omlxLogger.notice("oMLX LLM prefix warmup skipped: \(error.localizedDescription, privacy: .public)")
        }
    }

    func warmUpASR(baseURL: String, modelID: String) async {
        // 0.35s quiet pulse ensures oMLX has loaded the STT engine & compiled Metal kernels.
        let silent = Array(repeating: Float(0), count: 5_600)
        do {
            _ = try await transcribe(
                samples: silent,
                baseURL: baseURL,
                modelID: modelID,
                context: "",
                forcedLanguage: nil
            )
            omlxLogger.notice("Warmed up oMLX ASR model \(modelID, privacy: .public)")
        } catch {
            omlxLogger.notice("oMLX ASR warmup skipped: \(error.localizedDescription, privacy: .public)")
        }
    }

    private func elapsedMs(since start: ContinuousClock.Instant) -> Int {
        let duration = start.duration(to: .now)
        let ms = Int(duration.components.seconds * 1000)
            + Int(duration.components.attoseconds / 1_000_000_000_000_000)
        return max(ms, 0)
    }

    private func errorSnippet(from data: Data) -> String {
        let raw = String(data: data, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return raw.isEmpty ? "Unknown error" : String(raw.prefix(200))
    }

    private struct ModelsResponse: Decodable {
        struct Entry: Decodable {
            let id: String
            let modelType: String?
            enum CodingKeys: String, CodingKey {
                case id
                case modelType = "model_type"
            }
        }
        let data: [Entry]
    }

    private struct TranscriptionResponse: Decodable {
        let text: String
        let language: String?
    }

    private struct ChatCompletionResponse: Decodable {
        struct Choice: Decodable {
            struct Message: Decodable {
                let content: String?
            }
            let message: Message
            let finishReason: String?

            enum CodingKeys: String, CodingKey {
                case message
                case finishReason = "finish_reason"
            }
        }
        struct Usage: Decodable {
            struct PromptDetails: Decodable {
                let cachedTokens: Int?
                enum CodingKeys: String, CodingKey {
                    case cachedTokens = "cached_tokens"
                }
            }
            let promptTokens: Int?
            let completionTokens: Int?
            let promptTokensDetails: PromptDetails?
            enum CodingKeys: String, CodingKey {
                case promptTokens = "prompt_tokens"
                case completionTokens = "completion_tokens"
                case promptTokensDetails = "prompt_tokens_details"
            }
        }
        let choices: [Choice]
        let usage: Usage?
    }
}
