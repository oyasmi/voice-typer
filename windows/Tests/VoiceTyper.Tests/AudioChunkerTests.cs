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
}
