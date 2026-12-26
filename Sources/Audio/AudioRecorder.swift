import AudioToolbox
import AVFoundation
import CoreAudio
import Foundation

struct AudioCaptureConfig: Equatable, Sendable {
    var deviceUID: String = ""
    var backgroundAudioMode: BackgroundAudioProcessingMode = .raw
    var whisperMode: Bool = false
}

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

    /// Boosts quiet / whispered speech by `gain` (~+12 dB default) with smooth tanh soft-limiting
    /// so whispers reach clear ASR amplitude without harsh digital clipping.
    static func applyWhisperGain(samples: inout [Float], gain: Float = 4.0) {
        guard gain > 1.0 else { return }
        for i in samples.indices {
            samples[i] = tanh(samples[i] * gain)
        }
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

    private let lock = NSLock()
    private var engine: AVAudioEngine?
    private var samples: [Float] = []
    private var drainedCount: Int = 0
    private var isRecording = false
    private var activeWhisperMode = false
    private var activeVoiceProcessing = false
    private var converter: AVAudioConverter?
    private var monoDownmixFormat: AVAudioFormat?
    private var targetFormat: AVAudioFormat?
    private var levelHandler: (@Sendable (Float) -> Void)?

    var isVoiceProcessingActive: Bool {
        lock.withLock { activeVoiceProcessing }
    }

    func start(
        config: AudioCaptureConfig = AudioCaptureConfig(),
        onLevel: @escaping @Sendable (Float) -> Void
    ) throws {
        stopAndDiscard()

        let newEngine = AVAudioEngine()
        let inputNode = newEngine.inputNode
        let requestedDeviceID = AudioDeviceManager.deviceID(forUID: config.deviceUID)

        var vpioEnabled = false
        if config.backgroundAudioMode == .voiceProcessing {
            do {
                try inputNode.setVoiceProcessingEnabled(true)
                // Disable telephony AGC so fast quiet consonants (e.g. sh/r/f) are not compressed away.
                inputNode.isVoiceProcessingAGCEnabled = false
                inputNode.voiceProcessingOtherAudioDuckingConfiguration = AVAudioVoiceProcessingOtherAudioDuckingConfiguration(
                    enableAdvancedDucking: false,
                    duckingLevel: .min
                )
                vpioEnabled = true
            } catch {
                // Fall back cleanly to raw HAL input if VPIO cannot attach to the active hardware route.
                vpioEnabled = false
            }
        }

        if let deviceID = requestedDeviceID {
            let applied = applyInputDevice(deviceID, to: inputNode)
            if !applied && vpioEnabled {
                // Some external / aggregate devices reject device switching on VoiceProcessingIO;
                // fall back to standard HAL unit so the user's explicit microphone selection works.
                try? inputNode.setVoiceProcessingEnabled(false)
                vpioEnabled = false
                _ = applyInputDevice(deviceID, to: inputNode)
            }
        }

        let inputFormat = inputNode.outputFormat(forBus: 0)
        guard inputFormat.sampleRate > 0, inputFormat.channelCount > 0 else {
            throw AudioRecorderError.invalidInputFormat
        }

        guard let target = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: Self.targetSampleRate,
            channels: 1,
            interleaved: false
        ) else {
            throw AudioRecorderError.converterCreationFailed
        }

        // If hardware or VPIO presents >1 channel without a standard layout, downmix to mono Float32 first
        // so AVAudioConverter always constructs cleanly across multi-channel interfaces and Mac mic arrays.
        let directConverter = inputFormat.channelCount == 1
            ? AVAudioConverter(from: inputFormat, to: target)
            : nil

        let converterToUse: AVAudioConverter
        let downmixFormat: AVAudioFormat?
        if let directConverter {
            converterToUse = directConverter
            downmixFormat = nil
        } else {
            guard let mono = AVAudioFormat(
                commonFormat: .pcmFormatFloat32,
                sampleRate: inputFormat.sampleRate,
                channels: 1,
                interleaved: false
            ), let monoConv = AVAudioConverter(from: mono, to: target) else {
                throw AudioRecorderError.converterCreationFailed
            }
            converterToUse = monoConv
            downmixFormat = mono
        }

        lock.withLock {
            self.engine = newEngine
            self.samples.removeAll(keepingCapacity: true)
            self.samples.reserveCapacity(Int(Self.targetSampleRate * 15))
            self.drainedCount = 0
            self.isRecording = true
            self.activeWhisperMode = config.whisperMode
            self.activeVoiceProcessing = vpioEnabled
            self.converter = converterToUse
            self.monoDownmixFormat = downmixFormat
            self.targetFormat = target
            self.levelHandler = onLevel
        }

        inputNode.installTap(onBus: 0, bufferSize: 1024, format: inputFormat) { [weak self] buffer, _ in
            self?.handleInputBuffer(buffer)
        }

        newEngine.prepare()
        do {
            try newEngine.start()
        } catch {
            stopAndDiscard()
            throw error
        }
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

    /// Stops recording and returns any undrained tail samples alongside the full captured buffer and duration.
    func stopAndDrainRemaining() -> (remainingSamples: [Float], allSamples: [Float], totalDurationSeconds: Double) {
        tearDownEngine()

        return lock.withLock {
            isRecording = false
            activeVoiceProcessing = false
            converter = nil
            monoDownmixFormat = nil
            targetFormat = nil
            levelHandler = nil
            let totalDuration = Double(samples.count) / Self.targetSampleRate
            let allCopy = samples
            let tail: [Float]
            if drainedCount < samples.count {
                tail = Array(samples[drainedCount..<samples.count])
            } else {
                tail = []
            }
            samples.removeAll(keepingCapacity: false)
            drainedCount = 0
            return (tail, allCopy, totalDuration)
        }
    }

    func stop() -> RecordedAudio {
        tearDownEngine()

        let (rawSamples, whisper): ([Float], Bool) = lock.withLock {
            isRecording = false
            activeVoiceProcessing = false
            converter = nil
            monoDownmixFormat = nil
            targetFormat = nil
            levelHandler = nil
            let copy = samples
            let wasWhisper = activeWhisperMode
            samples.removeAll(keepingCapacity: false)
            drainedCount = 0
            return (copy, wasWhisper)
        }

        let threshold: Float = whisper ? 0.003 : 0.008
        let trimmed = AudioProcessing.trimSilence(
            samples: rawSamples,
            sampleRate: Int(Self.targetSampleRate),
            threshold: threshold
        )
        let duration = Double(trimmed.count) / Self.targetSampleRate
        return RecordedAudio(samples: trimmed, sampleRate: Int(Self.targetSampleRate), durationSeconds: duration)
    }

    func stopAndDiscard() {
        tearDownEngine()
        lock.withLock {
            isRecording = false
            activeVoiceProcessing = false
            converter = nil
            monoDownmixFormat = nil
            targetFormat = nil
            levelHandler = nil
            samples.removeAll(keepingCapacity: false)
            drainedCount = 0
        }
    }

    // MARK: - Private Helpers

    private func tearDownEngine() {
        let currentEngine: AVAudioEngine? = lock.withLock {
            let eng = engine
            engine = nil
            return eng
        }
        guard let currentEngine else { return }
        currentEngine.inputNode.removeTap(onBus: 0)
        if currentEngine.isRunning {
            currentEngine.stop()
        }
    }

    private func applyInputDevice(_ deviceID: AudioDeviceID, to inputNode: AVAudioInputNode) -> Bool {
        guard let audioUnit = inputNode.audioUnit else { return false }
        var id = deviceID
        let status = AudioUnitSetProperty(
            audioUnit,
            kAudioOutputUnitProperty_CurrentDevice,
            kAudioUnitScope_Global,
            0,
            &id,
            UInt32(MemoryLayout<AudioDeviceID>.size)
        )
        return status == noErr
    }

    private func handleInputBuffer(_ buffer: AVAudioPCMBuffer) {
        let (conv, downmixFmt, target, whisper, handler): (
            AVAudioConverter?,
            AVAudioFormat?,
            AVAudioFormat?,
            Bool,
            (@Sendable (Float) -> Void)?
        ) = lock.withLock {
            guard isRecording else { return (nil, nil, nil, false, nil) }
            return (converter, monoDownmixFormat, targetFormat, activeWhisperMode, levelHandler)
        }
        guard let conv, let target else { return }

        let sourceBuffer: AVAudioPCMBuffer
        if let downmixFmt {
            guard let monoBuf = downmixToMonoFloat32(buffer, format: downmixFmt) else { return }
            sourceBuffer = monoBuf
        } else {
            sourceBuffer = buffer
        }

        let ratio = target.sampleRate / sourceBuffer.format.sampleRate
        let outFrames = AVAudioFrameCount(ceil(Double(sourceBuffer.frameLength) * ratio)) + 16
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
            return sourceBuffer
        }

        guard status != .error, error == nil, outBuffer.frameLength > 0,
              let channelData = outBuffer.floatChannelData?[0] else {
            return
        }

        let count = Int(outBuffer.frameLength)
        let level: Float
        if whisper {
            var boosted = Array(UnsafeBufferPointer(start: channelData, count: count))
            AudioProcessing.applyWhisperGain(samples: &boosted)
            level = boosted.withUnsafeBufferPointer { AudioProcessing.computeNormalizedLevel(samples: $0) }
            lock.withLock {
                guard isRecording else { return }
                samples.append(contentsOf: boosted)
            }
        } else {
            let ptr = UnsafeBufferPointer(start: channelData, count: count)
            level = AudioProcessing.computeNormalizedLevel(samples: ptr)
            lock.withLock {
                guard isRecording else { return }
                samples.append(contentsOf: ptr)
            }
        }
        handler?(level)
    }

    private func downmixToMonoFloat32(_ buffer: AVAudioPCMBuffer, format: AVAudioFormat) -> AVAudioPCMBuffer? {
        let frames = Int(buffer.frameLength)
        guard frames > 0,
              let out = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: buffer.frameLength),
              let dst = out.floatChannelData?[0] else {
            return nil
        }
        out.frameLength = buffer.frameLength

        let channels = Int(buffer.format.channelCount)
        if let floatChannels = buffer.floatChannelData {
            if buffer.format.isInterleaved {
                let src = floatChannels[0]
                let scale = 1.0 / Float(max(channels, 1))
                for i in 0..<frames {
                    var sum: Float = 0
                    let base = i * channels
                    for ch in 0..<channels {
                        sum += src[base + ch]
                    }
                    dst[i] = sum * scale
                }
            } else {
                let scale = 1.0 / Float(max(channels, 1))
                for i in 0..<frames {
                    var sum: Float = 0
                    for ch in 0..<channels {
                        sum += floatChannels[ch][i]
                    }
                    dst[i] = sum * scale
                }
            }
            return out
        }

        if let int16Channels = buffer.int16ChannelData {
            let denom = Float(Int16.max) * Float(max(channels, 1))
            if buffer.format.isInterleaved {
                let src = int16Channels[0]
                for i in 0..<frames {
                    var sum: Float = 0
                    let base = i * channels
                    for ch in 0..<channels {
                        sum += Float(src[base + ch])
                    }
                    dst[i] = sum / denom
                }
            } else {
                for i in 0..<frames {
                    var sum: Float = 0
                    for ch in 0..<channels {
                        sum += Float(int16Channels[ch][i])
                    }
                    dst[i] = sum / denom
                }
            }
            return out
        }

        return nil
    }
}
