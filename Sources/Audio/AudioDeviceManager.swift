import CoreAudio
import Foundation

struct AudioInputDevice: Identifiable, Hashable, Sendable {
    let id: AudioDeviceID
    let uid: String
    let name: String
    let isDefault: Bool
}

final class AudioDeviceObserver: @unchecked Sendable {
    private let queue = DispatchQueue(label: "com.voicemore.audiodevice.observer")
    private var devicesBlock: AudioObjectPropertyListenerBlock?
    private var defaultInputBlock: AudioObjectPropertyListenerBlock?
    private var defaultOutputBlock: AudioObjectPropertyListenerBlock?
    private var outputRunningBlock: AudioObjectPropertyListenerBlock?
    private var outputDataSourceBlock: AudioObjectPropertyListenerBlock?
    private var observedOutputDeviceID: AudioDeviceID = AudioDeviceID(kAudioObjectUnknown)
    private let onOutputPlaybackChange: (@Sendable () -> Void)?
    private var isActive = false

    init(
        onChange: @escaping @Sendable () -> Void,
        onOutputPlaybackChange: (@Sendable () -> Void)? = nil
    ) {
        self.onOutputPlaybackChange = onOutputPlaybackChange

        let inputBlock: AudioObjectPropertyListenerBlock = { _, _ in
            onChange()
        }
        self.devicesBlock = inputBlock
        self.defaultInputBlock = inputBlock

        var devicesAddress = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDevices,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var defaultInputAddress = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultInputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )

        let systemObject = AudioObjectID(kAudioObjectSystemObject)
        let s1 = AudioObjectAddPropertyListenerBlock(systemObject, &devicesAddress, queue, inputBlock)
        let s2 = AudioObjectAddPropertyListenerBlock(systemObject, &defaultInputAddress, queue, inputBlock)
        var s3: OSStatus = noErr

        if let onOutputPlaybackChange {
            let outputChangedBlock: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
                self?.rebindDefaultOutputListenersOnQueue()
                onOutputPlaybackChange()
            }
            self.defaultOutputBlock = outputChangedBlock
            var defaultOutputAddress = AudioObjectPropertyAddress(
                mSelector: kAudioHardwarePropertyDefaultOutputDevice,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            s3 = AudioObjectAddPropertyListenerBlock(systemObject, &defaultOutputAddress, queue, outputChangedBlock)
            queue.sync {
                self.rebindDefaultOutputListenersOnQueue()
            }
        }

        isActive = (s1 == noErr || s2 == noErr || s3 == noErr)
    }

    deinit {
        stop()
    }

    func stop() {
        guard isActive else { return }
        isActive = false
        let systemObject = AudioObjectID(kAudioObjectSystemObject)
        if let devicesBlock {
            var devicesAddress = AudioObjectPropertyAddress(
                mSelector: kAudioHardwarePropertyDevices,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            AudioObjectRemovePropertyListenerBlock(systemObject, &devicesAddress, queue, devicesBlock)
        }
        if let defaultInputBlock {
            var defaultAddress = AudioObjectPropertyAddress(
                mSelector: kAudioHardwarePropertyDefaultInputDevice,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            AudioObjectRemovePropertyListenerBlock(systemObject, &defaultAddress, queue, defaultInputBlock)
        }
        if let defaultOutputBlock {
            var defaultOutAddress = AudioObjectPropertyAddress(
                mSelector: kAudioHardwarePropertyDefaultOutputDevice,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            AudioObjectRemovePropertyListenerBlock(systemObject, &defaultOutAddress, queue, defaultOutputBlock)
        }
        queue.sync {
            removeOutputDeviceListenersOnQueue()
        }
        devicesBlock = nil
        defaultInputBlock = nil
        defaultOutputBlock = nil
    }

    private func rebindDefaultOutputListenersOnQueue() {
        removeOutputDeviceListenersOnQueue()
        guard let onOutputPlaybackChange,
              let outID = AudioDeviceManager.defaultOutputDeviceID() else {
            return
        }

        let playbackBlock: AudioObjectPropertyListenerBlock = { _, _ in
            onOutputPlaybackChange()
        }
        var runningAddr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDeviceIsRunningSomewhere,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var dataSourceAddr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDataSource,
            mScope: kAudioObjectPropertyScopeOutput,
            mElement: kAudioObjectPropertyElementMain
        )

        if AudioObjectAddPropertyListenerBlock(outID, &runningAddr, queue, playbackBlock) == noErr {
            outputRunningBlock = playbackBlock
        }
        if AudioObjectHasProperty(outID, &dataSourceAddr),
           AudioObjectAddPropertyListenerBlock(outID, &dataSourceAddr, queue, playbackBlock) == noErr {
            outputDataSourceBlock = playbackBlock
        }
        observedOutputDeviceID = outID
    }

    private func removeOutputDeviceListenersOnQueue() {
        guard observedOutputDeviceID != AudioDeviceID(kAudioObjectUnknown) else { return }
        let outID = observedOutputDeviceID
        if let runningBlock = outputRunningBlock {
            var runningAddr = AudioObjectPropertyAddress(
                mSelector: kAudioDevicePropertyDeviceIsRunningSomewhere,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            AudioObjectRemovePropertyListenerBlock(outID, &runningAddr, queue, runningBlock)
            outputRunningBlock = nil
        }
        if let dsBlock = outputDataSourceBlock {
            var dataSourceAddr = AudioObjectPropertyAddress(
                mSelector: kAudioDevicePropertyDataSource,
                mScope: kAudioObjectPropertyScopeOutput,
                mElement: kAudioObjectPropertyElementMain
            )
            AudioObjectRemovePropertyListenerBlock(outID, &dataSourceAddr, queue, dsBlock)
            outputDataSourceBlock = nil
        }
        observedOutputDeviceID = AudioDeviceID(kAudioObjectUnknown)
    }
}

enum AudioDeviceManager {
    private static let internalSpeakerDataSource: UInt32 = 0x6973_706B // 'ispk'

    /// Filters out private CoreAudio VoiceProcessingIO / HAL aggregate devices created while VPIO
    /// is prepared or active so they never clutter the Microphone picker or trigger device-change loops.
    static func isInternalAggregateDevice(uid: String, name: String) -> Bool {
        uid.hasPrefix("VPAUAggregateAudioDevice")
            || uid.hasPrefix("CADefaultDeviceAggregate")
            || name.hasPrefix("VPAUAggregateAudioDevice")
            || name.hasPrefix("CADefaultDeviceAggregate")
    }

    static func defaultInputDeviceID() -> AudioDeviceID? {
        defaultDeviceID(selector: kAudioHardwarePropertyDefaultInputDevice)
    }

    static func defaultOutputDeviceID() -> AudioDeviceID? {
        defaultDeviceID(selector: kAudioHardwarePropertyDefaultOutputDevice)
    }

    private static func defaultDeviceID(selector: AudioObjectPropertySelector) -> AudioDeviceID? {
        var address = AudioObjectPropertyAddress(
            mSelector: selector,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var deviceID = AudioDeviceID(kAudioObjectUnknown)
        var dataSize = UInt32(MemoryLayout<AudioDeviceID>.size)
        let status = AudioObjectGetPropertyData(
            AudioObjectID(kAudioObjectSystemObject),
            &address,
            0,
            nil,
            &dataSize,
            &deviceID
        )
        guard status == noErr, deviceID != AudioDeviceID(kAudioObjectUnknown) else {
            return nil
        }
        return deviceID
    }

    static func listInputDevices() -> [AudioInputDevice] {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDevices,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var dataSize: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(
            AudioObjectID(kAudioObjectSystemObject),
            &address,
            0,
            nil,
            &dataSize
        ) == noErr, dataSize > 0 else {
            return []
        }

        let count = Int(dataSize) / MemoryLayout<AudioDeviceID>.size
        var deviceIDs = Array(repeating: AudioDeviceID(0), count: count)
        guard AudioObjectGetPropertyData(
            AudioObjectID(kAudioObjectSystemObject),
            &address,
            0,
            nil,
            &dataSize,
            &deviceIDs
        ) == noErr else {
            return []
        }

        let defaultID = defaultInputDeviceID()
        var results: [AudioInputDevice] = []
        results.reserveCapacity(deviceIDs.count)

        for id in deviceIDs {
            guard inputChannelCount(for: id) > 0,
                  let uid = stringProperty(kAudioDevicePropertyDeviceUID, for: id),
                  !uid.isEmpty else {
                continue
            }
            let name = stringProperty(kAudioObjectPropertyName, for: id) ?? uid
            if isInternalAggregateDevice(uid: uid, name: name) {
                continue
            }
            results.append(AudioInputDevice(
                id: id,
                uid: uid,
                name: name,
                isDefault: id == defaultID
            ))
        }

        return results.sorted { lhs, rhs in
            if lhs.isDefault != rhs.isDefault {
                return lhs.isDefault
            }
            return lhs.name.localizedCaseInsensitiveCompare(rhs.name) == .orderedAscending
        }
    }

    static func deviceID(forUID uid: String) -> AudioDeviceID? {
        let trimmed = uid.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        return listInputDevices().first(where: { $0.uid == trimmed })?.id
    }

    /// Returns true when the resolved input device (explicit UID or system default) uses a Bluetooth
    /// transport (or when transport cannot be queried), so callers avoid touching idle Bluetooth routes.
    static func isBluetoothInputDevice(uid: String) -> Bool {
        let resolvedID = deviceID(forUID: uid) ?? defaultInputDeviceID()
        guard let id = resolvedID else { return true }
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyTransportType,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var transport: UInt32 = 0
        var dataSize = UInt32(MemoryLayout<UInt32>.size)
        guard AudioObjectGetPropertyData(id, &address, 0, nil, &dataSize, &transport) == noErr else {
            return true
        }
        return transport == kAudioDeviceTransportTypeBluetooth
            || transport == kAudioDeviceTransportTypeBluetoothLE
    }

    /// Returns true when the default output device is the MacBook's built-in loudspeakers
    /// (excluding wired 3.5mm headphones `'hdpn'` and Bluetooth headsets) and audio is actively playing.
    static func isBuiltInSpeakerPlayingAudio() -> Bool {
        guard let outID = defaultOutputDeviceID() else { return false }

        var transportAddr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyTransportType,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var transport: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        guard AudioObjectGetPropertyData(outID, &transportAddr, 0, nil, &size, &transport) == noErr,
              transport == kAudioDeviceTransportTypeBuiltIn else {
            return false
        }

        var dsAddr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDataSource,
            mScope: kAudioObjectPropertyScopeOutput,
            mElement: kAudioObjectPropertyElementMain
        )
        if AudioObjectHasProperty(outID, &dsAddr) {
            var dataSource: UInt32 = 0
            var dsSize = UInt32(MemoryLayout<UInt32>.size)
            if AudioObjectGetPropertyData(outID, &dsAddr, 0, nil, &dsSize, &dataSource) == noErr,
               dataSource != internalSpeakerDataSource {
                return false
            }
        }

        var runningAddr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDeviceIsRunningSomewhere,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var running: UInt32 = 0
        var rSize = UInt32(MemoryLayout<UInt32>.size)
        guard AudioObjectGetPropertyData(outID, &runningAddr, 0, nil, &rSize, &running) == noErr else {
            return false
        }
        return running != 0
    }

    static func observeDeviceChanges(
        onChange: @escaping @Sendable () -> Void,
        onOutputPlaybackChange: (@Sendable () -> Void)? = nil
    ) -> AudioDeviceObserver {
        AudioDeviceObserver(onChange: onChange, onOutputPlaybackChange: onOutputPlaybackChange)
    }

    // MARK: - CoreAudio Helpers

    private static func inputChannelCount(for deviceID: AudioDeviceID) -> Int {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyStreamConfiguration,
            mScope: kAudioDevicePropertyScopeInput,
            mElement: kAudioObjectPropertyElementMain
        )
        var dataSize: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(deviceID, &address, 0, nil, &dataSize) == noErr,
              dataSize >= UInt32(MemoryLayout<AudioBufferList>.size) else {
            return 0
        }

        let rawPtr = UnsafeMutableRawPointer.allocate(
            byteCount: Int(dataSize),
            alignment: MemoryLayout<AudioBufferList>.alignment
        )
        defer { rawPtr.deallocate() }

        guard AudioObjectGetPropertyData(deviceID, &address, 0, nil, &dataSize, rawPtr) == noErr else {
            return 0
        }

        let bufferList = UnsafeMutableAudioBufferListPointer(rawPtr.assumingMemoryBound(to: AudioBufferList.self))
        return bufferList.reduce(0) { $0 + Int($1.mNumberChannels) }
    }

    private static func stringProperty(_ selector: AudioObjectPropertySelector, for deviceID: AudioDeviceID) -> String? {
        var address = AudioObjectPropertyAddress(
            mSelector: selector,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var cfStr: Unmanaged<CFString>?
        var dataSize = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        let status = AudioObjectGetPropertyData(deviceID, &address, 0, nil, &dataSize, &cfStr)
        guard status == noErr, let str = cfStr?.takeRetainedValue() else {
            return nil
        }
        return str as String
    }
}
