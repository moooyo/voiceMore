import AVFoundation
import Foundation
import Observation

/// Persists compressed 16 kHz mono AAC (.m4a) recordings for History playback and one-click retry,
/// enforcing a rolling disk budget (default 500 MB) by pruning oldest recordings automatically.
final class AudioArchiveStore: @unchecked Sendable {
    let directoryURL: URL

    static func defaultDirectoryURL() throws -> URL {
        let appSupport = try FileManager.default.url(
            for: .applicationSupportDirectory,
            in: .userDomainMask,
            appropriateFor: nil,
            create: true
        )
        let dir = appSupport
            .appendingPathComponent("VoiceMore", isDirectory: true)
            .appendingPathComponent("recordings", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }

    init(directoryURL: URL) throws {
        self.directoryURL = directoryURL
        try FileManager.default.createDirectory(at: directoryURL, withIntermediateDirectories: true)
    }

    convenience init() throws {
        try self.init(directoryURL: Self.defaultDirectoryURL())
    }

    func fileURL(for filename: String) -> URL? {
        let trimmed = filename.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, !trimmed.contains("/") else { return nil }
        let url = directoryURL.appendingPathComponent(trimmed)
        return FileManager.default.fileExists(atPath: url.path) ? url : nil
    }

    /// Saves 16 kHz mono Float32 PCM samples as compact AAC (.m4a) and enforces `maxDiskBytes`.
    @discardableResult
    func save(
        samples: [Float],
        sampleRate: Double = 16_000,
        maxDiskBytes: Int64 = 500 * 1024 * 1024
    ) throws -> String {
        guard !samples.isEmpty else {
            throw NSError(
                domain: "AudioArchiveStore",
                code: 1,
                userInfo: [NSLocalizedDescriptionKey: "Cannot archive empty audio buffer."]
            )
        }

        let filename = "rec-\(Int(Date().timeIntervalSince1970))-\(UUID().uuidString.prefix(8)).m4a"
        let destination = directoryURL.appendingPathComponent(filename)

        guard let pcmFormat = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: sampleRate,
            channels: 1,
            interleaved: false
        ), let buffer = AVAudioPCMBuffer(
            pcmFormat: pcmFormat,
            frameCapacity: AVAudioFrameCount(samples.count)
        ), let channelData = buffer.floatChannelData?[0] else {
            throw NSError(
                domain: "AudioArchiveStore",
                code: 2,
                userInfo: [NSLocalizedDescriptionKey: "Failed to allocate PCM buffer for archiving."]
            )
        }

        buffer.frameLength = AVAudioFrameCount(samples.count)
        samples.withUnsafeBufferPointer { src in
            if let base = src.baseAddress {
                channelData.update(from: base, count: samples.count)
            }
        }

        let aacSettings: [String: Any] = [
            AVFormatIDKey: kAudioFormatMPEG4AAC,
            AVSampleRateKey: sampleRate,
            AVNumberOfChannelsKey: 1,
            AVEncoderBitRateKey: 24_000
        ]

        let outputFile = try AVAudioFile(
            forWriting: destination,
            settings: aacSettings,
            commonFormat: .pcmFormatFloat32,
            interleaved: false
        )
        try outputFile.write(from: buffer)

        enforceDiskBudget(maxBytes: maxDiskBytes, protectedFilenames: [filename])
        return filename
    }

    /// Decodes an archived `.m4a` recording back into 16 kHz mono Float32 PCM samples for ASR retry.
    func loadSamples16kMono(filename: String) throws -> [Float] {
        guard let url = fileURL(for: filename) else {
            throw NSError(
                domain: "AudioArchiveStore",
                code: 3,
                userInfo: [NSLocalizedDescriptionKey: String(localized: "Archived audio file not found.")]
            )
        }

        let audioFile = try AVAudioFile(forReading: url)
        let processingFormat = audioFile.processingFormat
        let totalFrames = AVAudioFrameCount(audioFile.length)
        guard totalFrames > 0,
              let inputBuffer = AVAudioPCMBuffer(pcmFormat: processingFormat, frameCapacity: totalFrames) else {
            return []
        }
        try audioFile.read(into: inputBuffer)

        if processingFormat.sampleRate == 16_000,
           processingFormat.channelCount == 1,
           processingFormat.commonFormat == .pcmFormatFloat32,
           let ptr = inputBuffer.floatChannelData?[0] {
            return Array(UnsafeBufferPointer(start: ptr, count: Int(inputBuffer.frameLength)))
        }

        guard let targetFormat = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: 16_000,
            channels: 1,
            interleaved: false
        ), let converter = AVAudioConverter(from: processingFormat, to: targetFormat) else {
            throw NSError(
                domain: "AudioArchiveStore",
                code: 4,
                userInfo: [NSLocalizedDescriptionKey: "Failed to create audio decoder converter."]
            )
        }

        let ratio = 16_000.0 / processingFormat.sampleRate
        let outFrames = AVAudioFrameCount(ceil(Double(inputBuffer.frameLength) * ratio)) + 64
        guard let outBuffer = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: outFrames) else {
            return []
        }

        var error: NSError?
        var consumed = false
        let status = converter.convert(to: outBuffer, error: &error) { _, outStatus in
            if consumed {
                outStatus.pointee = .endOfStream
                return nil
            }
            consumed = true
            outStatus.pointee = .haveData
            return inputBuffer
        }

        guard status != .error, error == nil, let ptr = outBuffer.floatChannelData?[0] else {
            throw error ?? NSError(
                domain: "AudioArchiveStore",
                code: 5,
                userInfo: [NSLocalizedDescriptionKey: "Audio decoding failed."]
            )
        }
        return Array(UnsafeBufferPointer(start: ptr, count: Int(outBuffer.frameLength)))
    }

    func delete(filename: String) {
        guard let url = fileURL(for: filename) else { return }
        try? FileManager.default.removeItem(at: url)
    }

    func delete(filenames: [String]) {
        for name in filenames {
            delete(filename: name)
        }
    }

    func deleteAll() {
        let fm = FileManager.default
        guard let items = try? fm.contentsOfDirectory(at: directoryURL, includingPropertiesForKeys: nil) else {
            return
        }
        for item in items {
            try? fm.removeItem(at: item)
        }
    }

    func totalDiskBytes() -> Int64 {
        let fm = FileManager.default
        guard let items = try? fm.contentsOfDirectory(
            at: directoryURL,
            includingPropertiesForKeys: [.fileSizeKey],
            options: [.skipsHiddenFiles]
        ) else {
            return 0
        }
        return items.reduce(0) { total, url in
            let size = (try? url.resourceValues(forKeys: [.fileSizeKey]).fileSize) ?? 0
            return total + Int64(size)
        }
    }

    @discardableResult
    func enforceDiskBudget(maxBytes: Int64, protectedFilenames: Set<String> = []) -> [String] {
        guard maxBytes > 0 else { return [] }
        let fm = FileManager.default
        guard let items = try? fm.contentsOfDirectory(
            at: directoryURL,
            includingPropertiesForKeys: [.fileSizeKey, .contentModificationDateKey],
            options: [.skipsHiddenFiles]
        ) else {
            return []
        }

        struct Entry {
            let url: URL
            let size: Int64
            let modified: Date
        }

        let entries: [Entry] = items.map { url in
            let vals = try? url.resourceValues(forKeys: [.fileSizeKey, .contentModificationDateKey])
            return Entry(
                url: url,
                size: Int64(vals?.fileSize ?? 0),
                modified: vals?.contentModificationDate ?? .distantPast
            )
        }
        .sorted { $0.modified < $1.modified }

        var total = entries.reduce(Int64(0)) { $0 + $1.size }
        var removed: [String] = []
        for entry in entries where total > maxBytes {
            let name = entry.url.lastPathComponent
            if protectedFilenames.contains(name) { continue }
            if (try? fm.removeItem(at: entry.url)) != nil {
                total -= entry.size
                removed.append(name)
            }
        }
        return removed
    }
}

@MainActor
@Observable
final class AudioPlaybackController: NSObject, AVAudioPlayerDelegate {
    var playingRecordID: Int64?
    private var player: AVAudioPlayer?

    func togglePlay(recordID: Int64, url: URL) {
        if playingRecordID == recordID {
            stop()
            return
        }
        stop()
        do {
            let audioPlayer = try AVAudioPlayer(contentsOf: url)
            audioPlayer.delegate = self
            audioPlayer.prepareToPlay()
            audioPlayer.play()
            self.player = audioPlayer
            self.playingRecordID = recordID
        } catch {
            stop()
        }
    }

    func stop() {
        player?.stop()
        player = nil
        playingRecordID = nil
    }

    nonisolated func audioPlayerDidFinishPlaying(_ player: AVAudioPlayer, successfully flag: Bool) {
        let finishedID = ObjectIdentifier(player)
        Task { @MainActor in
            if let current = self.player, ObjectIdentifier(current) == finishedID {
                self.player = nil
                self.playingRecordID = nil
            }
        }
    }
}
