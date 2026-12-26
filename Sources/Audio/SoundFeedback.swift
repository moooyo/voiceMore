import AppKit
import Foundation

enum SoundFeedbackEvent: CaseIterable, Sendable {
    case recordingStart
    case recordingLocked
    case recordingCommit
    case recordingCancel
    case error
}

/// Synthesizes soft, low-latency WAV chimes played via NSSound so audio feedback works consistently
/// across macOS versions without external sound file dependencies.
enum SoundFeedback {
    private struct ToneSegment {
        let startFrequency: Double
        let endFrequency: Double
        let durationSeconds: Double
        let amplitude: Double
        let silenceAfterSeconds: Double
    }

    private static let sampleRate = 44_100
    private static let wavCache: [SoundFeedbackEvent: Data] = {
        var cache: [SoundFeedbackEvent: Data] = [:]
        for event in SoundFeedbackEvent.allCases {
            cache[event] = generateWAVData(for: event)
        }
        return cache
    }()

    @MainActor
    private static var activeSounds: [NSSound] = []

    @MainActor
    static func play(_ event: SoundFeedbackEvent, enabled: Bool) {
        guard enabled else { return }
        if ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil {
            return
        }
        guard let data = wavCache[event], let sound = NSSound(data: data) else { return }
        // Retain playing sounds briefly until finished so ARC doesn't truncate playback.
        activeSounds.removeAll { !$0.isPlaying }
        activeSounds.append(sound)
        sound.play()
    }

    static func generateWAVData(for event: SoundFeedbackEvent) -> Data {
        let segments: [ToneSegment]
        switch event {
        case .recordingStart:
            segments = [
                ToneSegment(startFrequency: 520, endFrequency: 680, durationSeconds: 0.085, amplitude: 0.16, silenceAfterSeconds: 0)
            ]
        case .recordingLocked:
            segments = [
                ToneSegment(startFrequency: 620, endFrequency: 660, durationSeconds: 0.055, amplitude: 0.14, silenceAfterSeconds: 0.025),
                ToneSegment(startFrequency: 820, endFrequency: 920, durationSeconds: 0.065, amplitude: 0.16, silenceAfterSeconds: 0)
            ]
        case .recordingCommit:
            segments = [
                ToneSegment(startFrequency: 680, endFrequency: 880, durationSeconds: 0.080, amplitude: 0.15, silenceAfterSeconds: 0)
            ]
        case .recordingCancel:
            segments = [
                ToneSegment(startFrequency: 460, endFrequency: 310, durationSeconds: 0.080, amplitude: 0.14, silenceAfterSeconds: 0)
            ]
        case .error:
            segments = [
                ToneSegment(startFrequency: 320, endFrequency: 280, durationSeconds: 0.070, amplitude: 0.16, silenceAfterSeconds: 0.030),
                ToneSegment(startFrequency: 260, endFrequency: 220, durationSeconds: 0.090, amplitude: 0.16, silenceAfterSeconds: 0)
            ]
        }

        var pcmSamples: [Int16] = []
        for seg in segments {
            let count = max(1, Int(Double(sampleRate) * seg.durationSeconds))
            var phase = 0.0
            for i in 0..<count {
                let t = Double(i) / Double(count)
                let freq = seg.startFrequency + (seg.endFrequency - seg.startFrequency) * t
                phase += (2.0 * Double.pi * freq) / Double(sampleRate)
                // Smooth Hann-like attack/release envelope eliminates click artifacts.
                let envelope = sin(Double.pi * t)
                let sample = (sin(phase) * 0.85 + sin(phase * 2.0) * 0.15) * envelope * seg.amplitude
                let clamped = max(-1.0, min(1.0, sample))
                pcmSamples.append(Int16(clamped * Double(Int16.max)))
            }
            let silenceCount = Int(Double(sampleRate) * seg.silenceAfterSeconds)
            if silenceCount > 0 {
                pcmSamples.append(contentsOf: repeatElement(Int16(0), count: silenceCount))
            }
        }

        return encodeMono16BitWAV(samples: pcmSamples, sampleRate: sampleRate)
    }

    private static func encodeMono16BitWAV(samples: [Int16], sampleRate: Int) -> Data {
        let dataByteCount = UInt32(samples.count * MemoryLayout<Int16>.size)
        let riffChunkSize = UInt32(36) + dataByteCount
        let byteRate = UInt32(sampleRate * 2)

        var data = Data()
        data.reserveCapacity(44 + Int(dataByteCount))

        func appendASCII(_ str: String) {
            data.append(contentsOf: str.utf8)
        }
        func appendLE<T: FixedWidthInteger>(_ value: T) {
            var le = value.littleEndian
            withUnsafeBytes(of: &le) { data.append(contentsOf: $0) }
        }

        appendASCII("RIFF")
        appendLE(riffChunkSize)
        appendASCII("WAVE")
        appendASCII("fmt ")
        appendLE(UInt32(16))          // PCM header size
        appendLE(UInt16(1))           // PCM format
        appendLE(UInt16(1))           // Mono
        appendLE(UInt32(sampleRate))
        appendLE(byteRate)
        appendLE(UInt16(2))           // Block align
        appendLE(UInt16(16))          // Bits per sample
        appendASCII("data")
        appendLE(dataByteCount)

        for sample in samples {
            appendLE(sample)
        }
        return data
    }
}
