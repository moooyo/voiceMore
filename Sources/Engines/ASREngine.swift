import Foundation
import HuggingFace
import MLX
import MLXAudioCore
import MLXAudioSTT
import MLXAudioVAD
import os

struct ASRResult: Sendable {
    let text: String
    let language: String?
    let elapsedMs: Int
    let tailElapsedMs: Int
    let segmentCount: Int
    let speechDurationSeconds: Double

    init(
        text: String,
        language: String?,
        elapsedMs: Int,
        tailElapsedMs: Int? = nil,
        segmentCount: Int = 1,
        speechDurationSeconds: Double = 0
    ) {
        self.text = text
        self.language = language
        self.elapsedMs = elapsedMs
        self.tailElapsedMs = tailElapsedMs ?? elapsedMs
        self.segmentCount = segmentCount
        self.speechDurationSeconds = speechDurationSeconds
    }
}

struct StreamingProgressUpdate: Sendable {
    let completedSegmentCount: Int
    let fullLiveTranscript: String
    let latestTranscript: String
    let isSpeechActive: Bool
    let transcriptChanged: Bool
    let didCommitSegment: Bool
}

/// Owns both SileroVAD and the local MLX ASR model on a single actor so all MLX Metal operations serialize safely.
actor LocalASREngine {
    private enum LoadedModel {
        case qwen3(Qwen3ASRModel)
        case glm(GLMASRModel)
    }

    private struct StreamingSession {
        let id: UUID
        let modelID: String
        let backend: InferenceBackend
        let omlxBaseURL: String
        let baseContext: String
        let forcedLanguage: String?
        let enableInterimASR: Bool
        var vadState: SileroVADStreamingState
        var chunker: StreamingVADChunker
        var pendingSamples: [Float] = []
        var completedTexts: [String] = []
        var rawInterimText: String = ""
        var displayInterimText: String = ""
        var lastInterimSampleCount: Int = 0
        var lastInterimSpeechFrames: Int = 0
        var lastInterimTrailingSilenceFrames: Int = 0
        var lastEmittedFullTranscript: String = ""
        var detectedLanguage: String?
        var totalAsrMs: Int = 0
        var totalSpeechSamples: Int = 0
    }

    private static let interimFirstPassSamples = 4_800     // ~0.30 s total (incl. pre-roll) before first live draft output
    private static let interimFastNewSamples = 4_800       // ~0.30 s refresh cadence for short live utterances (<4 s)
    private static let interimMediumNewSamples = 6_400     // ~0.40 s refresh cadence for medium utterances (4-8 s)
    private static let interimLongNewSamples = 8_000       // ~0.50 s refresh cadence for long uninterrupted monologues (>8 s)
    private static let finalTailSilencePadSamples = 2_400  // ~0.15 s trailing silence cushion for clean fast-speech endings
    static let tailReuseMinTrailingSilenceFrames = 5       // >= 160 ms VAD-confirmed trailing silence at release
    static let tailReuseMinInterimSilenceFrames = 3        // >= 96 ms trailing silence already seen by last interim pass

    private nonisolated let releasePending = OSAllocatedUnfairLock(initialState: false)
    private nonisolated let activeRemoteInterimTask = OSAllocatedUnfairLock<Task<(text: String, language: String?, elapsedMs: Int, wasCancelled: Bool), Never>?>(initialState: nil)
    private let omlxClient = OMLXClient()
    private var loadedBackend: InferenceBackend?
    private var loadedOMLXBaseURL: String?
    private var loadedID: String?
    private var model: LoadedModel?

    private var loadedVADID: String?
    private var vadModel: SileroVAD?

    private var session: StreamingSession?

    var currentModelID: String? { loadedID }
    var isLoaded: Bool {
        switch loadedBackend {
        case .localMLX: model != nil
        case .omlx: loadedID != nil
        case nil: false
        }
    }
    var isVADLoaded: Bool { vadModel != nil }

    func load(
        modelID: String,
        backend: InferenceBackend = .localMLX,
        omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL,
        warmUpRemote: Bool = false,
        onProgress: (@Sendable (Double) -> Void)? = nil
    ) async throws {
        switch backend {
        case .omlx:
            let normalizedURL = omlxBaseURL.trimmingCharacters(in: .whitespacesAndNewlines)
            if loadedBackend == .omlx, loadedID == modelID, loadedOMLXBaseURL == normalizedURL {
                onProgress?(1.0)
                return
            }
            if model != nil {
                model = nil
                MLX.Memory.clearCache()
            }
            try await omlxClient.verifyModelAvailable(baseURL: normalizedURL, modelID: modelID)
            if warmUpRemote {
                await omlxClient.warmUpASR(baseURL: normalizedURL, modelID: modelID)
            }
            loadedBackend = .omlx
            loadedOMLXBaseURL = normalizedURL
            loadedID = modelID
            onProgress?(1.0)

        case .localMLX:
            if loadedBackend == .localMLX, loadedID == modelID, model != nil {
                onProgress?(1.0)
                return
            }
            model = nil
            loadedID = nil
            loadedBackend = nil
            loadedOMLXBaseURL = nil
            MLX.Memory.clearCache()

            let modelDir = try await Self.downloadModelSnapshot(modelID: modelID, onProgress: onProgress)
            if modelID.lowercased().contains("glm-asr") {
                let loaded = try await GLMASRModel.fromModelDirectory(modelDir)
                self.model = .glm(loaded)
            } else {
                let loaded = try await Qwen3ASRModel.fromModelDirectory(modelDir)
                self.model = .qwen3(loaded)
            }
            self.loadedBackend = .localMLX
            self.loadedID = modelID
            onProgress?(1.0)
        }
    }

    /// Downloads an ASR model snapshot into the Hugging Face / mlx-audio cache without loading it into memory.
    @discardableResult
    static func downloadModelSnapshot(
        modelID: String,
        onProgress: (@Sendable (Double) -> Void)? = nil
    ) async throws -> URL {
        guard let repoID = HuggingFace.Repo.ID(rawValue: modelID) else {
            throw NSError(
                domain: "LocalASREngine",
                code: 1,
                userInfo: [NSLocalizedDescriptionKey: "Invalid repository ID: \(modelID)"]
            )
        }
        let hfToken: String? = ProcessInfo.processInfo.environment["HF_TOKEN"]
            ?? Bundle.main.object(forInfoDictionaryKey: "HF_TOKEN") as? String
        let client: HuggingFace.HubClient
        if let hfToken, !hfToken.isEmpty {
            client = HuggingFace.HubClient(host: HuggingFace.HubClient.defaultHost, bearerToken: hfToken, cache: .default)
        } else {
            client = HuggingFace.HubClient(cache: .default)
        }
        return try await ModelUtils.resolveOrDownloadModel(
            client: client,
            cache: client.cache ?? .default,
            repoID: repoID,
            requiredExtension: "safetensors",
            progressHandler: { @MainActor progress in
                onProgress?(progress.fractionCompleted)
            }
        )
    }

    func loadVAD(modelID: String = ModelCatalog.defaultVADID) async throws {
        if loadedVADID == modelID, vadModel != nil {
            return
        }
        vadModel = nil
        loadedVADID = nil
        let loaded = try await SileroVAD.fromPretrained(modelID)
        self.vadModel = loaded
        self.loadedVADID = modelID
    }

    func unload() {
        activeRemoteInterimTask.withLock { $0?.cancel(); $0 = nil }
        session = nil
        model = nil
        loadedID = nil
        loadedBackend = nil
        loadedOMLXBaseURL = nil
        vadModel = nil
        loadedVADID = nil
        MLX.Memory.clearCache()
    }

    // MARK: - Single-Shot Offline Transcription

    func transcribe(
        samples: [Float],
        modelID: String,
        context: String,
        forcedLanguage: String?,
        backend: InferenceBackend = .localMLX,
        omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL
    ) async throws -> ASRResult {
        try await load(modelID: modelID, backend: backend, omlxBaseURL: omlxBaseURL)
        let chunk = try await executeModel(
            samples: samples,
            backend: backend,
            omlxBaseURL: omlxBaseURL,
            modelID: modelID,
            context: context,
            forcedLanguage: forcedLanguage
        )
        return ASRResult(
            text: chunk.text,
            language: chunk.language,
            elapsedMs: chunk.elapsedMs,
            tailElapsedMs: chunk.elapsedMs,
            segmentCount: chunk.text.isEmpty ? 0 : 1,
            speechDurationSeconds: Double(samples.count) / 16_000.0
        )
    }

    // MARK: - Live SileroVAD Streaming Transcription (Committed + Interim)

    nonisolated func markReleasePending() {
        releasePending.withLock { $0 = true }
        activeRemoteInterimTask.withLock { $0?.cancel() }
    }

    /// Parses Qwen3-ASR's `language <Lang><asr_text><transcript>` output identically to `Qwen3ASRModel`.
    static func parseQwen3DecodedText(_ decodedText: String, forcedLanguage: String?) -> (language: String?, text: String) {
        let trimmed = decodedText.trimmingCharacters(in: .whitespacesAndNewlines)
        if let forced = forcedLanguage?.trimmingCharacters(in: .whitespacesAndNewlines), !forced.isEmpty {
            return (forced, trimmed)
        }
        let prefix = "language "
        let marker = "<asr_text>"
        if trimmed.hasPrefix(prefix), let markerRange = trimmed.range(of: marker) {
            let langStart = trimmed.index(trimmed.startIndex, offsetBy: prefix.count)
            let detected = trimmed[langStart..<markerRange.lowerBound]
                .trimmingCharacters(in: .whitespacesAndNewlines)
            let transcript = trimmed[markerRange.upperBound...]
                .trimmingCharacters(in: .whitespacesAndNewlines)
            if !detected.isEmpty {
                return (detected, transcript)
            }
            return (transcript.isEmpty ? nil : "English", transcript)
        }
        guard !trimmed.isEmpty else { return (nil, "") }
        return ("English", trimmed)
    }

    /// Pure safety predicate deciding whether the last interim transcript already covered the complete
    /// final utterance plus trailing silence so the redundant post-release tail ASR pass can be skipped.
    static func canReuseSilenceVerifiedInterim(
        rawInterimText: String,
        currentTrailingSilenceFrames: Int,
        currentSpeechFrames: Int,
        lastInterimSpeechFrames: Int,
        lastInterimTrailingSilenceFrames: Int
    ) -> Bool {
        !rawInterimText.isEmpty
            && currentTrailingSilenceFrames >= tailReuseMinTrailingSilenceFrames
            && lastInterimSpeechFrames > 0
            && lastInterimSpeechFrames == currentSpeechFrames
            && lastInterimTrailingSilenceFrames >= tailReuseMinInterimSilenceFrames
    }

    @discardableResult
    func beginStreamingSession(
        modelID: String,
        vadModelID: String,
        baseContext: String,
        forcedLanguage: String?,
        enableInterimASR: Bool = true,
        vadConfig: StreamingVADChunker.Config = .standard,
        backend: InferenceBackend = .localMLX,
        omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL
    ) async throws -> UUID? {
        releasePending.withLock { $0 = false }
        activeRemoteInterimTask.withLock { $0?.cancel(); $0 = nil }
        try await load(modelID: modelID, backend: backend, omlxBaseURL: omlxBaseURL)
        try await loadVAD(modelID: vadModelID)
        guard let vadModel else { return nil }

        let initialState = try vadModel.initialState(sampleRate: 16_000)
        let sessionID = UUID()
        session = StreamingSession(
            id: sessionID,
            modelID: modelID,
            backend: backend,
            omlxBaseURL: omlxBaseURL,
            baseContext: baseContext,
            forcedLanguage: forcedLanguage,
            enableInterimASR: enableInterimASR,
            vadState: initialState,
            chunker: StreamingVADChunker(config: vadConfig)
        )
        return sessionID
    }

    func cancelStreamingSession(id: UUID? = nil) {
        if let id, session?.id != id {
            return
        }
        releasePending.withLock { $0 = false }
        activeRemoteInterimTask.withLock { $0?.cancel(); $0 = nil }
        session = nil
    }

    func processStreamingSamples(_ newSamples: [Float], allowInterim: Bool = true) async throws -> StreamingProgressUpdate? {
        guard var active = session, let vadModel else { return nil }
        let sessionID = active.id
        guard !newSamples.isEmpty else {
            return StreamingProgressUpdate(
                completedSegmentCount: active.completedTexts.count,
                fullLiveTranscript: active.lastEmittedFullTranscript,
                latestTranscript: active.displayInterimText.isEmpty ? (active.completedTexts.last ?? "") : active.displayInterimText,
                isSpeechActive: active.chunker.isCurrentlySpeaking,
                transcriptChanged: false,
                didCommitSegment: false
            )
        }

        active.pendingSamples.append(contentsOf: newSamples)
        let frameSize = active.chunker.config.frameSize
        var offset = 0
        var readySegments: [[Float]] = []

        while offset + frameSize <= active.pendingSamples.count {
            let frame = Array(active.pendingSamples[offset..<(offset + frameSize)])
            offset += frameSize

            let (probArray, nextState) = try vadModel.feed(
                chunk: MLXArray(frame),
                state: active.vadState,
                sampleRate: 16_000
            )
            eval(probArray)
            let prob = probArray.item(Float.self)
            active.vadState = nextState

            if let readySegment = active.chunker.push(frame: frame, speechProbability: prob) {
                readySegments.append(readySegment)
            }
        }

        if offset > 0 {
            active.pendingSamples.removeFirst(offset)
        }

        var committedInThisCall = false
        for readySegment in readySegments {
            let ctx = contextualPrompt(base: active.baseContext, priorTexts: active.completedTexts)
            let backend = active.backend
            let omlxBaseURL = active.omlxBaseURL
            let modelID = active.modelID
            let forcedLanguage = active.forcedLanguage
            session = active

            let res = try await executeModel(
                samples: readySegment,
                backend: backend,
                omlxBaseURL: omlxBaseURL,
                modelID: modelID,
                context: ctx,
                forcedLanguage: forcedLanguage
            )
            guard var latest = session, latest.id == sessionID else { return nil }
            active = latest

            active.totalAsrMs += res.elapsedMs
            active.totalSpeechSamples += readySegment.count
            if !res.text.isEmpty {
                active.completedTexts.append(res.text)
            }
            if active.detectedLanguage == nil {
                active.detectedLanguage = res.language
            }
            active.rawInterimText = ""
            active.displayInterimText = ""
            active.lastInterimSampleCount = 0
            active.lastInterimSpeechFrames = 0
            active.lastInterimTrailingSilenceFrames = 0
            committedInThisCall = true
        }

        // Run a cancellable interim ASR pass on the currently spoken uncommitted sentence so text
        // appears live while speaking, yet aborts promptly if the user releases the hotkey mid-decode.
        let isReleasing = releasePending.withLock { $0 }
        if allowInterim && active.enableInterimASR && !committedInThisCall && !isReleasing {
            let liveSamples = active.chunker.currentSpeechSamples()
            let speechFramesAtStart = active.chunker.bufferedSpeechFrameCount
            let trailingSilenceAtStart = active.chunker.trailingSilenceFrames
            let delta = liveSamples.count - active.lastInterimSampleCount
            let threshold = active.lastInterimSampleCount == 0
                ? Self.interimFirstPassSamples
                : Self.interimNewSamplesThreshold(forLiveSampleCount: liveSamples.count)
            // Trigger one final settle pass once >=96ms trailing silence confirms the user finished a
            // phrase so the last syllable appears immediately and post-release tail ASR can reuse it at 0ms.
            let needsSilenceSettle = active.lastInterimSampleCount > 0
                && trailingSilenceAtStart >= Self.tailReuseMinInterimSilenceFrames
                && (active.lastInterimTrailingSilenceFrames < Self.tailReuseMinInterimSilenceFrames
                    || speechFramesAtStart > active.lastInterimSpeechFrames)
                && liveSamples.count > active.lastInterimSampleCount
            if liveSamples.count >= Self.interimFirstPassSamples && (delta >= threshold || needsSilenceSettle) {
                let ctx = contextualPrompt(base: active.baseContext, priorTexts: active.completedTexts)
                let interimMaxTokens = min(256, max(48, liveSamples.count / 500))

                let res: (text: String, language: String?, elapsedMs: Int, wasCancelled: Bool)
                switch active.backend {
                case .localMLX:
                    res = runCancellableInterimModel(
                        samples: liveSamples,
                        context: ctx,
                        forcedLanguage: active.forcedLanguage,
                        maxTokens: interimMaxTokens
                    )
                case .omlx:
                    let omlxBaseURL = active.omlxBaseURL
                    let modelID = active.modelID
                    let forcedLanguage = active.forcedLanguage
                    session = active
                    res = await runCancellableRemoteInterim(
                        samples: liveSamples,
                        baseURL: omlxBaseURL,
                        modelID: modelID,
                        context: ctx,
                        forcedLanguage: forcedLanguage
                    )
                    guard var latest = session, latest.id == sessionID else { return nil }
                    active = latest
                }

                if !res.wasCancelled && !releasePending.withLock({ $0 }) {
                    active.lastInterimSampleCount = liveSamples.count
                    active.lastInterimSpeechFrames = speechFramesAtStart
                    active.lastInterimTrailingSilenceFrames = trailingSilenceAtStart
                    if !res.text.isEmpty {
                        active.rawInterimText = res.text
                        let stabilized = StreamingVADChunker.stripUnstableInterimTrailingPunctuation(res.text)
                        active.displayInterimText = stabilized.isEmpty ? res.text : stabilized
                    }
                    if active.detectedLanguage == nil {
                        active.detectedLanguage = res.language
                    }
                }
            }
        }

        var combinedParts = active.completedTexts
        if !active.displayInterimText.isEmpty {
            combinedParts.append(active.displayInterimText)
        }
        let fullTranscript = StreamingVADChunker.joinTranscripts(combinedParts)
        let changed = fullTranscript != active.lastEmittedFullTranscript
        active.lastEmittedFullTranscript = fullTranscript

        session = active
        return StreamingProgressUpdate(
            completedSegmentCount: active.completedTexts.count,
            fullLiveTranscript: fullTranscript,
            latestTranscript: active.displayInterimText.isEmpty ? (active.completedTexts.last ?? "") : active.displayInterimText,
            isSpeechActive: active.chunker.isCurrentlySpeaking,
            transcriptChanged: changed,
            didCommitSegment: committedInThisCall
        )
    }

    func finishStreamingSession(remainingSamples: [Float]) async throws -> ASRResult {
        if let remoteInterim = activeRemoteInterimTask.withLock({ $0 }) {
            remoteInterim.cancel()
            _ = await remoteInterim.value
        }

        // Never run a throwaway interim ASR pass on remaining samples right before the final tail pass.
        if !remainingSamples.isEmpty {
            _ = try await processStreamingSamples(remainingSamples, allowInterim: false)
        }
        releasePending.withLock { $0 = false }

        guard var active = session else {
            return ASRResult(text: "", language: nil, elapsedMs: 0, tailElapsedMs: 0, segmentCount: 0, speechDurationSeconds: 0)
        }
        session = nil

        let frameSize = active.chunker.config.frameSize
        if !active.pendingSamples.isEmpty, let vadModel {
            var padded = active.pendingSamples
            padded.append(contentsOf: repeatElement(Float(0), count: frameSize - padded.count))
            let (probArray, nextState) = try vadModel.feed(
                chunk: MLXArray(padded),
                state: active.vadState,
                sampleRate: 16_000
            )
            eval(probArray)
            active.vadState = nextState
            if let readySegment = active.chunker.push(frame: padded, speechProbability: probArray.item(Float.self)) {
                let ctx = contextualPrompt(base: active.baseContext, priorTexts: active.completedTexts)
                let res = try await executeModel(
                    samples: readySegment,
                    backend: active.backend,
                    omlxBaseURL: active.omlxBaseURL,
                    modelID: active.modelID,
                    context: ctx,
                    forcedLanguage: active.forcedLanguage
                )
                active.totalAsrMs += res.elapsedMs
                active.totalSpeechSamples += readySegment.count
                if !res.text.isEmpty { active.completedTexts.append(res.text) }
                if active.detectedLanguage == nil { active.detectedLanguage = res.language }
                active.rawInterimText = ""
                active.displayInterimText = ""
                active.lastInterimSampleCount = 0
                active.lastInterimSpeechFrames = 0
                active.lastInterimTrailingSilenceFrames = 0
            }
        }

        var tailMs = 0
        let canReuseInterim = Self.canReuseSilenceVerifiedInterim(
            rawInterimText: active.rawInterimText,
            currentTrailingSilenceFrames: active.chunker.trailingSilenceFrames,
            currentSpeechFrames: active.chunker.bufferedSpeechFrameCount,
            lastInterimSpeechFrames: active.lastInterimSpeechFrames,
            lastInterimTrailingSilenceFrames: active.lastInterimTrailingSilenceFrames
        )

        if let tailSegment = active.chunker.flush(), !tailSegment.isEmpty {
            if canReuseInterim {
                // SileroVAD confirmed >=160ms trailing silence AND zero new voiced frames since an
                // interim pass that already included >=96ms trailing silence — safe 0ms tail reuse.
                active.totalSpeechSamples += tailSegment.count
                active.completedTexts.append(active.rawInterimText)
            } else {
                // Run a full final ASR pass with a 150ms trailing silence cushion so fast final
                // syllables never clip when the user releases the hotkey mid-speech.
                var paddedTail = tailSegment
                paddedTail.append(contentsOf: repeatElement(Float(0), count: Self.finalTailSilencePadSamples))

                let ctx = contextualPrompt(base: active.baseContext, priorTexts: active.completedTexts)
                let res = try await executeModel(
                    samples: paddedTail,
                    backend: active.backend,
                    omlxBaseURL: active.omlxBaseURL,
                    modelID: active.modelID,
                    context: ctx,
                    forcedLanguage: active.forcedLanguage
                )
                tailMs = res.elapsedMs
                active.totalAsrMs += res.elapsedMs
                active.totalSpeechSamples += tailSegment.count
                if !res.text.isEmpty {
                    active.completedTexts.append(res.text)
                }
                if active.detectedLanguage == nil {
                    active.detectedLanguage = res.language
                }
            }
        }

        let joined = StreamingVADChunker.joinTranscripts(active.completedTexts)
        return ASRResult(
            text: joined,
            language: active.detectedLanguage,
            elapsedMs: active.totalAsrMs,
            tailElapsedMs: tailMs,
            segmentCount: active.completedTexts.count,
            speechDurationSeconds: Double(active.totalSpeechSamples) / 16_000.0
        )
    }

    // MARK: - Internal Inference

    private func executeModel(
        samples: [Float],
        backend: InferenceBackend,
        omlxBaseURL: String,
        modelID: String,
        context: String,
        forcedLanguage: String?,
        maxTokens: Int = 2048
    ) async throws -> (text: String, language: String?, elapsedMs: Int) {
        switch backend {
        case .omlx:
            return try await omlxClient.transcribe(
                samples: samples,
                baseURL: omlxBaseURL,
                modelID: modelID,
                context: context,
                forcedLanguage: forcedLanguage
            )
        case .localMLX:
            return runModel(
                samples: samples,
                context: context,
                forcedLanguage: forcedLanguage,
                maxTokens: maxTokens
            )
        }
    }

    private func runCancellableRemoteInterim(
        samples: [Float],
        baseURL: String,
        modelID: String,
        context: String,
        forcedLanguage: String?
    ) async -> (text: String, language: String?, elapsedMs: Int, wasCancelled: Bool) {
        if releasePending.withLock({ $0 }) || Task.isCancelled {
            return ("", nil, 0, true)
        }
        let client = omlxClient
        let task = Task<(text: String, language: String?, elapsedMs: Int, wasCancelled: Bool), Never> {
            do {
                let res = try await client.transcribe(
                    samples: samples,
                    baseURL: baseURL,
                    modelID: modelID,
                    context: context,
                    forcedLanguage: forcedLanguage
                )
                return (res.text, res.language, res.elapsedMs, Task.isCancelled)
            } catch is CancellationError {
                return ("", nil, 0, true)
            } catch {
                // Transient interim failure shouldn't abort live dictation; final tail pass retries.
                return ("", nil, 0, true)
            }
        }
        activeRemoteInterimTask.withLock { $0 = task }
        if releasePending.withLock({ $0 }) {
            task.cancel()
        }
        let result = await task.value
        activeRemoteInterimTask.withLock { current in
            if current == task {
                current = nil
            }
        }
        return result
    }

    private func contextualPrompt(base: String, priorTexts: [String]) -> String {
        guard let last = priorTexts.last, !last.isEmpty else { return base }
        let tail = String(last.suffix(80))
        if base.isEmpty {
            return "Previous: \(tail)"
        }
        return "\(base). Previous: \(tail)"
    }

    private static func interimNewSamplesThreshold(forLiveSampleCount count: Int) -> Int {
        if count < 64_000 {          // < 4.0 s
            return interimFastNewSamples
        } else if count < 128_000 {  // 4.0-8.0 s
            return interimMediumNewSamples
        }
        return interimLongNewSamples
    }

    /// Runs Qwen3-ASR interim decoding directly on this actor with `asyncEval` GPU pipelining and
    /// per-token `releasePending` checks so hotkey release aborts in-flight interim decoding in ~5-10ms
    /// with zero detached tasks or concurrent Metal access.
    private func runCancellableInterimModel(
        samples: [Float],
        context: String,
        forcedLanguage: String?,
        maxTokens: Int
    ) -> (text: String, language: String?, elapsedMs: Int, wasCancelled: Bool) {
        guard let model, !samples.isEmpty else {
            return ("", nil, 0, false)
        }
        guard case .qwen3(let qwen) = model,
              let tokenizer = qwen.tokenizer,
              samples.count <= 16_000 * 30 else {
            let res = runModel(samples: samples, context: context, forcedLanguage: forcedLanguage, maxTokens: maxTokens)
            return (res.text, res.language, res.elapsedMs, false)
        }

        let start = ContinuousClock.now
        let elapsedMs: () -> Int = {
            let duration = start.duration(to: .now)
            let ms = Int(duration.components.seconds * 1000) + Int(duration.components.attoseconds / 1_000_000_000_000_000)
            return max(ms, 0)
        }
        let shouldAbort: () -> Bool = {
            self.releasePending.withLock { $0 } || Task.isCancelled
        }

        if shouldAbort() {
            return ("", nil, 0, true)
        }

        let normalizedLanguage = forcedLanguage?.trimmingCharacters(in: .whitespacesAndNewlines)
        let langParam = (normalizedLanguage?.isEmpty == false) ? normalizedLanguage : nil

        let audioArray = MLXArray(samples)
        let (inputFeatures, featureAttentionMask, numAudioTokens) = qwen.preprocessAudio(audioArray)
        if shouldAbort() {
            MLX.Memory.clearCache()
            return ("", nil, elapsedMs(), true)
        }

        let inputIds = qwen.buildPrompt(
            numAudioTokens: numAudioTokens,
            context: context,
            language: langParam
        )
        let cache = qwen.makeCache()
        let firstLogits = qwen.callAsFunction(
            inputIds: inputIds,
            inputFeatures: inputFeatures,
            featureAttentionMask: featureAttentionMask,
            cache: cache
        )
        var prevTokenArr = firstLogits[0..., -1, 0...].argMax(axis: -1)
        asyncEval(prevTokenArr)

        let eosTokenIds = [151645, 151643]
        var generatedTokens: [Int] = []
        generatedTokens.reserveCapacity(min(maxTokens, 64))

        for tokenIndex in 0..<maxTokens {
            let prevTokenInt = prevTokenArr.item(Int.self)
            if shouldAbort() {
                MLX.Memory.clearCache()
                return ("", nil, elapsedMs(), true)
            }
            if eosTokenIds.contains(prevTokenInt) {
                break
            }
            generatedTokens.append(prevTokenInt)

            if generatedTokens.count >= 24 && Set(generatedTokens.suffix(24)).count <= 3 {
                break
            }
            if tokenIndex == maxTokens - 1 {
                break
            }

            let nextInArr = MLXArray([Int32(prevTokenInt)]).expandedDimensions(axis: 0)
            let nextLogits = qwen.callAsFunction(inputIds: nextInArr, cache: cache)
            prevTokenArr = nextLogits[0..., -1, 0...].argMax(axis: -1)
            asyncEval(prevTokenArr)
        }

        let decoded = tokenizer.decode(tokens: generatedTokens)
        let parsed = Self.parseQwen3DecodedText(decoded, forcedLanguage: langParam)
        MLX.Memory.clearCache()
        return (parsed.text, parsed.language, elapsedMs(), false)
    }

    private func runModel(
        samples: [Float],
        context: String,
        forcedLanguage: String?,
        maxTokens: Int = 2048
    ) -> (text: String, language: String?, elapsedMs: Int) {
        guard let model, !samples.isEmpty else {
            return ("", nil, 0)
        }

        let start = ContinuousClock.now
        let audioArray = MLXArray(samples)
        let normalizedLanguage = forcedLanguage?.trimmingCharacters(in: .whitespacesAndNewlines)
        let langParam = (normalizedLanguage?.isEmpty == false) ? normalizedLanguage : nil

        let output: STTOutput
        switch model {
        case .qwen3(let qwen):
            output = qwen.generate(
                audio: audioArray,
                maxTokens: maxTokens,
                temperature: 0.0,
                context: context,
                language: langParam
            )
        case .glm(let glm):
            output = glm.generate(audio: audioArray)
        }

        let duration = start.duration(to: .now)
        let ms = Int(duration.components.seconds * 1000) + Int(duration.components.attoseconds / 1_000_000_000_000_000)

        return (
            output.text.trimmingCharacters(in: .whitespacesAndNewlines),
            output.language,
            max(ms, 0)
        )
    }
}
