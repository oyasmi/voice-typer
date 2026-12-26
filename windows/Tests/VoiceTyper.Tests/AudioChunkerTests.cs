using System;
using VoiceTyper.Services;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>C# 直译自 macOS <c>AudioCaptureService.swift</c> 内嵌的 <c>AudioChunker</c> 及其测试用例
/// （纯逻辑分帧器，与 WASAPI/线程无关）。丢一个样本就会让整段识别错位，所以这条规则值得钉死：
/// 凑满即吐出 chunk，不足的尾音靠 Drain 取走。</summary>
public class AudioChunkerTests
{
    private static float[] DecodeFloats(byte[] bytes)
    {
        var floats = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, floats, 0, bytes.Length);
        return floats;
    }

    [Fact]
    public void Append_AccumulatesAcrossCalls_AndEmitsEveryFullChunkInOrder()
    {
        var chunker = new AudioChunker(chunkSamples: 3);
        Assert.Empty(chunker.Append(new float[] { 1, 2 }));

        var chunks = chunker.Append(new float[] { 3, 4, 5, 6, 7 });

        Assert.Equal(2, chunks.Count);
        Assert.Equal(new float[] { 1, 2, 3 }, DecodeFloats(chunks[0]));
        Assert.Equal(new float[] { 4, 5, 6 }, DecodeFloats(chunks[1]));
        Assert.Equal(new float[] { 7 }, DecodeFloats(chunker.Drain()));
    }

    [Fact]
    public void Drain_ClearsTheBuffer()
    {
        var chunker = new AudioChunker(chunkSamples: 100);
        Assert.Empty(chunker.Drain());

        chunker.Append(new float[30]);
        Assert.Equal(30, DecodeFloats(chunker.Drain()).Length);
        Assert.Empty(chunker.Drain()); // 重复调用不能吐出同一批样本
    }

    private sealed class StubSampleProvider : NAudio.Wave.ISampleProvider
    {
        public NAudio.Wave.WaveFormat WaveFormat { get; }
        public StubSampleProvider(int channels) =>
            WaveFormat = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48_000, channels);
        public int Read(float[] buffer, int offset, int count) => 0;
    }

    [Fact]
    public void MultichannelDownmix_SingleActiveChannelOnInput2_AvoidsAttenuation()
    {
        var downmixer = new MultichannelToMonoSampleProvider(new StubSampleProvider(4));
        const int frames = 480;
        var interleaved = new float[frames * 4];
        var output = new float[frames];

        // 模拟 4 路 USB 声卡仅 Input 2（Ch1）插麦，其余通道静音；跑 12 块（~120ms）后权重应收敛到满增益 ~1.0x。
        for (int block = 0; block < 12; block++)
        {
            Array.Clear(interleaved);
            for (int f = 0; f < frames; f++)
            {
                interleaved[f * 4 + 1] = 0.5f * MathF.Sin(2f * MathF.PI * 440f * (block * frames + f) / 48_000f);
            }
            downmixer.MixInterleaved(interleaved, frames, output);
        }

        double outSq = 0;
        for (int f = 0; f < frames; f++) outSq += output[f] * output[f];
        double outRms = Math.Sqrt(outSq / frames);
        double expectedRms = 0.5 / Math.Sqrt(2.0);
        Assert.InRange(outRms, expectedRms * 0.95, expectedRms * 1.05);

        // 停顿静音后再次开口第一块：应记住 Ch1 掩码，不跌回 1/4 (-12dB) 衰减。
        Array.Clear(interleaved);
        for (int b = 0; b < 5; b++) downmixer.MixInterleaved(interleaved, frames, output);
        for (int f = 0; f < frames; f++)
        {
            interleaved[f * 4 + 1] = 0.5f * MathF.Sin(2f * MathF.PI * 440f * f / 48_000f);
        }
        downmixer.MixInterleaved(interleaved, frames, output);
        outSq = 0;
        for (int f = 0; f < frames; f++) outSq += output[f] * output[f];
        Assert.True(Math.Sqrt(outSq / frames) > expectedRms * 0.90);
    }

    [Fact]
    public void MultichannelDownmix_FourMicArrayAllActive_PreservesEqualAverage()
    {
        var downmixer = new MultichannelToMonoSampleProvider(new StubSampleProvider(4));
        const int frames = 480;
        var interleaved = new float[frames * 4];
        var output = new float[frames];

        for (int block = 0; block < 10; block++)
        {
            for (int f = 0; f < frames; f++)
            {
                float v = 0.4f * MathF.Sin(2f * MathF.PI * 300f * (block * frames + f) / 48_000f);
                interleaved[f * 4 + 0] = v;
                interleaved[f * 4 + 1] = v;
                interleaved[f * 4 + 2] = v;
                interleaved[f * 4 + 3] = v;
            }
            downmixer.MixInterleaved(interleaved, frames, output);
        }

        double outSq = 0;
        for (int f = 0; f < frames; f++) outSq += output[f] * output[f];
        double expectedRms = 0.4 / Math.Sqrt(2.0);
        Assert.InRange(Math.Sqrt(outSq / frames), expectedRms * 0.98, expectedRms * 1.02);
    }

    private sealed class RateSampleProvider : NAudio.Wave.ISampleProvider
    {
        public NAudio.Wave.WaveFormat WaveFormat { get; }
        public RateSampleProvider(int sampleRate, int channels) =>
            WaveFormat = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        public int Read(float[] buffer, int offset, int count) => 0;
    }

    [Fact]
    public void MultichannelDownmix_RejectsLowNoiseBelowFloor_AndNormalizesBlockDuration()
    {
        var floorMixer = new MultichannelToMonoSampleProvider(new RateSampleProvider(48_000, 4));
        const int frames = 480;
        var interleaved = new float[frames * 4];
        var output = new float[frames];
        for (int b = 0; b < 10; b++)
        {
            Array.Clear(interleaved);
            for (int f = 0; f < frames; f++) interleaved[f * 4 + 1] = 5e-4f;
            floorMixer.MixInterleaved(interleaved, frames, output, sampleRate: 48_000);
        }
        // 低于 1e-3 底噪门限时保持 4 路等权平均 (0.25x)，不误锁定噪声通道。
        Assert.InRange(output[^1], 5e-4f * 0.24f, 5e-4f * 0.26f);

        // 相同物理时长（120ms）：10ms×12 与 20ms×6 的稳态单通道输出应接近一致。
        var m10 = new MultichannelToMonoSampleProvider(new RateSampleProvider(48_000, 4));
        var m20 = new MultichannelToMonoSampleProvider(new RateSampleProvider(48_000, 4));
        var b10 = new float[480 * 4]; var o10 = new float[480];
        var b20 = new float[960 * 4]; var o20 = new float[960];
        for (int f = 0; f < 480; f++) b10[f * 4 + 1] = 0.5f;
        for (int f = 0; f < 960; f++) b20[f * 4 + 1] = 0.5f;
        for (int i = 0; i < 12; i++) m10.MixInterleaved(b10, 480, o10);
        for (int i = 0; i < 6; i++) m20.MixInterleaved(b20, 960, o20);
        Assert.InRange(Math.Abs(o10[^1] - o20[^1]), 0f, 0.03f);
    }

    [Fact]
    public void BuildResamplingChain_BypassesResamplerWhenInputIs16kHz()
    {
        var fmt16 = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1);
        var buf16 = AudioCaptureService.CreateInputBuffer(fmt16);
        var chain16 = AudioCaptureService.BuildResamplingChain(buf16, 1);
        Assert.IsNotType<NAudio.Wave.SampleProviders.WdlResamplingSampleProvider>(chain16);

        var fmt48 = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48_000, 1);
        var buf48 = AudioCaptureService.CreateInputBuffer(fmt48);
        var chain48 = AudioCaptureService.BuildResamplingChain(buf48, 1);
        Assert.IsType<NAudio.Wave.SampleProviders.WdlResamplingSampleProvider>(chain48);
    }
}
