using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using VoiceTyper.Asr;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Services;
using VoiceTyper.Support;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>
/// 进程内听写管线：200ms 分块进真实 <see cref="LocalAsrSession"/>，再经控制器的假采集 / 假插入。
/// 不打开麦克风、不注册热键、不碰剪贴板。比对象是同一引擎的整段贪心，避开跨 ORT 构建的浮点差。
/// </summary>
[Trait("Category", TestRequirements.ModelCategory)]
public class StreamingRecognitionTests
{
    [SkippableFact]
    public void ChunkedSession_PreviewAndFinal_MatchWholeRecognition()
    {
        using var loaded = Load();
        var replacer = ReplacerFor(loaded.Greedy);
        var replaced = replacer.Apply(loaded.Greedy);
        Assert.NotEqual(loaded.Greedy, replaced);

        using var pump = new AsrPump("VoiceTyper.Test.StreamSession");
        using var ui = new SessionUi();
        var partials = new ConcurrentQueue<string>();
        var finals = new ConcurrentQueue<string>();
        var session = new LocalAsrSession(
            pump, () => loaded.Engine, null, RecognitionBuffer.DefaultPreviewWindowSamples,
            vocabulary: replacer, post: ui.Post);
        session.OnPartial = text => { if (!string.IsNullOrEmpty(text)) partials.Enqueue(text); };
        session.OnFinal = finals.Enqueue;
        try
        {
            ui.Invoke(() =>
            {
                foreach (var chunk in Chunks(loaded.Samples)) session.SendAudio(chunk);
            });
            Assert.True(Wait(() => !partials.IsEmpty, 180_000), "分块送入后应至少出现一次预览");
            ui.Invoke(() => session.FinalizeStream(TimeSpan.FromSeconds(120)));
            Assert.True(Wait(() => !finals.IsEmpty, 180_000), "终稿没有在时限内返回");
            var finalText = Assert.Single(finals);
            Assert.Equal(replaced, finalText);
            Assert.Equal(
                OutputFormatter.FormatForOutput(replaced, replacer),
                OutputFormatter.FormatForOutput(finalText, replacer));
        }
        finally { session.Close(); }
    }

    [SkippableFact]
    public void Controller_InsertsFormattedText_FromRealSession()
    {
        using var loaded = Load();
        var vocab = VocabularyFor(loaded.Greedy);
        var replacer = new VocabularyReplacer(vocab);
        var expected = OutputFormatter.FormatForOutput(replacer.Apply(loaded.Greedy), replacer);

        using var pump = new AsrPump("VoiceTyper.Test.StreamController");
        using var ui = new SessionUi();
        var engine = loaded.Engine;
        var clock = new Clock();
        var hotkey = new PipeHotkey();
        var audio = new PipeAudio();
        var text = new PipeText();
        var previews = new ConcurrentQueue<string>();
        var config = new AppConfig
        {
            Hotkey = new HotkeyConfig { Modifiers = { "ctrl" }, Key = "f2" },
            Vocabulary = vocab,
        };
        var controller = new VoiceTyperController(
            config, new LiveFactory(pump, engine, ui.Post), hotkey, audio, text, llmCorrector: null,
            now: () => clock.Ticks, post: ui.Post, schedule: (_, _) => new Noop(),
            releaseTailCapture: TimeSpan.Zero);
        controller.PreviewUpdate = value => { if (!string.IsNullOrEmpty(value)) previews.Enqueue(value); };
        try
        {
            ui.Invoke(() => controller.Start());
            ui.Invoke(() => hotkey.OnPress!());
            ui.Invoke(() =>
            {
                foreach (var chunk in Chunks(loaded.Samples)) audio.OnChunk!(chunk);
            });
            Assert.True(Wait(() => !previews.IsEmpty, 180_000), "录音中应至少收到一次格式化预览");
            ui.Invoke(() =>
            {
                clock.Advance(500);
                hotkey.OnRelease!();
            });
            Assert.True(Wait(() => text.Inserted.Count > 0, 180_000), "终稿没有插入");
            Assert.Equal(expected, Assert.Single(text.Inserted));
        }
        finally
        {
            ui.Invoke(() => controller.Dispose());
        }
    }

    private static Loaded Load()
    {
        var wav = Path.Combine(AppContext.BaseDirectory, "Fixtures", "speech_zh_en_mixed.wav");
        Assert.True(File.Exists(wav), "缺少语音夹具 speech_zh_en_mixed.wav");
        var bundle = ModelLocator.Locate("");
        TestRequirements.RequireModel(bundle is not null, "本机未找到 SenseVoice 模型");
        var (samples, sampleRate) = EndToEndRecognitionTests.LoadMonoWav(wav);
        Assert.Equal(16000, sampleRate);
        var engine = new SenseVoiceEngine(bundle!, AsrLanguage.Auto, 4);
        var greedy = engine.Recognize(samples);
        Assert.True(greedy.Length >= 2, "夹具识别结果过短，无法构造替换别名");
        return new Loaded(engine, samples, greedy);
    }

    private static VocabularyConfig VocabularyFor(string greedy) => new VocabularyConfig
    {
        Entries = { new VocabularyEntry("VT", greedy[..2]) },
    }.Validated();

    private static VocabularyReplacer ReplacerFor(string greedy) => new(VocabularyFor(greedy));

    private static System.Collections.Generic.IEnumerable<byte[]> Chunks(float[] samples)
    {
        int chunk = AppConstants.ChunkSamples;
        for (int offset = 0; offset < samples.Length; offset += chunk)
        {
            int count = Math.Min(chunk, samples.Length - offset);
            var bytes = new byte[count * 4];
            Buffer.BlockCopy(samples, offset * 4, bytes, 0, bytes.Length);
            yield return bytes;
        }
    }

    private static bool Wait(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline) Thread.Sleep(20);
        return condition();
    }

    private sealed class Loaded : IDisposable
    {
        public Loaded(SenseVoiceEngine engine, float[] samples, string greedy)
        {
            Engine = engine;
            Samples = samples;
            Greedy = greedy;
        }

        public SenseVoiceEngine Engine { get; }
        public float[] Samples { get; }
        public string Greedy { get; }
        public void Dispose() => Engine.Dispose();
    }

    private sealed class Clock
    {
        public long Ticks = Stopwatch.GetTimestamp();
        public void Advance(double milliseconds) =>
            Ticks += (long)(milliseconds * Stopwatch.Frequency / 1000.0);
    }

    private sealed class LiveFactory : IDictationSessionFactory
    {
        private readonly AsrPump _pump;
        private readonly IAsrEngine _engine;
        private readonly Action<Action> _post;
        public LiveFactory(AsrPump pump, IAsrEngine engine, Action<Action> post)
        {
            _pump = pump;
            _engine = engine;
            _post = post;
        }

        public IDictationSession MakeSession(LlmCorrector? corrector, VocabularyReplacer vocabulary) =>
            new LocalAsrSession(_pump, () => _engine, corrector, RecognitionBuffer.DefaultPreviewWindowSamples,
                vocabulary: vocabulary, post: _post);

        public void SessionEnded() { }
    }

    private sealed class Noop : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class PipeHotkey : IHotkeyListening
    {
        public Action? OnPress { get; set; }
        public Action? OnRelease { get; set; }
        public Action? OnCancel { get; set; }
        public Action? OnGestureCancelled { get; set; }
        public Action<bool>? OnHealthChanged { get; set; }
        public bool AcceptsCancelWhenInactive { get; set; }
        public HotkeyTriggerStamp? LastTrigger { get; set; }
        public void Start(HotkeyConfig hotkey) { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class PipeAudio : IAudioCapturing
    {
        public Action<byte[]>? OnChunk { get; set; }
        public Action<byte[]>? OnTailChunk { get; set; }
        public Action? OnDeviceChanged { get; set; }
        public Action<float>? OnLevel { get; set; }
        public ActiveInputDevice? ActiveDevice { get; } = new("Test Mic", AudioTransport.BuiltIn, false);
        private readonly AudioStartTimings _timings = new() { ResolveTicks = 1, ActivateTicks = 2, InitTicks = 3, DeviceCached = true };
        public void PrepareInput(AudioInputPolicy policy) { }
        public void BeginStart(AudioInputPolicy policy, Action<AudioStartResult> completed) =>
            completed(new AudioStartResult.Started(_timings));
        public void Stop() => OnTailChunk?.Invoke(Array.Empty<byte>());
        public void StopWithoutResult() { }
        public void Dispose() { }
    }

    private sealed class PipeText : ITextInserting
    {
        public ConcurrentQueue<string> Inserted { get; } = new();
        public ForegroundTarget CaptureForegroundTarget() => new(IntPtr.Zero, 0);
        public TextInsertionResult Insert(string text, ForegroundTarget expected)
        {
            Inserted.Enqueue(text);
            return TextInsertionResult.Inserted;
        }
        public bool CopyToClipboard(string text) => true;
        public ForegroundElevation CheckForegroundElevation() => ForegroundElevation.NotElevated;
    }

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
            { IsBackground = true, Name = "VoiceTyper.Test.StreamUi" };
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
