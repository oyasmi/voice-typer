using System;

namespace VoiceTyper.UI;

/// <summary>浮窗语义主题：常规听写使用默认色板，选中改写与回复 / 指令生成使用 Fluent 紫光色板。</summary>
internal enum HudTheme
{
    Dictation,
    Assist,
}

/// <summary>
/// 9 柱中心对称滚动波浪的纯逻辑状态模型（对应 macOS 的 <c>RollingWaveformModel</c>）。
///
/// 不依赖 WinForms / GDI+，可在非 Windows 主机与 CI 中直接单测。
/// 录音态维护 5 槽历史能量环（对应距中心距离 <c>d = 0…4</c>），按固定步进节拍从中心柱向两侧推进涟漪，
/// 配合对称衰减包络与 60fps 快攻慢放阻尼平滑；其余阶段（Preparing / Recognizing / Correcting / Inserting）
/// 以不同节奏与振幅的相移正弦波浪传达状态。
/// </summary>
internal sealed class HudWaveformModel
{
    public enum Mode
    {
        Idle,
        Preparing,
        Recording,
        Recognizing,
        Correcting,
        Inserting,
    }

    public const int BarCount = 9;
    public const int CenterIndex = 4;
    public const int RingSlots = 5; // d = 0, 1, 2, 3, 4
    public const float MinBarHeight = 3.0f;
    public const float MaxBarHeight = 18.0f;

    /// <summary>距离中心 d = 0…4 的对称高度包络。</summary>
    public static readonly float[] SymmetricEnvelope = { 1.0f, 0.86f, 0.68f, 0.48f, 0.30f };

    /// <summary>系统关闭动画效果时的静态对称弧线高度（@96DPI）。</summary>
    public static readonly float[] StaticArcHeights = { 4.0f, 6.0f, 8.5f, 11.0f, 13.0f, 11.0f, 8.5f, 6.0f, 4.0f };

    /// <summary>能量环向外推进一格的节拍（秒）：每 ~55ms 推出一圈涟漪。</summary>
    public const double RippleStepIntervalSeconds = 0.055;
    public const float AttackSmoothing = 0.42f;
    public const float ReleaseSmoothing = 0.22f;

    private readonly float[] _ringLevels = new float[RingSlots];
    private readonly float[] _displayedHeights = new float[BarCount];
    private float _pendingPeak;
    private double _lastRippleTime;
    private double _phaseTime;

    public Mode CurrentMode { get; private set; } = Mode.Idle;

    public ReadOnlySpan<float> RingLevels => _ringLevels;
    public ReadOnlySpan<float> DisplayedHeights => _displayedHeights;

    public HudWaveformModel()
    {
        Array.Fill(_displayedHeights, MinBarHeight);
    }

    /// <summary>将线性 RMS 电平映射为人声友好的归一化值（0…1）。</summary>
    public static float NormalizeLevel(float rms)
    {
        if (!(rms > 1e-7f) || float.IsNaN(rms) || float.IsInfinity(rms)) return 0f;
        var db = 20.0 * Math.Log10(rms);
        var linear = Math.Clamp((db + 48.0) / 38.0, 0.0, 1.0);
        return (float)Math.Pow(linear, 0.85);
    }

    public void Reset(Mode mode, double nowSeconds = 0)
    {
        CurrentMode = mode;
        _pendingPeak = 0f;
        _ambientNoiseFloor = 0f;
        _lastRippleTime = nowSeconds;
        if (mode is Mode.Idle or Mode.Preparing or Mode.Recording)
        {
            Array.Clear(_ringLevels);
        }
        if (mode == Mode.Idle)
        {
            Array.Fill(_displayedHeights, MinBarHeight);
        }
    }

    private float _ambientNoiseFloor;

    /// <summary>录入一帧线性 RMS 电平（仅录音态有效），自适应扣除稳态环境底噪（对齐 macOS）。</summary>
    public void IngestLevel(float rms)
    {
        if (CurrentMode != Mode.Recording) return;
        var raw = float.IsFinite(rms) ? Math.Max(0f, rms) : 0f;
        // 低电平稳态环境底噪跟踪（<= 0.025）：避免空调/风扇底噪让波浪条常驻偏高。
        if (raw <= 0.025f)
        {
            _ambientNoiseFloor = _ambientNoiseFloor <= 0f
                ? raw
                : _ambientNoiseFloor * 0.92f + raw * 0.08f;
        }
        else if (_ambientNoiseFloor > 0f)
        {
            _ambientNoiseFloor *= 0.995f;
        }
        var adjusted = Math.Max(0f, raw - _ambientNoiseFloor * 0.85f);
        var normalized = NormalizeLevel(adjusted);
        if (normalized > _pendingPeak) _pendingPeak = normalized;
    }

    /// <summary>推进一帧动画（典型 dt = 1/60s），更新并返回 9 根柱高（@96DPI 像素）。</summary>
    public ReadOnlySpan<float> Step(double dtSeconds, double nowSeconds, bool motionEnabled)
    {
        var clampedDt = Math.Clamp(dtSeconds, 0.0, 0.05);
        _phaseTime += clampedDt;

        if (!motionEnabled)
        {
            if (CurrentMode == Mode.Idle)
            {
                Array.Fill(_displayedHeights, MinBarHeight);
            }
            else if (CurrentMode == Mode.Preparing)
            {
                Array.Fill(_displayedHeights, 4.0f);
            }
            else
            {
                Array.Copy(StaticArcHeights, _displayedHeights, BarCount);
            }
            return _displayedHeights;
        }

        Span<float> targets = stackalloc float[BarCount];
        switch (CurrentMode)
        {
            case Mode.Idle:
                targets.Fill(MinBarHeight);
                break;

            case Mode.Preparing:
                // 麦克风唤醒中：极轻的对称呼吸波（3.4–5.6px），表达“正在唤醒”而非卡死。
                for (int i = 0; i < BarCount; i++)
                {
                    var distance = Math.Abs(i - CenterIndex);
                    var breath = 0.5 + 0.5 * Math.Sin(_phaseTime * 3.4 - distance * 0.55);
                    targets[i] = 3.2f + (float)breath * (2.4f - distance * 0.35f);
                }
                break;

            case Mode.Recording:
                if (_lastRippleTime <= 0) _lastRippleTime = nowSeconds;
                if (nowSeconds - _lastRippleTime >= RippleStepIntervalSeconds - 1e-6)
                {
                    _lastRippleTime = nowSeconds;
                    for (int slot = RingSlots - 1; slot >= 1; slot--)
                    {
                        _ringLevels[slot] = _ringLevels[slot - 1];
                    }
                    _ringLevels[0] = Math.Max(_pendingPeak, _ringLevels[1] * 0.25f);
                    _pendingPeak = 0f;
                }
                for (int i = 0; i < BarCount; i++)
                {
                    var distance = Math.Abs(i - CenterIndex);
                    var energy = _ringLevels[distance] * SymmetricEnvelope[distance];
                    var breath = 0.5 + 0.5 * Math.Sin(_phaseTime * 2.8 - distance * 0.45);
                    var baseline = MinBarHeight + (float)breath * (1.1f - distance * 0.14f);
                    var height = baseline + (MaxBarHeight - baseline) * energy;
                    targets[i] = Math.Clamp(height, MinBarHeight, MaxBarHeight);
                }
                break;

            case Mode.Recognizing:
                // 本地识别：清晰的琥珀色左→右流动波浪（4.2–13.5px）。
                for (int i = 0; i < BarCount; i++)
                {
                    var distance = Math.Abs(i - CenterIndex);
                    var envelope = 1.0f - distance * 0.10f;
                    var wave = 0.5 + 0.5 * Math.Sin(_phaseTime * 5.6 - i * 0.62);
                    targets[i] = Math.Clamp(4.2f + (float)wave * 9.3f * envelope, MinBarHeight, MaxBarHeight);
                }
                break;

            case Mode.Correcting:
                // LLM 纠错：舒缓优雅的蓝紫相移波浪（4.2–13.0px）。
                for (int i = 0; i < BarCount; i++)
                {
                    var distance = Math.Abs(i - CenterIndex);
                    var envelope = 1.0f - distance * 0.09f;
                    var wave = 0.5 + 0.5 * Math.Sin(_phaseTime * 4.2 - i * 0.70);
                    targets[i] = Math.Clamp(4.2f + (float)wave * 8.8f * envelope, MinBarHeight, MaxBarHeight);
                }
                break;

            case Mode.Inserting:
                // 正在输入：柔和收敛的冰青微波（4.0–10.0px）。
                for (int i = 0; i < BarCount; i++)
                {
                    var distance = Math.Abs(i - CenterIndex);
                    var envelope = 1.0f - distance * 0.12f;
                    var wave = 0.5 + 0.5 * Math.Sin(_phaseTime * 6.4 - distance * 0.75);
                    targets[i] = Math.Clamp(4.0f + (float)wave * 6.0f * envelope, MinBarHeight, MaxBarHeight);
                }
                break;
        }

        var frameScale = (float)(clampedDt * 60.0);
        var attackAlpha = frameScale > 0f ? 1f - MathF.Pow(1f - AttackSmoothing, frameScale) : AttackSmoothing;
        var releaseAlpha = frameScale > 0f ? 1f - MathF.Pow(1f - ReleaseSmoothing, frameScale) : ReleaseSmoothing;
        for (int i = 0; i < BarCount; i++)
        {
            var current = _displayedHeights[i];
            var target = targets[i];
            var alpha = target >= current ? attackAlpha : releaseAlpha;
            _displayedHeights[i] = current + (target - current) * alpha;
        }
        return _displayedHeights;
    }
}
