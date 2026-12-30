import Foundation

/// Stateful frame-by-frame speech chunker driven by Silero VAD probabilities (512 samples = 32 ms @ 16 kHz).
/// Emits completed speech segments on natural pauses so ASR runs in the background while the user keeps talking.
struct StreamingVADChunker: Sendable {
    struct Config: Sendable {
        var sampleRate: Int = 16_000
        var frameSize: Int = 512
        var speechThreshold: Float = 0.50
        var preRollFrames: Int = 12         // ~384 ms before speech onset
        var trailingPadFrames: Int = 5      // ~160 ms after speech ends
        var minSpeechFrames: Int = 5        // ~160 ms minimum valid speech
        var minCommitSpeechFrames: Int = 64 // ~2.05 s speech before mid-recording commit
        var commitSilenceFrames: Int = 50   // ~1.60 s pause triggers mid-recording commit without chopping mid-sentence thoughts
        var shortSpeechCommitSilenceFrames: Int = 62 // ~1.98 s pause commits short 0.2s–2.0s utterances cleanly
        var maxSegmentFrames: Int = 938     // ~30.0 s hard split aligned with Qwen3-ASR's native chunk window

        static let standard = Config()

        /// Lower speech probability threshold and longer pre-roll for quiet / whispered office dictation.
        static let whisper = Config(
            sampleRate: 16_000,
            frameSize: 512,
            speechThreshold: 0.28,
            preRollFrames: 14,
            trailingPadFrames: 5,
            minSpeechFrames: 4,
            minCommitSpeechFrames: 48,
            commitSilenceFrames: 50,
            shortSpeechCommitSilenceFrames: 62,
            maxSegmentFrames: 938
        )
    }

    let config: Config

    private var preRoll: [[Float]] = []
    private var currentFrames: [[Float]] = []
    private var inSpeech: Bool = false
    private var speechFrameCount: Int = 0
    private var consecutiveSilenceFrames: Int = 0

    init(config: Config = Config()) {
        self.config = config
    }

    var isCurrentlySpeaking: Bool {
        inSpeech && consecutiveSilenceFrames < 4
    }

    /// Consecutive trailing silence frames buffered after the last voiced frame in the active segment.
    var trailingSilenceFrames: Int {
        inSpeech ? consecutiveSilenceFrames : 0
    }

    /// Total voiced frames accumulated in the active uncommitted speech segment.
    var bufferedSpeechFrameCount: Int {
        inSpeech ? speechFrameCount : 0
    }

    /// Snapshot of currently buffered uncommitted speech samples for live interim ASR preview.
    /// Excludes excess trailing silence beyond `trailingPadFrames` so silence pauses never grow
    /// the interim sample count or trigger redundant MLX ASR passes.
    func currentSpeechSamples() -> [Float] {
        guard inSpeech, speechFrameCount >= config.minSpeechFrames else { return [] }
        let trimCount = max(0, consecutiveSilenceFrames - config.trailingPadFrames)
        let activeCount = max(0, currentFrames.count - trimCount)
        guard activeCount > 0 else { return [] }

        let slice = currentFrames.prefix(activeCount)
        let total = slice.reduce(0) { $0 + $1.count }
        var flattened: [Float] = []
        flattened.reserveCapacity(total)
        for frame in slice {
            flattened.append(contentsOf: frame)
        }
        return flattened
    }

    /// Feeds one 512-sample frame and its Silero VAD speech probability.
    /// Returns a finalized audio segment when a natural pause or max chunk limit is reached.
    mutating func push(frame: [Float], speechProbability: Float) -> [Float]? {
        let isSpeech = speechProbability >= config.speechThreshold

        if !inSpeech {
            if isSpeech {
                inSpeech = true
                speechFrameCount = 1
                consecutiveSilenceFrames = 0
                currentFrames = preRoll
                currentFrames.append(frame)
                preRoll.removeAll(keepingCapacity: true)
            } else {
                preRoll.append(frame)
                if preRoll.count > config.preRollFrames {
                    preRoll.removeFirst(preRoll.count - config.preRollFrames)
                }
            }
            return nil
        }

        // Currently in a speech segment
        currentFrames.append(frame)

        if isSpeech {
            speechFrameCount += 1
            consecutiveSilenceFrames = 0
        } else {
            consecutiveSilenceFrames += 1
        }

        // Hard-split marathon monologues with no pauses so latency stays bounded
        if currentFrames.count >= config.maxSegmentFrames {
            return finalizeCurrentSegment(trimExcessSilence: true)
        }

        // Natural pause detected
        if consecutiveSilenceFrames >= config.commitSilenceFrames {
            if speechFrameCount >= config.minCommitSpeechFrames {
                return finalizeCurrentSegment(trimExcessSilence: true)
            }
            if speechFrameCount < config.minSpeechFrames {
                // Short noise click / breath burst: discard cleanly
                resetCurrent()
                return nil
            }
            // Short speech (0.2s–1.0s) followed by an extended pause: commit cleanly instead of
            // accumulating silence indefinitely.
            if consecutiveSilenceFrames >= config.shortSpeechCommitSilenceFrames {
                return finalizeCurrentSegment(trimExcessSilence: true)
            }
        }

        return nil
    }

    /// Flushes any remaining speech audio when the user releases the hotkey.
    mutating func flush() -> [Float]? {
        guard inSpeech, speechFrameCount >= config.minSpeechFrames else {
            resetAll()
            return nil
        }
        let result = finalizeCurrentSegment(trimExcessSilence: true)
        preRoll.removeAll(keepingCapacity: false)
        return result
    }

    mutating func resetAll() {
        resetCurrent()
        preRoll.removeAll(keepingCapacity: false)
    }

    private mutating func finalizeCurrentSegment(trimExcessSilence: Bool) -> [Float] {
        var framesToEmit = currentFrames
        if trimExcessSilence && consecutiveSilenceFrames > config.trailingPadFrames {
            let trimCount = consecutiveSilenceFrames - config.trailingPadFrames
            if trimCount < framesToEmit.count {
                framesToEmit.removeLast(trimCount)
            }
        }
        resetCurrent()

        let totalSamples = framesToEmit.reduce(0) { $0 + $1.count }
        var flattened: [Float] = []
        flattened.reserveCapacity(totalSamples)
        for frame in framesToEmit {
            flattened.append(contentsOf: frame)
        }
        return flattened
    }

    private mutating func resetCurrent() {
        currentFrames.removeAll(keepingCapacity: true)
        inSpeech = false
        speechFrameCount = 0
        consecutiveSilenceFrames = 0
    }

    /// Joins sequentially transcribed chunk texts without awkward extra spaces inside Chinese prose.
    static func joinTranscripts(_ segments: [String]) -> String {
        let cleaned = segments
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
        guard !cleaned.isEmpty else { return "" }

        var result = cleaned[0]
        for next in cleaned.dropFirst() {
            if needsSpaceBetween(result, next) {
                result += " " + next
            } else {
                result += next
            }
        }
        return result
    }

    /// Removes tentative sentence-final punctuation from uncommitted live interim ASR text
    /// so subsequent incremental updates remain clean appends rather than delete-and-retype churn.
    static func stripUnstableInterimTrailingPunctuation(_ text: String) -> String {
        let unstableTrailing: Set<Character> = [
            "。", "，", "、", "；", "？", "！",
            ".", ",", ";", "?", "!"
        ]
        var result = text.trimmingCharacters(in: .whitespacesAndNewlines)
        while let last = result.last, unstableTrailing.contains(last) {
            result.removeLast()
        }
        return result.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private static func needsSpaceBetween(_ left: String, _ right: String) -> Bool {
        guard let lastScalar = left.unicodeScalars.last,
              let firstScalar = right.unicodeScalars.first else {
            return false
        }
        // If either side is CJK or CJK punctuation, do not insert an ASCII space.
        if isCJK(lastScalar) || isCJK(firstScalar) {
            return false
        }
        return true
    }

    private static func isCJK(_ scalar: Unicode.Scalar) -> Bool {
        switch scalar.value {
        case 0x3000...0x303F, // CJK Symbols and Punctuation
             0x3400...0x4DBF, // CJK Unified Ideographs Extension A
             0x4E00...0x9FFF, // CJK Unified Ideographs
             0xF900...0xFAFF, // CJK Compatibility Ideographs
             0xFF00...0xFFEF: // Halfwidth and Fullwidth Forms
            return true
        default:
            return false
        }
    }
}
