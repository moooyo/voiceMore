import Accelerate
import AudioToolbox
import AVFoundation
import CoreAudio
import Foundation
import OSLog

struct AudioCaptureConfig: Equatable, Sendable {
    var deviceUID: String = ""
    var backgroundAudioMode: BackgroundAudioProcessingMode = .hybridAEC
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

    /// Gently boosts quiet speech toward `targetPeak` (-6 dBFS default) with linear gain capped
    /// at `maxGain` (+12 dB default), leaving silence below `minPeak` and normal/loud audio untouched.
    static func normalizeForASR(
        samples: [Float],
        minPeak: Float = 0.015,
        targetPeak: Float = 0.50,
        maxGain: Float = 4.0
    ) -> [Float] {
        guard !samples.isEmpty else { return samples }
        var peak: Float = 0
        vDSP_maxmgv(samples, 1, &peak, vDSP_Length(samples.count))
        guard peak >= minPeak else { return samples }

        var gain = min(maxGain, targetPeak / peak)
        guard gain > 1.05 else { return samples }

        var normalized = [Float](repeating: 0, count: samples.count)
        vDSP_vsmul(samples, 1, &gain, &normalized, 1, vDSP_Length(samples.count))
        return normalized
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
    /// Minimum time after hotkey release before accepting a CoreAudio tap callback as covering
    /// the final spoken syllable (accounts for ~15-25 ms ADC/HAL input pipeline latency).
    static let defaultTailDrainMinPostReleaseSeconds: Double = 0.03
    /// Upper bound on post-release drain wait (macOS AVAudioInputNode taps deliver every ~100 ms).
    static let defaultTailDrainMaxWaitSeconds: Double = 0.14

    private static let logger = Logger(subsystem: "com.voicemore.app", category: "AudioRecorder")

    private let lock = NSLock()
    private let reconfigureQueue = DispatchQueue(label: "com.voicemore.audio.reconfigure", qos: .userInitiated)
    private let aecQueue = DispatchQueue(label: "com.voicemore.audio.hybrid-aec", qos: .userInteractive)
    private let allowIdleWarmup: Bool
    private var engine: AVAudioEngine?
    private var configChangeObserver: NSObjectProtocol?
    private var idleEngine: AVAudioEngine?
    private var idleEngineDeviceUID: String = ""
    private var idleEngineObserver: NSObjectProtocol?
    private var configGeneration: UInt64 = 0
    private var activeConfig = AudioCaptureConfig()
    private var samples: [Float] = []
    private var drainedCount: Int = 0
    private var lastTapUptime: TimeInterval = 0
    private var isRecording = false
    private var activeWhisperMode = false
    private var activeHybridAEC = false
    private var sharedDTLN: DTLN128Engine?
    private var systemAudioTap: SystemAudioTap?
    private var hybridAEC: HybridAECProcessor?
    private var converter: AVAudioConverter?
    private var converterSourceFormat: AVAudioFormat?
    private var monoDownmixFormat: AVAudioFormat?
    private var targetFormat: AVAudioFormat?
    private var levelHandler: (@Sendable (Float) -> Void)?

    init(enableIdleWarmup: Bool = true) {
        self.allowIdleWarmup = enableIdleWarmup
    }

    deinit {
        stopSystemAudioTap()
        tearDownEngine(preserveForReuse: false)
        invalidateIdleEngine()
    }

    var isHybridAECActive: Bool {
        lock.withLock { activeHybridAEC }
    }

    /// Loads bundled DTLN-128 weights once off the main thread so the first speaker-echo dictation
    /// starts with zero model-load latency.
    func preloadAECModel() {
        reconfigureQueue.async { [weak self] in
            guard let self else { return }
            _ = self.resolveDTLNEngine()
        }
    }

    private func resolveDTLNEngine() -> DTLN128Engine? {
        if let existing = lock.withLock({ sharedDTLN }) {
            return existing
        }
        do {
            let loaded = try DTLN128Engine.loadBundled()
            lock.withLock {
                if sharedDTLN == nil {
                    sharedDTLN = loaded
                }
            }
            return loaded
        } catch {
            Self.logger.error("Failed to load bundled DTLN-128 weights: \(error.localizedDescription, privacy: .public)")
            return nil
        }
    }

    /// Pre-prepares a stopped raw HAL AVAudioEngine off the main thread for non-Bluetooth mics
    /// so dictation starts in ~50 ms with 0% idle CPU and zero speaker impact.
    func warmUpIfAppropriate(config: AudioCaptureConfig) {
        guard allowIdleWarmup else { return }
        reconfigureQueue.async { [weak self] in
            guard let self else { return }
            guard self.canReuseIdleEngine(for: config) else {
                self.invalidateIdleEngine()
                return
            }
            let shouldSkip: Bool = self.lock.withLock {
                self.isRecording
                    || (self.idleEngine != nil && self.idleEngineDeviceUID == config.deviceUID)
            }
            guard !shouldSkip else { return }

            let newEngine = AVAudioEngine()
            let inputNode = newEngine.inputNode
            if let deviceID = AudioDeviceManager.deviceID(forUID: config.deviceUID),
               !self.applyInputDevice(deviceID, to: inputNode) {
                return
            }
            let probeFormat = inputNode.outputFormat(forBus: 0)
            guard probeFormat.sampleRate > 0, probeFormat.channelCount > 0 else { return }

            newEngine.prepare()
            self.storeIdleEngine(newEngine, deviceUID: config.deviceUID)
        }
    }

    func invalidateIdleEngine() {
        let (staleEngine, staleObserver): (AVAudioEngine?, NSObjectProtocol?) = lock.withLock {
            let eng = idleEngine
            let obs = idleEngineObserver
            idleEngine = nil
            idleEngineDeviceUID = ""
            idleEngineObserver = nil
            return (eng, obs)
        }
        if let staleObserver {
            NotificationCenter.default.removeObserver(staleObserver)
        }
        if let staleEngine, staleEngine.isRunning {
            staleEngine.stop()
        }
    }

    /// Briefly waits after hotkey release so CoreAudio's pending ~100 ms input tap block flushes
    /// into `samples` instead of clipping the final spoken syllable.
    func waitForTailDrain(
        minPostReleaseSeconds: Double = defaultTailDrainMinPostReleaseSeconds,
        maxWaitSeconds: Double = defaultTailDrainMaxWaitSeconds
    ) async {
        let startGen: UInt64? = lock.withLock {
            isRecording ? configGeneration : nil
        }
        guard let startGen else { return }

        let releaseUptime = ProcessInfo.processInfo.systemUptime
        let minTarget = releaseUptime + minPostReleaseSeconds
        let deadline = releaseUptime + maxWaitSeconds
        while ProcessInfo.processInfo.systemUptime < deadline {
            let (stillActive, lastTap): (Bool, TimeInterval) = lock.withLock {
                (isRecording && configGeneration == startGen, lastTapUptime)
            }
            guard stillActive else { return }
            if lastTap >= minTarget {
                return
            }
            try? await Task.sleep(for: .milliseconds(15))
        }
    }

    func start(
        config: AudioCaptureConfig = AudioCaptureConfig(),
        onLevel: @escaping @Sendable (Float) -> Void
    ) throws {
        stopAndDiscard(invalidateWarmEngine: false)

        guard let target = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: Self.targetSampleRate,
            channels: 1,
            interleaved: false
        ) else {
            throw AudioRecorderError.converterCreationFailed
        }

        let gen: UInt64 = lock.withLock {
            self.configGeneration &+= 1
            self.activeConfig = config
            self.samples.removeAll(keepingCapacity: true)
            self.samples.reserveCapacity(Int(Self.targetSampleRate * 15))
            self.drainedCount = 0
            self.lastTapUptime = 0
            self.isRecording = true
            self.activeWhisperMode = config.whisperMode
            self.activeHybridAEC = false
            self.hybridAEC = nil
            self.converter = nil
            self.converterSourceFormat = nil
            self.monoDownmixFormat = nil
            self.targetFormat = target
            self.levelHandler = onLevel
            return self.configGeneration
        }

        // Smart bypass: engage read-only Process Tap + Hybrid RES only when enabled, not denied,
        // and a non-headphone speaker output is actively playing audio.
        if config.backgroundAudioMode == .hybridAEC
            && PermissionManager.systemAudioCaptureStatus() != .denied
            && AudioDeviceManager.shouldEngageSpeakerEchoCancellation() {
            startHybridAECIfAvailable(generation: gen)
        }

        do {
            try startCaptureEngine(config: config, generation: gen)
        } catch {
            stopAndDiscard(invalidateWarmEngine: true)
            throw error
        }
    }

    private func startHybridAECIfAvailable(generation: UInt64) {
        let dtln = resolveDTLNEngine()
        let processor = HybridAECProcessor(dtlnEngine: dtln)
        let tap = SystemAudioTap()
        do {
            try tap.start { [weak self, weak processor] refSamples, hostNs in
                guard let self, let processor else { return }
                self.aecQueue.async {
                    processor.pushReference(samples: refSamples, startHostNs: hostNs)
                }
            }
            let committed: Bool = lock.withLock {
                guard isRecording, configGeneration == generation else { return false }
                self.systemAudioTap = tap
                self.hybridAEC = processor
                self.activeHybridAEC = true
                return true
            }
            if !committed {
                tap.stop()
            } else {
                Self.logger.info("Hybrid RES engaged (Process Tap + AEC3 linear -> DTLN-128)")
            }
        } catch {
            tap.stop()
            Self.logger.notice("System Audio Tap unavailable, continuing with raw mic: \(error.localizedDescription, privacy: .public)")
        }
    }

    private func stopSystemAudioTap() {
        let tap: SystemAudioTap? = lock.withLock {
            let t = systemAudioTap
            systemAudioTap = nil
            return t
        }
        tap?.stop()
    }

    private func flushHybridAECIfActive(whisper: Bool) {
        let processor: HybridAECProcessor? = lock.withLock {
            let p = hybridAEC
            hybridAEC = nil
            activeHybridAEC = false
            return p
        }
        guard let processor else { return }

        // Drain all queued async chunks and flush DTLN overlap-add lookahead synchronously
        // without holding `lock`.
        var flushed = aecQueue.sync {
            processor.flush()
        }
        guard !flushed.isEmpty else { return }
        if whisper {
            AudioProcessing.applyWhisperGain(samples: &flushed)
        }
        lock.withLock {
            samples.append(contentsOf: flushed)
        }
    }

    private func startCaptureEngine(config: AudioCaptureConfig, generation: UInt64) throws {
        try attachAndStartEngine(config: config, generation: generation)
    }

    private func attachAndStartEngine(
        config: AudioCaptureConfig,
        generation: UInt64
    ) throws {
        if let warmed = takeIdleEngine(forDeviceUID: config.deviceUID) {
            do {
                try activateEngine(warmed, generation: generation, needsPrepare: false)
                return
            } catch {
                tearDownEngine(preserveForReuse: false)
            }
        }

        let newEngine = AVAudioEngine()
        let inputNode = newEngine.inputNode
        if let deviceID = AudioDeviceManager.deviceID(forUID: config.deviceUID) {
            _ = applyInputDevice(deviceID, to: inputNode)
        }

        try activateEngine(newEngine, generation: generation, needsPrepare: true)
    }

    private func activateEngine(
        _ newEngine: AVAudioEngine,
        generation: UInt64,
        needsPrepare: Bool
    ) throws {
        let inputNode = newEngine.inputNode
        let probeFormat = inputNode.outputFormat(forBus: 0)
        guard probeFormat.sampleRate > 0, probeFormat.channelCount > 0 else {
            throw AudioRecorderError.invalidInputFormat
        }

        let stillValidBeforeStart: Bool = lock.withLock {
            isRecording && configGeneration == generation
        }
        guard stillValidBeforeStart else { return }

        let observer = NotificationCenter.default.addObserver(
            forName: .AVAudioEngineConfigurationChange,
            object: newEngine,
            queue: nil
        ) { [weak self] _ in
            self?.scheduleConfigurationRecovery(forGeneration: generation)
        }

        // Pass `format: nil` so AVAudioInputNode uses its native hardware format and never
        // raises an NSException or -10868 when a custom mic or Bluetooth route changes sample rates.
        inputNode.installTap(onBus: 0, bufferSize: 1024, format: nil) { [weak self] buffer, when in
            self?.handleInputBuffer(buffer, when: when, generation: generation)
        }

        if needsPrepare {
            newEngine.prepare()
        }
        do {
            try newEngine.start()
        } catch {
            NotificationCenter.default.removeObserver(observer)
            inputNode.removeTap(onBus: 0)
            if newEngine.isRunning {
                newEngine.stop()
            }
            throw error
        }

        // Commit the started engine only if this recording generation is still active; otherwise
        // immediately stop and remove the tap so concurrent stop() never orphans a running mic.
        let committed: Bool = lock.withLock {
            guard isRecording, configGeneration == generation else { return false }
            self.engine = newEngine
            self.configChangeObserver = observer
            self.converter = nil
            self.converterSourceFormat = nil
            self.monoDownmixFormat = nil
            return true
        }
        if !committed {
            NotificationCenter.default.removeObserver(observer)
            inputNode.removeTap(onBus: 0)
            if newEngine.isRunning {
                newEngine.stop()
            }
        }
    }

    private func scheduleConfigurationRecovery(forGeneration generation: UInt64) {
        reconfigureQueue.asyncAfter(deadline: .now() + .milliseconds(120)) { [weak self] in
            guard let self else { return }
            let configToRestore: AudioCaptureConfig? = self.lock.withLock {
                guard self.isRecording, self.configGeneration == generation else { return nil }
                if let eng = self.engine, eng.isRunning {
                    return nil
                }
                return self.activeConfig
            }
            guard let configToRestore else { return }
            self.tearDownEngine(preserveForReuse: false)
            self.invalidateIdleEngine()
            try? self.startCaptureEngine(config: configToRestore, generation: generation)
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
        let wasWhisper: Bool = lock.withLock {
            configGeneration &+= 1
            isRecording = false
            return activeWhisperMode
        }
        tearDownEngine(preserveForReuse: true)
        stopSystemAudioTap()
        flushHybridAECIfActive(whisper: wasWhisper)

        return lock.withLock {
            converter = nil
            converterSourceFormat = nil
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
            lastTapUptime = 0
            return (tail, allCopy, totalDuration)
        }
    }

    func stop() -> RecordedAudio {
        let wasWhisper: Bool = lock.withLock {
            configGeneration &+= 1
            isRecording = false
            return activeWhisperMode
        }
        tearDownEngine(preserveForReuse: true)
        stopSystemAudioTap()
        flushHybridAECIfActive(whisper: wasWhisper)

        let rawSamples: [Float] = lock.withLock {
            converter = nil
            converterSourceFormat = nil
            monoDownmixFormat = nil
            targetFormat = nil
            levelHandler = nil
            let copy = samples
            samples.removeAll(keepingCapacity: false)
            drainedCount = 0
            lastTapUptime = 0
            return copy
        }

        let threshold: Float = wasWhisper ? 0.003 : 0.008
        let trimmed = AudioProcessing.trimSilence(
            samples: rawSamples,
            sampleRate: Int(Self.targetSampleRate),
            threshold: threshold
        )
        let duration = Double(trimmed.count) / Self.targetSampleRate
        return RecordedAudio(samples: trimmed, sampleRate: Int(Self.targetSampleRate), durationSeconds: duration)
    }

    func stopAndDiscard(invalidateWarmEngine: Bool = false) {
        lock.withLock {
            configGeneration &+= 1
            isRecording = false
            hybridAEC = nil
            activeHybridAEC = false
        }
        tearDownEngine(preserveForReuse: !invalidateWarmEngine)
        stopSystemAudioTap()
        if invalidateWarmEngine {
            invalidateIdleEngine()
        }
        lock.withLock {
            converter = nil
            converterSourceFormat = nil
            monoDownmixFormat = nil
            targetFormat = nil
            levelHandler = nil
            samples.removeAll(keepingCapacity: false)
            drainedCount = 0
            lastTapUptime = 0
        }
    }

    // MARK: - Private Helpers

    private func canReuseIdleEngine(for config: AudioCaptureConfig) -> Bool {
        // Both .hybridAEC and .raw use pure raw HAL input (no VPIO), so the warmed idle engine
        // always gives ~50 ms start latency with zero speaker DSP impact.
        allowIdleWarmup
            && !AudioDeviceManager.isBluetoothInputDevice(uid: config.deviceUID)
    }

    private func takeIdleEngine(forDeviceUID deviceUID: String) -> AVAudioEngine? {
        let (reused, observer): (AVAudioEngine?, NSObjectProtocol?) = lock.withLock {
            guard let eng = idleEngine, idleEngineDeviceUID == deviceUID else {
                return (nil, nil)
            }
            let obs = idleEngineObserver
            idleEngine = nil
            idleEngineDeviceUID = ""
            idleEngineObserver = nil
            return (eng, obs)
        }
        if let observer {
            NotificationCenter.default.removeObserver(observer)
        }
        return reused
    }

    private func storeIdleEngine(_ engine: AVAudioEngine, deviceUID: String) {
        let observer = NotificationCenter.default.addObserver(
            forName: .AVAudioEngineConfigurationChange,
            object: engine,
            queue: nil
        ) { [weak self] _ in
            self?.invalidateIdleEngine()
        }

        let (discardNew, oldEngine, oldObserver): (Bool, AVAudioEngine?, NSObjectProtocol?) = lock.withLock {
            if isRecording {
                return (true, nil, nil)
            }
            let prevEng = idleEngine
            let prevObs = idleEngineObserver
            idleEngine = engine
            idleEngineDeviceUID = deviceUID
            idleEngineObserver = observer
            return (false, prevEng, prevObs)
        }

        if discardNew {
            NotificationCenter.default.removeObserver(observer)
            if engine.isRunning { engine.stop() }
            return
        }
        if let oldObserver {
            NotificationCenter.default.removeObserver(oldObserver)
        }
        if let oldEngine, oldEngine.isRunning {
            oldEngine.stop()
        }
    }

    private func tearDownEngine(preserveForReuse: Bool) {
        let (currentEngine, observer, currentConfig): (AVAudioEngine?, NSObjectProtocol?, AudioCaptureConfig) = lock.withLock {
            let eng = engine
            let obs = configChangeObserver
            let cfg = activeConfig
            engine = nil
            configChangeObserver = nil
            return (eng, obs, cfg)
        }
        if let observer {
            NotificationCenter.default.removeObserver(observer)
        }
        guard let currentEngine else { return }
        currentEngine.inputNode.removeTap(onBus: 0)
        if currentEngine.isRunning {
            currentEngine.stop()
        }
        if preserveForReuse && allowIdleWarmup {
            reconfigureQueue.async { [weak self] in
                guard let self, self.canReuseIdleEngine(for: currentConfig) else { return }
                let stillIdle: Bool = self.lock.withLock { !self.isRecording && self.idleEngine == nil }
                guard stillIdle else { return }
                currentEngine.prepare()
                self.storeIdleEngine(currentEngine, deviceUID: currentConfig.deviceUID)
            }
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

    private func handleInputBuffer(_ buffer: AVAudioPCMBuffer, when: AVAudioTime, generation: UInt64) {
        let incomingFormat = buffer.format
        guard buffer.frameLength > 0, incomingFormat.sampleRate > 0, incomingFormat.channelCount > 0 else {
            return
        }

        let (conv, downmixFmt, target, whisper, aecProcessor, handler): (
            AVAudioConverter?,
            AVAudioFormat?,
            AVAudioFormat?,
            Bool,
            HybridAECProcessor?,
            (@Sendable (Float) -> Void)?
        ) = lock.withLock {
            guard isRecording, configGeneration == generation, let target = targetFormat else {
                return (nil, nil, nil, false, nil, nil)
            }
            if converter == nil || !formatsMatch(converterSourceFormat, incomingFormat) {
                let (builtConv, builtDownmix) = Self.makeConverter(from: incomingFormat, to: target)
                converter = builtConv
                converterSourceFormat = incomingFormat
                monoDownmixFormat = builtDownmix
            }
            return (converter, monoDownmixFormat, target, activeWhisperMode, hybridAEC, levelHandler)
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
        let tapUptime = ProcessInfo.processInfo.systemUptime

        if let aecProcessor {
            let chunk = Array(UnsafeBufferPointer(start: channelData, count: count))
            let hostTime = when.isHostTimeValid ? when.hostTime : mach_absolute_time()
            let hostNs = SystemAudioTap.hostTimeToNanoseconds(hostTime)
            aecQueue.async { [weak self] in
                guard let self else { return }
                var cleaned = aecProcessor.pushMicrophoneAndProcess(samples: chunk, startHostNs: hostNs)
                if cleaned.isEmpty {
                    self.lock.withLock {
                        if self.isRecording && self.configGeneration == generation {
                            self.lastTapUptime = tapUptime
                        }
                    }
                    return
                }
                if whisper {
                    AudioProcessing.applyWhisperGain(samples: &cleaned)
                }
                let level = cleaned.withUnsafeBufferPointer {
                    AudioProcessing.computeNormalizedLevel(samples: $0)
                }
                let stillActive: Bool = self.lock.withLock {
                    guard self.isRecording, self.configGeneration == generation else { return false }
                    self.samples.append(contentsOf: cleaned)
                    self.lastTapUptime = tapUptime
                    return true
                }
                if stillActive {
                    handler?(level)
                }
            }
            return
        }

        let level: Float
        if whisper {
            var boosted = Array(UnsafeBufferPointer(start: channelData, count: count))
            AudioProcessing.applyWhisperGain(samples: &boosted)
            level = boosted.withUnsafeBufferPointer { AudioProcessing.computeNormalizedLevel(samples: $0) }
            lock.withLock {
                guard isRecording, configGeneration == generation else { return }
                samples.append(contentsOf: boosted)
                lastTapUptime = tapUptime
            }
        } else {
            let ptr = UnsafeBufferPointer(start: channelData, count: count)
            level = AudioProcessing.computeNormalizedLevel(samples: ptr)
            lock.withLock {
                guard isRecording, configGeneration == generation else { return }
                samples.append(contentsOf: ptr)
                lastTapUptime = tapUptime
            }
        }
        handler?(level)
    }

    private func formatsMatch(_ lhs: AVAudioFormat?, _ rhs: AVAudioFormat) -> Bool {
        guard let lhs else { return false }
        return lhs.sampleRate == rhs.sampleRate
            && lhs.channelCount == rhs.channelCount
            && lhs.commonFormat == rhs.commonFormat
            && lhs.isInterleaved == rhs.isInterleaved
    }

    private static func makeConverter(
        from inputFormat: AVAudioFormat,
        to target: AVAudioFormat
    ) -> (AVAudioConverter?, AVAudioFormat?) {
        if inputFormat.channelCount == 1,
           let direct = AVAudioConverter(from: inputFormat, to: target) {
            return (direct, nil)
        }
        guard let mono = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: inputFormat.sampleRate,
            channels: 1,
            interleaved: false
        ), let monoConv = AVAudioConverter(from: mono, to: target) else {
            return (nil, nil)
        }
        return (monoConv, mono)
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
