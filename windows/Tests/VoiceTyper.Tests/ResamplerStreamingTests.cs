using System;
using System.Collections.Generic;
using NAudio.Wave;
using VoiceTyper.Services;
using Xunit;
using Xunit.Abstractions;

namespace VoiceTyper.Tests;

/// <summary>
/// 采集链路重采样（BufferedWaveProvider → [ToMono] → WdlResamplingSampleProvider）的流式供给正确性。
/// 生产里每次 WASAPI 回调只给约 10ms 数据，读取循环必然以"短读"收尾，而 WDL 在拉取模式下遇到短读
/// 会进入 flush 分支（临时补零并丢弃部分滤波历史）。这组测试把"流式分块"与"一次性整段"的输出
/// 做对比，量化该分支的实际影响，用来决定是否需要换成输入驱动的重采样。
///
/// 实现用的是生产同一条链（<see cref="AudioCaptureService.BuildResamplingChain"/> 与
/// <see cref="AudioCaptureService.DrainResampled"/>）。指标总是写入测试输出；
/// 严格门限（SNR ≥ 40dB）只在设置环境变量 <c>VOICETYPER_RESAMPLER_STRICT=1</c> 时断言，
/// 因为这是"先测量、再决定"的验证项，不应在测量结果出来前让常规 CI 变红。
/// </summary>
public class ResamplerStreamingTests
{
    private readonly ITestOutputHelper _output;

    public ResamplerStreamingTests(ITestOutputHelper output) => _output = output;

    private const int OutRate = 16_000;
    private const double Seconds = 2.0; // 一次性基线单次回调最多消费约 3s 输出（DrainResampled 的保险上限）

    /// <summary>440Hz + 1kHz 混合正弦，幅度 0.3，交错多声道（各声道相同）。</summary>
    private static float[] MakeSignal(int sampleRate, int channels)
    {
        int frames = (int)(sampleRate * Seconds);
        var data = new float[frames * channels];
        for (int i = 0; i < frames; i++)
        {
            double t = i / (double)sampleRate;
            float v = (float)(0.15 * Math.Sin(2 * Math.PI * 440 * t) + 0.15 * Math.Sin(2 * Math.PI * 1000 * t));
            for (int c = 0; c < channels; c++) data[i * channels + c] = v;
        }
        return data;
    }

    private static byte[] ToBytes(float[] samples)
    {
        var bytes = new byte[samples.Length * 4];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static List<float> Run(float[] signal, int sampleRate, int channels, Func<int, int> nextBlockFrames)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        var input = new BufferedWaveProvider(format)
        {
            BufferDuration = TimeSpan.FromSeconds(10),
            DiscardOnBufferOverflow = true,
            ReadFully = false, // 与生产一致
        };
        var chain = AudioCaptureService.BuildResamplingChain(input, channels);
        var output = new List<float>();
        var bytes = ToBytes(signal);
        int frameBytes = 4 * channels;
        int offset = 0;
        int block = 0;
        while (offset < bytes.Length)
        {
            int frames = Math.Max(1, nextBlockFrames(block++));
            int count = Math.Min(frames * frameBytes, bytes.Length - offset);
            input.AddSamples(bytes, offset, count);
            offset += count;
            AudioCaptureService.DrainResampled(chain, (buffer, n) =>
            {
                for (int i = 0; i < n; i++) output.Add(buffer[i]);
            });
        }
        return output;
    }

    private static (double SnrDb, double MaxJump) Compare(List<float> reference, List<float> streamed)
    {
        // 跳过两端各 50ms：滤波器起始 / 收尾的瞬态与分块方式无关。
        int skip = OutRate / 20;
        int n = Math.Min(reference.Count, streamed.Count) - skip;
        double signal = 0, error = 0, maxJump = 0;
        for (int i = skip; i < n; i++)
        {
            double r = reference[i], s = streamed[i];
            signal += r * r;
            error += (s - r) * (s - r);
            if (i > skip) maxJump = Math.Max(maxJump, Math.Abs(s - streamed[i - 1]));
        }
        double snr = error <= 0 ? double.PositiveInfinity : 10 * Math.Log10(signal / error);
        return (snr, maxJump);
    }

    public static IEnumerable<object[]> Formats() => new[]
    {
        new object[] { 48_000, 1 },
        new object[] { 48_000, 2 },
        // Windows 11 麦克风阵列（Intel Smart Sound 等）的共享模式混音格式可能是 4 声道。
        new object[] { 48_000, 4 },
        new object[] { 44_100, 1 },
        new object[] { 44_100, 2 },
        new object[] { 44_100, 3 },
    };

    [Theory]
    [MemberData(nameof(Formats))]
    public void FixedTenMillisecondBlocks_MatchOneShotOutput(int sampleRate, int channels)
    {
        var signal = MakeSignal(sampleRate, channels);
        var oneShot = Run(signal, sampleRate, channels, _ => 1_000_000);
        var streamed = Run(signal, sampleRate, channels, _ => sampleRate / 100);
        Report("10ms", sampleRate, channels, oneShot, streamed);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void RandomSevenToThirteenMillisecondBlocks_MatchOneShotOutput(int sampleRate, int channels)
    {
        var signal = MakeSignal(sampleRate, channels);
        var oneShot = Run(signal, sampleRate, channels, _ => 1_000_000);
        var random = new Random(12345);
        var streamed = Run(signal, sampleRate, channels, _ => sampleRate * random.Next(7, 14) / 1000);
        Report("7-13ms", sampleRate, channels, oneShot, streamed);
    }

    private void Report(string label, int sampleRate, int channels, List<float> oneShot, List<float> streamed)
    {
        double expected = Seconds * OutRate;
        double deviation = Math.Abs(streamed.Count - expected) / expected;
        var (snr, jump) = Compare(oneShot, streamed);
        _output.WriteLine(
            $"[{label}] {sampleRate}Hz x{channels}: 一次性={oneShot.Count} 流式={streamed.Count} 期望≈{expected:F0} "
            + $"偏差={deviation:P2} SNR={snr:F1}dB 最大相邻跳变={jump:F4}");

        Assert.True(streamed.Count > 0);
        Assert.True(deviation < 0.01, $"流式输出样本数偏离期望 {deviation:P2}，超过 1%");

        if (Environment.GetEnvironmentVariable("VOICETYPER_RESAMPLER_STRICT") == "1")
        {
            Assert.True(snr >= 40, $"流式与一次性输出的 SNR={snr:F1}dB，低于 40dB：应改为输入驱动的重采样（TRIAGE T3-1 第二步）");
        }
    }

    [Fact]
    public void SilenceInput_ProducesOnlySilence()
    {
        var signal = new float[48_000 * 2]; // 2 秒静音
        var streamed = Run(signal, 48_000, 1, _ => 480);
        Assert.NotEmpty(streamed);
        Assert.All(streamed, v => Assert.Equal(0f, v));
    }

    /// <summary>4 声道按帧平均下混，确保多声道麦克风阵列可正常输入。</summary>
    [Fact]
    public void FourChannelInput_IsAveragedToMonoPerFrame()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 4);
        var input = new BufferedWaveProvider(format) { ReadFully = false };
        // 两帧，各声道取不同值：验证按帧平均，而不是跨声道 / 跨帧错位折叠。
        input.AddSamples(ToBytes(new float[] { 1f, 2f, 3f, 4f, 8f, 6f, 4f, 2f }), 0, 8 * 4);
        var mono = new MultichannelToMonoSampleProvider(input.ToSampleProvider());
        var buffer = new float[8];
        int read = mono.Read(buffer, 0, buffer.Length);
        Assert.Equal(2, read);
        Assert.Equal(2.5f, buffer[0], precision: 4); // (1+2+3+4)/4
        Assert.Equal(5f, buffer[1], precision: 4);   // (8+6+4+2)/4
    }

    [Fact]
    public void ThreeAndFourChannelChains_ProduceSixteenKilohertzMono()
    {
        foreach (int channels in new[] { 3, 4 })
        {
            var signal = MakeSignal(48_000, channels);
            var streamed = Run(signal, 48_000, channels, _ => 480);
            Assert.True(streamed.Count > OutRate, $"{channels} 声道链路输出过短: {streamed.Count}");
            // 各声道信号相同 → 平均后仍是同一信号；静音段之外的幅值应接近原幅度，而不是被声道数除小。
            Assert.All(streamed.GetRange(OutRate / 10, 100), v => Assert.True(Math.Abs(v) > 0.001f));
        }
    }

    [Theory]
    [InlineData(48_000, 32, 1, WaveFormatEncoding.IeeeFloat)]
    [InlineData(48_000, 32, 2, WaveFormatEncoding.IeeeFloat)]
    [InlineData(48_000, 32, 4, WaveFormatEncoding.IeeeFloat)]
    [InlineData(44_100, 32, 2, WaveFormatEncoding.IeeeFloat)]
    [InlineData(48_000, 16, 2, WaveFormatEncoding.Pcm)]
    [InlineData(48_000, 24, 2, WaveFormatEncoding.Pcm)]
    public void WaveFormatExtensible_FromWasapiMixFormat_NormalizesAndResamplesWithoutError(
        int sampleRate,
        int bitsPerSample,
        int channels,
        WaveFormatEncoding expectedEncoding)
    {
        // WASAPI 共享模式 GetMixFormat() 通常返回 WAVEFORMATEXTENSIBLE（Encoding = Extensible）；
        // 直接传给 BufferedWaveProvider.ToSampleProvider() 会抛出 ArgumentException("Unsupported source encoding") (0x80070057)。
        var rawMixFormat = new WaveFormatExtensible(sampleRate, bitsPerSample, channels);
        Assert.Equal(WaveFormatEncoding.Extensible, rawMixFormat.Encoding);
        var rawEx = Assert.Throws<ArgumentException>(() => new BufferedWaveProvider(rawMixFormat).ToSampleProvider());
        Assert.Equal("Unsupported source encoding", rawEx.Message);
        Assert.Equal(unchecked((int)0x80070057), rawEx.HResult);

        var input = AudioCaptureService.CreateInputBuffer(rawMixFormat, TimeSpan.FromSeconds(2));
        Assert.Equal(expectedEncoding, input.WaveFormat.Encoding);
        Assert.Equal(sampleRate, input.WaveFormat.SampleRate);
        Assert.Equal(bitsPerSample, input.WaveFormat.BitsPerSample);
        Assert.Equal(channels, input.WaveFormat.Channels);
        Assert.Equal(rawMixFormat.BlockAlign, input.WaveFormat.BlockAlign);

        var chain = AudioCaptureService.BuildResamplingChain(input, input.WaveFormat.Channels);
        Assert.Equal(OutRate, chain.WaveFormat.SampleRate);
        Assert.Equal(1, chain.WaveFormat.Channels);

        // 灌入 200ms 有效音频数据，确认能正常下混并重采样出非零 16kHz 单声道样本。
        int frames = sampleRate / 5;
        byte[] bytes;
        if (expectedEncoding == WaveFormatEncoding.IeeeFloat)
        {
            var floats = new float[frames * channels];
            for (int i = 0; i < frames; i++)
            {
                float v = (float)(0.25 * Math.Sin(2 * Math.PI * 440 * i / sampleRate));
                for (int c = 0; c < channels; c++) floats[i * channels + c] = v;
            }
            bytes = ToBytes(floats);
        }
        else if (bitsPerSample == 16)
        {
            bytes = new byte[frames * channels * 2];
            for (int i = 0; i < frames; i++)
            {
                short v = (short)(8000 * Math.Sin(2 * Math.PI * 440 * i / sampleRate));
                for (int c = 0; c < channels; c++)
                {
                    int off = (i * channels + c) * 2;
                    bytes[off] = (byte)(v & 0xFF);
                    bytes[off + 1] = (byte)((v >> 8) & 0xFF);
                }
            }
        }
        else
        {
            bytes = new byte[frames * channels * 3];
            for (int i = 0; i < frames; i++)
            {
                int v = (int)(2_000_000 * Math.Sin(2 * Math.PI * 440 * i / sampleRate));
                for (int c = 0; c < channels; c++)
                {
                    int off = (i * channels + c) * 3;
                    bytes[off] = (byte)(v & 0xFF);
                    bytes[off + 1] = (byte)((v >> 8) & 0xFF);
                    bytes[off + 2] = (byte)((v >> 16) & 0xFF);
                }
            }
        }

        input.AddSamples(bytes, 0, bytes.Length);
        var output = new List<float>();
        AudioCaptureService.DrainResampled(chain, (buffer, n) =>
        {
            for (int i = 0; i < n; i++) output.Add(buffer[i]);
        });

        Assert.True(output.Count > OutRate / 10, $"输出样本过短: {output.Count}");
        Assert.Contains(output, s => Math.Abs(s) > 0.01f);
    }

    [Theory]
    [InlineData(48_000, 1)]
    [InlineData(48_000, 2)]
    [InlineData(48_000, 4)]
    [InlineData(44_100, 2)]
    public void SafeFramedStreamingWithFinalFlush_PreservesHighSnrAndFullLength(int sampleRate, int channels)
    {
        var signal = MakeSignal(sampleRate, channels);
        var oneShot = Run(signal, sampleRate, channels, _ => 1_000_000);

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        var input = new BufferedWaveProvider(format)
        {
            BufferDuration = TimeSpan.FromSeconds(10),
            DiscardOnBufferOverflow = true,
            ReadFully = false,
        };
        var chain = AudioCaptureService.BuildResamplingChain(input, channels);
        var streamed = new List<float>();
        var bytes = ToBytes(signal);
        int frameBytes = 4 * channels;
        int blockFrames = sampleRate / 100; // 10ms 采集块

        for (int offset = 0; offset < bytes.Length;)
        {
            int count = Math.Min(blockFrames * frameBytes, bytes.Length - offset);
            input.AddSamples(bytes, offset, count);
            offset += count;
            int safeFrames = AudioCaptureService.ComputeSafeOutputFrames(input.BufferedBytes, format, OutRate);
            if (safeFrames > 0)
            {
                AudioCaptureService.DrainResampled(chain, (buffer, n) =>
                {
                    for (int i = 0; i < n; i++) streamed.Add(buffer[i]);
                }, safeFrames);
            }
        }
        // 模拟 Stop() 时的最后一次完整排空 flush。
        AudioCaptureService.DrainResampled(chain, (buffer, n) =>
        {
            for (int i = 0; i < n; i++) streamed.Add(buffer[i]);
        });

        var (snr, _) = Compare(oneShot, streamed);
        double expected = Seconds * OutRate;
        double deviation = Math.Abs(streamed.Count - expected) / expected;
        Assert.True(deviation < 0.01, $"总样本偏差 {deviation:P2} 超过 1%");
        Assert.True(snr >= 40, $"{sampleRate}Hz x{channels} 安全拉取流式重采样 SNR={snr:F1}dB 低于 40dB");
    }

    [Fact]
    public void MultichannelResetBufferOnly_PreservesActiveChannelWeightsAcrossWarmReuse()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 4);
        var input = new BufferedWaveProvider(format) { ReadFully = false };
        var downmixer = new MultichannelToMonoSampleProvider(input.ToSampleProvider());

        // 仅 Ch1 有 0.4 幅值信号，其余 3 通道静音；经过数个块后权重应收敛至 Ch1≈1.0。
        const int frames = 400;
        var chunk = new float[frames * 4];
        for (int f = 0; f < frames; f++) chunk[f * 4 + 1] = 0.4f;
        var output = new float[frames];
        for (int b = 0; b < 8; b++)
        {
            input.AddSamples(ToBytes(chunk), 0, chunk.Length * 4);
            Assert.Equal(frames, downmixer.Read(output, 0, frames));
        }
        Assert.True(output[^1] > 0.36f, $"收敛前尾值偏低: {output[^1]}");

        // 热保持复用重置：清零内部临时缓冲但保留已收敛权重，新句首帧直接无衰减输出。
        input.ClearBuffer();
        downmixer.ResetBufferOnly();
        input.AddSamples(ToBytes(chunk), 0, chunk.Length * 4);
        Assert.Equal(frames, downmixer.Read(output, 0, frames));
        Assert.True(output[0] > 0.36f, $"热保持复用后首帧不应回落衰减，实际 {output[0]}");
    }
}
