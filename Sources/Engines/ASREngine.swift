import Foundation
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

/// Manages bundled CPU SileroVAD chunking and oMLX speech-to-text transcription on a single actor.
actor LocalASREngine {
    private struct StreamingSession {
        let id: UUID
        let modelID: String
        let omlxBaseURL: String
        let baseContext: String
        let forcedLanguage: String?
        let enableInterimASR: Bool
        let normalizeAudio: Bool
        var vadState: SileroVADState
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
    static let maxFullRecordingFinalPassSamples = 20 * 16_000   // <= 20.0 s recording eligible for unified full-audio pass
    static let maxFullRecordingExtraSilenceSamples = 3 * 16_000 // <= 3.0 s extra context beyond VAD slice
    static let tailReuseMinTrailingSilenceFrames = 5       // >= 160 ms VAD-confirmed trailing silence at release
    static let tailReuseMinInterimSilenceFrames = 3        // >= 96 ms trailing silence already seen by last interim pass

    private struct InFlightRemoteInterim: Sendable {
        let task: Task<(text: String, language: String?, elapsedMs: Int, wasCancelled: Bool), Never>
        let trailingSilenceFramesAtStart: Int
    }

    private nonisolated let releasePending = OSAllocatedUnfairLock(initialState: false)
    private nonisolated let activeRemoteInterimTask = OSAllocatedUnfairLock<InFlightRemoteInterim?>(initialState: nil)
    private let omlxClient = OMLXClient()
    private var loadedOMLXBaseURL: String?
    private var loadedID: String?
    private var vadEngine: SileroVADEngine?
    private var session: StreamingSession?

    var currentModelID: String? { loadedID }
    var isLoaded: Bool { loadedID != nil }
    var isVADLoaded: Bool { vadEngine != nil }
    var hasActiveStreamingSession: Bool { session != nil }

    func load(
        modelID: String,
        omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL,
        warmUpRemote: Bool = false
    ) async throws {
        let normalizedURL = omlxBaseURL.trimmingCharacters(in: .whitespacesAndNewlines)
        if loadedID == modelID, loadedOMLXBaseURL == normalizedURL {
            return
        }
        try await omlxClient.verifyModelAvailable(baseURL: normalizedURL, modelID: modelID)
        if warmUpRemote {
            await omlxClient.warmUpASR(baseURL: normalizedURL, modelID: modelID)
        }
        loadedOMLXBaseURL = normalizedURL
        loadedID = modelID
    }

    func loadVAD() throws {
        if vadEngine != nil {
            return
        }
        vadEngine = try SileroVADEngine.loadBundled()
    }

    func unload() {
        activeRemoteInterimTask.withLock { $0?.task.cancel(); $0 = nil }
        session = nil
        loadedID = nil
        loadedOMLXBaseURL = nil
    }

    // MARK: - Single-Shot Offline Transcription

    func transcribe(
        samples: [Float],
        modelID: String,
        context: String,
        forcedLanguage: String?,
        omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL,
        normalizeAudio: Bool = true
    ) async throws -> ASRResult {
        try await load(modelID: modelID, omlxBaseURL: omlxBaseURL)
        let preparedSamples = prepareSamplesForASR(samples, normalize: normalizeAudio)
        let chunk = try await omlxClient.transcribe(
            samples: preparedSamples,
            baseURL: omlxBaseURL,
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

    /// Returns true when an in-flight oMLX interim pass cannot satisfy post-release silence-verified
    /// reuse and should be cancelled on hotkey release. Silence-settled passes (>=96 ms trailing silence)
    /// are allowed to finish instead of creating a zombie server job behind a redundant final request.
    nonisolated static func shouldCancelInFlightInterimOnRelease(trailingSilenceFramesAtStart: Int) -> Bool {
        trailingSilenceFramesAtStart < tailReuseMinInterimSilenceFrames
    }

    nonisolated func markReleasePending() {
        releasePending.withLock { $0 = true }
        activeRemoteInterimTask.withLock { inFlight in
            if let inFlight,
               Self.shouldCancelInFlightInterimOnRelease(trailingSilenceFramesAtStart: inFlight.trailingSilenceFramesAtStart) {
                inFlight.task.cancel()
            }
        }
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

    /// Returns true when a single-segment final tail pass should transcribe the complete
    /// uncropped recording instead of the VAD-trimmed slice, avoiding aggressive onset cropping
    /// around Qwen3-ASR's 1.0 s encoder chunk boundaries while still trimming long pre-speech silence.
    nonisolated static func shouldUseFullRecordingForFinalPass(
        completedSegmentCount: Int,
        fullRecordingSampleCount: Int,
        tailSegmentSampleCount: Int
    ) -> Bool {
        completedSegmentCount == 0
            && fullRecordingSampleCount > tailSegmentSampleCount
            && fullRecordingSampleCount <= maxFullRecordingFinalPassSamples
            && (fullRecordingSampleCount - tailSegmentSampleCount) <= maxFullRecordingExtraSilenceSamples
    }

    /// Returns true when a short/medium recording (<= 20 s) was split mid-utterance by an extended
    /// pause during live streaming and should be reconciled in one unified full-recording pass on
    /// release to eliminate spurious mid-sentence periods and restore full acoustic context.
    nonisolated static func shouldReconcileSplitRecordingWithFullPass(
        completedSegmentCount: Int,
        fullRecordingSampleCount: Int
    ) -> Bool {
        completedSegmentCount > 0
            && fullRecordingSampleCount > 0
            && fullRecordingSampleCount <= maxFullRecordingFinalPassSamples
    }

    @discardableResult
    func beginStreamingSession(
        modelID: String,
        baseContext: String,
        forcedLanguage: String?,
        enableInterimASR: Bool = true,
        vadConfig: StreamingVADChunker.Config = .standard,
        omlxBaseURL: String = ModelCatalog.defaultOMLXBaseURL,
        normalizeAudio: Bool = true
    ) async throws -> UUID? {
        releasePending.withLock { $0 = false }
        activeRemoteInterimTask.withLock { $0?.task.cancel(); $0 = nil }
        try await load(modelID: modelID, omlxBaseURL: omlxBaseURL)
        try loadVAD()
        guard vadEngine != nil else { return nil }

        let sessionID = UUID()
        session = StreamingSession(
            id: sessionID,
            modelID: modelID,
            omlxBaseURL: omlxBaseURL,
            baseContext: baseContext,
            forcedLanguage: forcedLanguage,
            enableInterimASR: enableInterimASR,
            normalizeAudio: normalizeAudio,
            vadState: .initial,
            chunker: StreamingVADChunker(config: vadConfig)
        )
        return sessionID
    }

    func cancelStreamingSession(id: UUID? = nil) {
        if let id, session?.id != id {
            return
        }
        releasePending.withLock { $0 = false }
        activeRemoteInterimTask.withLock { $0?.task.cancel(); $0 = nil }
        session = nil
    }

    func processStreamingSamples(_ newSamples: [Float], allowInterim: Bool = true) async throws -> StreamingProgressUpdate? {
        guard var active = session, let vadEngine else { return nil }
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

            let prob = try vadEngine.feed(frame: frame, state: &active.vadState)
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
            let omlxBaseURL = active.omlxBaseURL
            let modelID = active.modelID
            let forcedLanguage = active.forcedLanguage
            let preparedSegment = prepareSamplesForASR(readySegment, normalize: active.normalizeAudio)
            session = active

            let res = try await omlxClient.transcribe(
                samples: preparedSegment,
                baseURL: omlxBaseURL,
                modelID: modelID,
                context: ctx,
                forcedLanguage: forcedLanguage
            )
            guard let latest = session, latest.id == sessionID else { return nil }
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
                let omlxBaseURL = active.omlxBaseURL
                let modelID = active.modelID
                let forcedLanguage = active.forcedLanguage
                let preparedLive = prepareSamplesForASR(liveSamples, normalize: active.normalizeAudio)
                session = active

                let res = await runCancellableRemoteInterim(
                    samples: preparedLive,
                    baseURL: omlxBaseURL,
                    modelID: modelID,
                    context: ctx,
                    forcedLanguage: forcedLanguage,
                    trailingSilenceFramesAtStart: trailingSilenceAtStart
                )
                guard let latest = session, latest.id == sessionID else { return nil }
                active = latest

                if !res.wasCancelled {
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

    func finishStreamingSession(
        remainingSamples: [Float],
        fullRecordingSamples: [Float]? = nil
    ) async throws -> ASRResult {
        if let remoteInterim = activeRemoteInterimTask.withLock({ $0 }) {
            if Self.shouldCancelInFlightInterimOnRelease(trailingSilenceFramesAtStart: remoteInterim.trailingSilenceFramesAtStart) {
                remoteInterim.task.cancel()
            }
            _ = await remoteInterim.task.value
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
        if !active.pendingSamples.isEmpty, let vadEngine {
            var padded = active.pendingSamples
            padded.append(contentsOf: repeatElement(Float(0), count: frameSize - padded.count))
            let prob = try vadEngine.feed(frame: padded, state: &active.vadState)
            if let readySegment = active.chunker.push(frame: padded, speechProbability: prob) {
                let ctx = contextualPrompt(base: active.baseContext, priorTexts: active.completedTexts)
                let preparedSegment = prepareSamplesForASR(readySegment, normalize: active.normalizeAudio)
                let res = try await omlxClient.transcribe(
                    samples: preparedSegment,
                    baseURL: active.omlxBaseURL,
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
        let trailingSilenceFrames = active.chunker.trailingSilenceFrames
        let canReuseInterim = Self.canReuseSilenceVerifiedInterim(
            rawInterimText: active.rawInterimText,
            currentTrailingSilenceFrames: trailingSilenceFrames,
            currentSpeechFrames: active.chunker.bufferedSpeechFrameCount,
            lastInterimSpeechFrames: active.lastInterimSpeechFrames,
            lastInterimTrailingSilenceFrames: active.lastInterimTrailingSilenceFrames
        )

        let tailSegment = active.chunker.flush()
        if let full = fullRecordingSamples,
           Self.shouldReconcileSplitRecordingWithFullPass(
               completedSegmentCount: active.completedTexts.count,
               fullRecordingSampleCount: full.count
           ) {
            let trimThreshold: Float = active.normalizeAudio ? 0.008 : 0.003
            let outerTrimmed = AudioProcessing.trimSilence(
                samples: full,
                sampleRate: 16_000,
                threshold: trimThreshold,
                padMs: 250
            )
            var reconciledSamples = outerTrimmed.isEmpty ? full : outerTrimmed
            if trailingSilenceFrames < Self.tailReuseMinInterimSilenceFrames {
                reconciledSamples.append(contentsOf: repeatElement(Float(0), count: Self.finalTailSilencePadSamples))
            }
            let preparedFull = prepareSamplesForASR(reconciledSamples, normalize: active.normalizeAudio)
            let res = try await omlxClient.transcribe(
                samples: preparedFull,
                baseURL: active.omlxBaseURL,
                modelID: active.modelID,
                context: active.baseContext,
                forcedLanguage: active.forcedLanguage
            )
            tailMs = res.elapsedMs
            active.totalAsrMs += res.elapsedMs
            if let tailSegment, !tailSegment.isEmpty {
                active.totalSpeechSamples += tailSegment.count
            }
            if !res.text.isEmpty {
                active.completedTexts = [res.text]
                if let lang = res.language {
                    active.detectedLanguage = lang
                }
            } else if let tailSegment, !tailSegment.isEmpty, canReuseInterim {
                active.completedTexts.append(active.rawInterimText)
            }
        } else if let tailSegment, !tailSegment.isEmpty {
            if canReuseInterim {
                // SileroVAD confirmed >=160ms trailing silence AND zero new voiced frames since an
                // interim pass that already included >=96ms trailing silence — safe 0ms tail reuse.
                active.totalSpeechSamples += tailSegment.count
                active.completedTexts.append(active.rawInterimText)
            } else {
                let useFullRecording = fullRecordingSamples.map {
                    Self.shouldUseFullRecordingForFinalPass(
                        completedSegmentCount: active.completedTexts.count,
                        fullRecordingSampleCount: $0.count,
                        tailSegmentSampleCount: tailSegment.count
                    )
                } ?? false
                var finalSamples = (useFullRecording ? fullRecordingSamples : nil) ?? tailSegment
                // Append a 150ms trailing silence cushion only when the user released mid-speech
                // (<96ms natural trailing silence); otherwise preserve the recording's natural room tail.
                if trailingSilenceFrames < Self.tailReuseMinInterimSilenceFrames {
                    finalSamples.append(contentsOf: repeatElement(Float(0), count: Self.finalTailSilencePadSamples))
                }
                let preparedFinal = prepareSamplesForASR(finalSamples, normalize: active.normalizeAudio)

                let ctx = contextualPrompt(base: active.baseContext, priorTexts: active.completedTexts)
                let res = try await omlxClient.transcribe(
                    samples: preparedFinal,
                    baseURL: active.omlxBaseURL,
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

    // MARK: - Helpers

    private func runCancellableRemoteInterim(
        samples: [Float],
        baseURL: String,
        modelID: String,
        context: String,
        forcedLanguage: String?,
        trailingSilenceFramesAtStart: Int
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
        let inFlight = InFlightRemoteInterim(task: task, trailingSilenceFramesAtStart: trailingSilenceFramesAtStart)
        activeRemoteInterimTask.withLock { $0 = inFlight }
        if releasePending.withLock({ $0 }),
           Self.shouldCancelInFlightInterimOnRelease(trailingSilenceFramesAtStart: trailingSilenceFramesAtStart) {
            task.cancel()
        }
        let result = await task.value
        activeRemoteInterimTask.withLock { current in
            if current?.task == task {
                current = nil
            }
        }
        return result
    }

    private func prepareSamplesForASR(_ samples: [Float], normalize: Bool) -> [Float] {
        normalize ? AudioProcessing.normalizeForASR(samples: samples) : samples
    }

    private func contextualPrompt(base: String, priorTexts: [String]) -> String {
        guard let last = priorTexts.last, !last.isEmpty else { return base }
        let tail = String(last.suffix(80))
        if base.isEmpty {
            return tail
        }
        return "\(base)\n\(tail)"
    }

    private static func interimNewSamplesThreshold(forLiveSampleCount count: Int) -> Int {
        if count < 64_000 {          // < 4.0 s
            return interimFastNewSamples
        } else if count < 128_000 {  // 4.0-8.0 s
            return interimMediumNewSamples
        }
        return interimLongNewSamples
    }
}
