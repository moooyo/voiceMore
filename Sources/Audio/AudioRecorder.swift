import AudioToolbox
import AVFoundation
import CoreAudio
import Foundation

struct AudioCaptureConfig: Equatable, Sendable {
    var deviceUID: String = ""
    var backgroundAudioMode: BackgroundAudioProcessingMode = .auto
    var whisperMode: Bool = false
    var prefersVoiceIsolation: Bool = false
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
    /// Minimum time after hotkey release before accepting a CoreAudio tap callback as covering
    /// the final spoken syllable (accounts for ~15-25 ms ADC/HAL input pipeline latency).
    static let defaultTailDrainMinPostReleaseSeconds: Double = 0.03
    /// Upper bound on post-release drain wait (macOS AVAudioInputNode taps deliver every ~100 ms).
    static let defaultTailDrainMaxWaitSeconds: Double = 0.14

    private let lock = NSLock()
    private let reconfigureQueue = DispatchQueue(label: "com.voicemore.audio.reconfigure", qos: .userInitiated)
    private let allowIdleWarmup: Bool
    private var engine: AVAudioEngine?
    private var configChangeObserver: NSObjectProtocol?
    private var idleEngine: AVAudioEngine?
    private var idleEngineDeviceUID: String = ""
    private var idleEngineUseVPIO: Bool = false
    private var idleEngineObserver: NSObjectProtocol?
    private var configGeneration: UInt64 = 0
    private var activeConfig = AudioCaptureConfig()
    private var samples: [Float] = []
    private var drainedCount: Int = 0
    private var lastTapUptime: TimeInterval = 0
    private var isRecording = false
    private var activeWhisperMode = false
    private var activeVoiceProcessing = false
    private var converter: AVAudioConverter?
    private var converterSourceFormat: AVAudioFormat?
    private var monoDownmixFormat: AVAudioFormat?
    private var targetFormat: AVAudioFormat?
    private var levelHandler: (@Sendable (Float) -> Void)?

    init(enableIdleWarmup: Bool = true) {
        self.allowIdleWarmup = enableIdleWarmup
    }

    deinit {
        tearDownEngine(preserveForReuse: false)
        invalidateIdleEngine()
    }

    var isVoiceProcessingActive: Bool {
        lock.withLock { activeVoiceProcessing }
    }

    /// Pure policy deciding whether to engage Apple VoiceProcessingIO (hardware-reference AEC +
    /// optional macOS Neural Engine Voice Isolation) for a recording session.
    static func shouldUseVoiceProcessing(
        mode: BackgroundAudioProcessingMode,
        isBluetoothInput: Bool,
        isBuiltInSpeakerPlaying: Bool,
        prefersVoiceIsolation: Bool
    ) -> Bool {
        switch mode {
        case .raw:
            return false
        case .voiceProcessing:
            return true
        case .auto:
            // Never force VPIO on Bluetooth headsets (avoids A2DP -> low-quality HFP drop);
            // automatically engage VPIO when MacBook speakers are playing video/audio or when
            // the user enabled macOS Voice Isolation in Control Center.
            return !isBluetoothInput && (isBuiltInSpeakerPlaying || prefersVoiceIsolation)
        }
    }

    private func resolveUseVPIO(for config: AudioCaptureConfig) -> Bool {
        Self.shouldUseVoiceProcessing(
            mode: config.backgroundAudioMode,
            isBluetoothInput: AudioDeviceManager.isBluetoothInputDevice(uid: config.deviceUID),
            isBuiltInSpeakerPlaying: AudioDeviceManager.isBuiltInSpeakerPlayingAudio(),
            prefersVoiceIsolation: config.prefersVoiceIsolation
        )
    }

    /// Pre-prepares a stopped AVAudioEngine (raw HAL or VPIO) off the main thread for non-Bluetooth
    /// mics so pressing the dictation hotkey starts capture in ~45-75 ms (instead of ~900 ms for
    /// cold VPIO) with 0% idle CPU and no persistent macOS microphone indicator.
    func warmUpIfAppropriate(config: AudioCaptureConfig) {
        guard allowIdleWarmup else { return }
        reconfigureQueue.async { [weak self] in
            guard let self else { return }
            guard self.canReuseIdleEngine(for: config) else {
                self.invalidateIdleEngine()
                return
            }
            let wantsVPIO = self.resolveUseVPIO(for: config)
            let shouldSkip: Bool = self.lock.withLock {
                self.isRecording
                    || (self.idleEngine != nil
                        && self.idleEngineDeviceUID == config.deviceUID
                        && self.idleEngineUseVPIO == wantsVPIO)
            }
            guard !shouldSkip else { return }

            let newEngine = AVAudioEngine()
            let inputNode = newEngine.inputNode
            let requestedDeviceID = AudioDeviceManager.deviceID(forUID: config.deviceUID)
            if let deviceID = requestedDeviceID,
               !self.applyInputDevice(deviceID, to: inputNode) {
                return
            }
            if wantsVPIO {
                do {
                    try self.configureVoiceProcessing(on: inputNode, requestedDeviceID: requestedDeviceID)
                } catch {
                    return
                }
            }
            let probeFormat = inputNode.outputFormat(forBus: 0)
            guard probeFormat.sampleRate > 0, probeFormat.channelCount > 0 else { return }

            newEngine.prepare()
            self.storeIdleEngine(newEngine, deviceUID: config.deviceUID, useVPIO: wantsVPIO)
        }
    }

    func invalidateIdleEngine() {
        let (staleEngine, staleObserver): (AVAudioEngine?, NSObjectProtocol?) = lock.withLock {
            let eng = idleEngine
            let obs = idleEngineObserver
            idleEngine = nil
            idleEngineDeviceUID = ""
            idleEngineUseVPIO = false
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
            self.activeVoiceProcessing = false
            self.converter = nil
            self.converterSourceFormat = nil
            self.monoDownmixFormat = nil
            self.targetFormat = target
            self.levelHandler = onLevel
            return self.configGeneration
        }

        do {
            try startCaptureEngine(config: config, generation: gen)
        } catch {
            stopAndDiscard(invalidateWarmEngine: true)
            throw error
        }
    }

    private func startCaptureEngine(config: AudioCaptureConfig, generation: UInt64) throws {
        if resolveUseVPIO(for: config) {
            do {
                try attachAndStartEngine(config: config, useVPIO: true, generation: generation)
                return
            } catch {
                // VPIO can fail at prepare()/start() on Bluetooth/AirPods, input-only mics, or
                // virtual/aggregate devices; retry on a clean AVAudioEngine with raw HAL input.
                tearDownEngine(preserveForReuse: false)
            }
        }
        try attachAndStartEngine(config: config, useVPIO: false, generation: generation)
    }

    private func configureVoiceProcessing(
        on inputNode: AVAudioInputNode,
        requestedDeviceID: AudioDeviceID?
    ) throws {
        try inputNode.setVoiceProcessingEnabled(true)
        // Disable telephony AGC so fast quiet consonants (e.g. sh/r/f) are not compressed away.
        inputNode.isVoiceProcessingAGCEnabled = false
        // Keep playing videos/music at full volume without muting or ducking.
        inputNode.voiceProcessingOtherAudioDuckingConfiguration = AVAudioVoiceProcessingOtherAudioDuckingConfiguration(
            enableAdvancedDucking: false,
            duckingLevel: .min
        )
        // Re-assert explicit device if needed after VPIO unit swap; fail cleanly to raw HAL if rejected.
        if let deviceID = requestedDeviceID, !applyInputDevice(deviceID, to: inputNode) {
            throw AudioRecorderError.invalidInputFormat
        }
    }

    private func attachAndStartEngine(
        config: AudioCaptureConfig,
        useVPIO: Bool,
        generation: UInt64
    ) throws {
        if let warmed = takeIdleEngine(forDeviceUID: config.deviceUID, useVPIO: useVPIO) {
            do {
                try activateEngine(warmed, useVPIO: useVPIO, generation: generation, needsPrepare: false)
                return
            } catch {
                tearDownEngine(preserveForReuse: false)
            }
        }

        let newEngine = AVAudioEngine()
        let inputNode = newEngine.inputNode
        let requestedDeviceID = AudioDeviceManager.deviceID(forUID: config.deviceUID)

        // Apply an explicit microphone BEFORE enabling VPIO so VPIO never binds to an unintended
        // default Bluetooth headset (forcing A2DP -> HFP) when the user picked another mic.
        if let deviceID = requestedDeviceID {
            let applied = applyInputDevice(deviceID, to: inputNode)
            if !applied && useVPIO {
                throw AudioRecorderError.invalidInputFormat
            }
        }

        if useVPIO {
            try configureVoiceProcessing(on: inputNode, requestedDeviceID: requestedDeviceID)
        }

        try activateEngine(newEngine, useVPIO: useVPIO, generation: generation, needsPrepare: true)
    }

    private func activateEngine(
        _ newEngine: AVAudioEngine,
        useVPIO: Bool,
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

        // Pass `format: nil` so AVAudioInputNode uses its native hardware/VPIO format and never
        // raises an NSException or -10868 when a custom mic or Bluetooth route changes sample rates.
        inputNode.installTap(onBus: 0, bufferSize: 1024, format: nil) { [weak self] buffer, _ in
            self?.handleInputBuffer(buffer)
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
            self.activeVoiceProcessing = useVPIO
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
        lock.withLock {
            configGeneration &+= 1
            isRecording = false
        }
        tearDownEngine(preserveForReuse: true)

        return lock.withLock {
            activeVoiceProcessing = false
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
        lock.withLock {
            configGeneration &+= 1
            isRecording = false
        }
        tearDownEngine(preserveForReuse: true)

        let (rawSamples, whisper): ([Float], Bool) = lock.withLock {
            activeVoiceProcessing = false
            converter = nil
            converterSourceFormat = nil
            monoDownmixFormat = nil
            targetFormat = nil
            levelHandler = nil
            let copy = samples
            let wasWhisper = activeWhisperMode
            samples.removeAll(keepingCapacity: false)
            drainedCount = 0
            lastTapUptime = 0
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

    func stopAndDiscard(invalidateWarmEngine: Bool = false) {
        lock.withLock {
            configGeneration &+= 1
            isRecording = false
        }
        tearDownEngine(preserveForReuse: !invalidateWarmEngine)
        if invalidateWarmEngine {
            invalidateIdleEngine()
        }
        lock.withLock {
            activeVoiceProcessing = false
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
        allowIdleWarmup
            && !AudioDeviceManager.isBluetoothInputDevice(uid: config.deviceUID)
    }

    private func takeIdleEngine(forDeviceUID deviceUID: String, useVPIO: Bool) -> AVAudioEngine? {
        let (reused, observer): (AVAudioEngine?, NSObjectProtocol?) = lock.withLock {
            guard let eng = idleEngine,
                  idleEngineDeviceUID == deviceUID,
                  idleEngineUseVPIO == useVPIO else {
                return (nil, nil)
            }
            let obs = idleEngineObserver
            idleEngine = nil
            idleEngineDeviceUID = ""
            idleEngineUseVPIO = false
            idleEngineObserver = nil
            return (eng, obs)
        }
        if let observer {
            NotificationCenter.default.removeObserver(observer)
        }
        return reused
    }

    private func storeIdleEngine(_ engine: AVAudioEngine, deviceUID: String, useVPIO: Bool) {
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
            idleEngineUseVPIO = useVPIO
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
        let (currentEngine, observer, wasVPIO, currentConfig): (AVAudioEngine?, NSObjectProtocol?, Bool, AudioCaptureConfig) = lock.withLock {
            let eng = engine
            let obs = configChangeObserver
            let vpio = activeVoiceProcessing
            let cfg = activeConfig
            engine = nil
            configChangeObserver = nil
            return (eng, obs, vpio, cfg)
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
                guard let self,
                      self.canReuseIdleEngine(for: currentConfig),
                      self.resolveUseVPIO(for: currentConfig) == wasVPIO else {
                    return
                }
                let stillIdle: Bool = self.lock.withLock { !self.isRecording && self.idleEngine == nil }
                guard stillIdle else { return }
                currentEngine.prepare()
                self.storeIdleEngine(currentEngine, deviceUID: currentConfig.deviceUID, useVPIO: wasVPIO)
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

    private func handleInputBuffer(_ buffer: AVAudioPCMBuffer) {
        let incomingFormat = buffer.format
        guard buffer.frameLength > 0, incomingFormat.sampleRate > 0, incomingFormat.channelCount > 0 else {
            return
        }

        let (conv, downmixFmt, target, whisper, handler): (
            AVAudioConverter?,
            AVAudioFormat?,
            AVAudioFormat?,
            Bool,
            (@Sendable (Float) -> Void)?
        ) = lock.withLock {
            guard isRecording, let target = targetFormat else { return (nil, nil, nil, false, nil) }
            if converter == nil || !formatsMatch(converterSourceFormat, incomingFormat) {
                let (builtConv, builtDownmix) = Self.makeConverter(from: incomingFormat, to: target)
                converter = builtConv
                converterSourceFormat = incomingFormat
                monoDownmixFormat = builtDownmix
            }
            return (converter, monoDownmixFormat, target, activeWhisperMode, levelHandler)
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
        let level: Float
        if whisper {
            var boosted = Array(UnsafeBufferPointer(start: channelData, count: count))
            AudioProcessing.applyWhisperGain(samples: &boosted)
            level = boosted.withUnsafeBufferPointer { AudioProcessing.computeNormalizedLevel(samples: $0) }
            lock.withLock {
                guard isRecording else { return }
                samples.append(contentsOf: boosted)
                lastTapUptime = tapUptime
            }
        } else {
            let ptr = UnsafeBufferPointer(start: channelData, count: count)
            level = AudioProcessing.computeNormalizedLevel(samples: ptr)
            lock.withLock {
                guard isRecording else { return }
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
