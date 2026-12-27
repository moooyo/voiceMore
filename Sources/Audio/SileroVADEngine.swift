import Accelerate
import Foundation

/// Per-stream recurrent state for 16 kHz Silero VAD (512-sample / 32 ms frames).
struct SileroVADState: Sendable {
    var context: [Float]
    var hidden: [Float]
    var cell: [Float]
    var hasLSTMState: Bool

    static let initial = SileroVADState(
        context: Array(repeating: 0, count: SileroVADEngine.contextSize),
        hidden: Array(repeating: 0, count: SileroVADEngine.hiddenSize),
        cell: Array(repeating: 0, count: SileroVADEngine.hiddenSize),
        hasLSTMState: false
    )
}

enum SileroVADError: Error, LocalizedError, Sendable {
    case resourceNotFound
    case invalidWeights(String)
    case unexpectedFrameSize(expected: Int, got: Int)

    var errorDescription: String? {
        switch self {
        case .resourceNotFound:
            "Bundled silero_vad_16k.safetensors resource was not found."
        case .invalidWeights(let detail):
            "Invalid Silero VAD weights: \(detail)"
        case .unexpectedFrameSize(let expected, let got):
            "Expected \(expected) audio samples per VAD frame, got \(got)."
        }
    }
}

/// Pure-Swift + Accelerate CPU inference engine for 16 kHz Silero VAD (MIT-licensed weights).
/// Executes the exact STFT-Conv -> 4x Conv1d -> LSTM -> Linear forward pass with zero GPU/MLX overhead.
struct SileroVADEngine: Sendable {
    static let sampleRate = 16_000
    static let frameSize = 512
    static let contextSize = 64
    static let reflectPad = 64
    static let hiddenSize = 128

    // Pre-transposed weight matrices [inDim, outC] for direct row-major vDSP_mmul.
    private let stftWeightT: [Float]    // [256, 258]
    private let conv1WeightT: [Float]   // [387, 128]
    private let conv1Bias: [Float]      // [128]
    private let conv2WeightT: [Float]   // [384, 64]
    private let conv2Bias: [Float]      // [64]
    private let conv3WeightT: [Float]   // [192, 64]
    private let conv3Bias: [Float]      // [64]
    private let conv4WeightT: [Float]   // [192, 128]
    private let conv4Bias: [Float]      // [128]
    private let lstmWxT: [Float]        // [128, 512]
    private let lstmWhT: [Float]        // [128, 512]
    private let lstmBias: [Float]       // [512]
    private let finalWeight: [Float]    // [128]
    private let finalBias: Float

    static func loadBundled(in bundle: Bundle = .main) throws -> SileroVADEngine {
        guard let url = bundle.url(forResource: "silero_vad_16k", withExtension: "safetensors") else {
            throw SileroVADError.resourceNotFound
        }
        return try SileroVADEngine(weightsURL: url)
    }

    init(weightsURL: URL) throws {
        let data = try Data(contentsOf: weightsURL)
        let tensors = try Self.parseSafetensorsFloat32(data)

        func require(_ key: String, count: Int) throws -> [Float] {
            guard let values = tensors[key], values.count == count else {
                throw SileroVADError.invalidWeights("Missing or malformed tensor \(key)")
            }
            return values
        }

        let stftW = try require("vad_16k.stft_conv.weight", count: 258 * 256)
        let c1W = try require("vad_16k.conv1.weight", count: 128 * 3 * 129)
        let c1B = try require("vad_16k.conv1.bias", count: 128)
        let c2W = try require("vad_16k.conv2.weight", count: 64 * 3 * 128)
        let c2B = try require("vad_16k.conv2.bias", count: 64)
        let c3W = try require("vad_16k.conv3.weight", count: 64 * 3 * 64)
        let c3B = try require("vad_16k.conv3.bias", count: 64)
        let c4W = try require("vad_16k.conv4.weight", count: 128 * 3 * 64)
        let c4B = try require("vad_16k.conv4.bias", count: 128)
        let wx = try require("vad_16k.lstm.Wx", count: 512 * 128)
        let wh = try require("vad_16k.lstm.Wh", count: 512 * 128)
        let lBias = try require("vad_16k.lstm.bias", count: 512)
        let fW = try require("vad_16k.final_conv.weight", count: 128)
        let fB = try require("vad_16k.final_conv.bias", count: 1)

        self.stftWeightT = Self.transpose(stftW, rows: 258, cols: 256)
        self.conv1WeightT = Self.transpose(c1W, rows: 128, cols: 387)
        self.conv1Bias = c1B
        self.conv2WeightT = Self.transpose(c2W, rows: 64, cols: 384)
        self.conv2Bias = c2B
        self.conv3WeightT = Self.transpose(c3W, rows: 64, cols: 192)
        self.conv3Bias = c3B
        self.conv4WeightT = Self.transpose(c4W, rows: 128, cols: 192)
        self.conv4Bias = c4B
        self.lstmWxT = Self.transpose(wx, rows: 512, cols: 128)
        self.lstmWhT = Self.transpose(wh, rows: 512, cols: 128)
        self.lstmBias = lBias
        self.finalWeight = fW
        self.finalBias = fB[0]
    }

    /// Evaluates one 512-sample (32 ms) 16 kHz mono frame and advances `state`, returning speech probability in (0, 1).
    func feed(frame: [Float], state: inout SileroVADState) throws -> Float {
        guard frame.count == Self.frameSize else {
            throw SileroVADError.unexpectedFrameSize(expected: Self.frameSize, got: frame.count)
        }

        // 1. Prepend 64-sample context (576 samples) and right reflect-pad by 64 samples (640 samples).
        var window = [Float](repeating: 0, count: 640)
        for i in 0..<Self.contextSize {
            window[i] = state.context[i]
        }
        for i in 0..<Self.frameSize {
            window[Self.contextSize + i] = frame[i]
        }
        // Reflect indices: 574, 573, ..., 511
        let baseLen = Self.contextSize + Self.frameSize
        for i in 0..<Self.reflectPad {
            window[baseLen + i] = window[baseLen - 2 - i]
        }

        // Update rolling context to the last 64 samples of the current frame.
        let tailStart = Self.frameSize - Self.contextSize
        for i in 0..<Self.contextSize {
            state.context[i] = frame[tailStart + i]
        }

        // 2. STFT conv1d: 4 windows of 256 samples (stride 128) -> [4, 258] -> magnitude [4, 129].
        var stftCols = [Float](repeating: 0, count: 4 * 256)
        for t in 0..<4 {
            let srcStart = t * 128
            let dstStart = t * 256
            for k in 0..<256 {
                stftCols[dstStart + k] = window[srcStart + k]
            }
        }
        var stftOut = [Float](repeating: 0, count: 4 * 258)
        vDSP_mmul(stftCols, 1, stftWeightT, 1, &stftOut, 1, 4, 258, 256)

        var mag = [Float](repeating: 0, count: 4 * 129)
        for t in 0..<4 {
            let srcBase = t * 258
            let dstBase = t * 129
            for f in 0..<129 {
                let re = stftOut[srcBase + f]
                let im = stftOut[srcBase + 129 + f]
                mag[dstBase + f] = sqrtf(re * re + im * im)
            }
        }

        // 3. Four Conv1d + ReLU blocks: [4,129] -> [4,128] -> [2,64] -> [1,64] -> [1,128].
        let h1 = Self.conv1dReLU(
            input: mag, length: 4, inChannels: 129,
            weightT: conv1WeightT, bias: conv1Bias, outChannels: 128,
            kernelSize: 3, stride: 1, pad: 1
        )
        let h2 = Self.conv1dReLU(
            input: h1, length: 4, inChannels: 128,
            weightT: conv2WeightT, bias: conv2Bias, outChannels: 64,
            kernelSize: 3, stride: 2, pad: 1
        )
        let h3 = Self.conv1dReLU(
            input: h2, length: 2, inChannels: 64,
            weightT: conv3WeightT, bias: conv3Bias, outChannels: 64,
            kernelSize: 3, stride: 2, pad: 1
        )
        let h4 = Self.conv1dReLU(
            input: h3, length: 1, inChannels: 64,
            weightT: conv4WeightT, bias: conv4Bias, outChannels: 128,
            kernelSize: 3, stride: 1, pad: 1
        )

        // 4. Single-step LSTM (128 -> 128), gates ordered [i, f, g, o].
        var wxOut = [Float](repeating: 0, count: 512)
        vDSP_mmul(h4, 1, lstmWxT, 1, &wxOut, 1, 1, 512, 128)
        var ifgo = [Float](repeating: 0, count: 512)
        vDSP_vadd(wxOut, 1, lstmBias, 1, &ifgo, 1, 512)

        if state.hasLSTMState {
            var hh = [Float](repeating: 0, count: 512)
            vDSP_mmul(state.hidden, 1, lstmWhT, 1, &hh, 1, 1, 512, 128)
            var summed = [Float](repeating: 0, count: 512)
            vDSP_vadd(ifgo, 1, hh, 1, &summed, 1, 512)
            ifgo = summed
        }

        for j in 0..<Self.hiddenSize {
            let gi = 1.0 / (1.0 + expf(-ifgo[j]))
            let gf = 1.0 / (1.0 + expf(-ifgo[128 + j]))
            let gg = tanhf(ifgo[256 + j])
            let go = 1.0 / (1.0 + expf(-ifgo[384 + j]))

            let nextCell = state.hasLSTMState ? (gf * state.cell[j] + gi * gg) : (gi * gg)
            let nextHidden = go * tanhf(nextCell)
            state.cell[j] = nextCell
            state.hidden[j] = nextHidden
        }
        state.hasLSTMState = true

        // 5. Final 1x1 conv on ReLU(hidden) + sigmoid.
        let reluHidden = state.hidden.map { $0 > 0 ? $0 : 0 }
        var dot: Float = 0
        vDSP_dotpr(reluHidden, 1, finalWeight, 1, &dot, vDSP_Length(Self.hiddenSize))
        let logit = dot + finalBias
        return 1.0 / (1.0 + expf(-logit))
    }

    // MARK: - Helpers

    private static func conv1dReLU(
        input: [Float],
        length: Int,
        inChannels: Int,
        weightT: [Float],
        bias: [Float],
        outChannels: Int,
        kernelSize: Int,
        stride: Int,
        pad: Int
    ) -> [Float] {
        let outLength = (length + 2 * pad - kernelSize) / stride + 1
        let colWidth = kernelSize * inChannels
        var cols = [Float](repeating: 0, count: outLength * colWidth)

        for t in 0..<outLength {
            let inBase = t * stride - pad
            let dstRow = t * colWidth
            for k in 0..<kernelSize {
                let pos = inBase + k
                if pos >= 0 && pos < length {
                    let srcOffset = pos * inChannels
                    let dstOffset = dstRow + k * inChannels
                    for c in 0..<inChannels {
                        cols[dstOffset + c] = input[srcOffset + c]
                    }
                }
            }
        }

        var out = [Float](repeating: 0, count: outLength * outChannels)
        vDSP_mmul(
            cols, 1,
            weightT, 1,
            &out, 1,
            vDSP_Length(outLength),
            vDSP_Length(outChannels),
            vDSP_Length(colWidth)
        )

        for t in 0..<outLength {
            let rowStart = t * outChannels
            for c in 0..<outChannels {
                let v = out[rowStart + c] + bias[c]
                out[rowStart + c] = v > 0 ? v : 0
            }
        }
        return out
    }

    private static func transpose(_ matrix: [Float], rows: Int, cols: Int) -> [Float] {
        var out = [Float](repeating: 0, count: rows * cols)
        vDSP_mtrans(matrix, 1, &out, 1, vDSP_Length(cols), vDSP_Length(rows))
        return out
    }

    private struct TensorEntry: Decodable {
        let dtype: String
        let shape: [Int]
        let data_offsets: [Int]
    }

    private static func parseSafetensorsFloat32(_ data: Data) throws -> [String: [Float]] {
        guard data.count >= 8 else {
            throw SileroVADError.invalidWeights("File truncated before header length")
        }
        let headerLength = data.withUnsafeBytes { ptr -> Int in
            let le = ptr.loadUnaligned(fromByteOffset: 0, as: UInt64.self)
            return Int(UInt64(littleEndian: le))
        }
        let payloadStart = 8 + headerLength
        guard headerLength > 0, payloadStart <= data.count else {
            throw SileroVADError.invalidWeights("Invalid safetensors header length")
        }

        let headerData = data.subdata(in: 8..<payloadStart)
        let rawMap = try JSONSerialization.jsonObject(with: headerData) as? [String: Any]
        guard let rawMap else {
            throw SileroVADError.invalidWeights("Header JSON is not an object")
        }

        var result: [String: [Float]] = [:]
        result.reserveCapacity(rawMap.count)
        let decoder = JSONDecoder()

        for (key, value) in rawMap where key != "__metadata__" {
            guard JSONSerialization.isValidJSONObject(value),
                  let entryData = try? JSONSerialization.data(withJSONObject: value),
                  let entry = try? decoder.decode(TensorEntry.self, from: entryData) else {
                continue
            }
            guard entry.dtype == "F32", entry.data_offsets.count == 2 else {
                throw SileroVADError.invalidWeights("Unsupported tensor \(key) dtype=\(entry.dtype)")
            }
            let start = payloadStart + entry.data_offsets[0]
            let end = payloadStart + entry.data_offsets[1]
            let byteCount = end - start
            guard start >= payloadStart, end <= data.count, byteCount >= 0, byteCount % 4 == 0 else {
                throw SileroVADError.invalidWeights("Out-of-bounds tensor \(key)")
            }

            let floatCount = byteCount / 4
            var floats = [Float](repeating: 0, count: floatCount)
            data.withUnsafeBytes { rawBuf in
                guard let base = rawBuf.baseAddress else { return }
                let src = base.advanced(by: start)
                floats.withUnsafeMutableBytes { dstBuf in
                    if let dst = dstBuf.baseAddress {
                        memcpy(dst, src, byteCount)
                    }
                }
            }
            result[key] = floats
        }
        return result
    }
}
