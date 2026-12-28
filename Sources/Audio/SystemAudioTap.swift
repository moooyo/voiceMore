import AVFoundation
import CoreAudio
import Foundation

enum SystemAudioTapError: Error, LocalizedError, Sendable {
    case noDefaultOutputDevice
    case tapCreationFailed(OSStatus)
    case aggregateDeviceCreationFailed(OSStatus)
    case ioProcSetupFailed(OSStatus)
    case converterCreationFailed

    var errorDescription: String? {
        switch self {
        case .noDefaultOutputDevice:
            String(localized: "No active speaker output device found.")
        case .tapCreationFailed(let status):
            String(localized: "System audio reference unavailable (OSStatus \(status)). Grant “System Audio Recording Only” in System Settings.")
        case .aggregateDeviceCreationFailed(let status):
            String(localized: "Failed to create read-only audio tap device (OSStatus \(status)).")
        case .ioProcSetupFailed(let status):
            String(localized: "Failed to start system audio reference capture (OSStatus \(status)).")
        case .converterCreationFailed:
            String(localized: "Failed to create 16 kHz reference audio converter.")
        }
    }
}

/// Captures a read-only 16 kHz mono digital reference of currently playing system audio via macOS
/// CoreAudio Process Tap (`AudioHardwareCreateProcessTap`), without touching speaker DSP, volume,
/// or playback continuity.
final class SystemAudioTap: @unchecked Sendable {
    static let aggregateUIDPrefix = "com.voicemore.systap."
    static let targetSampleRate: Double = 16_000

    private let lock = NSLock()
    private let ioQueue = DispatchQueue(label: "com.voicemore.audio.systap", qos: .userInteractive)
    private var tapID: AudioObjectID = AudioObjectID(kAudioObjectUnknown)
    private var aggregateDeviceID: AudioDeviceID = AudioDeviceID(kAudioObjectUnknown)
    private var ioProcID: AudioDeviceIOProcID?
    private var tapFormat = AudioStreamBasicDescription()
    private var converter: AVAudioConverter?
    private var monoSourceFormat: AVAudioFormat?
    private var targetFormat: AVAudioFormat?
    private var chunkHandler: (@Sendable ([Float], UInt64) -> Void)?
    private var isRunning = false

    deinit {
        stop()
    }

    /// Starts read-only global stereo capture excluding nothing (unmuted, private), delivering
    /// timestamped 16 kHz mono Float32 chunks on `ioQueue`.
    func start(onChunk: @escaping @Sendable ([Float], UInt64) -> Void) throws {
        stop()

        guard let outID = AudioDeviceManager.defaultOutputDeviceID(),
              let outUID = AudioDeviceManager.deviceUID(for: outID) else {
            throw SystemAudioTapError.noDefaultOutputDevice
        }

        let tapDesc = CATapDescription(stereoGlobalTapButExcludeProcesses: [])
        tapDesc.name = "VoiceMoreSystemAudioRef"
        tapDesc.uuid = UUID()
        tapDesc.muteBehavior = .unmuted
        tapDesc.isPrivate = true

        var createdTapID = AudioObjectID(kAudioObjectUnknown)
        let tapStatus = AudioHardwareCreateProcessTap(tapDesc, &createdTapID)
        guard tapStatus == noErr, createdTapID != AudioObjectID(kAudioObjectUnknown) else {
            throw SystemAudioTapError.tapCreationFailed(tapStatus)
        }

        let aggUID = "\(Self.aggregateUIDPrefix)\(UUID().uuidString)"
        let aggDict: [String: Any] = [
            kAudioAggregateDeviceNameKey: "VoiceMoreSystemAudioTap",
            kAudioAggregateDeviceUIDKey: aggUID,
            kAudioAggregateDeviceMainSubDeviceKey: outUID,
            kAudioAggregateDeviceIsPrivateKey: true,
            kAudioAggregateDeviceIsStackedKey: false,
            kAudioAggregateDeviceTapAutoStartKey: true,
            kAudioAggregateDeviceSubDeviceListKey: [
                [kAudioSubDeviceUIDKey: outUID]
            ],
            kAudioAggregateDeviceTapListKey: [
                [
                    kAudioSubTapUIDKey: tapDesc.uuid.uuidString,
                    kAudioSubTapDriftCompensationKey: true
                ]
            ]
        ]

        var createdAggID = AudioDeviceID(kAudioObjectUnknown)
        let aggStatus = AudioHardwareCreateAggregateDevice(aggDict as CFDictionary, &createdAggID)
        guard aggStatus == noErr, createdAggID != AudioDeviceID(kAudioObjectUnknown) else {
            _ = AudioHardwareDestroyProcessTap(createdTapID)
            throw SystemAudioTapError.aggregateDeviceCreationFailed(aggStatus)
        }

        let inputASBD = Self.streamFormat(
            for: createdAggID,
            selector: kAudioDevicePropertyStreamFormat,
            scope: kAudioDevicePropertyScopeInput
        ) ?? Self.streamFormat(
            for: createdTapID,
            selector: kAudioTapPropertyFormat,
            scope: kAudioObjectPropertyScopeGlobal
        ) ?? AudioStreamBasicDescription(
            mSampleRate: 48_000,
            mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked,
            mBytesPerPacket: 8,
            mFramesPerPacket: 1,
            mBytesPerFrame: 8,
            mChannelsPerFrame: 2,
            mBitsPerChannel: 32,
            mReserved: 0
        )

        guard let monoSrc = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: inputASBD.mSampleRate,
            channels: 1,
            interleaved: false
        ), let target = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: Self.targetSampleRate,
            channels: 1,
            interleaved: false
        ), let conv = AVAudioConverter(from: monoSrc, to: target) else {
            _ = AudioHardwareDestroyAggregateDevice(createdAggID)
            _ = AudioHardwareDestroyProcessTap(createdTapID)
            throw SystemAudioTapError.converterCreationFailed
        }

        lock.withLock {
            self.tapID = createdTapID
            self.aggregateDeviceID = createdAggID
            self.tapFormat = inputASBD
            self.monoSourceFormat = monoSrc
            self.targetFormat = target
            self.converter = conv
            self.chunkHandler = onChunk
            self.isRunning = true
        }

        var procID: AudioDeviceIOProcID?
        let createStatus = AudioDeviceCreateIOProcIDWithBlock(&procID, createdAggID, ioQueue) {
            [weak self] inNow, inInputData, inInputTime, _, _ in
            self?.handleCallback(inNow: inNow, inInputData: inInputData, inInputTime: inInputTime)
        }
        guard createStatus == noErr, let procID else {
            stop()
            throw SystemAudioTapError.ioProcSetupFailed(createStatus)
        }

        lock.withLock {
            self.ioProcID = procID
        }

        let startStatus = AudioDeviceStart(createdAggID, procID)
        guard startStatus == noErr else {
            stop()
            throw SystemAudioTapError.ioProcSetupFailed(startStatus)
        }
    }

    func stop() {
        let (aggID, procID, tID): (AudioDeviceID, AudioDeviceIOProcID?, AudioObjectID) = lock.withLock {
            let a = aggregateDeviceID
            let p = ioProcID
            let t = tapID
            aggregateDeviceID = AudioDeviceID(kAudioObjectUnknown)
            ioProcID = nil
            tapID = AudioObjectID(kAudioObjectUnknown)
            converter = nil
            monoSourceFormat = nil
            targetFormat = nil
            chunkHandler = nil
            isRunning = false
            return (a, p, t)
        }

        if let procID, aggID != AudioDeviceID(kAudioObjectUnknown) {
            _ = AudioDeviceStop(aggID, procID)
            _ = AudioDeviceDestroyIOProcID(aggID, procID)
        }
        if aggID != AudioDeviceID(kAudioObjectUnknown) {
            _ = AudioHardwareDestroyAggregateDevice(aggID)
        }
        if tID != AudioObjectID(kAudioObjectUnknown) {
            _ = AudioHardwareDestroyProcessTap(tID)
        }
    }

    /// Attempts to briefly create and start a read-only Process Tap so macOS displays the
    /// one-time "System Audio Recording Only" permission prompt if not yet granted.
    static func requestOrVerifyAccess() -> Bool {
        let probe = SystemAudioTap()
        do {
            try probe.start { _, _ in }
            probe.stop()
            return true
        } catch {
            probe.stop()
            return false
        }
    }

    static func hostTimeToNanoseconds(_ hostTime: UInt64) -> UInt64 {
        var info = mach_timebase_info_data_t()
        mach_timebase_info(&info)
        guard info.denom != 0 else { return hostTime }
        let (hi, lo) = hostTime.multipliedFullWidth(by: UInt64(info.numer))
        return UInt64(info.denom).dividingFullWidth((hi, lo)).quotient
    }

    // MARK: - Private IOProc

    private func handleCallback(
        inNow: UnsafePointer<AudioTimeStamp>,
        inInputData: UnsafePointer<AudioBufferList>,
        inInputTime: UnsafePointer<AudioTimeStamp>
    ) {
        let (active, fmt, monoFmt, target, conv, handler): (
            Bool,
            AudioStreamBasicDescription,
            AVAudioFormat?,
            AVAudioFormat?,
            AVAudioConverter?,
            (@Sendable ([Float], UInt64) -> Void)?
        ) = lock.withLock {
            (isRunning, tapFormat, monoSourceFormat, targetFormat, converter, chunkHandler)
        }
        guard active, let monoFmt, let target, let conv, let handler else { return }

        let mono = extractMonoFloat32(from: inInputData, format: fmt)
        guard !mono.isEmpty else { return }

        let frameCount = AVAudioFrameCount(mono.count)
        guard let srcBuf = AVAudioPCMBuffer(pcmFormat: monoFmt, frameCapacity: frameCount),
              let srcDst = srcBuf.floatChannelData?[0] else {
            return
        }
        srcBuf.frameLength = frameCount
        _ = mono.withUnsafeBufferPointer { ptr in
            memcpy(srcDst, ptr.baseAddress!, mono.count * MemoryLayout<Float>.size)
        }

        let ratio = target.sampleRate / monoFmt.sampleRate
        let outCapacity = AVAudioFrameCount(ceil(Double(frameCount) * ratio)) + 16
        guard let outBuf = AVAudioPCMBuffer(pcmFormat: target, frameCapacity: outCapacity) else {
            return
        }

        var error: NSError?
        var consumed = false
        let status = conv.convert(to: outBuf, error: &error) { _, outStatus in
            if consumed {
                outStatus.pointee = .noDataNow
                return nil
            }
            consumed = true
            outStatus.pointee = .haveData
            return srcBuf
        }
        guard status != .error, error == nil, outBuf.frameLength > 0,
              let outPtr = outBuf.floatChannelData?[0] else {
            return
        }

        let hostTime = inInputTime.pointee.mFlags.contains(.hostTimeValid)
            ? inInputTime.pointee.mHostTime
            : inNow.pointee.mHostTime
        let hostNs = Self.hostTimeToNanoseconds(hostTime)
        let samples16k = Array(UnsafeBufferPointer(start: outPtr, count: Int(outBuf.frameLength)))
        handler(samples16k, hostNs)
    }

    private func extractMonoFloat32(
        from bufferList: UnsafePointer<AudioBufferList>,
        format: AudioStreamBasicDescription
    ) -> [Float] {
        let abl = UnsafeMutableAudioBufferListPointer(UnsafeMutablePointer(mutating: bufferList))
        guard let first = abl.first, let mData = first.mData, first.mDataByteSize > 0 else {
            return []
        }

        let isNonInterleaved = (format.mFormatFlags & kAudioFormatFlagIsNonInterleaved) != 0
        let channels = max(1, Int(format.mChannelsPerFrame))

        if isNonInterleaved {
            let frames = Int(first.mDataByteSize) / MemoryLayout<Float>.size
            guard frames > 0 else { return [] }
            if abl.count >= 2, let mDataR = abl[1].mData {
                let framesR = min(frames, Int(abl[1].mDataByteSize) / MemoryLayout<Float>.size)
                let pL = mData.assumingMemoryBound(to: Float.self)
                let pR = mDataR.assumingMemoryBound(to: Float.self)
                var mono = [Float](repeating: 0, count: framesR)
                for i in 0..<framesR {
                    mono[i] = 0.5 * (pL[i] + pR[i])
                }
                return mono
            }
            let p = mData.assumingMemoryBound(to: Float.self)
            return Array(UnsafeBufferPointer(start: p, count: frames))
        } else if channels >= 2 {
            let totalFloats = Int(first.mDataByteSize) / MemoryLayout<Float>.size
            let frames = totalFloats / channels
            guard frames > 0 else { return [] }
            let p = mData.assumingMemoryBound(to: Float.self)
            let inv = 1.0 / Float(channels)
            var mono = [Float](repeating: 0, count: frames)
            for i in 0..<frames {
                var sum: Float = 0
                let base = i * channels
                for c in 0..<channels {
                    sum += p[base + c]
                }
                mono[i] = sum * inv
            }
            return mono
        } else {
            let frames = Int(first.mDataByteSize) / MemoryLayout<Float>.size
            guard frames > 0 else { return [] }
            let p = mData.assumingMemoryBound(to: Float.self)
            return Array(UnsafeBufferPointer(start: p, count: frames))
        }
    }

    private static func streamFormat(
        for objectID: AudioObjectID,
        selector: AudioObjectPropertySelector,
        scope: AudioObjectPropertyScope
    ) -> AudioStreamBasicDescription? {
        var address = AudioObjectPropertyAddress(
            mSelector: selector,
            mScope: scope,
            mElement: kAudioObjectPropertyElementMain
        )
        var asbd = AudioStreamBasicDescription()
        var size = UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
        let status = AudioObjectGetPropertyData(objectID, &address, 0, nil, &size, &asbd)
        guard status == noErr, asbd.mSampleRate > 0 else { return nil }
        return asbd
    }
}
