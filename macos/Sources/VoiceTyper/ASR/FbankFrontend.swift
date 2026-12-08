import Accelerate
import Foundation

/// Kaldi 兼容的 fbank 特征前端，参数对齐 `kaldi_native_fbank`（knf 1.22.3）在
/// `client-server/server/voice_typer_server/recognizer.py` 里的生效配置：
///
/// ```
/// frame_opts: samp_freq=16000  frame_length_ms=25  frame_shift_ms=10
///             dither=0  preemph_coeff=0.97  remove_dc_offset=true
///             window_type=hamming  round_to_power_of_two=true  snip_edges=true
/// mel_opts:   num_bins=80  low_freq=20  high_freq=0(→nyquist)  is_librosa=0
/// ```
///
/// 已用 `dump_reference_fixtures.py` 生成的金标准逐帧比对：max abs diff ≈ 6e-5
/// （详见 macos/DESIGN.md §4.2、FbankParityTests）。
struct FbankOptions {
    var sampleRate: Double = 16000
    var frameLengthMs: Double = 25
    var frameShiftMs: Double = 10
    var numMelBins: Int = 80
    var lowFreq: Double = 20
    /// 0 表示用 Nyquist（sampleRate/2）。
    var highFreq: Double = 0
    var preemphCoeff: Double = 0.97
    var removeDCOffset: Bool = true
}

/// 不足一帧（25ms @16kHz = 400 samples）的输入无法产出任何 fbank 帧。
/// 对应服务端 recognizer.py 的 `_MIN_SAMPLES = 400` 硬下限。
let fbankMinimumSamples = 400

final class FbankFrontend {
    private let opts: FbankOptions
    let frameLength: Int
    let frameShift: Int
    private let fftSize: Int
    private let window: [Float]
    /// 稠密行主序梅尔滤波器权重矩阵 `[fftSize/2 × numMelBins]`，供 `vDSP_mmul` 批量矩阵乘直调 AMX/NEON（P2-4）。
    private let melFilterMatrix: [Float]
    private let log2n: vDSP_Length
    private let fftSetup: FFTSetup

    init(opts: FbankOptions = FbankOptions()) {
        self.opts = opts
        self.frameLength = Int((opts.frameLengthMs * opts.sampleRate / 1000).rounded())
        self.frameShift = Int((opts.frameShiftMs * opts.sampleRate / 1000).rounded())

        var n = 1
        while n < frameLength { n <<= 1 } // round_to_power_of_two
        self.fftSize = n
        self.log2n = vDSP_Length(log2(Double(n)))
        self.fftSetup = vDSP_create_fftsetup(log2n, FFTRadix(kFFTRadix2))!

        // Hamming 窗，作用在原始 frameLength 个样本上（不是补零后的 fftSize）。
        var w = [Float](repeating: 0, count: frameLength)
        let denom = Double(frameLength - 1)
        for i in 0..<frameLength {
            w[i] = Float(0.54 - 0.46 * cos(2.0 * Double.pi * Double(i) / denom))
        }
        self.window = w

        let nyquist = opts.sampleRate / 2
        let highFreq = opts.highFreq > 0 ? opts.highFreq : nyquist
        func melScale(_ freq: Double) -> Double { 1127.0 * log(1.0 + freq / 700.0) }
        let melLow = melScale(opts.lowFreq)
        let melHigh = melScale(highFreq)
        let numBins = opts.numMelBins
        let melFreqDelta = (melHigh - melLow) / Double(numBins + 1)

        let numFFTBins = fftSize / 2
        let fftBinWidth = opts.sampleRate / Double(fftSize)

        var matrix = [Float](repeating: 0, count: numFFTBins * numBins)
        for bin in 0..<numBins {
            let leftMel = melLow + Double(bin) * melFreqDelta
            let centerMel = melLow + Double(bin + 1) * melFreqDelta
            let rightMel = melLow + Double(bin + 2) * melFreqDelta

            for fftBin in 0..<numFFTBins {
                let freq = Double(fftBin) * fftBinWidth
                let mel = melScale(freq)
                guard mel > leftMel, mel < rightMel else { continue }
                let weight = mel <= centerMel
                    ? (mel - leftMel) / (centerMel - leftMel)
                    : (rightMel - mel) / (rightMel - centerMel)
                matrix[fftBin * numBins + bin] = Float(weight)
            }
        }
        self.melFilterMatrix = matrix
    }

    deinit {
        vDSP_destroy_fftsetup(fftSetup)
    }

    /// - Parameter waveform: 原始 float32 采样，范围 [-1, 1]（尚未按 knf 约定乘以 32768）。
    /// - Returns: `[numFrames][numMelBins]` 的对数 mel 能量；样本不足一帧时返回空数组。
    func compute(_ waveform: [Float]) -> [[Float]] {
        let flat = computeFlat(waveform)
        guard flat.frameCount > 0 else { return [] }
        var result: [[Float]] = []
        result.reserveCapacity(flat.frameCount)
        let dim = flat.melDim
        for f in 0..<flat.frameCount {
            let start = f * dim
            result.append(Array(flat.features[start..<(start + dim)]))
        }
        return result
    }

    /// 扁平化批处理向量化 fbank 计算（S-5 / P2-4）：
    /// - 功率谱采用 `vDSP_zvmags` + `vDSP_vsmul` 向量化计算（消除逐 bin 标量平方和）；
    /// - 按批（最多 1024 帧，L2-cache 友好且无长音频内存尖峰）拼接 `[batch × fftBins]` 功率谱，
    ///   单次 `vDSP_mmul` 矩阵乘 `[batch × numMelBins]`（Apple Silicon 调度 AMX/NEON），
    ///   随后批量 `vDSP_vthr` 下限夹逼与 `vvlogf` 直接写入连续输出缓冲。
    func computeFlat(_ waveform: [Float]) -> (features: [Float], frameCount: Int, melDim: Int) {
        let n = waveform.count
        let numMelBins = opts.numMelBins
        guard n >= frameLength else { return ([], 0, numMelBins) }

        let numFrames = (n - frameLength) / frameShift + 1
        var output = [Float](repeating: 0, count: numFrames * numMelBins)

        let half = fftSize / 2
        let batchCapacity = min(numFrames, 1024)
        var frameBuf = [Float](repeating: 0, count: fftSize)
        var realp = [Float](repeating: 0, count: half)
        var imagp = [Float](repeating: 0, count: half)
        var powerBatch = [Float](repeating: 0, count: batchCapacity * half)
        var pcmScale: Float = 32768.0
        var logFloor: Float = Float.ulpOfOne

        waveform.withUnsafeBufferPointer { wavePtr in
            window.withUnsafeBufferPointer { winPtr in
                melFilterMatrix.withUnsafeBufferPointer { melPtr in
                    output.withUnsafeMutableBufferPointer { outPtr in
                        frameBuf.withUnsafeMutableBufferPointer { framePtr in
                            realp.withUnsafeMutableBufferPointer { realPtr in
                                imagp.withUnsafeMutableBufferPointer { imagPtr in
                                    powerBatch.withUnsafeMutableBufferPointer { batchPtr in
                                        let waveBase = wavePtr.baseAddress!
                                        let winBase = winPtr.baseAddress!
                                        let melBase = melPtr.baseAddress!
                                        let outBase = outPtr.baseAddress!
                                        let fBase = framePtr.baseAddress!
                                        let rBase = realPtr.baseAddress!
                                        let iBase = imagPtr.baseAddress!
                                        let pBatchBase = batchPtr.baseAddress!

                                        var batchStart = 0
                                        while batchStart < numFrames {
                                            let batchCount = min(batchCapacity, numFrames - batchStart)
                                            for localIdx in 0..<batchCount {
                                                let f = batchStart + localIdx
                                                let start = f * frameShift
                                                vDSP_vsmul(waveBase + start, 1, &pcmScale, fBase, 1, vDSP_Length(frameLength))
                                                if fftSize > frameLength {
                                                    vDSP_vclr(fBase + frameLength, 1, vDSP_Length(fftSize - frameLength))
                                                }

                                                if opts.removeDCOffset {
                                                    var mean: Float = 0
                                                    vDSP_meanv(fBase, 1, &mean, vDSP_Length(frameLength))
                                                    var negMean = -mean
                                                    vDSP_vsadd(fBase, 1, &negMean, fBase, 1, vDSP_Length(frameLength))
                                                }

                                                if opts.preemphCoeff != 0 {
                                                    // Kaldi 的预加重按倒序原地修改：x[i] -= coeff*x[i-1]（i 从高到低），
                                                    // 最后单独处理 x[0] -= coeff*x[0]。顺序不可颠倒，否则会用到"未来"的已修改值。
                                                    let coeff = Float(opts.preemphCoeff)
                                                    var i = frameLength - 1
                                                    while i > 0 {
                                                        fBase[i] -= coeff * fBase[i - 1]
                                                        i -= 1
                                                    }
                                                    fBase[0] -= coeff * fBase[0]
                                                }

                                                vDSP_vmul(fBase, 1, winBase, 1, fBase, 1, vDSP_Length(frameLength))
                                                computePowerSpectrum(
                                                    frameBase: fBase,
                                                    realBase: rBase,
                                                    imagBase: iBase,
                                                    powerOut: pBatchBase + localIdx * half
                                                )
                                            }

                                            // 整批功率谱 × 梅尔滤波矩阵 → 连续输出切片；随后原地阈值夹逼与批量自然对数。
                                            let batchOut = outBase + batchStart * numMelBins
                                            vDSP_mmul(
                                                pBatchBase, 1,
                                                melBase, 1,
                                                batchOut, 1,
                                                vDSP_Length(batchCount),
                                                vDSP_Length(numMelBins),
                                                vDSP_Length(half)
                                            )
                                            let totalElements = batchCount * numMelBins
                                            // 对数下限对齐 kaldi_native_fbank 的 std::numeric_limits<float>::epsilon()
                                            // （Float.ulpOfOne ≈ 1.19e-7，而非 Float.leastNormalMagnitude，R4-10）。
                                            vDSP_vthr(batchOut, 1, &logFloor, batchOut, 1, vDSP_Length(totalElements))
                                            var logCount = Int32(totalElements)
                                            vvlogf(batchOut, batchOut, &logCount)

                                            batchStart += batchCount
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        return (output, numFrames, numMelBins)
    }

    /// 实数输入的功率谱，vDSP 实 FFT + `vDSP_zvmags` 向量化模平方，写入 `powerOut[0..<fftSize/2]`。
    private func computePowerSpectrum(
        frameBase: UnsafePointer<Float>,
        realBase: UnsafeMutablePointer<Float>,
        imagBase: UnsafeMutablePointer<Float>,
        powerOut: UnsafeMutablePointer<Float>
    ) {
        let half = fftSize / 2
        var split = DSPSplitComplex(realp: realBase, imagp: imagBase)
        frameBase.withMemoryRebound(to: DSPComplex.self, capacity: half) { complexPtr in
            vDSP_ctoz(complexPtr, 2, &split, 1, vDSP_Length(half))
        }
        vDSP_fft_zrip(fftSetup, &split, 1, log2n, FFTDirection(kFFTDirection_Forward))

        // vDSP_fft_zrip 的输出是"标准"正向 DFT 结果的 2 倍；实数 FFT 打包约定下
        // realp[0] 存 DC 分量（bin 0），imagp[0] 存 Nyquist 分量（梅尔滤波器只用 0..<half）。
        let dc = split.realp[0] * 0.5
        vDSP_zvmags(&split, 1, powerOut, 1, vDSP_Length(half))
        var quarterScale: Float = 0.25
        vDSP_vsmul(powerOut, 1, &quarterScale, powerOut, 1, vDSP_Length(half))
        powerOut[0] = dc * dc
    }
}
