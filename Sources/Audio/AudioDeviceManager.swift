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
    private var isActive = false

    init(onChange: @escaping @Sendable () -> Void) {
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
        isActive = (s1 == noErr || s2 == noErr)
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
        devicesBlock = nil
        defaultInputBlock = nil
    }
}

enum AudioDeviceManager {
    /// FourCC `'ispk'` (MacBook internal speakers).
    static let internalSpeakerDataSource: UInt32 = 0x6973706B
    /// FourCC `'hdpn'` (wired 3.5 mm headphones).
    static let headphoneDataSource: UInt32 = 0x6864706E

    /// Filters out private CoreAudio VoiceProcessingIO / HAL / Process Tap aggregate devices so
    /// they never clutter the Microphone picker or trigger device-change loops.
    static func isInternalAggregateDevice(uid: String, name: String) -> Bool {
        uid.hasPrefix("VPAUAggregateAudioDevice")
            || uid.hasPrefix("CADefaultDeviceAggregate")
            || uid.hasPrefix(SystemAudioTap.aggregateUIDPrefix)
            || name.hasPrefix("VPAUAggregateAudioDevice")
            || name.hasPrefix("CADefaultDeviceAggregate")
            || name == "VoiceMoreSystemAudioTap"
    }

    static func defaultOutputDeviceID() -> AudioDeviceID? {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultOutputDevice,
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

    static func deviceUID(for deviceID: AudioDeviceID) -> String? {
        stringProperty(kAudioDevicePropertyDeviceUID, for: deviceID)
    }

    /// Pure classification helper determining whether an output route is speaker-like (can bleed
    /// into the microphone) vs headphone-like (isolated from the microphone -> smart bypass).
    static func isSpeakerOutput(transportType: UInt32, dataSource: UInt32?, name: String) -> Bool {
        // Bluetooth outputs (AirPods / wireless headsets) do not acoustically bleed into desk mics
        if transportType == kAudioDeviceTransportTypeBluetooth
            || transportType == kAudioDeviceTransportTypeBluetoothLE {
            return false
        }
        if let dataSource {
            if dataSource == headphoneDataSource {
                return false
            }
            if dataSource == internalSpeakerDataSource {
                return true
            }
        }
        let lower = name.lowercased()
        let headphoneKeywords = ["headphone", "headset", "airpods", "earpods", "earbuds", "耳机"]
        if headphoneKeywords.contains(where: { lower.contains($0) }) {
            return false
        }
        return true
    }

    static func isDefaultOutputSpeakerLike() -> Bool {
        guard let outID = defaultOutputDeviceID() else { return false }
        var transportAddr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyTransportType,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var transport: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        let tStatus = AudioObjectGetPropertyData(outID, &transportAddr, 0, nil, &size, &transport)
        guard tStatus == noErr else { return false }

        var dsAddr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDataSource,
            mScope: kAudioDevicePropertyScopeOutput,
            mElement: kAudioObjectPropertyElementMain
        )
        var dataSource: UInt32 = 0
        var dsSize = UInt32(MemoryLayout<UInt32>.size)
        let resolvedDS: UInt32? = AudioObjectGetPropertyData(outID, &dsAddr, 0, nil, &dsSize, &dataSource) == noErr
            ? dataSource
            : nil

        let name = stringProperty(kAudioObjectPropertyName, for: outID) ?? ""
        return isSpeakerOutput(transportType: transport, dataSource: resolvedDS, name: name)
    }

    static func isDefaultOutputPlayingAudio() -> Bool {
        guard let outID = defaultOutputDeviceID() else { return false }
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDeviceIsRunningSomewhere,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var isRunning: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        let status = AudioObjectGetPropertyData(outID, &address, 0, nil, &size, &isRunning)
        return status == noErr && isRunning != 0
    }

    /// Smart bypass gate: engage Process Tap + Hybrid RES only when a non-headphone speaker output
    /// is actively playing audio; otherwise stay on pure raw microphone with zero overhead.
    static func shouldEngageSpeakerEchoCancellation() -> Bool {
        isDefaultOutputSpeakerLike() && isDefaultOutputPlayingAudio()
    }

    static func defaultInputDeviceID() -> AudioDeviceID? {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultInputDevice,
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

    static func observeDeviceChanges(onChange: @escaping @Sendable () -> Void) -> AudioDeviceObserver {
        AudioDeviceObserver(onChange: onChange)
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
