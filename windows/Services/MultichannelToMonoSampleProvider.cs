using System;
using NAudio.Wave;

namespace VoiceTyper.Services;

/// <summary>
/// 自适应多声道（≥2）→ 单声道下混器：
/// 1. 专业 USB 声卡只在单通道（如 Input 1 或 Input 2）接麦、其余通道静音时，自动只对活跃通道混音，
///    避免等权平均导致 -6~-18 dB 人声衰减，也避免写死 Ch0 导致接在 Ch1 的麦全程无声；
/// 2. 立体声 USB 麦或 4 麦阵列等多通道同时拾音（各通道平滑能量在最强通道 -12 dB 以内）时，
///    等权平均保留阵列拾音效果；
/// 3. 声道权重按块 EMA 平滑并在块首线性斜坡过渡，停顿期记忆活跃通道掩码，避免切通道爆音或句首衰减。
/// 与 macOS 端 <c>AdaptiveMultichannelDownmixer</c> 保持相同算法与参数。
/// 只在重采样器的唯一拉取线程上被调用，内部帧缓冲只增不减。
/// </summary>
internal sealed class MultichannelToMonoSampleProvider : ISampleProvider
{
    internal const float ActiveFloor = 1e-3f;
    internal const float ActiveRelativeRatio = 0.25f; // -12 dB
    internal const double TauAttack = 0.0144;
    internal const double TauRelease = 0.12;
    internal const double TauWeight = 0.0232;
    private const int RampFrames = 64;

    private static float BlockAlpha(int frames, double sampleRate, double tau)
    {
        double dt = Math.Max(frames / Math.Max(1.0, sampleRate), 1e-4);
        return (float)(1.0 - Math.Exp(-dt / tau));
    }

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly float[] _emaRms;
    private readonly float[] _weights;
    private readonly float[] _targetWeights;
    private readonly float[] _prevWeights;
    private bool _hasDetectedActive;
    private float[] _frameBuffer = Array.Empty<float>();

    public WaveFormat WaveFormat { get; }

    public MultichannelToMonoSampleProvider(ISampleProvider source)
    {
        _channels = source.WaveFormat.Channels;
        if (_channels < 2)
            throw new ArgumentOutOfRangeException(nameof(source), $"声道数 {_channels} 小于 2，无需多声道下混");
        _source = source;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);

        _emaRms = new float[_channels];
        _weights = new float[_channels];
        _targetWeights = new float[_channels];
        _prevWeights = new float[_channels];
        float uniform = 1f / _channels;
        for (int c = 0; c < _channels; c++)
        {
            _weights[c] = uniform;
            _targetWeights[c] = uniform;
            _prevWeights[c] = uniform;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int sourceSamples = count * _channels;
        if (_frameBuffer.Length < sourceSamples) Array.Resize(ref _frameBuffer, sourceSamples);
        int read = _source.Read(_frameBuffer, 0, sourceSamples);
        int frames = read / _channels; // 上游按整帧供给；万一出现不足整帧的尾巴，丢弃而不是错位折叠
        if (frames <= 0) return 0;

        MixInterleaved(_frameBuffer, frames, buffer, offset);
        return frames;
    }

    /// <summary>
    /// 热保持复用到新一轮听写前清零内部临时帧缓冲，同时保留已分配的缓冲容量与已收敛的活跃声道权重，
    /// 避免每句重复分配大数组与句首声道权重重新爬坡衰减。
    /// </summary>
    internal void ResetBufferOnly()
    {
        if (_frameBuffer.Length > 0)
        {
            Array.Clear(_frameBuffer, 0, _frameBuffer.Length);
        }
        Array.Copy(_weights, _prevWeights, _channels);
    }

    /// <summary>纯数值自适应下混入口，供单测直接调用验证权重收敛与防衰减特性。</summary>
    internal void MixInterleaved(ReadOnlySpan<float> interleaved, int frames, Span<float> output, int outputOffset = 0, double? sampleRate = null)
    {
        if (frames <= 0) return;
        double effectiveRate = sampleRate ?? WaveFormat.SampleRate;
        float emaAttack = BlockAlpha(frames, effectiveRate, TauAttack);
        float emaRelease = BlockAlpha(frames, effectiveRate, TauRelease);
        float weightSmoothAlpha = BlockAlpha(frames, effectiveRate, TauWeight);

        // 1. 计算本块各声道 RMS 并更新快起慢落 EMA。
        float peakEma = 0f;
        for (int c = 0; c < _channels; c++)
        {
            double sumSq = 0;
            for (int f = 0; f < frames; f++)
            {
                float s = interleaved[f * _channels + c];
                sumSq += s * (double)s;
            }
            float blockRms = (float)Math.Sqrt(sumSq / frames);
            float alpha = blockRms >= _emaRms[c] ? emaAttack : emaRelease;
            _emaRms[c] += alpha * (blockRms - _emaRms[c]);
            if (_emaRms[c] > peakEma) peakEma = _emaRms[c];
        }

        // 2. 更新目标权重：有活跃信号时仅对 [-12 dB, 0 dB] 内的活跃声道等权混音；
        //    静默期保持上次已识别出的活跃掩码（首次开口前保持均匀权重）。
        if (peakEma >= ActiveFloor)
        {
            float cutoff = peakEma * ActiveRelativeRatio;
            int activeCount = 0;
            for (int c = 0; c < _channels; c++)
            {
                if (_emaRms[c] >= cutoff) activeCount++;
            }
            if (activeCount > 0)
            {
                float w = 1f / activeCount;
                for (int c = 0; c < _channels; c++)
                {
                    _targetWeights[c] = _emaRms[c] >= cutoff ? w : 0f;
                }
                _hasDetectedActive = true;
            }
        }
        else if (!_hasDetectedActive)
        {
            float uniform = 1f / _channels;
            for (int c = 0; c < _channels; c++) _targetWeights[c] = uniform;
        }

        // 3. 平滑逼近目标权重并归一化，保留块前权重用于块首线性斜坡，消除权重切换爆音。
        float weightSum = 0f;
        for (int c = 0; c < _channels; c++)
        {
            _prevWeights[c] = _weights[c];
            _weights[c] += weightSmoothAlpha * (_targetWeights[c] - _weights[c]);
            weightSum += _weights[c];
        }
        if (weightSum > 1e-6f)
        {
            float inv = 1f / weightSum;
            for (int c = 0; c < _channels; c++) _weights[c] *= inv;
        }

        // 4. 混音输出：块首最多 64 帧线性斜坡过渡，其余帧用稳定权重。
        int ramp = Math.Min(frames, RampFrames);
        for (int f = 0; f < ramp; f++)
        {
            float t = (f + 1f) / ramp;
            float invT = 1f - t;
            double acc = 0;
            int b = f * _channels;
            for (int c = 0; c < _channels; c++)
            {
                float w = _prevWeights[c] * invT + _weights[c] * t;
                acc += interleaved[b + c] * w;
            }
            output[outputOffset + f] = (float)acc;
        }
        for (int f = ramp; f < frames; f++)
        {
            double acc = 0;
            int b = f * _channels;
            for (int c = 0; c < _channels; c++)
            {
                acc += interleaved[b + c] * _weights[c];
            }
            output[outputOffset + f] = (float)acc;
        }
    }
}
