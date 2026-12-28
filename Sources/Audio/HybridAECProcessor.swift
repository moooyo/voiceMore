import Accelerate
import Foundation
import VoiceMoreAEC3

/// Two-stage Hybrid Residual Echo Suppressor (Hybrid RES) at 16 kHz mono:
///   Stage 1: WebRTC AEC3 pure linear adaptive filter (0–500 ms dynamic delay + 80 Hz HPF, zero consonant chewing)
///   Stage 2: Pure-Swift Accelerate DTLN-AEC 128 neural residual echo suppressor (removes loud speaker DRC nonlinearity)
///
/// Includes host-time stream synchronization, automatic external-speaker delay shifting for Stage 2,
/// and smart digital-silence bypass so clean/quiet sessions pass microphone audio through untouched.
final class HybridAECProcessor: @unchecked Sendable {
    static let sampleRate = 16_000
    static let aec3FrameSize = 160       // 10 ms at 16 kHz
    static let dtlnHopSize = 128         // 8 ms at 16 kHz
    static let dtlnLookaheadSamples = 384 // 512 - 128 overlap-add padding
    /// Reference RMS below -66 dBFS is treated as digital silence (smart bypass).
    static let silenceRMSThreshold: Float = 0.0005
    /// Keep Hybrid RES warm for 1.5 s after the last audible reference frame to avoid mid-video clicks.
    static let activeHangoverFrames = 150 // 150 * 10 ms = 1.5 s
    /// MacBook built-in speakers report ~16 ms AEC3 render buffer delay (39 ms total acoustic delay).
    private static let baselineRenderDelayMs: Int32 = 16

    private let dtlnEngine: DTLN128Engine?
    private var aec3Handle: OpaquePointer?
    private let dtlnState = DTLN128State()

    // Host-time alignment state (nanoseconds)
    private var micOriginNs: UInt64?
    private var refOriginNs: UInt64?
    private var micQueue: [Float] = []
    private var micReadIndex = 0
    private var refQueue: [Float] = []
    private var refReadIndex = 0
    private var alignmentApplied = false

    // Stage 1 -> Stage 2 staging queues
    private var linearQueue: [Float] = []
    private var linearReadIndex = 0
    private var stage2RefQueue: [Float] = []
    private var stage2RefReadIndex = 0
    private var stage2DelayLine: [Float] = []
    private var stage2DelayLineIndex = 0
    private var currentExtraDelaySamples = 0
    private var dtlnPrimed = false
    private var dtlnDiscardRemaining = 0

    // Smart silence bypass tracking
    private var hasSeenAudibleRef = false
    private var hangoverFramesRemaining = 0
    private var totalFedToPipeline = 0
    private var totalEmittedFromPipeline = 0

    // Reusable 10 ms / 8 ms scratch buffers
    private var aec3OutFrame = [Float](repeating: 0, count: aec3FrameSize)
    private var dtlnOutHop = [Float](repeating: 0, count: dtlnHopSize)

    init(dtlnEngine: DTLN128Engine?) {
        self.dtlnEngine = dtlnEngine
        self.aec3Handle = voicemore_aec3_create()
        micQueue.reserveCapacity(16_000)
        refQueue.reserveCapacity(16_000)
        linearQueue.reserveCapacity(4096)
        stage2RefQueue.reserveCapacity(4096)
    }

    deinit {
        if let handle = aec3Handle {
            voicemore_aec3_destroy(handle)
            aec3Handle = nil
        }
    }

    /// Appends a timestamped 16 kHz mono far-end reference chunk from `SystemAudioTap`.
    func pushReference(samples: [Float], startHostNs: UInt64) {
        guard !samples.isEmpty else { return }
        if refOriginNs == nil {
            refOriginNs = startHostNs
        }
        refQueue.append(contentsOf: samples)
        applyInitialAlignmentIfReady()
    }

    /// Appends a timestamped 16 kHz mono microphone chunk and returns all newly cleaned 16 kHz samples.
    func pushMicrophoneAndProcess(samples: [Float], startHostNs: UInt64) -> [Float] {
        guard !samples.isEmpty else { return [] }
        if micOriginNs == nil {
            micOriginNs = startHostNs
        }
        micQueue.append(contentsOf: samples)
        applyInitialAlignmentIfReady()

        // If Process Tap hasn't delivered its first frame yet and mic already accumulated > 40 ms
        // (e.g., silent tap or denied permission), emit untouched raw mic immediately.
        if refOriginNs == nil {
            let pendingMic = micQueue.count - micReadIndex
            if pendingMic >= 640 {
                let passthrough = Array(micQueue[micReadIndex..<micQueue.count])
                micQueue.removeAll(keepingCapacity: true)
                micReadIndex = 0
                return passthrough
            }
            return []
        }

        return drainAlignedPairs(allowZeroPadRef: false)
    }

    /// Flushes any remaining partial frames and DTLN overlap-add tail when recording stops.
    func flush() -> [Float] {
        // If Process Tap never delivered a frame (e.g. denied permission or ultra-short tap),
        // return all pending raw microphone samples untouched.
        if refOriginNs == nil {
            let pending = Array(micQueue[micReadIndex..<micQueue.count])
            micQueue.removeAll(keepingCapacity: false)
            micReadIndex = 0
            return pending
        }

        var output = drainAlignedPairs(allowZeroPadRef: true)

        // Flush any remaining < 160 mic samples (tail of final syllable)
        let remMic = micQueue.count - micReadIndex
        if remMic > 0 {
            var paddedMic = [Float](repeating: 0, count: Self.aec3FrameSize)
            var paddedRef = [Float](repeating: 0, count: Self.aec3FrameSize)
            for i in 0..<remMic {
                paddedMic[i] = micQueue[micReadIndex + i]
                if refReadIndex + i < refQueue.count {
                    paddedRef[i] = refQueue[refReadIndex + i]
                }
            }
            micReadIndex = micQueue.count
            refReadIndex = min(refQueue.count, refReadIndex + remMic)

            let tailProcessed = processSingle10msPair(
                micFrame: paddedMic,
                refFrame: paddedRef,
                realSampleCount: remMic
            )
            output.append(contentsOf: tailProcessed)
        }

        // Flush DTLN overlap-add look-ahead (384 samples) if DTLN was primed
        if dtlnPrimed, let dtlnEngine {
            let needed = max(0, totalFedToPipeline - totalEmittedFromPipeline)
            if needed > 0 {
                let padCount = Self.dtlnLookaheadSamples + Self.dtlnHopSize * 2
                let padZeros = [Float](repeating: 0, count: padCount)
                linearQueue.append(contentsOf: padZeros)
                stage2RefQueue.append(contentsOf: padZeros)

                var flushed = [Float]()
                flushed.reserveCapacity(needed + Self.dtlnHopSize)
                while flushed.count < needed,
                      linearReadIndex + Self.dtlnHopSize <= linearQueue.count,
                      stage2RefReadIndex + Self.dtlnHopSize <= stage2RefQueue.count {
                    linearQueue.withUnsafeBufferPointer { lPtr in
                        stage2RefQueue.withUnsafeBufferPointer { rPtr in
                            dtlnOutHop.withUnsafeMutableBufferPointer { oPtr in
                                dtlnEngine.processHop(
                                    nearHop: lPtr.baseAddress!.advanced(by: linearReadIndex),
                                    refHop: rPtr.baseAddress!.advanced(by: stage2RefReadIndex),
                                    outHop: oPtr.baseAddress!,
                                    state: dtlnState
                                )
                            }
                        }
                    }
                    linearReadIndex += Self.dtlnHopSize
                    stage2RefReadIndex += Self.dtlnHopSize
                    appendWithInitialDiscard(dtlnOutHop, to: &flushed)
                }
                let emitCount = min(needed, flushed.count)
                output.append(contentsOf: flushed.prefix(emitCount))
                totalEmittedFromPipeline += emitCount
            }
        }

        compactQueues()
        return output
    }

    /// Synchronous helper for deterministic unit tests and offline evaluation.
    func processOffline(mic: [Float], ref: [Float]) -> [Float] {
        let count = min(mic.count, ref.count)
        guard count > 0 else { return [] }
        pushReference(samples: Array(ref.prefix(count)), startHostNs: 1_000_000)
        var out = pushMicrophoneAndProcess(samples: Array(mic.prefix(count)), startHostNs: 1_000_000)
        out.append(contentsOf: flush())
        return Array(out.prefix(count))
    }

    // MARK: - Private Pipeline

    private func applyInitialAlignmentIfReady() {
        guard !alignmentApplied, let mNs = micOriginNs, let rNs = refOriginNs else { return }
        alignmentApplied = true

        // Align stream origins using exact CoreAudio host timestamps (16 kHz = 16 samples/ms).
        if mNs > rNs {
            let deltaNs = mNs - rNs
            let shiftSamples = Int((Double(deltaNs) * Double(Self.sampleRate) / 1e9).rounded())
            if shiftSamples > 0 {
                if shiftSamples < refQueue.count - refReadIndex {
                    refReadIndex += shiftSamples
                } else {
                    // Mic started significantly after ref; keep ref synced to mic start.
                    refQueue.removeAll(keepingCapacity: true)
                    refReadIndex = 0
                }
            }
        } else if rNs > mNs {
            let deltaNs = rNs - mNs
            let padSamples = min(Self.sampleRate / 2, Int((Double(deltaNs) * Double(Self.sampleRate) / 1e9).rounded()))
            if padSamples > 0 {
                // Mic started slightly before Process Tap delivered its first callback -> prepend silent ref
                refQueue.insert(contentsOf: repeatElement(Float(0), count: padSamples), at: refReadIndex)
            }
        }
    }

    private func drainAlignedPairs(allowZeroPadRef: Bool) -> [Float] {
        var emitted = [Float]()
        var micFrame = [Float](repeating: 0, count: Self.aec3FrameSize)
        var refFrame = [Float](repeating: 0, count: Self.aec3FrameSize)

        while true {
            let availMic = micQueue.count - micReadIndex
            let availRef = refQueue.count - refReadIndex
            guard availMic >= Self.aec3FrameSize else { break }

            if availRef < Self.aec3FrameSize {
                // Allow up to ~30 ms waiting for the next Process Tap callback before zero-padding
                if !allowZeroPadRef && availMic < Self.aec3FrameSize * 4 {
                    break
                }
            }

            for i in 0..<Self.aec3FrameSize {
                micFrame[i] = micQueue[micReadIndex + i]
                refFrame[i] = (refReadIndex + i < refQueue.count) ? refQueue[refReadIndex + i] : 0
            }
            micReadIndex += Self.aec3FrameSize
            refReadIndex = min(refQueue.count, refReadIndex + Self.aec3FrameSize)

            let cleaned = processSingle10msPair(micFrame: micFrame, refFrame: refFrame)
            emitted.append(contentsOf: cleaned)
        }

        compactQueues()
        return emitted
    }

    private func processSingle10msPair(
        micFrame: [Float],
        refFrame: [Float],
        realSampleCount: Int = aec3FrameSize
    ) -> [Float] {
        // Measure reference RMS for smart digital-silence bypass
        var refRMS: Float = 0
        vDSP_rmsqv(refFrame, 1, &refRMS, vDSP_Length(Self.aec3FrameSize))

        if refRMS >= Self.silenceRMSThreshold {
            hasSeenAudibleRef = true
            hangoverFramesRemaining = Self.activeHangoverFrames
        } else if hangoverFramesRemaining > 0 {
            hangoverFramesRemaining -= 1
        }

        // Smart bypass: if no audible speaker audio has played yet, pass raw mic through untouched.
        guard hasSeenAudibleRef else {
            return realSampleCount == Self.aec3FrameSize ? micFrame : Array(micFrame.prefix(realSampleCount))
        }

        // Stage 1: WebRTC AEC3 pure linear echo cancellation
        var delayMs: Int32 = Self.baselineRenderDelayMs
        if let handle = aec3Handle {
            delayMs = micFrame.withUnsafeBufferPointer { mPtr in
                refFrame.withUnsafeBufferPointer { rPtr in
                    aec3OutFrame.withUnsafeMutableBufferPointer { oPtr in
                        voicemore_aec3_process_frame(handle, rPtr.baseAddress!, mPtr.baseAddress!, oPtr.baseAddress!)
                    }
                }
            }
        } else {
            aec3OutFrame = micFrame
        }

        // If DTLN-128 weights failed to load, degrade gracefully to Stage-1 linear output
        guard let dtlnEngine else {
            return realSampleCount == Self.aec3FrameSize ? aec3OutFrame : Array(aec3OutFrame.prefix(realSampleCount))
        }

        // Align Stage-2 reference if external speakers introduce > 12 ms extra render buffer delay
        let extraDelayMs = max(0, delayMs - Self.baselineRenderDelayMs)
        let targetExtraSamples = extraDelayMs > 12 ? min(Self.sampleRate / 2, Int(extraDelayMs) * 16) : 0
        let delayedRef = applyStage2RefDelay(refFrame, extraDelaySamples: targetExtraSamples)

        if !dtlnPrimed {
            dtlnPrimed = true
            // Match DTLN offline zero-padding (384 leading zeros -> discard first 384 emitted samples)
            linearQueue.append(contentsOf: repeatElement(Float(0), count: Self.dtlnLookaheadSamples))
            stage2RefQueue.append(contentsOf: repeatElement(Float(0), count: Self.dtlnLookaheadSamples))
            dtlnDiscardRemaining = Self.dtlnLookaheadSamples
        }

        linearQueue.append(contentsOf: aec3OutFrame.prefix(realSampleCount))
        stage2RefQueue.append(contentsOf: delayedRef.prefix(realSampleCount))
        totalFedToPipeline += realSampleCount

        var output = [Float]()
        while (linearQueue.count - linearReadIndex) >= Self.dtlnHopSize,
              (stage2RefQueue.count - stage2RefReadIndex) >= Self.dtlnHopSize {
            linearQueue.withUnsafeBufferPointer { lPtr in
                stage2RefQueue.withUnsafeBufferPointer { rPtr in
                    dtlnOutHop.withUnsafeMutableBufferPointer { oPtr in
                        dtlnEngine.processHop(
                            nearHop: lPtr.baseAddress!.advanced(by: linearReadIndex),
                            refHop: rPtr.baseAddress!.advanced(by: stage2RefReadIndex),
                            outHop: oPtr.baseAddress!,
                            state: dtlnState
                        )
                    }
                }
            }
            linearReadIndex += Self.dtlnHopSize
            stage2RefReadIndex += Self.dtlnHopSize
            appendWithInitialDiscard(dtlnOutHop, to: &output)
        }

        let maxAllowed = max(0, totalFedToPipeline - totalEmittedFromPipeline)
        if output.count > maxAllowed {
            output = Array(output.prefix(maxAllowed))
        }
        totalEmittedFromPipeline += output.count
        return output
    }

    private func applyStage2RefDelay(_ frame: [Float], extraDelaySamples: Int) -> [Float] {
        guard extraDelaySamples > 0 else {
            if currentExtraDelaySamples != 0 {
                currentExtraDelaySamples = 0
                stage2DelayLine.removeAll(keepingCapacity: true)
                stage2DelayLineIndex = 0
            }
            return frame
        }
        if extraDelaySamples != currentExtraDelaySamples {
            currentExtraDelaySamples = extraDelaySamples
            stage2DelayLine = [Float](repeating: 0, count: extraDelaySamples)
            stage2DelayLineIndex = 0
        }
        var out = [Float](repeating: 0, count: frame.count)
        let cap = stage2DelayLine.count
        for i in 0..<frame.count {
            out[i] = stage2DelayLine[stage2DelayLineIndex]
            stage2DelayLine[stage2DelayLineIndex] = frame[i]
            stage2DelayLineIndex += 1
            if stage2DelayLineIndex == cap { stage2DelayLineIndex = 0 }
        }
        return out
    }

    private func appendWithInitialDiscard(_ hop: [Float], to output: inout [Float]) {
        if dtlnDiscardRemaining >= hop.count {
            dtlnDiscardRemaining -= hop.count
            return
        }
        if dtlnDiscardRemaining > 0 {
            output.append(contentsOf: hop[dtlnDiscardRemaining...])
            dtlnDiscardRemaining = 0
            return
        }
        output.append(contentsOf: hop)
    }

    private func compactQueues() {
        if micReadIndex > 4096 {
            micQueue.removeFirst(micReadIndex)
            micReadIndex = 0
        }
        if refReadIndex > 4096 {
            refQueue.removeFirst(refReadIndex)
            refReadIndex = 0
        }
        if linearReadIndex > 2048 {
            linearQueue.removeFirst(linearReadIndex)
            linearReadIndex = 0
        }
        if stage2RefReadIndex > 2048 {
            stage2RefQueue.removeFirst(stage2RefReadIndex)
            stage2RefReadIndex = 0
        }
    }
}
