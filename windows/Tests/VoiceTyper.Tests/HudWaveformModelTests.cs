using System;
using VoiceTyper.UI;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>9 柱中心对称滚动波浪纯算法单测（无 WinForms / GDI+ 依赖）。</summary>
public class HudWaveformModelTests
{
    [Fact]
    public void RecordingMode_PropagatesSymmetricallyFromCenterOutward()
    {
        var model = new HudWaveformModel();
        model.Reset(HudWaveformModel.Mode.Recording, nowSeconds: 1.0);
        model.IngestLevel(0.25f);

        var t1 = 1.0 + HudWaveformModel.RippleStepIntervalSeconds;
        var h1 = model.Step(1.0 / 60.0, t1, motionEnabled: true).ToArray();
        Assert.Equal(HudWaveformModel.BarCount, h1.Length);
        Assert.True(model.RingLevels[0] > 0.5f);
        Assert.Equal(0f, model.RingLevels[1], precision: 5);
        for (int offset = 1; offset <= 4; offset++)
        {
            Assert.Equal(h1[4 - offset], h1[4 + offset], precision: 5);
        }

        // 下一拍无新语音：中心波峰向外传到 ring[1]。
        var t2 = t1 + HudWaveformModel.RippleStepIntervalSeconds;
        var h2 = model.Step(1.0 / 60.0, t2, motionEnabled: true).ToArray();
        Assert.True(model.RingLevels[1] > 0.5f);
        for (int offset = 1; offset <= 4; offset++)
        {
            Assert.Equal(h2[4 - offset], h2[4 + offset], precision: 5);
        }
    }

    [Theory]
    [InlineData(nameof(HudWaveformModel.Mode.Recognizing), 6.0f)]
    [InlineData(nameof(HudWaveformModel.Mode.Correcting), 6.0f)]
    [InlineData(nameof(HudWaveformModel.Mode.Inserting), 4.0f)]
    [InlineData(nameof(HudWaveformModel.Mode.Preparing), 1.5f)]
    public void ActiveWaveModes_StayInBoundsAndHaveVisibleAmplitude(string modeName, float minExpectedSwing)
    {
        var mode = Enum.Parse<HudWaveformModel.Mode>(modeName);
        var model = new HudWaveformModel();
        model.Reset(mode, nowSeconds: 0.0);
        float minH = float.MaxValue;
        float maxH = 0f;

        for (int frame = 1; frame <= 72; frame++)
        {
            var heights = model.Step(1.0 / 60.0, frame / 60.0, motionEnabled: true);
            for (int i = 0; i < heights.Length; i++)
            {
                Assert.InRange(heights[i], HudWaveformModel.MinBarHeight - 0.01f, HudWaveformModel.MaxBarHeight + 0.01f);
                minH = Math.Min(minH, heights[i]);
                maxH = Math.Max(maxH, heights[i]);
            }
        }

        Assert.True(maxH - minH >= minExpectedSwing,
            $"{mode} 态波浪振幅应至少 {minExpectedSwing}px，实际为 {maxH - minH:F2}px");
    }

    [Fact]
    public void DisabledMotion_ReturnsStaticSymmetricalArc()
    {
        var model = new HudWaveformModel();
        model.Reset(HudWaveformModel.Mode.Recording, nowSeconds: 0.0);
        var heights = model.Step(1.0 / 60.0, 0.5, motionEnabled: false).ToArray();
        Assert.Equal(HudWaveformModel.StaticArcHeights, heights);
    }

    [Fact]
    public void HudTheme_DistinguishesDictationAndRewrite()
    {
        Assert.NotEqual(HudTheme.Dictation, HudTheme.Assist);
    }

    [Fact]
    public void RecordingWaveform_SubtractsSteadyAmbientNoiseFloor()
    {
        var model = new HudWaveformModel();
        model.Reset(HudWaveformModel.Mode.Recording, nowSeconds: 0.0);
        // 持续送入 0.015 稳态环境底噪，底噪跟踪应把波峰压低在低幅区间。
        double t = 0;
        for (int i = 0; i < 40; i++)
        {
            model.IngestLevel(0.015f);
            t += 1.0 / 60.0;
            model.Step(1.0 / 60.0, t, motionEnabled: true);
        }
        var quietCenter = model.Step(1.0 / 60.0, t + 1.0 / 60.0, motionEnabled: true)[HudWaveformModel.BarCount / 2];

        // 突然开口（0.15）：中心柱应明显抬高。
        for (int i = 0; i < 10; i++)
        {
            model.IngestLevel(0.15f);
            t += 1.0 / 60.0;
            model.Step(1.0 / 60.0, t, motionEnabled: true);
        }
        var speechCenter = model.Step(1.0 / 60.0, t + 1.0 / 60.0, motionEnabled: true)[HudWaveformModel.BarCount / 2];
        Assert.True(speechCenter > quietCenter + 4.0f, $"speech={speechCenter:F2}, quiet={quietCenter:F2}");
    }
}
