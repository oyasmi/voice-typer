using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Threading;
using VoiceTyper.Support;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.Services;

/// <summary>
/// 极轻的麦克风就绪提示音播放器：
/// 首次播放时在内存生成一段 ~45ms、柔和包络的双音正弦提示 WAV（16kHz 16-bit 单声道，约 1.5 KB），
/// 经 <c>winmm.dll!PlaySoundW(SND_MEMORY | SND_ASYNC | SND_NODEFAULT)</c> 异步播放，
/// 零临时文件、零外部依赖、绝不阻塞 UI 线程。
/// </summary>
internal static class ReadyCuePlayer
{
    private const int SampleRate = 16_000;
    private const int DurationMs = 48;
    private const double Amplitude = 0.16; // 轻巧克制，不惊扰周围环境

    private static readonly Lazy<IntPtr> PinnedWavPtr = new(() =>
    {
        var wav = BuildCueWav();
        // 静态进程级固定约 1.5 KB 缓冲区：SND_ASYNC 异步播放期间内存地址必须长期有效。
        var handle = GCHandle.Alloc(wav, GCHandleType.Pinned);
        return handle.AddrOfPinnedObject();
    });

    private static readonly WaitCallback PlayWorkItem = _ => PlayOnThreadPool();

    /// <summary>经线程池异步触发就绪提示音，避免休眠蓝牙/HDMI 声卡唤醒阻塞 UI STA 线程。</summary>
    public static void Play()
    {
        if (!OperatingSystem.IsWindows()) return;
        ThreadPool.UnsafeQueueUserWorkItem(PlayWorkItem, null);
    }

    private static void PlayOnThreadPool()
    {
        try
        {
            var ptr = PinnedWavPtr.Value;
            if (ptr != IntPtr.Zero)
            {
                _ = PlaySoundW(ptr, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug("audio", $"播放就绪提示音失败（忽略）: {ex.Message}");
        }
    }

    /// <summary>纯逻辑构造 16-bit PCM WAV 字节流（RIFF/WAVE 标准 44 字节头），供生产与单测共用。</summary>
    internal static byte[] BuildCueWav(int sampleRate = SampleRate, int durationMs = DurationMs)
    {
        int sampleCount = Math.Max(1, sampleRate * durationMs / 1000);
        int dataBytes = sampleCount * sizeof(short);
        var wav = new byte[44 + dataBytes];
        var span = wav.AsSpan();

        // RIFF header
        wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), 36 + dataBytes);
        wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';

        // fmt  chunk
        wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(16, 4), 16); // PCM chunk size
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(20, 2), 1);  // AudioFormat = PCM
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(22, 2), 1);  // NumChannels = 1
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(28, 4), sampleRate * sizeof(short));
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(32, 2), sizeof(short)); // BlockAlign
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(34, 2), 16);            // BitsPerSample

        // data chunk
        wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(40, 4), dataBytes);

        // 柔和双频轻鸣（784Hz → 1046.5Hz 轻滑 + 汉宁窗包络，起止零爆音）
        for (int i = 0; i < sampleCount; i++)
        {
            double t = (double)i / sampleRate;
            double progress = (double)i / Math.Max(1, sampleCount - 1);
            double envelope = Math.Sin(Math.PI * progress);
            envelope *= envelope; // 平滑钟形包络，彻底消除首尾咔嗒声
            double freq = 784.0 + 262.5 * progress;
            double sample = Math.Sin(2.0 * Math.PI * freq * t) * Amplitude * envelope;
            short pcm = (short)Math.Clamp(Math.Round(sample * short.MaxValue), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(44 + i * 2, 2), pcm);
        }

        return wav;
    }
}
