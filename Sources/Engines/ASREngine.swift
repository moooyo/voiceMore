import Foundation
import MLX
import MLXAudioCore
import MLXAudioSTT
import MLXAudioVAD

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
    let latestTranscript: String
    let isSpeechActive: Bool
}

/// Owns both SileroVAD and the local MLX ASR model on a single actor so all MLX Metal operations serialize safely.
actor LocalASREngine {
    private enum LoadedModel {
        case qwen3(Qwen3ASRModel)
        case glm(GLMASRModel)
    }

    private struct StreamingSession {
        let modelID: String
        let baseContext: String
        let forcedLanguage: String?
        var vadState: SileroVADStreamingState
        var chunker: StreamingVADChunker
        var pendingSamples: [Float] = []
        var completedTexts: [String] = []
        var detectedLanguage: String?
        var totalAsrMs: Int = 0
        var totalSpeechSamples: Int = 0
    }

    private var loadedID: String?
    private var model: LoadedModel?

    private var loadedVADID: String?
    private var vadModel: SileroVAD?

    private var session: StreamingSession?

    var currentModelID: String? { loadedID }
    var isLoaded: Bool { model != nil }
    var isVADLoaded: Bool { vadModel != nil }

    func load(modelID: String) async throws {
        if loadedID == modelID, model != nil {
            return
        }

        model = nil
        loadedID = nil
        MLX.Memory.clearCache()

        if modelID.lowercased().contains("glm-asr") {
            let loaded = try await GLMASRModel.fromPretrained(modelID)
            self.model = .glm(loaded)
        } else {
            let loaded = try await Qwen3ASRModel.fromPretrained(modelID)
            self.model = .qwen3(loaded)
        }
        self.loadedID = modelID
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
        session = nil
        model = nil
        loadedID = nil
        vadModel = nil
        loadedVADID = nil
        MLX.Memory.clearCache()
    }

    // MARK: - Single-Shot Offline Transcription

    func transcribe(
        samples: [Float],
        modelID: String,
        context: String,
        forcedLanguage: String?
    ) async throws -> ASRResult {
        try await load(modelID: modelID)
        let chunk = runModel(samples: samples, context: context, forcedLanguage: forcedLanguage)
        return ASRResult(
            text: chunk.text,
            language: chunk.language,
            elapsedMs: chunk.elapsedMs,
            tailElapsedMs: chunk.elapsedMs,
            segmentCount: chunk.text.isEmpty ? 0 : 1,
            speechDurationSeconds: Double(samples.count) / 16_000.0
        )
    }

    // MARK: - Live SileroVAD Streaming Transcription

    func beginStreamingSession(
        modelID: String,
        vadModelID: String,
        baseContext: String,
        forcedLanguage: String?
    ) async throws {
        try await load(modelID: modelID)
        try await loadVAD(modelID: vadModelID)
        guard let vadModel else { return }

        let initialState = try vadModel.initialState(sampleRate: 16_000)
        session = StreamingSession(
            modelID: modelID,
            baseContext: baseContext,
            forcedLanguage: forcedLanguage,
            vadState: initialState,
            chunker: StreamingVADChunker()
        )
    }

    func cancelStreamingSession() {
        session = nil
    }

    func processStreamingSamples(_ newSamples: [Float]) throws -> StreamingProgressUpdate? {
        guard var active = session, let vadModel else { return nil }
        guard !newSamples.isEmpty else {
            return StreamingProgressUpdate(
                completedSegmentCount: active.completedTexts.count,
                latestTranscript: active.completedTexts.last ?? "",
                isSpeechActive: active.chunker.isCurrentlySpeaking
            )
        }

        active.pendingSamples.append(contentsOf: newSamples)
        let frameSize = active.chunker.config.frameSize
        var offset = 0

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
                let ctx = contextualPrompt(base: active.baseContext, priorTexts: active.completedTexts)
                let res = runModel(
                    samples: readySegment,
                    context: ctx,
                    forcedLanguage: active.forcedLanguage
                )
                active.totalAsrMs += res.elapsedMs
                active.totalSpeechSamples += readySegment.count
                if !res.text.isEmpty {
                    active.completedTexts.append(res.text)
                }
                if active.detectedLanguage == nil {
                    active.detectedLanguage = res.language
                }
            }
        }

        if offset > 0 {
            active.pendingSamples.removeFirst(offset)
        }

        session = active
        return StreamingProgressUpdate(
            completedSegmentCount: active.completedTexts.count,
            latestTranscript: active.completedTexts.last ?? "",
            isSpeechActive: active.chunker.isCurrentlySpeaking
        )
    }

    func finishStreamingSession(remainingSamples: [Float]) throws -> ASRResult {
        if !remainingSamples.isEmpty {
            _ = try processStreamingSamples(remainingSamples)
        }

        guard var active = session else {
            return ASRResult(text: "", language: nil, elapsedMs: 0, tailElapsedMs: 0, segmentCount: 0, speechDurationSeconds: 0)
        }
        session = nil

        // Feed a zero-padded final partial frame if we have >= half a frame left
        let frameSize = active.chunker.config.frameSize
        if active.pendingSamples.count >= frameSize / 2, let vadModel {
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
                let res = runModel(samples: readySegment, context: ctx, forcedLanguage: active.forcedLanguage)
                active.totalAsrMs += res.elapsedMs
                active.totalSpeechSamples += readySegment.count
                if !res.text.isEmpty { active.completedTexts.append(res.text) }
                if active.detectedLanguage == nil { active.detectedLanguage = res.language }
            }
        }

        var tailMs = 0
        if let tailSegment = active.chunker.flush(), !tailSegment.isEmpty {
            let ctx = contextualPrompt(base: active.baseContext, priorTexts: active.completedTexts)
            let res = runModel(
                samples: tailSegment,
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

    private func contextualPrompt(base: String, priorTexts: [String]) -> String {
        guard let last = priorTexts.last, !last.isEmpty else { return base }
        let tail = String(last.suffix(80))
        if base.isEmpty {
            return "Previous: \(tail)"
        }
        return "\(base). Previous: \(tail)"
    }

    private func runModel(
        samples: [Float],
        context: String,
        forcedLanguage: String?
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
                maxTokens: 2048,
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
