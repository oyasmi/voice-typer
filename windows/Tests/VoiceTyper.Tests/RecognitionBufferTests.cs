using System;
using System.Collections.Generic;
using System.Reflection;
using VoiceTyper.Asr;
using Xunit;

namespace VoiceTyper.Tests;

public class RecognitionBufferTests
{
    private sealed class FakeEngine : ISenseVoiceRecognizing
    {
        public int CallCount;
        public readonly List<int> CallLengths = new();

        public string Recognize(ReadOnlySpan<float> samples)
        {
            CallCount++;
            CallLengths.Add(samples.Length);
            // 用样本长度做一个确定性、可区分的"文本"，足以验证滑窗/固化/finalize 行为，
            // 不需要真实模型。
            return $"[{samples.Length}]";
        }
    }

    [Fact]
    public void Preview_DoesNotRoll_BeforeExceedingWindow()
    {
        var engine = new FakeEngine();
        var buffer = new RecognitionBuffer(engine, previewWindowSamples: 16000);

        buffer.Append(new float[8000]);
        Assert.False(string.IsNullOrEmpty(buffer.Preview()));

        buffer.Append(new float[8000]);
        Assert.False(string.IsNullOrEmpty(buffer.Preview()));

        Assert.Equal(0, GetCommittedN(buffer));
    }

    [Fact]
    public void Preview_RollsWindow_WhenExceedingPreviewWindow()
    {
        var engine = new FakeEngine();
        var buffer = new RecognitionBuffer(engine, previewWindowSamples: 16000);

        buffer.Append(new float[32000]);
        var preview = buffer.Preview();

        Assert.False(string.IsNullOrEmpty(preview));
        Assert.True(GetCommittedN(buffer) > 0, "超过窗口后应发生滚动固化");
    }

    [Fact]
    public void Preview_DefaultWindowRoll_RetainsShortTail()
    {
        var engine = new FakeEngine();
        var buffer = new RecognitionBuffer(engine);
        int totalSamples = RecognitionBuffer.DefaultPreviewWindowSamples + 10_000; // 154_000 > 144_000 (9s)
        buffer.Append(new float[totalSamples]);

        var preview = buffer.Preview();

        // 全零音频下，target = 96_000，radius = 8_000，首个候选点 lo = 88_000 获胜，剩余尾段 66_000（约 4.1s）。
        Assert.Equal(new[] { 88_000, 66_000 }, engine.CallLengths);
        Assert.Equal("[88000][66000]", preview);
        Assert.Equal(88_000, buffer.CommittedSampleCount);
    }

    [Fact]
    public void CommitCachedPreview_CommitsWithoutExtraInference()
    {
        var engine = new FakeEngine();
        var buffer = new RecognitionBuffer(engine);
        const int firstSentence = 40_000; // 2.5s >= 2.0s
        buffer.Append(new float[firstSentence]);

        var outcome = buffer.PreviewWithMetadata();
        Assert.Equal(firstSentence, outcome.CoveredSampleCount);
        Assert.Equal(new[] { firstSentence }, engine.CallLengths);

        Assert.True(buffer.CommitCachedPreview(firstSentence));
        Assert.Equal(new[] { firstSentence }, engine.CallLengths);
        Assert.Equal(firstSentence, buffer.CommittedSampleCount);

        const int secondSentence = 8_000;
        buffer.Append(new float[secondSentence]);
        var next = buffer.Preview();
        Assert.Equal(new[] { firstSentence, secondSentence }, engine.CallLengths);
        Assert.Equal("[40000][8000]", next);

        var final = buffer.Finalize();
        Assert.Equal("[48000]", final);
    }

    [Fact]
    public void CommitCachedPreview_RejectsShortSegmentOrMismatchedSample()
    {
        var engine = new FakeEngine();
        var buffer = new RecognitionBuffer(engine);
        const int shortSegment = 16_000; // 1.0s < 2.0s
        buffer.Append(new float[shortSegment]);

        _ = buffer.PreviewWithMetadata();
        Assert.False(buffer.CommitCachedPreview(shortSegment));
        Assert.Equal(0, buffer.CommittedSampleCount);

        buffer.Append(new float[24_000]); // 合计 40_000
        var outcome = buffer.PreviewWithMetadata();
        Assert.Equal(40_000, outcome.CoveredSampleCount);
        Assert.False(buffer.CommitCachedPreview(43_200));
        Assert.Equal(0, buffer.CommittedSampleCount);
    }

    [Fact]
    public void TrimSilenceRange_OnlyAdvancesFromCommittedCursor()
    {
        var engine1 = new FakeEngine();
        var buffer1 = new RecognitionBuffer(engine1);
        buffer1.Append(new float[64_000]);

        _ = buffer1.PreviewWithMetadata(trimSilenceStart: 0, trimSilenceEnd: 60_800);
        Assert.Equal(60_800, buffer1.CommittedSampleCount);
        Assert.Equal(new[] { 3_200 }, engine1.CallLengths);

        var engine2 = new FakeEngine();
        var buffer2 = new RecognitionBuffer(engine2);
        buffer2.Append(new float[64_000]);

        // 未固化音频位于 0..16_000，绝不能跳过。
        _ = buffer2.PreviewWithMetadata(trimSilenceStart: 16_000, trimSilenceEnd: 48_000);
        Assert.Equal(0, buffer2.CommittedSampleCount);
        Assert.Equal(new[] { 64_000 }, engine2.CallLengths);
    }

    [Fact]
    public void Finalize_RunsOverFullAudio_NotWindowedPreview()
    {
        var engine = new FakeEngine();
        var buffer = new RecognitionBuffer(engine, previewWindowSamples: 16000);

        buffer.Append(new float[40000]);
        _ = buffer.Preview(); // 触发一次滚动，制造 committed 前缀
        var final = buffer.Finalize();

        // finalize 对完整 40000 样本整段重跑，不受 preview 滚动固化影响。
        Assert.Contains("[40000]", final);
    }

    [Fact]
    public void JoinSegmentTexts_InsertsSpaceOnlyAtAsciiBoundaries()
    {
        Assert.Equal("hello world", RecognitionBuffer.JoinSegmentTexts("hello", "world"));
        Assert.Equal("Hello, world", RecognitionBuffer.JoinSegmentTexts("Hello,", "world"));
        Assert.Equal("第一句。第二句", RecognitionBuffer.JoinSegmentTexts("第一句。", "第二句"));
        Assert.Equal("你好world", RecognitionBuffer.JoinSegmentTexts("你好", "world"));
        Assert.Equal("hello", RecognitionBuffer.JoinSegmentTexts("", "hello"));
        Assert.Equal("hello", RecognitionBuffer.JoinSegmentTexts("hello", ""));
    }

    private static int GetCommittedN(RecognitionBuffer buffer)
    {
        var field = typeof(RecognitionBuffer).GetField("_committedN", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (int)field.GetValue(buffer)!;
    }
}
