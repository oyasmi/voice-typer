using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Asr;
using VoiceTyper.Support;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>会话内的静音门限与打点（不需要 ONNX 与 UI 线程的部分）。</summary>
public class LocalAsrSessionBehaviorTests
{
    [Fact]
    public void ContainsSpeech_UsesRmsThreshold()
    {
        Assert.False(LocalAsrSession.ContainsSpeech(ReadOnlySpan<float>.Empty));
        Assert.False(LocalAsrSession.ContainsSpeech(new float[1600]));
        Assert.False(LocalAsrSession.ContainsSpeech(Constant(1600, AppConstants.SilenceRmsThreshold * 0.5f)));
        Assert.True(LocalAsrSession.ContainsSpeech(Constant(1600, AppConstants.SilenceRmsThreshold * 2f)));
        Assert.True(LocalAsrSession.ContainsSpeech(Constant(1600, -0.1f)));
    }

    /// <summary>200ms 块内前 50ms 为轻声尾音（RMS 0.006）、后 150ms 为静音（整块均方根仅 0.003）：
    /// 按 50ms 子窗检测仍能识别为有语音，避免句尾轻声被稀释漏检。</summary>
    [Fact]
    public void ContainsSpeech_DetectsSoftTailSyllableInsideQuietChunk()
    {
        var chunk = new float[3200];
        Array.Fill(chunk, 0.006f, 0, 800);
        Assert.True(LocalAsrSession.ContainsSpeech(chunk));
    }

    [Fact]
    public void AdaptiveVoiceDetector_AdaptsToSteadyNoiseFloor_AndRejectsSingleKeyClick()
    {
        var detector = new AdaptiveVoiceDetector();
        // 持续 400ms 的稳态空调底噪（RMS = 0.01）：前几拍触发后应快速学成底噪并回落静默。
        var steadyNoise = Constant(3200, 0.01f);
        _ = detector.ContainsSpeech(steadyNoise);
        _ = detector.ContainsSpeech(steadyNoise);
        Assert.False(detector.ContainsSpeech(steadyNoise), "稳态底噪适应后应判定为静默");
        Assert.True(detector.EffectiveThreshold > 0.01f);

        // 真正人声（RMS = 0.08）必须准确检出。
        Assert.True(detector.ContainsSpeech(Constant(3200, 0.08f)));

        // 静默期孤立单发机械键盘敲击（50ms 内仅 2 个样本高幅尖峰，波峰因数 >> 6.5）：视为脉冲噪声忽略。
        var keyClick = new float[3200];
        keyClick[100] = 0.6f;
        keyClick[101] = -0.5f;
        Assert.False(detector.ContainsSpeech(keyClick), "孤立高波峰因数瞬态敲击不应误判为说话");
    }

    /// <summary>测试用串行 UI 队列：模拟 WinForms 单线程消息循环，避免后台回调与主调用竞态。</summary>
    private sealed class TestUiQueue : IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _queue = new();
        private readonly Thread _thread;

        public TestUiQueue()
        {
            _thread = new Thread(() =>
            {
                foreach (var action in _queue.GetConsumingEnumerable()) action();
            })
            {
                IsBackground = true,
                Name = "VoiceTyper.Test.UiQueue",
            };
            _thread.Start();
        }

        public void Post(Action action)
        {
            try { _queue.Add(action); } catch (InvalidOperationException) { }
        }

        public void Invoke(Action action)
        {
            using var done = new ManualResetEventSlim(false);
            Exception? captured = null;
            Post(() =>
            {
                try { action(); }
                catch (Exception ex) { captured = ex; }
                finally { done.Set(); }
            });
            if (!done.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("UI 队列执行超时");
            if (captured is not null) throw captured;
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            if (_thread.Join(TimeSpan.FromSeconds(2))) _queue.Dispose();
        }
    }

    private sealed class RecordingAsrEngine : IAsrEngine
    {
        private readonly object _lock = new();
        private readonly List<int> _callLengths = new();
        public Func<int, int, string>? Script { get; set; }
        public ManualResetEventSlim? Gate { get; set; }

        public int[] SnapshotCallLengths() { lock (_lock) return _callLengths.ToArray(); }
        public int CallCount { get { lock (_lock) return _callLengths.Count; } }

        public string Recognize(ReadOnlySpan<float> samples)
        {
            int index;
            lock (_lock)
            {
                index = _callLengths.Count;
                _callLengths.Add(samples.Length);
            }
            Gate?.Wait(TimeSpan.FromSeconds(5));
            return Script?.Invoke(index, samples.Length) ?? $"text{index}";
        }

        public void Abort() { }
        public void ResetAbort() { }
        public void SetLanguage(AsrLanguage language) { }
        public void Dispose() { }
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline) Thread.Sleep(10);
        return condition();
    }

    /// <summary>说话停顿后送入 200ms 尾随静音：即使不足 300ms 新样本，也必须补跑且仅补跑一次收尾预览；
    /// 随后持续沉默不再重跑推理。</summary>
    [Fact]
    public void TrailingSilence_TriggersSingleFlush_ThenStaysIdle()
    {
        using var pump = new AsrPump("VoiceTyper.Test.FlushPump");
        using var ui = new TestUiQueue();
        var engine = new RecordingAsrEngine { Script = (i, _) => i == 0 ? "你好" : "你好世界。" };
        var partials = new List<string>();
        var session = new LocalAsrSession(pump, () => engine, null, RecognitionBuffer.DefaultPreviewWindowSamples, post: ui.Post);
        session.OnPartial = t => { lock (partials) partials.Add(t); };
        try
        {
            ui.Invoke(() => session.SendAudio(ToBytes(Constant(6400, 0.1f))));
            Assert.True(WaitUntil(() => { lock (partials) return partials.Count == 1; }));
            Assert.Equal(new[] { 6400 }, engine.SnapshotCallLengths());

            // 停口 200ms 静音 → 必须补刷一次收尾。
            ui.Invoke(() => session.SendAudio(ToBytes(new float[3200])));
            Assert.True(WaitUntil(() => { lock (partials) return partials.Count == 2; }));
            Assert.Equal(new[] { 6400, 9600 }, engine.SnapshotCallLengths());
            lock (partials) Assert.Equal(new[] { "你好", "你好世界。" }, partials);

            // 持续沉默：不再触发多余推理。
            ui.Invoke(() =>
            {
                session.SendAudio(ToBytes(new float[3200]));
                session.SendAudio(ToBytes(new float[3200]));
                session.SendAudio(ToBytes(new float[3200]));
            });
            Thread.Sleep(150);
            Assert.Equal(2, engine.CallCount);
            Assert.True(session.Timings.PreviewSkipped >= 2);
        }
        finally { ui.Invoke(session.Close); }
    }

    /// <summary>句间停顿（400ms 静音）零推理固化第一句；思考数秒后再说第二句时跳过句间死静音（保留 200ms 前导），
    /// 第二句只对新语音推理，松键终稿仍对完整音频整段重跑。</summary>
    [Fact]
    public void PauseCommit_ResetsActiveWindow_AndTrimsInterSentenceSilence()
    {
        using var pump = new AsrPump("VoiceTyper.Test.PauseCommitPump");
        using var ui = new TestUiQueue();
        var engine = new RecordingAsrEngine
        {
            Script = (i, _) => i switch
            {
                0 => "第一句",
                1 => "第一句。",
                2 => "第二句",
                _ => "第一句。第二句。",
            }
        };
        var partials = new List<string>();
        string? finalText = null;
        var session = new LocalAsrSession(pump, () => engine, null, RecognitionBuffer.DefaultPreviewWindowSamples, post: ui.Post);
        session.OnPartial = t => { lock (partials) partials.Add(t); };
        session.OnFinal = t => Volatile.Write(ref finalText, t);
        try
        {
            // 第一句：3.0s 语音。
            ui.Invoke(() => session.SendAudio(ToBytes(Constant(48_000, 0.1f))));
            Assert.True(WaitUntil(() => { lock (partials) return partials.Count == 1; }));

            // 停顿 200ms → 收尾刷新。
            ui.Invoke(() => session.SendAudio(ToBytes(new float[3200])));
            Assert.True(WaitUntil(() => { lock (partials) return partials.Count == 2; }));
            Assert.Equal(new[] { 48_000, 51_200 }, engine.SnapshotCallLengths());

            // 再静默 200ms（累计 400ms）触发零推理固化，再静默 3.0s 思考。
            ui.Invoke(() =>
            {
                session.SendAudio(ToBytes(new float[3200]));
                session.SendAudio(ToBytes(new float[48_000]));
            });
            Thread.Sleep(150);
            Assert.Equal(2, engine.CallCount);

            // 第二句：400ms 语音 → 仅对 200ms 前导静音 + 400ms 新语音（9600 样本）推理。
            ui.Invoke(() => session.SendAudio(ToBytes(Constant(6400, 0.1f))));
            Assert.True(WaitUntil(() => { lock (partials) return partials.Count == 3; }));
            Assert.Equal(new[] { 48_000, 51_200, 9600 }, engine.SnapshotCallLengths());
            lock (partials) Assert.Equal("第一句。第二句", partials[^1]);

            // 松键终稿：依然对全部 108_800 样本整段识别。
            ui.Invoke(() => session.FinalizeStream(TimeSpan.FromSeconds(5)));
            Assert.True(WaitUntil(() => Volatile.Read(ref finalText) is not null));
            Assert.Equal("第一句。第二句。", Volatile.Read(ref finalText));
            Assert.Equal(108_800, engine.SnapshotCallLengths()[^1]);
        }
        finally { ui.Invoke(session.Close); }
    }

    /// <summary>预览在飞且冷却期内已收到足够新语音时，冷却到期后自动补跑，不必白等下一个采集块。</summary>
    [Fact]
    public void CooldownRetry_FiresAutomatically_WithoutWaitingForNextChunk()
    {
        using var pump = new AsrPump("VoiceTyper.Test.CooldownPump");
        using var ui = new TestUiQueue();
        using var gate = new ManualResetEventSlim(false);
        var engine = new RecordingAsrEngine { Gate = gate };
        var session = new LocalAsrSession(pump, () => engine, null, RecognitionBuffer.DefaultPreviewWindowSamples, post: ui.Post);
        try
        {
            ui.Invoke(() => session.SendAudio(ToBytes(Constant(6400, 0.1f))));
            Assert.True(WaitUntil(() => engine.CallCount == 1));

            // 预览在飞期间持续约 40ms（冷却约 20ms）并送入足够新语音。
            Thread.Sleep(40);
            ui.Invoke(() => session.SendAudio(ToBytes(Constant(6400, 0.1f))));
            engine.Gate = null;
            gate.Set();

            // 不再送任何新块，冷却到期后应自动发起第 2 次预览。
            Assert.True(WaitUntil(() => engine.CallCount == 2, timeoutMs: 2000));
            Assert.Equal(2, engine.CallCount);
        }
        finally { gate.Set(); ui.Invoke(session.Close); }
    }

    /// <summary>
    /// 冷恢复：引擎未就绪时缓存的有声音频，在引擎就绪、回灌 buffer 后必须恢复"有语音"标记。
    /// 否则用户恰好停顿（之后只有静音）时，预览会一直被跳过直到松键。
    /// </summary>
    [Fact]
    public void ReplayingCachedSpeech_RestoresSpeechFlag_SoPreviewRuns()
    {
        var pump = new AsrPump("VoiceTyper.Test.ReplayPump");
        try
        {
            IAsrEngine? engine = null;
            var session = new LocalAsrSession(pump, () => engine, null, 15 * AppConstants.TargetSampleRate);

            session.SendAudio(ToBytes(Constant(9600, 0.1f))); // 引擎未就绪：有声音频被缓存
            var fake = new FakeAsrEngine();
            engine = fake;
            session.SendAudio(ToBytes(new float[9600])); // 引擎就绪后只送静音

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (fake.RecognizeCalls == 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
            Assert.True(fake.RecognizeCalls >= 1, "回灌缓存音频后应至少触发一次预览");
            session.Close();
        }
        finally { pump.Dispose(); }
    }

    [Fact]
    public void ReplayingCachedSilence_DoesNotTriggerPreview()
    {
        var pump = new AsrPump("VoiceTyper.Test.ReplaySilencePump");
        try
        {
            IAsrEngine? engine = null;
            var session = new LocalAsrSession(pump, () => engine, null, 15 * AppConstants.TargetSampleRate);

            session.SendAudio(ToBytes(new float[9600]));
            var fake = new FakeAsrEngine();
            engine = fake;
            session.SendAudio(ToBytes(new float[9600]));

            Thread.Sleep(200);
            Assert.Equal(0, fake.RecognizeCalls);
            session.Close();
        }
        finally { pump.Dispose(); }
    }

    [Fact]
    public void Close_ReleasesLeaseExactlyOnce()
    {
        var pump = new AsrPump("VoiceTyper.Test.LeasePump");
        try
        {
            var released = 0;
            var session = new LocalAsrSession(pump, () => null, null, 16_000, onClosed: () => released++);
            session.Close();
            session.Close();
            Assert.Equal(1, released);
        }
        finally { pump.Dispose(); }
    }

    /// <summary>永不返回的 LLM 服务，只在请求被取消时结束。</summary>
    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private static LlmCorrector HangingCorrector() => new(new LlmCorrector.Config
    {
        ChatCompletionsUrl = new Uri("https://example.invalid/v1/chat/completions"),
        ApiKey = "k", Model = "m", Temperature = 0, MaxTokens = 800, Timeout = 60,
    }, new HttpClient(new HangingHandler()));

    [Fact]
    public async Task SkipCorrection_FinishesWithRawText_AndMarksSkipped()
    {
        var pump = new AsrPump("VoiceTyper.Test.SkipPump");
        try
        {
            using var corrector = HangingCorrector();
            var session = new LocalAsrSession(pump, () => null, corrector, 16_000);
            var final = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.OnFinal = text => final.TrySetResult(text);
            var started = 0;
            session.OnCorrectionStarted = () => started++;

            session.CompleteWithAsrText("原始识别文本");
            Assert.Equal(1, started);
            Assert.False(final.Task.IsCompleted); // 纠错请求挂着，还没有结果

            session.SkipCorrection();
            Assert.Equal("原始识别文本", await final.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(AsrSessionTimings.LlmOutcome.Skipped, session.Timings.LlmResult);
            session.Close();
        }
        finally { pump.Dispose(); }
    }

    [Fact]
    public async Task CloseDuringCorrection_DiscardsResult_AndSkipAfterwardsIsNoOp()
    {
        var pump = new AsrPump("VoiceTyper.Test.CloseCorrectionPump");
        try
        {
            using var corrector = HangingCorrector();
            var session = new LocalAsrSession(pump, () => null, corrector, 16_000);
            var finals = 0;
            session.OnFinal = _ => Interlocked.Increment(ref finals);

            session.CompleteWithAsrText("原始识别文本");
            session.Close();
            session.SkipCorrection(); // 已关闭：不应再产生结果
            await Task.Delay(200);
            Assert.Equal(0, Volatile.Read(ref finals));
        }
        finally { pump.Dispose(); }
    }

    // ─── 录音阶段的"在等模型"提示 ─────────────────────────────────

    [Fact]
    public void EngineWaitDuringRecording_NotifiedAfterOneSecondOfPendingAudio()
    {
        var pump = new AsrPump("VoiceTyper.Test.RecordingWaitPump");
        try
        {
            IAsrEngine? engine = null;
            var session = new LocalAsrSession(pump, () => engine, null, 15 * AppConstants.TargetSampleRate);
            var waits = new List<bool>();
            session.OnEngineWait = waiting => waits.Add(waiting);

            // 攒了 0.6 秒：还不到提示阈值（多数冷恢复几百毫秒内就绪，不值得闪一下）。
            session.SendAudio(ToBytes(Constant(AppConstants.TargetSampleRate * 6 / 10, 0.1f)));
            Assert.Empty(waits);

            session.SendAudio(ToBytes(Constant(AppConstants.TargetSampleRate * 6 / 10, 0.1f))); // 累计 1.2s
            Assert.Equal(new[] { true }, waits);

            var fake = new FakeAsrEngine();
            engine = fake;
            session.SendAudio(ToBytes(Constant(3200, 0.1f))); // 引擎就绪：配对地通知结束
            Assert.Equal(new[] { true, false }, waits);
            session.Close();
        }
        finally { pump.Dispose(); }
    }

    // ─── 纠错结果在上屏前经 OnPartial 预览 ───────────────────────

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }

    [Fact]
    public async Task CorrectionSuccess_PreviewsCorrectedText_BeforeFinal()
    {
        var pump = new AsrPump("VoiceTyper.Test.CorrectPreviewPump");
        try
        {
            using var corrector = new LlmCorrector(new LlmCorrector.Config
            {
                ChatCompletionsUrl = new Uri("https://example.invalid/v1/chat/completions"),
                ApiKey = "k", Model = "m", Temperature = 0, MaxTokens = 800, Timeout = 5,
            }, new HttpClient(new StubHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"choices":[{"message":{"content":"修正后的文本"},"finish_reason":"stop"}]}"""),
            })));
            var session = new LocalAsrSession(pump, () => null, corrector, 16_000);
            var partials = new List<string>();
            var final = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.OnPartial = t => partials.Add(t);
            session.OnFinal = t => final.TrySetResult(t);

            session.CompleteWithAsrText("原始识别文本");
            Assert.Equal("修正后的文本", await final.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            // 先看到 ASR 原文、再看到纠错后的文本：插入被推迟 / 降级为复制时，这是用户校对的唯一窗口。
            Assert.Equal(new[] { "原始识别文本", "修正后的文本" }, partials);
            session.Close();
        }
        finally { pump.Dispose(); }
    }

    private static byte[] ToBytes(float[] samples)
    {
        var bytes = new byte[samples.Length * 4];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] Constant(int count, float value)
    {
        var data = new float[count];
        Array.Fill(data, value);
        return data;
    }

    // 只对比首轮调度门槛，不以模拟推理推断真实可读首字或改变采集默认值。
    [Theory]
    [InlineData(3200, 2, 6400)]
    [InlineData(1600, 3, 4800)]
    public void FirstPreviewChunkExperimentKeepsFullFinal(int chunkSize, int chunks, int expectedFirst)
    {
        using var pump = new AsrPump("VoiceTyper.Test.FirstPreview");
        using var ui = new TestUiQueue();
        using var first = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        var engine = new RecordingAsrEngine();
        var session = new LocalAsrSession(pump, () => engine, null, RecognitionBuffer.DefaultPreviewWindowSamples, post: ui.Post);
        session.OnPartial = _ => first.Set();
        session.OnFinal = _ => done.Set();
        try
        {
            for (int n = 0; n < chunks; n++)
                ui.Invoke(() => session.SendAudio(ToBytes(Constant(chunkSize, 0.1f))));
            Assert.True(first.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(expectedFirst, engine.SnapshotCallLengths()[0]);
            ui.Invoke(() =>
            {
                session.StopPreviews();
                session.SendAudio(ToBytes(Constant(9600 - expectedFirst, 0.1f)));
                session.FinalizeStream(TimeSpan.FromSeconds(5));
            });
            Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(9600, engine.SnapshotCallLengths()[^1]);
        }
        finally { ui.Invoke(session.Close); }
    }

    [Fact]
    public void ColdStartTwoDisjointSilences_PreservesFirstSentenceInPreviewAndFullFinal_AndRecordsBreakdown()
    {
        using var pump = new AsrPump("VoiceTyper.Test.ColdTwoSilences");
        using var ui = new TestUiQueue();
        using var first = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        var engine = new RecordingAsrEngine();
        bool ready = false;
        var session = new LocalAsrSession(pump, () => ready ? engine : null, null,
            RecognitionBuffer.DefaultPreviewWindowSamples, post: ui.Post);
        session.OnPartial = _ => first.Set();
        session.OnFinal = _ => done.Set();
        try
        {
            var silence = ToBytes(Constant(3200, 0f));
            var speech = ToBytes(Constant(3200, 0.1f));
            ui.Invoke(() =>
            {
                for (int i = 0; i < 3; i++) session.SendAudio(silence);
                for (int i = 0; i < 2; i++) session.SendAudio(speech);
                for (int i = 0; i < 3; i++) session.SendAudio(silence);
                for (int i = 0; i < 2; i++) session.SendAudio(speech);
                ready = true;
                session.SendAudio(speech);
            });
            Assert.True(first.Wait(TimeSpan.FromSeconds(5)));
            var firstLen = engine.SnapshotCallLengths()[0];
            Assert.InRange(firstLen, 25_600, 28_800);

            ui.Invoke(() =>
            {
                session.StopPreviews();
                session.FinalizeStream(TimeSpan.FromSeconds(5));
            });
            Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(35_200, engine.SnapshotCallLengths()[^1]);
            Assert.NotNull(session.Timings.FinalizeDispatchedAt);
            Assert.NotNull(session.Timings.FinalizeRunStartedAt);
            Assert.NotNull(session.Timings.FinalizeRunCompletedAt);
            Assert.NotNull(session.Timings.AsrCompletedAt);
        }
        finally { ui.Invoke(session.Close); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SendAudio_ZeroCopyView_PreservesBitExactSamplesEvenWhenCallerOverwritesBuffer(bool coldStart)
    {
        using var pump = new AsrPump("VoiceTyper.Test.ZeroCopy");
        using var ui = new TestUiQueue();
        using var done = new ManualResetEventSlim();
        float[]? capturedFinal = null;
        var engine = new SampleCapturingEngine(samples => capturedFinal = samples.ToArray());
        bool ready = !coldStart;
        var session = new LocalAsrSession(pump, () => ready ? engine : null, null,
            RecognitionBuffer.DefaultPreviewWindowSamples, post: ui.Post);
        session.OnFinal = _ => done.Set();
        try
        {
            const int totalSamples = 80_839;
            var expected = new float[totalSamples];
            for (int i = 0; i < totalSamples; i++) expected[i] = (i % 111 - 55) / 128f;

            int offset = 0;
            int chunkIndex = 0;
            while (offset < totalSamples)
            {
                int count = Math.Min(3200, totalSamples - offset);
                var bytes = ToBytes(expected.AsSpan(offset, count).ToArray());
                int idx = chunkIndex;
                ui.Invoke(() =>
                {
                    if (coldStart && idx == 10) ready = true;
                    session.SendAudio(bytes);
                    // 立即覆写调用方缓冲区：证明会话已将数据拷入独立样本数组，不悬垂引用外部字节数组。
                    Array.Fill(bytes, (byte)0xFF);
                });
                offset += count;
                chunkIndex++;
            }

            ui.Invoke(() =>
            {
                session.StopPreviews();
                session.FinalizeStream(TimeSpan.FromSeconds(5));
            });
            Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
            Assert.NotNull(capturedFinal);
            Assert.Equal(expected.Length, capturedFinal!.Length);
            Assert.Equal(expected, capturedFinal);
        }
        finally { ui.Invoke(session.Close); }
    }

    private sealed class SampleCapturingEngine : IAsrEngine
    {
        private readonly Action<ReadOnlySpan<float>> _onCall;
        public SampleCapturingEngine(Action<ReadOnlySpan<float>> onCall) => _onCall = onCall;
        public string Recognize(ReadOnlySpan<float> samples) { _onCall(samples); return "ok"; }
        public void SetLanguage(AsrLanguage language) { }
        public void Dispose() { }
    }

    [Fact]
    public void LatePreviewAfterStopPreviews_DoesNotIncrementPreviewRuns()
    {
        using var ui = new TestUiQueue();
        using var pump = new AsrPump();
        var previewEntered = new ManualResetEventSlim(false);
        var releasePreview = new ManualResetEventSlim(false);
        var engine = new SampleCapturingEngine(samples =>
        {
            if (samples.Length <= 8000)
            {
                previewEntered.Set();
                releasePreview.Wait(TimeSpan.FromSeconds(5));
            }
        });
        long fakeTick = 1000;
        var session = new LocalAsrSession(
            pump,
            () => engine,
            llmCorrector: null,
            previewWindowSamples: 16000,
            post: ui.Post,
            getTimestamp: () => Interlocked.Add(ref fakeTick, 10));

        try
        {
            var speech = new float[6400]; // 400ms
            Array.Fill(speech, 0.25f);
            ui.Invoke(() => session.SendAudio(ToBytes(speech)));
            Assert.True(previewEntered.Wait(TimeSpan.FromSeconds(5)));

            // 在飞预览尚未完成时停止预览，再放行推理完成。
            ui.Invoke(() => session.StopPreviews());
            releasePreview.Set();
            Thread.Sleep(80);
            Assert.Equal(0, session.Timings.PreviewRuns);
            Assert.True(Volatile.Read(ref fakeTick) > 1000);
        }
        finally
        {
            releasePreview.Set();
            ui.Invoke(session.Close);
        }
    }

    [Fact]
    public void AdaptiveVoiceDetector_DetectsConsecutiveImpulsiveBurstAcrossChunkBoundary()
    {
        var detector = new AdaptiveVoiceDetector();

        // 块 1 末尾 50ms 子窗（下标 2400..3200）出现单个高波峰脉冲：尚未确认连续，返回 false。
        var chunk1 = new float[3200];
        chunk1[2500] = 0.60f;
        Assert.False(detector.ContainsSpeech(chunk1));

        // 紧接着块 2 首个 50ms 子窗（下标 0..800）再次出现脉冲：跨块连续双子窗，保守判为语音。
        var chunk2 = new float[3200];
        chunk2[100] = 0.60f;
        Assert.True(detector.ContainsSpeech(chunk2));

        // 中间隔静音子窗的两发孤立脉冲（块 3 尾脉冲 → 块 4 首子窗静音、次子窗脉冲）仍视为按键噪声忽略。
        var chunk3 = new float[3200];
        chunk3[2500] = 0.60f;
        Assert.False(detector.ContainsSpeech(chunk3));

        var chunk4 = new float[3200];
        chunk4[900] = 0.60f;
        Assert.False(detector.ContainsSpeech(chunk4));
    }

    [Fact]
    public void CanSkipReleaseTailCapture_TracksSpeechSilenceFlushAndResumedSpeech()
    {
        using var pump = new AsrPump("VoiceTyper.Test.SkipTailPump");
        using var ui = new TestUiQueue();
        var engine = new FakeAsrEngine { Result = "你好" };
        var session = new LocalAsrSession(pump, () => engine, null,
            RecognitionBuffer.DefaultPreviewWindowSamples, post: ui.Post);
        try
        {
            // 初始未说话时（即使收到纯静音）不可跳过补录。
            Assert.False(session.CanSkipReleaseTailCapture);
            ui.Invoke(() => session.SendAudio(ToBytes(Constant(3200, 0f))));
            Assert.False(session.CanSkipReleaseTailCapture);

            // 说话中不可跳过。
            ui.Invoke(() => session.SendAudio(ToBytes(Constant(6400, 0.1f))));
            Assert.False(session.CanSkipReleaseTailCapture);

            // 等待首轮预览完成，再送入 200ms 尾随静音触发停口收尾刷新。
            Assert.True(SpinWait.SpinUntil(() => engine.RecognizeCalls >= 1, TimeSpan.FromSeconds(5)));
            ui.Invoke(() => session.SendAudio(ToBytes(Constant(3200, 0f))));
            Assert.True(SpinWait.SpinUntil(() => session.CanSkipReleaseTailCapture, TimeSpan.FromSeconds(5)));

            // 再次开口说话：立即恢复不可跳过。
            ui.Invoke(() => session.SendAudio(ToBytes(Constant(3200, 0.1f))));
            Assert.False(session.CanSkipReleaseTailCapture);
        }
        finally
        {
            ui.Invoke(session.Close);
            Assert.False(session.CanSkipReleaseTailCapture);
        }
    }
}
