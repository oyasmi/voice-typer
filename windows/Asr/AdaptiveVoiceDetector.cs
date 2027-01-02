using System;
using VoiceTyper.Support;

namespace VoiceTyper.Asr;

/// <summary>
/// 纯算法自适应抗噪语音活动检测器（对齐 macOS <c>AdaptiveVoiceDetector</c>）：
/// 1. 按 50ms 子窗检测，避免句尾轻声被 200ms 整块稀释；
/// 2. 追踪稳态低幅背景底噪（空调、风扇、高增益麦克风），自动抬升门限 <c>max(base, noiseFloor * 2.2)</c>；
/// 3. 通过波峰因数（<c>peak / rms</c>）过滤静默期孤立单发机械键盘敲击/点击瞬态脉冲。
/// 仅驱动预览调度与句间停顿固化，终稿仍由 <c>Finalize</c> 对完整音频识别。
/// </summary>
internal struct AdaptiveVoiceDetector
{
    public const int SubwindowSamples = 800; // 50ms @ 16kHz
    public const float DefaultBaseThreshold = AppConstants.SilenceRmsThreshold;
    public const float MaxTrackableNoiseFloor = 0.025f;
    public const float NoiseMultiplier = 2.2f;
    public const float MaxAdaptiveThreshold = 0.045f;
    public const float ImpulsiveCrestFactor = 6.5f;
    public const int SteadyConfirmSubwindows = 4;

    private readonly float _baseThreshold;
    private float _noiseFloor;
    private float? _lastSubwindowRms;
    private int _steadyLowSubwindows;
    /// <summary>跨块保留的末尾连续高波峰因数脉冲子窗计数，使跨越音频块边界的连续双子窗爆破语音不被切碎误杀。</summary>
    private int _consecutiveImpulsiveSubwindows;

    public AdaptiveVoiceDetector(float baseThreshold = DefaultBaseThreshold)
    {
        _baseThreshold = baseThreshold;
        _noiseFloor = 0f;
        _lastSubwindowRms = null;
        _steadyLowSubwindows = 0;
        _consecutiveImpulsiveSubwindows = 0;
    }

    public float BaseThreshold => _baseThreshold > 0f ? _baseThreshold : DefaultBaseThreshold;

    public float NoiseFloor => _noiseFloor;

    public float EffectiveThreshold =>
        Math.Min(MaxAdaptiveThreshold, Math.Max(BaseThreshold, _noiseFloor * NoiseMultiplier));

    public bool ContainsSpeech(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return false;
        bool detectedSpeech = false;

        for (int offset = 0; offset < samples.Length; offset += SubwindowSamples)
        {
            int count = Math.Min(SubwindowSamples, samples.Length - offset);
            var slice = samples.Slice(offset, count);
            double sumSquares = 0;
            float peak = 0f;
            foreach (var sample in slice)
            {
                float absVal = Math.Abs(sample);
                if (absVal > peak) peak = absVal;
                sumSquares += sample * (double)sample;
            }
            float rms = (float)Math.Sqrt(sumSquares / count);
            float threshold = EffectiveThreshold;

            if (rms >= threshold)
            {
                float crestFactor = rms > 1e-6f ? peak / rms : 0f;
                bool isImpulsive = crestFactor >= ImpulsiveCrestFactor && count >= SubwindowSamples / 2;
                if (isImpulsive)
                {
                    _consecutiveImpulsiveSubwindows++;
                    if (_consecutiveImpulsiveSubwindows >= 2)
                    {
                        detectedSpeech = true;
                    }
                }
                else
                {
                    _consecutiveImpulsiveSubwindows = 0;
                    detectedSpeech = true;
                }
            }
            else
            {
                _consecutiveImpulsiveSubwindows = 0;
            }

            UpdateNoiseFloor(rms);
        }

        return detectedSpeech;
    }

    private void UpdateNoiseFloor(float rms)
    {
        float baseThreshold = BaseThreshold;
        try
        {
            if (rms <= baseThreshold)
            {
                _steadyLowSubwindows = Math.Min(SteadyConfirmSubwindows, _steadyLowSubwindows + 1);
                _noiseFloor = _noiseFloor == 0f ? rms : (_noiseFloor * 0.8f + rms * 0.2f);
                return;
            }
            if (rms < _noiseFloor)
            {
                _noiseFloor = _noiseFloor * 0.7f + rms * 0.3f;
                _steadyLowSubwindows = Math.Min(SteadyConfirmSubwindows, _steadyLowSubwindows + 1);
                return;
            }
            if (rms > MaxTrackableNoiseFloor)
            {
                _steadyLowSubwindows = 0;
                return;
            }
            if (_lastSubwindowRms is { } prev && Math.Abs(rms - prev) <= Math.Max(0.001f, prev * 0.25f))
            {
                _steadyLowSubwindows++;
                if (_steadyLowSubwindows >= SteadyConfirmSubwindows)
                {
                    _noiseFloor = _noiseFloor < rms * 0.5f
                        ? (_noiseFloor * 0.4f + rms * 0.6f)
                        : (_noiseFloor * 0.8f + rms * 0.2f);
                }
            }
            else
            {
                _steadyLowSubwindows = 0;
            }
        }
        finally
        {
            _lastSubwindowRms = rms;
        }
    }
}
