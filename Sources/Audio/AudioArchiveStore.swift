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

    /// Saves 16 kHz mono Float32 PCM samples as compact AAC (.m4a) atomically and enforces `maxDiskBytes`.
    @discardableResult
    func save(
        samples: [Float],
        sampleRate: Double = 16_000,
        maxDiskBytes: Int64 = 500 * 1024 * 1024
    ) throws -> String {
        try saveAndEnforceBudget(
            samples: samples,
            sampleRate: sampleRate,
            maxDiskBytes: maxDiskBytes
        ).filename
    }

    /// Writes AAC to a hidden temp file, closes it so the MP4 moov atom is flushed to disk,
    /// atomically moves it into place, and enforces `maxDiskBytes` returning any evicted filenames.
    func saveAndEnforceBudget(
        samples: [Float],
        sampleRate: Double = 16_000,
        maxDiskBytes: Int64 = 500 * 1024 * 1024
    ) throws -> (filename: String, evictedFilenames: [String]) {
        guard !samples.isEmpty else {
            throw NSError(
                domain: "AudioArchiveStore",
                code: 1,
                userInfo: [NSLocalizedDescriptionKey: "Cannot archive empty audio buffer."]
            )
        }

        let filename = "rec-\(Int(Date().timeIntervalSince1970))-\(UUID().uuidString.prefix(8)).m4a"
        let tempURL = directoryURL.appendingPathComponent(".\(filename).tmp.m4a")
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

        let fm = FileManager.default
        do {
            // Scope AVAudioFile so it closes and flushes the MP4 moov atom BEFORE moving and sizing.
            try {
                let outputFile = try AVAudioFile(
                    forWriting: tempURL,
                    settings: aacSettings,
                    commonFormat: .pcmFormatFloat32,
                    interleaved: false
                )
                try outputFile.write(from: buffer)
            }()
            try fm.moveItem(at: tempURL, to: destination)
        } catch {
            try? fm.removeItem(at: tempURL)
            throw error
        }

        let evicted = enforceDiskBudget(maxBytes: maxDiskBytes, protectedFilenames: [filename])
        return (filename, evicted)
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
        let rawLength = audioFile.length
        guard rawLength > 0, processingFormat.sampleRate > 0, processingFormat.channelCount > 0 else {
            return []
        }

        // Read in chunks until EOF because compressed AAC (.m4a) length is an estimate and
        // ExtAudioFileRead may return partial frames per call.
        let chunkFrames: AVAudioFrameCount = 4096
        guard let chunkBuffer = AVAudioPCMBuffer(pcmFormat: processingFormat, frameCapacity: chunkFrames) else {
            return []
        }

        var monoPCM: [Float] = []
        monoPCM.reserveCapacity(Int(min(rawLength, 16_000 * 600)))

        while audioFile.framePosition < rawLength {
            let remaining = rawLength - audioFile.framePosition
            let framesToRead = AVAudioFrameCount(min(Int64(chunkFrames), remaining))
            guard framesToRead > 0 else { break }

            chunkBuffer.frameLength = 0
            do {
                try audioFile.read(into: chunkBuffer, frameCount: framesToRead)
            } catch let err as NSError where err.domain == NSOSStatusErrorDomain && err.code == Int(eofErr) {
                break
            }
            let readFrames = Int(chunkBuffer.frameLength)
            guard readFrames > 0 else { break }

            if let channels = chunkBuffer.floatChannelData {
                let chCount = Int(processingFormat.channelCount)
                if chCount == 1 {
                    monoPCM.append(contentsOf: UnsafeBufferPointer(start: channels[0], count: readFrames))
                } else {
                    let scale = 1.0 / Float(chCount)
                    for i in 0..<readFrames {
                        var sum: Float = 0
                        for ch in 0..<chCount { sum += channels[ch][i] }
                        monoPCM.append(sum * scale)
                    }
                }
            }
        }

        guard !monoPCM.isEmpty else { return [] }
        if processingFormat.sampleRate == 16_000 {
            return monoPCM
        }

        guard let monoSourceFormat = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: processingFormat.sampleRate,
            channels: 1,
            interleaved: false
        ), let sourceBuffer = AVAudioPCMBuffer(
            pcmFormat: monoSourceFormat,
            frameCapacity: AVAudioFrameCount(monoPCM.count)
        ), let srcPtr = sourceBuffer.floatChannelData?[0],
           let targetFormat = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: 16_000,
            channels: 1,
            interleaved: false
        ), let converter = AVAudioConverter(from: monoSourceFormat, to: targetFormat) else {
            throw NSError(
                domain: "AudioArchiveStore",
                code: 4,
                userInfo: [NSLocalizedDescriptionKey: "Failed to create audio decoder converter."]
            )
        }

        sourceBuffer.frameLength = AVAudioFrameCount(monoPCM.count)
        monoPCM.withUnsafeBufferPointer { buf in
            if let base = buf.baseAddress {
                srcPtr.update(from: base, count: monoPCM.count)
            }
        }

        let ratio = 16_000.0 / processingFormat.sampleRate
        let outFrames = AVAudioFrameCount(ceil(Double(monoPCM.count) * ratio)) + 64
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
            return sourceBuffer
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
    var progress: Double = 0
    private var player: AVAudioPlayer?
    private var progressTimer: Timer?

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
            guard audioPlayer.play() else {
                stop()
                return
            }
            self.player = audioPlayer
            self.playingRecordID = recordID
            self.progress = 0
            startProgressTimer()
        } catch {
            stop()
        }
    }

    func stop() {
        progressTimer?.invalidate()
        progressTimer = nil
        player?.stop()
        player = nil
        playingRecordID = nil
        progress = 0
    }

    private func startProgressTimer() {
        progressTimer?.invalidate()
        progressTimer = Timer.scheduledTimer(withTimeInterval: 0.05, repeats: true) { [weak self] _ in
            Task { @MainActor in
                guard let self, let player = self.player, player.duration > 0 else { return }
                self.progress = min(max(player.currentTime / player.duration, 0), 1)
            }
        }
    }

    nonisolated func audioPlayerDidFinishPlaying(_ player: AVAudioPlayer, successfully flag: Bool) {
        clearIfCurrent(player)
    }

    nonisolated func audioPlayerDecodeErrorDidOccur(_ player: AVAudioPlayer, error: (any Error)?) {
        clearIfCurrent(player)
    }

    private nonisolated func clearIfCurrent(_ target: AVAudioPlayer) {
        let finishedID = ObjectIdentifier(target)
        Task { @MainActor in
            if let current = self.player, ObjectIdentifier(current) == finishedID {
                self.progressTimer?.invalidate()
                self.progressTimer = nil
                self.player = nil
                self.playingRecordID = nil
                self.progress = 0
            }
        }
    }
}

extension AudioArchiveStore {
    /// Extracts normalized per-bar RMS amplitudes (0.18...1.0) from an archived recording
    /// using 92nd-percentile normalization + gentle compression so speech bursts look crisp and natural.
    static func waveformBars(for url: URL, barCount: Int = 48) -> [CGFloat] {
        guard barCount > 0,
              let file = try? AVAudioFile(forReading: url),
              file.length > 0 else {
            return fallbackWaveformBars(seed: url.lastPathComponent.hashValue, barCount: barCount)
        }
        let format = file.processingFormat
        let totalFrames = Int(file.length)
        let chunkFrames = max(1, min(totalFrames, 16_384))
        guard let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(chunkFrames)) else {
            return fallbackWaveformBars(seed: url.lastPathComponent.hashValue, barCount: barCount)
        }

        var sumSquares = Array(repeating: Double(0), count: barCount)
        var counts = Array(repeating: Int(0), count: barCount)
        let framesPerBar = max(1, totalFrames / barCount)
        var frameOffset = 0

        while file.framePosition < file.length {
            let remaining = Int(file.length - file.framePosition)
            let toRead = AVAudioFrameCount(min(chunkFrames, remaining))
            buffer.frameLength = 0
            do {
                try file.read(into: buffer, frameCount: toRead)
            } catch {
                break
            }
            let readCount = Int(buffer.frameLength)
            guard readCount > 0, let channel = buffer.floatChannelData?[0] else { break }

            let step = 4
            var idx = 0
            while idx < readCount {
                let sample = Double(channel[idx])
                let barIndex = min(barCount - 1, (frameOffset + idx) / framesPerBar)
                sumSquares[barIndex] += sample * sample
                counts[barIndex] += 1
                idx += step
            }
            frameOffset += readCount
        }

        let rmsValues: [Double] = (0..<barCount).map { i in
            counts[i] > 0 ? sqrt(sumSquares[i] / Double(counts[i])) : 0
        }
        let sortedNonZero = rmsValues.filter { $0 > 0.0001 }.sorted()
        guard !sortedNonZero.isEmpty else {
            return fallbackWaveformBars(seed: url.lastPathComponent.hashValue, barCount: barCount)
        }
        let refIndex = min(sortedNonZero.count - 1, Int(Double(sortedNonZero.count - 1) * 0.92))
        let refLevel = max(sortedNonZero[refIndex], 0.001)

        return rmsValues.map { rms in
            let norm = min(1.0, rms / refLevel)
            let curved = pow(norm, 0.55)
            return CGFloat(0.18 + curved * 0.82)
        }
    }

    static func fallbackWaveformBars(seed: Int, barCount: Int = 56) -> [CGFloat] {
        let base = Double(abs(seed % 997) + 1)
        return (0..<barCount).map { i in
            let v = abs(sin(Double(i) * 0.85 + base) * cos(Double(i) * 0.37 + base * 1.7))
            return CGFloat(0.16 + v * 0.84)
        }
    }
}
