import Accelerate
import Foundation

enum DTLN128Error: Error, LocalizedError, Sendable {
    case resourceNotFound
    case invalidWeights(String)
    case fftSetupFailed

    var errorDescription: String? {
        switch self {
        case .resourceNotFound:
            "Bundled dtln_aec_128.safetensors resource was not found."
        case .invalidWeights(let detail):
            "Invalid DTLN-AEC 128 weights: \(detail)"
        case .fftSetupFailed:
            "Failed to create vDSP 512-point FFT setup."
        }
    }
}

/// Reusable mutable recurrent state and pre-allocated scratch buffers for streaming DTLN-AEC 128.
/// All buffers are allocated once per recording session so the 125 Hz audio loop is allocation-free.
final class DTLN128State {
    static let blockLen = 512
    static let blockShift = 128
    static let fftBins = 257
    static let hiddenSize = 128

    // Rolling STFT input/output overlap-add buffers
    var inBuffer = [Float](repeating: 0, count: blockLen)
    var lpbBuffer = [Float](repeating: 0, count: blockLen)
    var outBuffer = [Float](repeating: 0, count: blockLen)

    // Stage 1 LSTM states
    var s1H1 = [Float](repeating: 0, count: hiddenSize)
    var s1C1 = [Float](repeating: 0, count: hiddenSize)
    var s1H2 = [Float](repeating: 0, count: hiddenSize)
    var s1C2 = [Float](repeating: 0, count: hiddenSize)

    // Stage 2 LSTM states
    var s2H1 = [Float](repeating: 0, count: hiddenSize)
    var s2C1 = [Float](repeating: 0, count: hiddenSize)
    var s2H2 = [Float](repeating: 0, count: hiddenSize)
    var s2C2 = [Float](repeating: 0, count: hiddenSize)

    // Pre-allocated FFT & neural scratch buffers
    var inReal = [Float](repeating: 0, count: blockLen / 2)
    var inImag = [Float](repeating: 0, count: blockLen / 2)
    var lpbReal = [Float](repeating: 0, count: blockLen / 2)
    var lpbImag = [Float](repeating: 0, count: blockLen / 2)
    var inMag = [Float](repeating: 0, count: fftBins)
    var lpbMag = [Float](repeating: 0, count: fftBins)
    var s1Concat = [Float](repeating: 0, count: fftBins * 2)
    var gates = [Float](repeating: 0, count: hiddenSize * 4)
    var whGates = [Float](repeating: 0, count: hiddenSize * 4)
    var s1Mask = [Float](repeating: 0, count: fftBins)
    var estTime = [Float](repeating: 0, count: blockLen)
    var encIn = [Float](repeating: 0, count: blockLen)
    var encLpb = [Float](repeating: 0, count: blockLen)
    var s2Concat = [Float](repeating: 0, count: blockLen * 2)
    var s2Mask = [Float](repeating: 0, count: blockLen)
    var maskedEnc = [Float](repeating: 0, count: blockLen)
    var outBlock = [Float](repeating: 0, count: blockLen)

    func reset() {
        inBuffer.withUnsafeMutableBufferPointer { vDSP_vclr($0.baseAddress!, 1, vDSP_Length($0.count)) }
        lpbBuffer.withUnsafeMutableBufferPointer { vDSP_vclr($0.baseAddress!, 1, vDSP_Length($0.count)) }
        outBuffer.withUnsafeMutableBufferPointer { vDSP_vclr($0.baseAddress!, 1, vDSP_Length($0.count)) }
        s1H1.withUnsafeMutableBufferPointer { vDSP_vclr($0.baseAddress!, 1, vDSP_Length($0.count)) }
        s1C1.withUnsafeMutableBufferPointer { vDSP_vclr($0.baseAddress!, 1, vDSP_Length($0.count)) }
        s1H2.withUnsafeMutableBufferPointer { vDSP_vclr($0.baseAddress!, 1, vDSP_Length($0.count)) }
        s1C2.withUnsafeMutableBufferPointer { vDSP_vclr($0.baseAddress!, 1, vDSP_Length($0.count)) }
        s2H1.withUnsafeMutableBufferPointer { vDSP_vclr($0.baseAddress!, 1, vDSP_Length($0.count)) }
        s2C1.withUnsafeMutableBufferPointer { vDSP_vclr($0.baseAddress!, 1, vDSP_Length($0.count)) }
        s2H2.withUnsafeMutableBufferPointer { vDSP_vclr($0.baseAddress!, 1, vDSP_Length($0.count)) }
        s2C2.withUnsafeMutableBufferPointer { vDSP_vclr($0.baseAddress!, 1, vDSP_Length($0.count)) }
    }
}

/// Pure-Swift + Accelerate inference engine for MIT-licensed DTLN-AEC 128 (16 kHz, 8 ms hop).
/// Runs Stage-2 neural residual echo suppression directly on CPU via BLAS/vDSP with zero external dependencies.
final class DTLN128Engine: @unchecked Sendable {
    static let sampleRate = 16_000
    static let blockLen = DTLN128State.blockLen
    static let blockShift = DTLN128State.blockShift
    static let fftBins = DTLN128State.fftBins
    static let hiddenSize = DTLN128State.hiddenSize
    private static let fftLog2N: vDSP_Length = 9 // 2^9 = 512
    private static let normEps: Float = 1e-7

    private let fftSetup: FFTSetup

    // Stage 1 weights (row-major [outDim, inDim] for cblas_sgemv CblasNoTrans)
    private let s1LnInGamma: [Float]    // [257]
    private let s1LnInBeta: [Float]     // [257]
    private let s1LnLpbGamma: [Float]   // [257]
    private let s1LnLpbBeta: [Float]    // [257]
    private let s1Lstm1Wx: [Float]      // [512, 514]
    private let s1Lstm1Wh: [Float]      // [512, 128]
    private let s1Lstm1B: [Float]       // [512]
    private let s1Lstm2Wx: [Float]      // [512, 128]
    private let s1Lstm2Wh: [Float]      // [512, 128]
    private let s1Lstm2B: [Float]       // [512]
    private let s1DenseW: [Float]       // [257, 128]
    private let s1DenseB: [Float]       // [257]

    // Stage 2 weights
    private let s2EncW: [Float]         // [512, 512]
    private let s2LnInGamma: [Float]    // [512]
    private let s2LnInBeta: [Float]     // [512]
    private let s2LnLpbGamma: [Float]   // [512]
    private let s2LnLpbBeta: [Float]    // [512]
    private let s2Lstm1Wx: [Float]      // [512, 1024]
    private let s2Lstm1Wh: [Float]      // [512, 128]
    private let s2Lstm1B: [Float]       // [512]
    private let s2Lstm2Wx: [Float]      // [512, 128]
    private let s2Lstm2Wh: [Float]      // [512, 128]
    private let s2Lstm2B: [Float]       // [512]
    private let s2DenseW: [Float]       // [512, 128]
    private let s2DenseB: [Float]       // [512]
    private let s2DecW: [Float]         // [512, 512]

    static func loadBundled(in bundle: Bundle = .main) throws -> DTLN128Engine {
        guard let url = bundle.url(forResource: "dtln_aec_128", withExtension: "safetensors") else {
            throw DTLN128Error.resourceNotFound
        }
        return try DTLN128Engine(weightsURL: url)
    }

    init(weightsURL: URL) throws {
        guard let setup = vDSP_create_fftsetup(Self.fftLog2N, FFTRadix(kFFTRadix2)) else {
            throw DTLN128Error.fftSetupFailed
        }
        self.fftSetup = setup

        let data = try Data(contentsOf: weightsURL)
        let tensors = try Self.parseSafetensors(data)

        func require(_ key: String, count: Int) throws -> [Float] {
            guard let arr = tensors[key], arr.count == count else {
                throw DTLN128Error.invalidWeights("Missing or malformed tensor \(key) (expected \(count))")
            }
            return arr
        }

        s1LnInGamma  = try require("s1.ln_in.gamma", count: 257)
        s1LnInBeta   = try require("s1.ln_in.beta", count: 257)
        s1LnLpbGamma = try require("s1.ln_lpb.gamma", count: 257)
        s1LnLpbBeta  = try require("s1.ln_lpb.beta", count: 257)
        s1Lstm1Wx    = try require("s1.lstm1.Wx", count: 512 * 514)
        s1Lstm1Wh    = try require("s1.lstm1.Wh", count: 512 * 128)
        s1Lstm1B     = try require("s1.lstm1.b", count: 512)
        s1Lstm2Wx    = try require("s1.lstm2.Wx", count: 512 * 128)
        s1Lstm2Wh    = try require("s1.lstm2.Wh", count: 512 * 128)
        s1Lstm2B     = try require("s1.lstm2.b", count: 512)
        s1DenseW     = try require("s1.dense.W", count: 257 * 128)
        s1DenseB     = try require("s1.dense.b", count: 257)

        s2EncW       = try require("s2.enc.W", count: 512 * 512)
        s2LnInGamma  = try require("s2.ln_in.gamma", count: 512)
        s2LnInBeta   = try require("s2.ln_in.beta", count: 512)
        s2LnLpbGamma = try require("s2.ln_lpb.gamma", count: 512)
        s2LnLpbBeta  = try require("s2.ln_lpb.beta", count: 512)
        s2Lstm1Wx    = try require("s2.lstm1.Wx", count: 512 * 1024)
        s2Lstm1Wh    = try require("s2.lstm1.Wh", count: 512 * 128)
        s2Lstm1B     = try require("s2.lstm1.b", count: 512)
        s2Lstm2Wx    = try require("s2.lstm2.Wx", count: 512 * 128)
        s2Lstm2Wh    = try require("s2.lstm2.Wh", count: 512 * 128)
        s2Lstm2B     = try require("s2.lstm2.b", count: 512)
        s2DenseW     = try require("s2.dense.W", count: 512 * 128)
        s2DenseB     = try require("s2.dense.b", count: 512)
        s2DecW       = try require("s2.dec.W", count: 512 * 512)
    }

    deinit {
        vDSP_destroy_fftsetup(fftSetup)
    }

    /// Processes one 128-sample (8 ms) hop of `nearHop` and `refHop`, writing 128 cleaned output samples into `outHop`.
    /// Note: overlap-add introduces an inherent 384-sample (24 ms) algorithmic look-ahead delay; call `flushHop` 3 times on stop.
    func processHop(
        nearHop: UnsafePointer<Float>,
        refHop: UnsafePointer<Float>,
        outHop: UnsafeMutablePointer<Float>,
        state: DTLN128State
    ) {
        let shift = Self.blockShift
        let keep = Self.blockLen - shift

        // Shift rolling 512-sample input buffers by 128 samples
        state.inBuffer.withUnsafeMutableBufferPointer { buf in
            memmove(buf.baseAddress!, buf.baseAddress!.advanced(by: shift), keep * MemoryLayout<Float>.size)
            memcpy(buf.baseAddress!.advanced(by: keep), nearHop, shift * MemoryLayout<Float>.size)
        }
        state.lpbBuffer.withUnsafeMutableBufferPointer { buf in
            memmove(buf.baseAddress!, buf.baseAddress!.advanced(by: shift), keep * MemoryLayout<Float>.size)
            memcpy(buf.baseAddress!.advanced(by: keep), refHop, shift * MemoryLayout<Float>.size)
        }

        // 1. Forward 512-point real FFT on near and ref blocks (vDSP output is 2x standard DFT)
        forwardRealFFT(input: state.inBuffer, real: &state.inReal, imag: &state.inImag, magOut: &state.inMag)
        forwardRealFFT(input: state.lpbBuffer, real: &state.lpbReal, imag: &state.lpbImag, magOut: &state.lpbMag)

        // 2. Stage 1: log(mag^2 + eps) -> Instant LayerNorm -> concat[514] -> 2x LSTM(128) -> Dense(257) -> sigmoid
        logPowerLayerNorm(mag: state.inMag, gamma: s1LnInGamma, beta: s1LnInBeta, dst: &state.s1Concat, dstOffset: 0)
        logPowerLayerNorm(mag: state.lpbMag, gamma: s1LnLpbGamma, beta: s1LnLpbBeta, dst: &state.s1Concat, dstOffset: Self.fftBins)

        stepLSTM(
            x: state.s1Concat, xCount: 514,
            h: &state.s1H1, c: &state.s1C1,
            wx: s1Lstm1Wx, wh: s1Lstm1Wh, bias: s1Lstm1B,
            gates: &state.gates, whGates: &state.whGates
        )
        stepLSTM(
            x: state.s1H1, xCount: 128,
            h: &state.s1H2, c: &state.s1C2,
            wx: s1Lstm2Wx, wh: s1Lstm2Wh, bias: s1Lstm2B,
            gates: &state.gates, whGates: &state.whGates
        )

        // s1Mask = sigmoid(s1DenseW @ s1H2 + s1DenseB)
        gemvAddBias(mat: s1DenseW, rows: Self.fftBins, cols: 128, vec: state.s1H2, bias: s1DenseB, out: &state.s1Mask)
        applySigmoidInPlace(&state.s1Mask)

        // 3. Apply Stage-1 frequency mask and inverse real FFT -> estTime[512]
        state.inReal[0] *= state.s1Mask[0]
        state.inImag[0] *= state.s1Mask[Self.fftBins - 1]
        for k in 1..<(Self.blockLen / 2) {
            let m = state.s1Mask[k]
            state.inReal[k] *= m
            state.inImag[k] *= m
        }
        inverseRealFFT(real: &state.inReal, imag: &state.inImag, outTime: &state.estTime)

        // 4. Stage 2: Shared Conv1D encoder -> Instant LayerNorm -> concat[1024] -> 2x LSTM(128) -> Dense(512) -> sigmoid -> mask -> decoder
        gemvNoBias(mat: s2EncW, rows: 512, cols: 512, vec: state.estTime, out: &state.encIn)
        gemvNoBias(mat: s2EncW, rows: 512, cols: 512, vec: state.lpbBuffer, out: &state.encLpb)

        layerNorm(src: state.encIn, gamma: s2LnInGamma, beta: s2LnInBeta, dst: &state.s2Concat, dstOffset: 0)
        layerNorm(src: state.encLpb, gamma: s2LnLpbGamma, beta: s2LnLpbBeta, dst: &state.s2Concat, dstOffset: 512)

        stepLSTM(
            x: state.s2Concat, xCount: 1024,
            h: &state.s2H1, c: &state.s2C1,
            wx: s2Lstm1Wx, wh: s2Lstm1Wh, bias: s2Lstm1B,
            gates: &state.gates, whGates: &state.whGates
        )
        stepLSTM(
            x: state.s2H1, xCount: 128,
            h: &state.s2H2, c: &state.s2C2,
            wx: s2Lstm2Wx, wh: s2Lstm2Wh, bias: s2Lstm2B,
            gates: &state.gates, whGates: &state.whGates
        )

        gemvAddBias(mat: s2DenseW, rows: 512, cols: 128, vec: state.s2H2, bias: s2DenseB, out: &state.s2Mask)
        applySigmoidInPlace(&state.s2Mask)

        vDSP_vmul(state.encIn, 1, state.s2Mask, 1, &state.maskedEnc, 1, 512)
        gemvNoBias(mat: s2DecW, rows: 512, cols: 512, vec: state.maskedEnc, out: &state.outBlock)

        // 5. Overlap-add and emit leading 128 samples
        state.outBuffer.withUnsafeMutableBufferPointer { buf in
            let base = buf.baseAddress!
            memmove(base, base.advanced(by: shift), keep * MemoryLayout<Float>.size)
            vDSP_vclr(base.advanced(by: keep), 1, vDSP_Length(shift))
            vDSP_vadd(base, 1, state.outBlock, 1, base, 1, vDSP_Length(Self.blockLen))
            memcpy(outHop, base, shift * MemoryLayout<Float>.size)
        }
    }

    /// Evaluates a complete 16 kHz utterance offline (matching `run_aec.py` padding and trimming exactly).
    func processOffline(near: [Float], ref: [Float]) -> [Float] {
        let count = min(near.count, ref.count)
        guard count > 0 else { return [] }

        let padCount = Self.blockLen - Self.blockShift // 384 samples
        var nearPadded = [Float](repeating: 0, count: padCount + count + padCount)
        var refPadded = [Float](repeating: 0, count: padCount + count + padCount)
        nearPadded.replaceSubrange(padCount..<(padCount + count), with: near.prefix(count))
        refPadded.replaceSubrange(padCount..<(padCount + count), with: ref.prefix(count))

        let state = DTLN128State()
        let numBlocks = (nearPadded.count - padCount) / Self.blockShift
        var outAll = [Float](repeating: 0, count: nearPadded.count)

        nearPadded.withUnsafeBufferPointer { nPtr in
            refPadded.withUnsafeBufferPointer { rPtr in
                outAll.withUnsafeMutableBufferPointer { oPtr in
                    for idx in 0..<numBlocks {
                        let off = idx * Self.blockShift
                        processHop(
                            nearHop: nPtr.baseAddress!.advanced(by: off),
                            refHop: rPtr.baseAddress!.advanced(by: off),
                            outHop: oPtr.baseAddress!.advanced(by: off),
                            state: state
                        )
                    }
                }
            }
        }

        var result = Array(outAll[padCount..<(padCount + count)])
        var peak: Float = 0
        vDSP_maxmgv(result, 1, &peak, vDSP_Length(result.count))
        if peak > 1.0 {
            var scale = 0.99 / peak
            vDSP_vsmul(result, 1, &scale, &result, 1, vDSP_Length(result.count))
        }
        return result
    }

    // MARK: - Math Primitives

    private func forwardRealFFT(
        input: [Float],
        real: inout [Float],
        imag: inout [Float],
        magOut: inout [Float]
    ) {
        let half = Self.blockLen / 2
        real.withUnsafeMutableBufferPointer { rBuf in
            imag.withUnsafeMutableBufferPointer { iBuf in
                var split = DSPSplitComplex(realp: rBuf.baseAddress!, imagp: iBuf.baseAddress!)
                input.withUnsafeBytes { raw in
                    let complexPtr = raw.bindMemory(to: DSPComplex.self).baseAddress!
                    vDSP_ctoz(complexPtr, 2, &split, 1, vDSP_Length(half))
                }
                vDSP_fft_zrip(fftSetup, &split, 1, Self.fftLog2N, FFTDirection(kFFTDirection_Forward))
                // vDSP_fft_zrip output is 2x standard rfft; realp[0] = 2*DC, imagp[0] = 2*Nyquist
                magOut[0] = abs(rBuf[0]) * 0.5
                magOut[half] = abs(iBuf[0]) * 0.5
                for k in 1..<half {
                    magOut[k] = hypot(rBuf[k], iBuf[k]) * 0.5
                }
            }
        }
    }

    private func inverseRealFFT(
        real: inout [Float],
        imag: inout [Float],
        outTime: inout [Float]
    ) {
        let half = Self.blockLen / 2
        real.withUnsafeMutableBufferPointer { rBuf in
            imag.withUnsafeMutableBufferPointer { iBuf in
                var split = DSPSplitComplex(realp: rBuf.baseAddress!, imagp: iBuf.baseAddress!)
                vDSP_fft_zrip(fftSetup, &split, 1, Self.fftLog2N, FFTDirection(kFFTDirection_Inverse))
                outTime.withUnsafeMutableBytes { raw in
                    let complexPtr = raw.bindMemory(to: DSPComplex.self).baseAddress!
                    vDSP_ztoc(&split, 1, complexPtr, 2, vDSP_Length(half))
                }
            }
        }
        // Forward (x2) * Inverse (xN) = 2 * 512 = 1024
        var invScale: Float = 1.0 / Float(Self.blockLen * 2)
        vDSP_vsmul(outTime, 1, &invScale, &outTime, 1, vDSP_Length(Self.blockLen))
    }

    private func logPowerLayerNorm(
        mag: [Float],
        gamma: [Float],
        beta: [Float],
        dst: inout [Float],
        dstOffset: Int
    ) {
        let n = mag.count
        var sum: Double = 0
        for i in 0..<n {
            let v = log(mag[i] * mag[i] + Self.normEps)
            dst[dstOffset + i] = v
            sum += Double(v)
        }
        let mean = sum / Double(n)
        var varSum: Double = 0
        for i in 0..<n {
            let d = Double(dst[dstOffset + i]) - mean
            dst[dstOffset + i] = Float(d)
            varSum += d * d
        }
        let invStd = Float(1.0 / sqrt(varSum / Double(n) + Double(Self.normEps)))
        for i in 0..<n {
            dst[dstOffset + i] = dst[dstOffset + i] * invStd * gamma[i] + beta[i]
        }
    }

    private func layerNorm(
        src: [Float],
        gamma: [Float],
        beta: [Float],
        dst: inout [Float],
        dstOffset: Int
    ) {
        let n = src.count
        var sum: Double = 0
        for i in 0..<n {
            sum += Double(src[i])
        }
        let mean = sum / Double(n)
        var varSum: Double = 0
        for i in 0..<n {
            let d = Double(src[i]) - mean
            dst[dstOffset + i] = Float(d)
            varSum += d * d
        }
        let invStd = Float(1.0 / sqrt(varSum / Double(n) + Double(Self.normEps)))
        for i in 0..<n {
            dst[dstOffset + i] = dst[dstOffset + i] * invStd * gamma[i] + beta[i]
        }
    }

    private func gemvNoBias(mat: [Float], rows: Int, cols: Int, vec: [Float], out: inout [Float]) {
        vDSP_mmul(
            mat, 1,
            vec, 1,
            &out, 1,
            vDSP_Length(rows),
            1,
            vDSP_Length(cols)
        )
    }

    private func gemvAddBias(mat: [Float], rows: Int, cols: Int, vec: [Float], bias: [Float], out: inout [Float]) {
        vDSP_mmul(
            mat, 1,
            vec, 1,
            &out, 1,
            vDSP_Length(rows),
            1,
            vDSP_Length(cols)
        )
        vDSP_vadd(out, 1, bias, 1, &out, 1, vDSP_Length(rows))
    }

    private func stepLSTM(
        x: [Float],
        xCount: Int,
        h: inout [Float],
        c: inout [Float],
        wx: [Float],
        wh: [Float],
        bias: [Float],
        gates: inout [Float],
        whGates: inout [Float]
    ) {
        let hDim = Self.hiddenSize
        let gateCount = hDim * 4
        vDSP_mmul(wx, 1, x, 1, &gates, 1, vDSP_Length(gateCount), 1, vDSP_Length(xCount))
        vDSP_mmul(wh, 1, h, 1, &whGates, 1, vDSP_Length(gateCount), 1, vDSP_Length(hDim))
        vDSP_vadd(gates, 1, whGates, 1, &gates, 1, vDSP_Length(gateCount))
        vDSP_vadd(gates, 1, bias, 1, &gates, 1, vDSP_Length(gateCount))

        // Gate order verified against DTLN-aec TFLite graph: [i, f, g, o]
        for k in 0..<hDim {
            let iGate = 1.0 / (1.0 + exp(-gates[k]))
            let fGate = 1.0 / (1.0 + exp(-gates[hDim + k]))
            let gGate = tanh(gates[hDim * 2 + k])
            let oGate = 1.0 / (1.0 + exp(-gates[hDim * 3 + k]))
            let cNew = fGate * c[k] + iGate * gGate
            c[k] = cNew
            h[k] = oGate * tanh(cNew)
        }
    }

    private func applySigmoidInPlace(_ values: inout [Float]) {
        for i in values.indices {
            values[i] = 1.0 / (1.0 + exp(-values[i]))
        }
    }

    // MARK: - Safetensors Loader (F16 & F32)

    private struct TensorEntry: Decodable {
        let dtype: String
        let shape: [Int]
        let data_offsets: [Int]
    }

    private static func parseSafetensors(_ data: Data) throws -> [String: [Float]] {
        guard data.count >= 8 else {
            throw DTLN128Error.invalidWeights("File truncated before header length")
        }
        let headerLength = data.withUnsafeBytes { ptr -> Int in
            Int(UInt64(littleEndian: ptr.loadUnaligned(fromByteOffset: 0, as: UInt64.self)))
        }
        let payloadStart = 8 + headerLength
        guard headerLength > 0, payloadStart <= data.count else {
            throw DTLN128Error.invalidWeights("Invalid safetensors header length")
        }

        let headerData = data.subdata(in: 8..<payloadStart)
        guard let rawMap = try JSONSerialization.jsonObject(with: headerData) as? [String: Any] else {
            throw DTLN128Error.invalidWeights("Header JSON is not an object")
        }

        var result: [String: [Float]] = [:]
        result.reserveCapacity(rawMap.count)
        let decoder = JSONDecoder()

        for (key, value) in rawMap where key != "__metadata__" {
            guard JSONSerialization.isValidJSONObject(value),
                  let entryData = try? JSONSerialization.data(withJSONObject: value),
                  let entry = try? decoder.decode(TensorEntry.self, from: entryData),
                  entry.data_offsets.count == 2 else {
                continue
            }

            let start = payloadStart + entry.data_offsets[0]
            let end = payloadStart + entry.data_offsets[1]
            let byteCount = end - start
            guard start >= payloadStart, end <= data.count, byteCount >= 0 else {
                throw DTLN128Error.invalidWeights("Out-of-bounds tensor \(key)")
            }

            switch entry.dtype {
            case "F32":
                guard byteCount % 4 == 0 else {
                    throw DTLN128Error.invalidWeights("Misaligned F32 tensor \(key)")
                }
                var floats = [Float](repeating: 0, count: byteCount / 4)
                data.withUnsafeBytes { raw in
                    guard let base = raw.baseAddress else { return }
                    floats.withUnsafeMutableBytes { dst in
                        if let dstBase = dst.baseAddress {
                            memcpy(dstBase, base.advanced(by: start), byteCount)
                        }
                    }
                }
                result[key] = floats

            case "F16":
                guard byteCount % 2 == 0 else {
                    throw DTLN128Error.invalidWeights("Misaligned F16 tensor \(key)")
                }
                let count = byteCount / 2
                var floats = [Float](repeating: 0, count: count)
                data.withUnsafeBytes { raw in
                    guard let base = raw.baseAddress else { return }
                    let src = base.advanced(by: start)
                    for i in 0..<count {
                        let bits = src.loadUnaligned(fromByteOffset: i * 2, as: UInt16.self)
                        floats[i] = Float(Float16(bitPattern: UInt16(littleEndian: bits)))
                    }
                }
                result[key] = floats

            default:
                throw DTLN128Error.invalidWeights("Unsupported dtype \(entry.dtype) for tensor \(key)")
            }
        }
        return result
    }
}
