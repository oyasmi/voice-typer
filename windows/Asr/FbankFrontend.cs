using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;

namespace VoiceTyper.Asr;

/// <summary>
/// Kaldi 兼容的 fbank 特征前端。C# 对应 <c>macos/Sources/VoiceTyper/ASR/FbankFrontend.swift</c>，
/// 参数对齐 <c>kaldi_native_fbank</c>（knf 1.22.3）在 SenseVoice（<c>funasr-onnx</c>）
/// 参考链路里的生效配置：
///
/// <code>
/// frame_opts: samp_freq=16000  frame_length_ms=25  frame_shift_ms=10
///             dither=0  preemph_coeff=0.97  remove_dc_offset=true
///             window_type=hamming  round_to_power_of_two=true  snip_edges=true
/// mel_opts:   num_bins=80  low_freq=20  high_freq=0(→nyquist)  is_librosa=0
/// </code>
///
/// 用 <c>macos/Tests/VoiceTyperTests/Fixtures/</c> 下的金标准夹具逐帧比对验证（阈值 1e-3），
/// 与 macOS 侧共用同一份 Python 参考输出。
/// </summary>
internal sealed class FbankOptions
{
    public double SampleRate { get; init; } = 16000;
    public double FrameLengthMs { get; init; } = 25;
    public double FrameShiftMs { get; init; } = 10;
    public int NumMelBins { get; init; } = 80;
    public double LowFreq { get; init; } = 20;
    /// <summary>0 表示用 Nyquist（sampleRate/2）。</summary>
    public double HighFreq { get; init; } = 0;
    public double PreemphCoeff { get; init; } = 0.97;
    public bool RemoveDCOffset { get; init; } = true;
}

internal sealed class FbankFrontend
{
    /// <summary>
    /// 不足一帧（25ms @16kHz = 400 samples）的输入无法产出任何 fbank 帧，硬下限 400 样本。
    /// </summary>
    public const int MinimumSamples = 400;

    /// <summary>
    /// 对齐 <c>kaldi_native_fbank</c> 的 <c>std::numeric_limits&lt;float&gt;::epsilon()</c>
    /// （FLT_EPSILON ≈ 1.1920929e-7），而不是最小正规化 float（FLT_MIN ≈ 1.175e-38，
    /// 差 31 个数量级）——用真实全零输入实测 Python 参考值确认过：全零帧的对数能量应为
    /// <c>log(FLT_EPSILON) ≈ -15.942385</c>，不是 <c>log(FLT_MIN) ≈ -87.3</c>（与 macOS 一致）。
    /// 注意 C# 的 <see cref="float.Epsilon"/> **不是** FLT_EPSILON，而是最小次正规数
    /// （≈1.4e-45）——那是另一个更容易踩的坑，必须用下面这个显式常量。
    /// 写错不会崩，只会让静音帧的 log 能量偏低几十——这是最难在测试里发现的一类 bug，
    /// 金标准测试里全零输入的回归用例能抓到（见 FbankParityTests）。
    /// </summary>
    private const float LogFloor = 1.1920929E-7f;

    private readonly FbankOptions _opts;
    public int FrameLength { get; }
    public int FrameShift { get; }
    public int NumMelBins => _opts.NumMelBins;
    private readonly int _fftSize;
    private readonly float[] _window;
    private readonly float[][] _melFilters;
    private readonly (int lo, int hi)[] _melBinRanges;
    private readonly Rfft _fft;

    public FbankFrontend(FbankOptions? opts = null)
    {
        _opts = opts ?? new FbankOptions();

        FrameLength = (int)Math.Round(_opts.FrameLengthMs * _opts.SampleRate / 1000);
        FrameShift = (int)Math.Round(_opts.FrameShiftMs * _opts.SampleRate / 1000);

        int n = 1;
        while (n < FrameLength) n <<= 1; // round_to_power_of_two
        _fftSize = n;
        _fft = new Rfft(n);

        // Hamming 窗，作用在原始 FrameLength 个样本上（不是补零后的 fftSize）。
        _window = new float[FrameLength];
        double denom = FrameLength - 1;
        for (int i = 0; i < FrameLength; i++)
        {
            _window[i] = (float)(0.54 - 0.46 * Math.Cos(2.0 * Math.PI * i / denom));
        }

        double nyquist = _opts.SampleRate / 2;
        double highFreq = _opts.HighFreq > 0 ? _opts.HighFreq : nyquist;
        double MelScale(double freq) => 1127.0 * Math.Log(1.0 + freq / 700.0);
        double melLow = MelScale(_opts.LowFreq);
        double melHigh = MelScale(highFreq);
        int numBins = _opts.NumMelBins;
        double melFreqDelta = (melHigh - melLow) / (numBins + 1);

        int numFFTBins = _fftSize / 2;
        double fftBinWidth = _opts.SampleRate / _fftSize;

        var filters = new List<float[]>(numBins);
        var ranges = new (int, int)[numBins];
        for (int bin = 0; bin < numBins; bin++)
        {
            double leftMel = melLow + bin * melFreqDelta;
            double centerMel = melLow + (bin + 1) * melFreqDelta;
            double rightMel = melLow + (bin + 2) * melFreqDelta;

            var thisBin = new float[numFFTBins];
            int firstIndex = -1;
            int lastIndex = -1;
            for (int fftBin = 0; fftBin < numFFTBins; fftBin++)
            {
                double freq = fftBin * fftBinWidth;
                double mel = MelScale(freq);
                if (!(mel > leftMel && mel < rightMel)) continue;
                double weight = mel <= centerMel
                    ? (mel - leftMel) / (centerMel - leftMel)
                    : (rightMel - mel) / (rightMel - centerMel);
                thisBin[fftBin] = (float)weight;
                if (firstIndex == -1) firstIndex = fftBin;
                lastIndex = fftBin;
            }
            if (firstIndex == -1) { firstIndex = 0; lastIndex = -1; }

            int span = Math.Max(0, lastIndex + 1 - firstIndex);
            var dense = new float[span];
            Array.Copy(thisBin, firstIndex, dense, 0, span);
            filters.Add(dense);
            ranges[bin] = (firstIndex, lastIndex);
        }
        _melFilters = filters.ToArray();
        _melBinRanges = ranges;
    }

    /// <summary>估算给定样本数可产出的 fbank 帧数；不足一帧返回 0。</summary>
    public int EstimateFrameCount(int sampleCount) =>
        sampleCount < FrameLength ? 0 : (sampleCount - FrameLength) / FrameShift + 1;

    /// <param name="waveform">原始 float32 采样，范围 [-1, 1]（尚未按 knf 约定乘以 32768）。</param>
    /// <returns><c>[numFrames][numMelBins]</c> 的对数 mel 能量；样本不足一帧时返回空数组。</returns>
    public float[][] Compute(ReadOnlySpan<float> waveform)
    {
        int numFrames = EstimateFrameCount(waveform.Length);
        if (numFrames <= 0) return Array.Empty<float[]>();

        int numMelBins = _opts.NumMelBins;
        var pool = ArrayPool<float>.Shared;
        float[] flat = pool.Rent(numFrames * numMelBins);
        try
        {
            ComputeFlat(waveform, flat.AsSpan(0, numFrames * numMelBins));
            var result = new float[numFrames][];
            for (int f = 0; f < numFrames; f++)
            {
                var row = new float[numMelBins];
                flat.AsSpan(f * numMelBins, numMelBins).CopyTo(row);
                result[f] = row;
            }
            return result;
        }
        finally
        {
            pool.Return(flat);
        }
    }

    /// <summary>
    /// 将 fbank 特征直接写入行主序连续缓冲 <c>[numFrames * NumMelBins]</c>，
    /// 复用池化 FFT/功率谱工作缓冲，消除每 10ms 帧的锯齿数组分配。
    /// </summary>
    public int ComputeFlat(ReadOnlySpan<float> waveform, Span<float> destination)
    {
        int numFrames = EstimateFrameCount(waveform.Length);
        if (numFrames <= 0) return 0;

        int numMelBins = _opts.NumMelBins;
        if (destination.Length < numFrames * numMelBins)
        {
            throw new ArgumentException("fbank 输出缓冲容量不足", nameof(destination));
        }

        int numFFTBins = _fftSize / 2;
        var pool = ArrayPool<float>.Shared;
        float[] real = pool.Rent(_fftSize);
        float[] imag = pool.Rent(_fftSize);
        // 每帧预计算一次功率谱并使用 SIMD 向量化点积，消除 80 个重叠梅尔滤波器间的重复平方和。
        float[] power = pool.Rent(numFFTBins);
        float logFloorValue = MathF.Log(LogFloor);
        try
        {
            for (int f = 0; f < numFrames; f++)
            {
                int start = f * FrameShift;
                // knf 约定的 int16 量级缩放，逐帧就地完成（不再整段复制一份放大后的波形）。
                for (int i = 0; i < FrameLength; i++) real[i] = waveform[start + i] * 32768.0f;
                for (int i = FrameLength; i < _fftSize; i++) real[i] = 0f;
                Array.Clear(imag, 0, _fftSize);

                if (_opts.RemoveDCOffset)
                {
                    float mean = 0;
                    for (int i = 0; i < FrameLength; i++) mean += real[i];
                    mean /= FrameLength;
                    for (int i = 0; i < FrameLength; i++) real[i] -= mean;
                }

                if (_opts.PreemphCoeff != 0)
                {
                    // Kaldi 的预加重按倒序原地修改：x[i] -= coeff*x[i-1]（i 从高到低），
                    // 最后单独处理 x[0] -= coeff*x[0]。顺序不可颠倒，否则会用到"未来"的已修改值。
                    float coeff = (float)_opts.PreemphCoeff;
                    for (int i = FrameLength - 1; i > 0; i--)
                    {
                        real[i] -= coeff * real[i - 1];
                    }
                    real[0] -= coeff * real[0];
                }

                for (int i = 0; i < FrameLength; i++) real[i] *= _window[i];

                _fft.Forward(real, imag);

                ComputePowerSpectrum(real, imag, power, numFFTBins);

                var rowOut = destination.Slice(f * numMelBins, numMelBins);
                for (int bin = 0; bin < numMelBins; bin++)
                {
                    var (lo, hi) = _melBinRanges[bin];
                    if (hi < lo)
                    {
                        rowOut[bin] = logFloorValue;
                        continue;
                    }
                    var weights = _melFilters[bin];
                    float sum = DotProduct(power.AsSpan(lo, hi - lo + 1), weights);
                    rowOut[bin] = MathF.Log(MathF.Max(sum, LogFloor));
                }
            }
            return numFrames;
        }
        finally
        {
            pool.Return(power);
            pool.Return(imag);
            pool.Return(real);
        }
    }

    private static void ComputePowerSpectrum(float[] real, float[] imag, float[] power, int n)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            int vecLen = Vector<float>.Count;
            for (; i <= n - vecLen; i += vecLen)
            {
                var vr = new Vector<float>(real, i);
                var vi = new Vector<float>(imag, i);
                (vr * vr + vi * vi).CopyTo(power, i);
            }
        }
        for (; i < n; i++)
        {
            power[i] = real[i] * real[i] + imag[i] * imag[i];
        }
    }

    private static float DotProduct(ReadOnlySpan<float> lhs, ReadOnlySpan<float> rhs)
    {
        float sum = 0f;
        int i = 0;
        int n = lhs.Length;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            int vecLen = Vector<float>.Count;
            var acc = Vector<float>.Zero;
            for (; i <= n - vecLen; i += vecLen)
            {
                acc += new Vector<float>(lhs.Slice(i, vecLen)) * new Vector<float>(rhs.Slice(i, vecLen));
            }
            sum = Vector.Sum(acc);
        }
        for (; i < n; i++)
        {
            sum += lhs[i] * rhs[i];
        }
        return sum;
    }
}
