using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using VoiceTyper.Asr;
using VoiceTyper.Asr.Hotword;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Support;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>
/// macOS <c>LocalASRSessionTests</c> 里 Windows 尚未锁住的会话语义：静音后终稿仍跑、
/// 看门狗起算点、引擎确定不可用、关闭后丢弃迟到回调、终稿词汇替换与解码统计、
/// 引擎已就绪时跨上限裁剪、校对失败回落原文。
/// </summary>
public class LocalAsrSessionParityTests
{
    [Fact]
    public void SilenceOnly_StillFinalizesFullAudio()
    {
        using var pump = new AsrPump("VoiceTyper.Test.SilenceFinal");
        using var ui = new SessionUi();
        var fake = new FakeAsrEngine { Result = "silence-final" };
        var finals = new ConcurrentQueue<string>();
        var session = new LocalAsrSession(pump, () => fake, null, 16_000, post: ui.Post);
        session.OnFinal = finals.Enqueue;
        try
        {
            ui.Invoke(() =>
            {
                session.SendAudio(Pcm(AppConstants.ChunkSamples, 0f));
                session.FinalizeStream(TimeSpan.Zero);
            });
            Assert.True(Wait(() => finals.Count > 0));
            Assert.Equal("silence-final", Assert.Single(finals));
            Assert.True(fake.RecognizeCalls >= 1, "静音只跳过预览，终稿必须对完整音频重跑");
        }
        finally { session.Close(); }
    }

    [Fact]
    public void FinalizeWatchdog_FiresWhenRecognitionHangs()
    {
        using var pump = new AsrPump("VoiceTyper.Test.WatchdogHang");
        using var ui = new SessionUi();
        using var gate = new ManualResetEventSlim(false);
        var fake = new FakeAsrEngine { Gate = gate };
        var errors = new ConcurrentQueue<string>();
        var session = new LocalAsrSession(pump, () => fake, null, 16_000, post: ui.Post);
        session.OnError = errors.Enqueue;
        try
        {
            ui.Invoke(() => session.SendAudio(Pcm(20_000, 0.1f)));
            Assert.True(Wait(() => fake.RecognizeCalls >= 1), "预览应已阻塞在引擎里");
            ui.Invoke(() => session.FinalizeStream(TimeSpan.FromMilliseconds(200)));
            Assert.True(Wait(() => errors.Count > 0, 3_000));
            Assert.Equal("识别超时", Assert.Single(errors));
            Assert.True(session.Timings.FinalizeTimedOut);
        }
        finally
        {
            gate.Set();
            session.Close();
        }
    }

    [Fact]
    public void FinalizeWatchdog_DoesNotCountEngineLoadTime()
    {
        using var pump = new AsrPump("VoiceTyper.Test.WatchdogLoad");
        using var ui = new SessionUi();
        var box = new EngineBox();
        var errors = new ConcurrentQueue<string>();
        var finals = new ConcurrentQueue<string>();
        var session = new LocalAsrSession(pump, () => box.Current, null, 16_000, post: ui.Post);
        session.OnError = errors.Enqueue;
        session.OnFinal = finals.Enqueue;
        try
        {
            ui.Invoke(() =>
            {
                session.SendAudio(Pcm(5_000, 0.1f));
                session.FinalizeStream(TimeSpan.FromMilliseconds(150));
            });
            Thread.Sleep(400);
            Assert.Empty(errors);
            box.Current = new FakeAsrEngine { Result = "late-engine" };
            Assert.True(Wait(() => finals.Count > 0));
            Assert.Equal("late-engine", Assert.Single(finals));
            Assert.False(session.Timings.FinalizeTimedOut);
        }
        finally { session.Close(); }
    }

    [Fact]
    public void EngineUnavailable_FailsImmediately()
    {
        using var pump = new AsrPump("VoiceTyper.Test.EngineGone");
        using var ui = new SessionUi();
        var errors = new ConcurrentQueue<string>();
        var session = new LocalAsrSession(
            pump, () => null, null, 16_000, engineLoadError: () => "识别引擎尚未就绪", post: ui.Post);
        session.OnError = errors.Enqueue;
        try
        {
            ui.Invoke(() =>
            {
                session.SendAudio(Pcm(5_000, 0.1f));
                session.FinalizeStream(TimeSpan.FromSeconds(30));
            });
            Assert.Equal("识别引擎尚未就绪", Assert.Single(errors));
            Assert.False(session.Timings.FinalizeTimedOut);
        }
        finally { session.Close(); }
    }

    [Fact]
    public void Final_AppliesVocabulary_AndRecordsDecodeStats()
    {
        using var pump = new AsrPump("VoiceTyper.Test.VocabFinal");
        using var ui = new SessionUi();
        var engine = new StatsEngine(
            "用克劳德写voice typer",
            new DecodeStats(DecodeStats.DecodeMode.Beam, 2, 3_000_000));
        var replacer = new VocabularyReplacer(new VocabularyConfig
        {
            Entries =
            {
                new VocabularyEntry("Claude", "克劳德"),
                new VocabularyEntry("VoiceTyper"),
            },
        }.Validated());
        var finals = new ConcurrentQueue<string>();
        var session = new LocalAsrSession(pump, () => engine, null, 16_000, vocabulary: replacer, post: ui.Post);
        session.OnFinal = finals.Enqueue;
        try
        {
            ui.Invoke(() =>
            {
                session.StopPreviews();
                session.SendAudio(Pcm(8_000, 0.1f));
                session.FinalizeStream(TimeSpan.FromSeconds(5));
            });
            Assert.True(Wait(() => finals.Count > 0));
            Assert.Equal("用Claude写VoiceTyper", Assert.Single(finals));
            Assert.Equal(DecodeStats.DecodeMode.Beam, session.Timings.DecodeMode);
            Assert.Equal(2, session.Timings.HotwordHits);
            Assert.Equal(3_000_000, session.Timings.DecodeTicks);
        }
        finally { session.Close(); }
    }

    [Fact]
    public void Close_SuppressesLatePreview_AndFinalizeIsNoOp()
    {
        using var pump = new AsrPump("VoiceTyper.Test.CloseLate");
        using var ui = new SessionUi();
        using var gate = new ManualResetEventSlim(false);
        var fake = new FakeAsrEngine { Gate = gate, Result = "late" };
        var partials = new ConcurrentQueue<string>();
        var finals = new ConcurrentQueue<string>();
        var session = new LocalAsrSession(pump, () => fake, null, 16_000, post: ui.Post);
        session.OnPartial = partials.Enqueue;
        session.OnFinal = finals.Enqueue;
        try
        {
            ui.Invoke(() => session.SendAudio(Pcm(20_000, 0.1f)));
            Assert.True(Wait(() => fake.RecognizeCalls >= 1));
            ui.Invoke(() => session.Close());
            gate.Set();
            Thread.Sleep(200);
            Assert.Empty(partials);
            ui.Invoke(() => session.FinalizeStream(TimeSpan.FromMilliseconds(50)));
            Thread.Sleep(150);
            Assert.Empty(finals);
        }
        finally { gate.Set(); }
    }

    [Fact]
    public void BufferCrossingCap_ClipsAndTriggersOnce()
    {
        using var pump = new AsrPump("VoiceTyper.Test.CapClip");
        using var ui = new SessionUi();
        int max = AppConstants.MaxSessionSeconds * AppConstants.TargetSampleRate;
        var engine = new LengthEngine();
        var capped = 0;
        var session = new LocalAsrSession(pump, () => engine, null, 16_000, post: ui.Post);
        session.OnSessionCapped = () => capped++;
        try
        {
            ui.Invoke(() =>
            {
                session.SendAudio(Pcm(max - 1, 0.1f));
                Assert.Equal(0, capped);
                session.SendAudio(Pcm(2, 0.1f));
                Assert.Equal(1, capped);
                session.SendAudio(Pcm(1_000, 0.1f));
                Assert.Equal(1, capped);
                session.FinalizeStream(TimeSpan.FromSeconds(5));
            });
            Assert.True(Wait(() => engine.Saw(max)));
            Assert.Equal(max, session.Timings.ReceivedSamples);
        }
        finally { session.Close(); }
    }

    [Fact]
    public void LlmFallback_FinalizesWithOriginalText()
    {
        using var pump = new AsrPump("VoiceTyper.Test.LlmFallback");
        using var ui = new SessionUi();
        using var client = new HttpClient(new StatusHandler(HttpStatusCode.InternalServerError));
        var corrector = new LlmCorrector(new LlmCorrector.Config
        {
            ChatCompletionsUrl = new Uri("https://stub.invalid/v1/chat/completions"),
            ApiKey = "test-key",
            Model = "gpt-4o-mini",
            Temperature = 0,
            MaxTokens = 800,
            Timeout = 5,
        }, client);
        var fake = new FakeAsrEngine { Result = "raw-asr-text" };
        var finals = new ConcurrentQueue<string>();
        var warnings = new ConcurrentQueue<string>();
        var session = new LocalAsrSession(pump, () => fake, corrector, 16_000, post: ui.Post);
        session.OnFinal = finals.Enqueue;
        session.OnWarning = warnings.Enqueue;
        try
        {
            ui.Invoke(() =>
            {
                session.StopPreviews();
                session.SendAudio(Pcm(8_000, 0.1f));
                session.FinalizeStream(TimeSpan.FromSeconds(5));
            });
            Assert.True(Wait(() => finals.Count > 0, 5_000));
            Assert.Equal("raw-asr-text", Assert.Single(finals));
            Assert.Equal(AsrSessionTimings.LlmOutcome.FellBack, session.Timings.LlmResult);
            Assert.Contains("智能纠错未成功，已使用识别原文", warnings);
        }
        finally { session.Close(); }
    }

    private static byte[] Pcm(int samples, float value)
    {
        var data = new float[samples];
        if (value != 0f) Array.Fill(data, value);
        var bytes = new byte[data.Length * 4];
        Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static bool Wait(Func<bool> condition, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline) Thread.Sleep(10);
        return condition();
    }

    private sealed class EngineBox
    {
        private readonly object _gate = new();
        private IAsrEngine? _current;
        public IAsrEngine? Current
        {
            get { lock (_gate) return _current; }
            set { lock (_gate) _current = value; }
        }
    }

    private sealed class StatsEngine : IAsrEngine
    {
        private readonly string _text;
        public StatsEngine(string text, DecodeStats stats)
        {
            _text = text;
            LastDecodeStats = stats;
        }

        public DecodeStats LastDecodeStats { get; }
        public string Recognize(ReadOnlySpan<float> samples) => _text;
        public void Abort() { }
        public void ResetAbort() { }
        public void SetLanguage(AsrLanguage language) { }
        public void Dispose() { }
    }

    private sealed class LengthEngine : IAsrEngine
    {
        private readonly object _gate = new();
        private readonly List<int> _lengths = new();
        public string Recognize(ReadOnlySpan<float> samples)
        {
            lock (_gate) _lengths.Add(samples.Length);
            return "";
        }

        public bool Saw(int length)
        {
            lock (_gate) return _lengths.Contains(length);
        }

        public void Abort() { }
        public void ResetAbort() { }
        public void SetLanguage(AsrLanguage language) { }
        public void Dispose() { }
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        public StatusHandler(HttpStatusCode status) => _status = status;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent("boom") });
    }

    /// <summary>串行队列，模拟 UI 线程。已在该线程上时直接执行，避免 SendAudio 再排一圈。</summary>
    private sealed class SessionUi : IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _queue = new();
        private readonly Thread _thread;

        public SessionUi()
        {
            _thread = new Thread(() =>
            {
                foreach (var action in _queue.GetConsumingEnumerable()) action();
            })
            { IsBackground = true, Name = "VoiceTyper.Test.SessionUi" };
            _thread.Start();
        }

        public void Post(Action action)
        {
            if (Thread.CurrentThread == _thread)
            {
                action();
                return;
            }
            try { _queue.Add(action); } catch (InvalidOperationException) { }
        }

        public void Invoke(Action action)
        {
            Exception? captured = null;
            using var done = new ManualResetEventSlim(false);
            Post(() =>
            {
                try { action(); }
                catch (Exception ex) { captured = ex; }
                finally { done.Set(); }
            });
            Assert.True(done.Wait(TimeSpan.FromSeconds(30)), "UI 队列没有执行调用");
            if (captured is not null) throw captured;
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(2));
            _queue.Dispose();
        }
    }
}
