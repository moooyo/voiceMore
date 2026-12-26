import AVFoundation
import Foundation

enum AudioProcessing {
    /// Trims leading and trailing silence below `threshold` RMS while keeping `padMs` padding.
    static func trimSilence(
        samples: [Float],
        sampleRate: Int = 16_000,
        threshold: Float = 0.008,
        windowMs: Int = 20,
        padMs: Int = 120
    ) -> [Float] {
        guard !samples.isEmpty else { return [] }
        let windowSize = max(1, sampleRate * windowMs / 1000)
        let padSamples = sampleRate * padMs / 1000

        var firstSpeechIndex: Int?
        var lastSpeechIndex: Int?

        var offset = 0
        while offset < samples.count {
            let end = min(offset + windowSize, samples.count)
            var sumSq: Float = 0
            for i in offset..<end {
                let s = samples[i]
                sumSq += s * s
            }
            let rms = sqrt(sumSq / Float(end - offset))
            if rms >= threshold {
                if firstSpeechIndex == nil {
                    firstSpeechIndex = offset
                }
                lastSpeechIndex = end
            }
            offset = end
        }

        guard let start = firstSpeechIndex, let end = lastSpeechIndex else {
            return []
        }

        let paddedStart = max(0, start - padSamples)
        let paddedEnd = min(samples.count, end + padSamples)
        return Array(samples[paddedStart..<paddedEnd])
    }

    static func computeNormalizedLevel(samples: UnsafeBufferPointer<Float>) -> Float {
        guard !samples.isEmpty else { return 0 }
        var sumSq: Float = 0
        for s in samples {
            sumSq += s * s
        }
        let rms = sqrt(sumSq / Float(samples.count))
        // Convert to perceptual 0...1 bar height (-50 dB to -8 dB)
        let db = 20 * log10(max(rms, 1e-6))
        let normalized = (db + 50) / 42
        return min(max(normalized, 0), 1)
    }
}

struct RecordedAudio: Sendable {
    let samples: [Float]
    let sampleRate: Int
    let durationSeconds: Double
}

enum AudioRecorderError: Error, LocalizedError {
    case invalidInputFormat
    case converterCreationFailed

    var errorDescription: String? {
        switch self {
        case .invalidInputFormat: String(localized: "No valid audio input format available.")
        case .converterCreationFailed: String(localized: "Failed to create 16 kHz mono audio converter.")
        }
    }
}

final class AudioRecorder: @unchecked Sendable {
    static let targetSampleRate: Double = 16_000

    private let engine = AVAudioEngine()
    private let lock = NSLock()
    private var samples: [Float] = []
    private var drainedCount: Int = 0
    private var isRecording = false
    private var converter: AVAudioConverter?
    private var targetFormat: AVAudioFormat?
    private var levelHandler: (@Sendable (Float) -> Void)?

    func start(onLevel: @escaping @Sendable (Float) -> Void) throws {
        stopAndDiscard()

        let inputNode = engine.inputNode
        let inputFormat = inputNode.outputFormat(forBus: 0)
        guard inputFormat.sampleRate > 0, inputFormat.channelCount > 0 else {
            throw AudioRecorderError.invalidInputFormat
        }

        guard let target = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: Self.targetSampleRate,
            channels: 1,
            interleaved: false
        ), let conv = AVAudioConverter(from: inputFormat, to: target) else {
            throw AudioRecorderError.converterCreationFailed
        }

        lock.withLock {
            self.samples.removeAll(keepingCapacity: true)
            self.samples.reserveCapacity(Int(Self.targetSampleRate * 15))
            self.drainedCount = 0
            self.isRecording = true
            self.converter = conv
            self.targetFormat = target
            self.levelHandler = onLevel
        }

        inputNode.installTap(onBus: 0, bufferSize: 1024, format: inputFormat) { [weak self] buffer, _ in
            self?.handleInputBuffer(buffer)
        }

        engine.prepare()
        try engine.start()
    }

    /// Incrementally returns newly captured 16 kHz mono samples since the previous drain call.
    func drainNewSamples() -> [Float] {
        lock.withLock {
            guard drainedCount < samples.count else { return [] }
            let slice = Array(samples[drainedCount..<samples.count])
            drainedCount = samples.count
            return slice
        }
    }

    /// Stops recording and returns any undrained tail samples alongside total captured duration.
    func stopAndDrainRemaining() -> (remainingSamples: [Float], totalDurationSeconds: Double) {
        engine.inputNode.removeTap(onBus: 0)
        engine.stop()

        return lock.withLock {
            isRecording = false
            converter = nil
            targetFormat = nil
            levelHandler = nil
            let totalDuration = Double(samples.count) / Self.targetSampleRate
            let tail: [Float]
            if drainedCount < samples.count {
                tail = Array(samples[drainedCount..<samples.count])
            } else {
                tail = []
            }
            samples.removeAll(keepingCapacity: false)
            drainedCount = 0
            return (tail, totalDuration)
        }
    }

    func stop() -> RecordedAudio {
        engine.inputNode.removeTap(onBus: 0)
        engine.stop()

        let rawSamples: [Float] = lock.withLock {
            isRecording = false
            converter = nil
            targetFormat = nil
            levelHandler = nil
            let copy = samples
            samples.removeAll(keepingCapacity: false)
            drainedCount = 0
            return copy
        }

        let trimmed = AudioProcessing.trimSilence(samples: rawSamples, sampleRate: Int(Self.targetSampleRate))
        let duration = Double(trimmed.count) / Self.targetSampleRate
        return RecordedAudio(samples: trimmed, sampleRate: Int(Self.targetSampleRate), durationSeconds: duration)
    }

    func stopAndDiscard() {
        engine.inputNode.removeTap(onBus: 0)
        if engine.isRunning {
            engine.stop()
        }
        lock.withLock {
            isRecording = false
            converter = nil
            targetFormat = nil
            levelHandler = nil
            samples.removeAll(keepingCapacity: false)
            drainedCount = 0
        }
    }

    private func handleInputBuffer(_ buffer: AVAudioPCMBuffer) {
        let (conv, target, handler): (AVAudioConverter?, AVAudioFormat?, (@Sendable (Float) -> Void)?) = lock.withLock {
            guard isRecording else { return (nil, nil, nil) }
            return (converter, targetFormat, levelHandler)
        }
        guard let conv, let target else { return }

        let ratio = target.sampleRate / buffer.format.sampleRate
        let outFrames = AVAudioFrameCount(ceil(Double(buffer.frameLength) * ratio)) + 16
        guard let outBuffer = AVAudioPCMBuffer(pcmFormat: target, frameCapacity: outFrames) else { return }

        var error: NSError?
        var consumed = false
        let status = conv.convert(to: outBuffer, error: &error) { _, outStatus in
            if consumed {
                outStatus.pointee = .noDataNow
                return nil
            }
            consumed = true
            outStatus.pointee = .haveData
            return buffer
        }

        guard status != .error, error == nil, outBuffer.frameLength > 0,
              let channelData = outBuffer.floatChannelData?[0] else {
            return
        }

        let count = Int(outBuffer.frameLength)
        let ptr = UnsafeBufferPointer(start: channelData, count: count)
        let level = AudioProcessing.computeNormalizedLevel(samples: ptr)

        lock.withLock {
            guard isRecording else { return }
            samples.append(contentsOf: ptr)
        }
        handler?(level)
    }
}
