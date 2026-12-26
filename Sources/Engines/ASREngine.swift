import Foundation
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

    private nonisolated let releasePending = OSAllocatedUnfairLock(initialState: false)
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

    // MARK: - Live SileroVAD Streaming Transcription (Committed + Interim)

    nonisolated func markReleasePending() {
        releasePending.withLock { $0 = true }
    }

    @discardableResult
    func beginStreamingSession(
        modelID: String,
        vadModelID: String,
        baseContext: String,
        forcedLanguage: String?,
        enableInterimASR: Bool = true,
        vadConfig: StreamingVADChunker.Config = .standard
    ) async throws -> UUID? {
        releasePending.withLock { $0 = false }
        try await load(modelID: modelID)
        try await loadVAD(modelID: vadModelID)
        guard let vadModel else { return nil }

        let initialState = try vadModel.initialState(sampleRate: 16_000)
        let sessionID = UUID()
        session = StreamingSession(
            id: sessionID,
            modelID: modelID,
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
        session = nil
    }

    func processStreamingSamples(_ newSamples: [Float], allowInterim: Bool = true) throws -> StreamingProgressUpdate? {
        guard var active = session, let vadModel else { return nil }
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
        var committedInThisCall = false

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
                active.rawInterimText = ""
                active.displayInterimText = ""
                active.lastInterimSampleCount = 0
                committedInThisCall = true
            }
        }

        if offset > 0 {
            active.pendingSamples.removeFirst(offset)
        }

        // Run a fast interim ASR pass on the currently spoken uncommitted sentence so text appears live while speaking.
        let isReleasing = releasePending.withLock { $0 }
        if allowInterim && active.enableInterimASR && !committedInThisCall && !isReleasing {
            let liveSamples = active.chunker.currentSpeechSamples()
            let delta = liveSamples.count - active.lastInterimSampleCount
            let threshold = active.lastInterimSampleCount == 0
                ? Self.interimFirstPassSamples
                : Self.interimNewSamplesThreshold(forLiveSampleCount: liveSamples.count)
            if liveSamples.count >= Self.interimFirstPassSamples && delta >= threshold {
                let ctx = contextualPrompt(base: active.baseContext, priorTexts: active.completedTexts)
                let interimMaxTokens = min(256, max(48, liveSamples.count / 500))
                let res = runModel(
                    samples: liveSamples,
                    context: ctx,
                    forcedLanguage: active.forcedLanguage,
                    maxTokens: interimMaxTokens
                )
                active.lastInterimSampleCount = liveSamples.count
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

    func finishStreamingSession(remainingSamples: [Float]) throws -> ASRResult {
        // Never run a throwaway interim ASR pass on remaining samples right before the final tail pass.
        if !remainingSamples.isEmpty {
            _ = try processStreamingSamples(remainingSamples, allowInterim: false)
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
                let res = runModel(samples: readySegment, context: ctx, forcedLanguage: active.forcedLanguage)
                active.totalAsrMs += res.elapsedMs
                active.totalSpeechSamples += readySegment.count
                if !res.text.isEmpty { active.completedTexts.append(res.text) }
                if active.detectedLanguage == nil { active.detectedLanguage = res.language }
                active.rawInterimText = ""
                active.displayInterimText = ""
                active.lastInterimSampleCount = 0
            }
        }

        var tailMs = 0
        if let tailSegment = active.chunker.flush(), !tailSegment.isEmpty {
            // Always run a full final ASR pass on release (never reuse a cut-off interim pass)
            // and append a brief trailing silence cushion so fast final syllables decode cleanly.
            var paddedTail = tailSegment
            paddedTail.append(contentsOf: repeatElement(Float(0), count: Self.finalTailSilencePadSamples))

            let ctx = contextualPrompt(base: active.baseContext, priorTexts: active.completedTexts)
            let res = runModel(
                samples: paddedTail,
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

    private static func interimNewSamplesThreshold(forLiveSampleCount count: Int) -> Int {
        if count < 64_000 {          // < 4.0 s
            return interimFastNewSamples
        } else if count < 128_000 {  // 4.0-8.0 s
            return interimMediumNewSamples
        }
        return interimLongNewSamples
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
