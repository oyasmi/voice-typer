using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Services;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>
/// 覆盖改写与回复及无选区生成的全部控制器核心路径与故障安全不变量（对等 macOS <c>AssistControllerTests.swift</c>）。
/// </summary>
public class AssistControllerTests
{
    private sealed class FakeDualHotkey : IHotkeyListening
    {
        public Action? OnPress { get; set; }
        public Action? OnRelease { get; set; }
        public Action? OnForcedRelease { get; set; }
        public Action? OnCancel { get; set; }
        public Action? OnGestureCancelled { get; set; }
        public Action<HotkeySlot>? OnSlotPress { get; set; }
        public Action<HotkeySlot>? OnSlotRelease { get; set; }
        public Action<HotkeySlot>? OnSlotForcedRelease { get; set; }
        public Action<HotkeySlot>? OnSlotGestureCancelled { get; set; }
        public Action<bool>? OnHealthChanged { get; set; }
        public bool AcceptsCancelWhenInactive { get; set; }
        public HotkeyTriggerStamp? LastTrigger { get; set; }
        public HotkeyConfig? StartedPrimary { get; private set; }
        public HotkeyConfig? StartedSecondary { get; private set; }

        public void Start(HotkeyConfig hotkey) => StartedPrimary = hotkey;
        public void Start(HotkeyConfig primary, HotkeyConfig? secondary)
        {
            StartedPrimary = primary;
            StartedSecondary = secondary;
        }
        public void Stop() => AcceptsCancelWhenInactive = false;
        public void Dispose() { }

        public void Press(HotkeySlot slot) => OnSlotPress?.Invoke(slot);
        public void Release(HotkeySlot slot) => OnSlotRelease?.Invoke(slot);
        public void Cancel() => OnCancel?.Invoke();
        public void CancelGesture(HotkeySlot slot) => OnSlotGestureCancelled?.Invoke(slot);
    }

    private sealed class FakeAudio : IAudioCapturing
    {
        public Action<byte[]>? OnChunk { get; set; }
        public Action<byte[]>? OnTailChunk { get; set; }
        public Action? OnDeviceChanged { get; set; }
        public Action<float>? OnLevel { get; set; }
        public ActiveInputDevice? ActiveDevice { get; set; } = new("Test Mic", AudioTransport.BuiltIn, false);
        public int StartCount { get; private set; }
        public int PrewarmCount { get; private set; }
        public int StopCount { get; private set; }
        public int StopWithoutResultCount { get; private set; }
        public int ReleaseWarmCount { get; private set; }

        public void PrepareInput(AudioInputPolicy policy) { }
        public void PrewarmForStart(AudioInputPolicy policy) => PrewarmCount++;
        public void ReleaseWarmSession() => ReleaseWarmCount++;
        public void BeginStart(AudioInputPolicy policy, Action<AudioStartResult> completed)
        {
            StartCount++;
            completed(new AudioStartResult.Started(new AudioStartTimings()));
        }
        public void Stop()
        {
            StopCount++;
            OnTailChunk?.Invoke(Array.Empty<byte>());
        }
        public void StopWithoutResult() => StopWithoutResultCount++;
        public void Dispose() { }
    }

    private sealed class FakeText : ITextInserting
    {
        public TextInsertionResult InsertResult = TextInsertionResult.Inserted;
        public TextInsertionResult ReplaceResult = TextInsertionResult.Inserted;
        public bool CanCopy = true;
        private bool _hasDeferredCopyPending;
        public ForegroundTarget CurrentTarget = new(new IntPtr(101), 77);
        public readonly List<string> Inserted = new();
        public readonly List<string> Replaced = new();
        public readonly List<string> Copied = new();
        public readonly List<(string Text, TimeSpan RestoreAfter)> TemporaryCopies = new();

        public ForegroundTarget CaptureForegroundTarget() => CurrentTarget;

        public TextInsertionResult Insert(string text, ForegroundTarget expected)
        {
            if (expected != CurrentTarget) return TextInsertionResult.FocusChanged;
            Inserted.Add(text);
            return InsertResult;
        }

        public TextInsertionResult ReplaceSelection(string text, ForegroundTarget expected, Func<bool> verifySelection)
        {
            if (ReplaceResult is TextInsertionResult.BackupPending or TextInsertionResult.ModifiersHeld) return ReplaceResult;
            if (!verifySelection()) return TextInsertionResult.SelectionChanged;
            if (expected != CurrentTarget) return TextInsertionResult.FocusChanged;
            Replaced.Add(text);
            return ReplaceResult;
        }

        public bool CopyToClipboard(string text)
        {
            Copied.Add(text);
            return true;
        }

        public readonly List<bool> DeferredTemporaryCopyFlags = new();
        public readonly List<TimeSpan> ScheduledDeferredRestores = new();

        public bool CopyTemporarilyToClipboard(string text, TimeSpan restoreAfter)
        {
            TemporaryCopies.Add((text, restoreAfter));
            return true;
        }

        public bool CopyTemporarilyToClipboard(string text, TimeSpan restoreAfter, bool deferRestoreUntilDismiss)
        {
            TemporaryCopies.Add((text, restoreAfter));
            DeferredTemporaryCopyFlags.Add(deferRestoreUntilDismiss);
            _hasDeferredCopyPending = CanCopy && deferRestoreUntilDismiss;
            return CanCopy;
        }

        public void ScheduleDeferredClipboardRestore(TimeSpan delay)
        {
            // 与真实 TextInsertionService 幂等守卫保持一致：仅当延迟恢复快照存在且尚未启动时才登记。
            if (!_hasDeferredCopyPending) return;
            _hasDeferredCopyPending = false;
            ScheduledDeferredRestores.Add(delay);
        }

        public ForegroundElevation CheckForegroundElevation() => ForegroundElevation.NotElevated;
    }

    private sealed class FakeSelectionCapture : ISelectionCapturing
    {
        public int WarmupCalls { get; private set; }
        public int SyncL1Calls { get; private set; }
        public int AsyncCalls { get; private set; }
        public int? LastAsyncCallerThreadId { get; private set; }
        public bool SharedModeShouldFallback { get; set; }
        public SelectionCaptureResult SyncL1Result = SelectionCaptureResult.None;
        public SelectionCaptureResult AsyncResult = SelectionCaptureResult.None;
        public TaskCompletionSource<SelectionCaptureResult>? DeferredAsyncTcs;
        public bool SelectionStillPresent = true;

        public void Warmup() => WarmupCalls++;

        public TaskCompletionSource<SelectionCaptureResult>? DeferredL1;
        public Task<SelectionCaptureResult> CaptureL1Async(int maxChars, CancellationToken cancellationToken)
        {
            SyncL1Calls++;
            return DeferredL1?.Task ?? Task.FromResult(SyncL1Result);
        }

        public bool ShouldFallbackToClipboardInSharedMode(SelectionCaptureResult l1Result) =>
            SharedModeShouldFallback;

        public SelectionVerification VerifySelection(SelectionContext context) =>
            SelectionStillPresent ? SelectionVerification.Match : SelectionVerification.Changed;

        public Task<SelectionCaptureResult> CaptureAsync(bool allowClipboardFallback, int maxChars, CancellationToken cancellationToken = default)
        {
            AsyncCalls++;
            LastAsyncCallerThreadId = Environment.CurrentManagedThreadId;
            if (DeferredAsyncTcs is { } tcs)
            {
                cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
                return tcs.Task;
            }
            return Task.FromResult(AsyncResult);
        }
    }

    private sealed class FakeSession : IDictationSession
    {
        public Action<string>? OnPartial { get; set; }
        public Action<string>? OnFinal { get; set; }
        public Action<string>? OnWarning { get; set; }
        public Action<string>? OnError { get; set; }
        public Action? OnSessionCapped { get; set; }
        public Action? OnCorrectionStarted { get; set; }
        public Action<bool>? OnEngineWait { get; set; }
        public AsrSessionTimings Timings { get; } = new();
        public string ScriptedFinalText = "";
        public LlmCorrector? ReceivedCorrector;
        public bool ReceivedTraceEnabled;

        public void SendAudio(byte[] data) { }
        public void SkipCorrection() { }
        public void FinalizeStream(TimeSpan timeout) => OnFinal?.Invoke(ScriptedFinalText);
        public void Close() { }
    }

    private sealed class FakeSessionFactory : IDictationSessionFactory
    {
        public string NextFinalText = "";
        public FakeSession? LastSession;

        public IDictationSession MakeSession(LlmCorrector? corrector, VocabularyReplacer vocabulary) =>
            MakeSession(corrector, vocabulary, traceEnabled: false);

        public IDictationSession MakeSession(LlmCorrector? corrector, VocabularyReplacer vocabulary, bool traceEnabled)
        {
            var s = new FakeSession
            {
                ScriptedFinalText = NextFinalText,
                ReceivedCorrector = corrector,
                ReceivedTraceEnabled = traceEnabled,
            };
            LastSession = s;
            return s;
        }

        public void SessionEnded() { }
    }

    private sealed class FakeAssistant : IAssistExecuting
    {
        public AssistSourceTag SourceTag => AssistSourceTag.Reuse;
        public AssistOutcome NextOutcome = AssistOutcome.Ok("rewritten", null, false, AssistMode.Rewrite, false);
        public AssistMode? StreamEmitMode;
        public string[] StreamPreviews = [];
        public bool SuspendUntilCancelled;
        public int AssistCalls { get; private set; }
        public int GenerateCalls { get; private set; }
        public EditabilityConfidence? LastEditability { get; private set; }
        public bool LastIsReadOnly => LastEditability == EditabilityConfidence.ReadOnly;
        public IReadOnlyList<string>? LastGlossary { get; private set; }
        public string? LastInstruction { get; private set; }
        public TaskCompletionSource<bool> StartedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AssistOutcome> AssistAsync(
            string selectedText,
            string instruction,
            IReadOnlyList<string>? glossary = null,
            AppSceneCategory scene = AppSceneCategory.General,
            EditabilityConfidence editability = EditabilityConfidence.Editable,
            Action<AssistMode>? onModeResolved = null,
            Action<string>? onDelta = null,
            CancellationToken cancellationToken = default)
        {
            AssistCalls++;
            LastEditability = editability;
            LastGlossary = glossary;
            LastInstruction = instruction;
            StartedSignal.TrySetResult(true);
            if (StreamEmitMode is { } resolvedMode)
            {
                onModeResolved?.Invoke(resolvedMode);
            }
            foreach (var text in StreamPreviews) onDelta?.Invoke(text);
            if (SuspendUntilCancelled)
            {
                try { await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return AssistOutcome.Fail(AssistFailureReason.Cancelled); }
            }
            return NextOutcome;
        }

        public async Task<AssistOutcome> GenerateAsync(
            string instruction,
            IReadOnlyList<string>? glossary = null,
            AppSceneCategory scene = AppSceneCategory.General,
            Action<string>? onDelta = null,
            CancellationToken cancellationToken = default)
        {
            GenerateCalls++;
            LastGlossary = glossary;
            LastInstruction = instruction;
            StartedSignal.TrySetResult(true);
            if (SuspendUntilCancelled)
            {
                try { await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return AssistOutcome.Fail(AssistFailureReason.Cancelled); }
            }
            return NextOutcome;
        }

        public void Dispose() { }
    }

    private sealed class FakeClock
    {
        private long _ticks = Stopwatch.Frequency;
        public long Now() => _ticks;
        public void AdvanceMs(double ms) => _ticks += (long)(ms * Stopwatch.Frequency / 1000.0);
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class Harness : IDisposable
    {
        public required VoiceTyperController Controller { get; init; }
        public required FakeDualHotkey Hotkey { get; init; }
        public required FakeAudio Audio { get; init; }
        public required FakeText Text { get; init; }
        public required FakeSelectionCapture Selection { get; init; }
        public required FakeSessionFactory Sessions { get; init; }
        public required FakeAssistant Assistant { get; init; }
        public required FakeClock Clock { get; init; }
        public readonly List<DictationMetrics> Metrics = new();
        public readonly List<(AssistRejectReason Reason, string Message)> Rejections = new();
        public readonly List<string> FinalTexts = new();
        public readonly List<ResultCardPresentation> ResultCardPresentations = new();
        public readonly List<string> ResultCards = new();
        public readonly List<AssistTask> AssistTasks = new();
        public readonly List<AssistMode> ResolvedModes = new();
        public readonly List<(string Text, RecognitionHistory.ResultSource Source, RecognitionHistory.ResultKind Kind)> HistoryEntries = new();
        public readonly List<AppStateInfo> States = new();
        public int CancelledCount;
        public int EmptyCount;

        public void Dispose() => Controller.Dispose();
    }

    private static Harness CreateHarness(Action<AppConfig>? configure = null, bool injectAssistant = true,
        Action<TimeSpan, Action>? scheduled = null,
        VoiceTyperController.CaptureWatchdogOptions? watchdogs = null)
    {
        var config = new AppConfig();
        configure?.Invoke(config);
        var hotkey = new FakeDualHotkey();
        var audio = new FakeAudio();
        var text = new FakeText();
        var selection = new FakeSelectionCapture();
        var sessions = new FakeSessionFactory();
        var assistant = new FakeAssistant();
        var clock = new FakeClock();
        var h = new Harness
        {
            Controller = new VoiceTyperController(
                config,
                sessions,
                hotkey,
                audio,
                text,
                llmCorrector: null,
                now: clock.Now,
                post: action => action(),
                schedule: (delay, action) => { scheduled?.Invoke(delay, action); return new NoopDisposable(); },
                releaseTailCapture: TimeSpan.Zero,
                selectionCapture: selection,
                llmAssistant: injectAssistant ? assistant : null,
                watchdogs: watchdogs),
            Hotkey = hotkey,
            Audio = audio,
            Text = text,
            Selection = selection,
            Sessions = sessions,
            Assistant = assistant,
            Clock = clock,
        };
        h.Controller.MetricsReported = m => h.Metrics.Add(m);
        h.Controller.AssistRejected = (r, msg) => h.Rejections.Add((r, msg));
        h.Controller.FinalTextReady = s => h.FinalTexts.Add(s);
        h.Controller.ResultCardReady = p =>
        {
            h.ResultCardPresentations.Add(p);
            h.ResultCards.Add(p.Text);
        };
        h.Controller.AssistStarted = mode => h.AssistTasks.Add(mode);
        h.Controller.AssistModeResolved = mode => h.ResolvedModes.Add(mode);
        h.Controller.HistoryEntryReady = (t, src, kind) => h.HistoryEntries.Add((t, src, kind));
        h.Controller.StateChanged = st => h.States.Add(st);
        h.Controller.Cancelled = () => h.CancelledCount++;
        h.Controller.EmptyRecognition = () => h.EmptyCount++;
        h.Controller.Start();
        return h;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            await Task.Delay(10);
        }
    }

    /// <summary>#1: rewrite.enabled == false 按主热键 → 0 次调用选区捕获，正常进入 Dictate。</summary>
    [Fact]
    public void Path01_DisabledRewriteNeverCallsSelectionCapture()
    {
        using var h = CreateHarness(cfg => cfg.Assist.Enabled = false);
        h.Sessions.NextFinalText = "你好世界";

        h.Hotkey.Press(HotkeySlot.Dictation);
        Assert.Equal(0, h.Selection.SyncL1Calls);
        Assert.Equal(0, h.Selection.AsyncCalls);
        Assert.IsType<VoiceTyperController.SessionIntent.Dictate>(h.Controller.ActiveSessionIntent);

        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);

        Assert.Equal(new[] { "你好世界" }, h.Text.Inserted);
        Assert.Empty(h.Text.Replaced);
        Assert.Equal(0, h.Assistant.AssistCalls);
    }

    /// <summary>#2: shared_hotkey + L1 无选区 → 平稳进入 Dictate。</summary>
    [Fact]
    public void Path02_SharedHotkeyNoSelectionDictatesSmoothly()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        });
        h.Selection.SyncL1Result = SelectionCaptureResult.None;
        h.Sessions.NextFinalText = "普通听写";

        h.Hotkey.Press(HotkeySlot.Dictation);
        Assert.Equal(1, h.Selection.SyncL1Calls);
        Assert.Empty(h.Rejections);
        Assert.IsType<VoiceTyperController.SessionIntent.Dictate>(h.Controller.ActiveSessionIntent);

        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        Assert.Equal(new[] { "普通听写" }, h.Text.Inserted);
    }

    /// <summary>#3: shared_hotkey + L1 有效选区 → 进入 Rewrite，跳过 OutputFormatter，走 ReplaceSelection 写回。</summary>
    [Fact]
    public async Task Path03_SharedHotkeyValidSelectionRewritesAndReplacesAtomically()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        });
        var ctx = new SelectionContext("hello", 5, SelectionSource.UiAutomation, h.Text.CurrentTarget);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(ctx);
        h.Sessions.NextFinalText = "改成中文注释";
        // 含紧邻中英文，验证跳过 OutputFormatter 不被强插空格
        h.Assistant.NextOutcome = AssistOutcome.Ok("// 你好World", null, false, AssistMode.Rewrite);

        h.Hotkey.Press(HotkeySlot.Dictation);
        Assert.IsType<VoiceTyperController.SessionIntent.Selection>(h.Controller.ActiveSessionIntent);
        Assert.Null(h.Sessions.LastSession!.ReceivedCorrector);

        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 1);

        Assert.Contains("sel_check_ms=", Assert.Single(h.Metrics).SummaryLine());
        Assert.Equal(1, h.Assistant.AssistCalls);
        Assert.Equal(new[] { AssistTask.Selection }, h.AssistTasks);
        Assert.Equal(new[] { "// 你好World" }, h.Text.Replaced);
        Assert.Empty(h.Text.Inserted);
        Assert.Equal(new[] { "// 你好World" }, h.FinalTexts);
    }

    /// <summary>#4: shared_hotkey + 超限选区 → 不开麦、不退回听写，outcome == SelectionTooLong。</summary>
    [Fact]
    public void Path04_SharedHotkeyOversizedSelectionRejectsWithoutOpeningMic()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
            cfg.Assist.MaxSelectionChars = 8000;
        });
        h.Selection.SyncL1Result = SelectionCaptureResult.Oversized(12_000);

        h.Hotkey.Press(HotkeySlot.Dictation);

        Assert.Equal(0, h.Audio.StartCount);
        Assert.False(h.Controller.HasActiveDictation);
        Assert.Single(h.Rejections);
        Assert.Equal(AssistRejectReason.SelectionTooLong, h.Rejections[0].Reason);
        Assert.Equal(DictationOutcome.SelectionTooLong, h.Metrics[^1].Outcome);
    }

    /// <summary>#5: shared_hotkey + 有效选区 + LLM 未配置 → 不开麦，outcome == AssistNotConfigured。</summary>
    [Fact]
    public void Path05_SharedHotkeyUnconfiguredRejectsWithoutDictating()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        }, injectAssistant: false);
        var ctx = new SelectionContext("原文", 2, SelectionSource.UiAutomation, h.Text.CurrentTarget);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(ctx);

        h.Hotkey.Press(HotkeySlot.Dictation);

        Assert.Equal(0, h.Audio.StartCount);
        Assert.Single(h.Rejections);
        Assert.Equal(AssistRejectReason.AssistNotConfigured, h.Rejections[0].Reason);
        Assert.Equal(DictationOutcome.AssistNotConfigured, h.Metrics[^1].Outcome);
    }

    /// <summary>#6: dedicated_hotkey + 无选区 + allow_without_selection == false → 拒止且 outcome == NoSelection。</summary>
    [Fact]
    public async Task Path06_DedicatedHotkeyNoSelectionWithoutAllowRejects()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.DedicatedHotkey;
            cfg.Assist.GenerateWithoutSelection = false;
        });
        h.Selection.AsyncResult = SelectionCaptureResult.None;

        h.Hotkey.Press(HotkeySlot.Assist);
        await WaitUntilAsync(() => h.Rejections.Count == 1);

        Assert.Equal(0, h.Audio.StartCount);
        Assert.Equal(AssistRejectReason.NoSelection, h.Rejections[0].Reason);
        Assert.Equal(DictationOutcome.NoSelection, h.Metrics[^1].Outcome);
    }

    /// <summary>#7: dedicated_hotkey + 无选区 + allow_without_selection == true → 进入 Generate 并插入。</summary>
    [Fact]
    public async Task Path07_DedicatedHotkeyNoSelectionWithAllowGeneratesAndInserts()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.DedicatedHotkey;
            cfg.Assist.GenerateWithoutSelection = true;
        });
        h.Selection.AsyncResult = SelectionCaptureResult.None;
        h.Sessions.NextFinalText = "写一个查找大文件的命令";
        h.Assistant.NextOutcome = AssistOutcome.Ok("dir /s", null, false);

        h.Hotkey.Press(HotkeySlot.Assist);
        await WaitUntilAsync(() => h.Controller.ActiveSessionIntent is VoiceTyperController.SessionIntent.Generate);

        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Assist);
        await WaitUntilAsync(() => h.Metrics.Count == 1);

        Assert.Equal(1, h.Assistant.GenerateCalls);
        Assert.Equal(new[] { AssistTask.Generate }, h.AssistTasks);
        Assert.Equal(new[] { "dir /s" }, h.Text.Inserted);
        Assert.Empty(h.Text.Replaced);
    }

    /// <summary>#8: 改写与回复中空口令 / 短录音 &lt;300ms / 手势取消 → 0 次调用改写器、0 次插入/替换。</summary>
    [Fact]
    public void Path08_EmptyShortOrGestureCancelNeverTouchesSelection()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        });
        var ctx = new SelectionContext("珍贵选区", 4, SelectionSource.UiAutomation, h.Text.CurrentTarget);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(ctx);

        // (a) 空口令
        h.Sessions.NextFinalText = "";
        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        Assert.Equal(1, h.EmptyCount);

        // (b) 录音 < 300ms
        h.Sessions.NextFinalText = "翻译成英文";
        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(100);
        h.Hotkey.Release(HotkeySlot.Dictation);

        // (c) 手势取消
        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.CancelGesture(HotkeySlot.Dictation);

        Assert.Equal(0, h.Assistant.AssistCalls);
        Assert.Empty(h.Text.Inserted);
        Assert.Empty(h.Text.Replaced);
    }

    /// <summary>#9: 改写与回复失败枚举（超时 / HTTP / Auth / 截断 / 标签泄漏 / 空响应 / 复读）→ 0 次插入/替换，outcome == AssistFailed。</summary>
    [Fact]
    public async Task Path09_RewriteFailuresNeverTouchSelection()
    {
        var reasons = new[]
        {
            AssistFailureReason.Timeout,
            AssistFailureReason.HttpError,
            AssistFailureReason.Auth,
            AssistFailureReason.Truncated,
            AssistFailureReason.TagLeak,
            AssistFailureReason.EmptyResponse,
            AssistFailureReason.DegenerateLoop,
        };
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        });
        var ctx = new SelectionContext("原始段落", 4, SelectionSource.UiAutomation, h.Text.CurrentTarget);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(ctx);
        h.Sessions.NextFinalText = "翻译成英文";

        for (int i = 0; i < reasons.Length; i++)
        {
            var reason = reasons[i];
            h.Assistant.NextOutcome = AssistOutcome.Fail(reason);
            h.Hotkey.Press(HotkeySlot.Dictation);
            h.Clock.AdvanceMs(500);
            h.Hotkey.Release(HotkeySlot.Dictation);
            await WaitUntilAsync(() => h.Metrics.Count == i + 1);

            Assert.Equal(DictationOutcome.AssistFailed, h.Metrics[^1].Outcome);
            Assert.Equal(reason, h.Metrics[^1].AssistFailure);
            Assert.Empty(h.Text.Inserted);
            Assert.Empty(h.Text.Replaced);
        }
    }

    /// <summary>#10: 等待 LLM 期间按 Esc 或再按热键 → 取消请求、0 次写入。</summary>
    [Fact]
    public async Task Path10_CancelOrPressHotkeyDuringRewriteCancelsSafely()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        });
        var ctx = new SelectionContext("等待中原文", 5, SelectionSource.UiAutomation, h.Text.CurrentTarget);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(ctx);
        h.Sessions.NextFinalText = "润色一下";
        h.Assistant.SuspendUntilCancelled = true;

        // (a) Esc 取消
        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await h.Assistant.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        h.Hotkey.Cancel();
        await WaitUntilAsync(() => h.CancelledCount == 1);
        Assert.Empty(h.Text.Inserted);
        Assert.Empty(h.Text.Replaced);

        // (b) 再按热键同样取消
        h.Assistant.StartedSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await h.Assistant.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        h.Hotkey.Press(HotkeySlot.Dictation);
        Assert.Equal(1, h.CancelledCount);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.CancelledCount == 2);
        Assert.Equal(2, h.CancelledCount);
        Assert.Empty(h.Text.Inserted);
        Assert.Empty(h.Text.Replaced);
    }

    /// <summary>#11: 改写完成时前台窗口已切换 → 不盲目替换，改为复制到剪贴板并记历史。</summary>
    [Fact]
    public async Task Path11_FocusChangedDegradesToClipboardWithoutReplacing()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        });
        var ctx = new SelectionContext("原文", 2, SelectionSource.UiAutomation, h.Text.CurrentTarget);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(ctx);
        h.Sessions.NextFinalText = "翻译成英文";
        h.Assistant.NextOutcome = AssistOutcome.Ok("Translated text", null, false, AssistMode.Rewrite);

        h.Hotkey.Press(HotkeySlot.Dictation);
        // 录音途中用户切到别的窗口
        h.Text.CurrentTarget = new ForegroundTarget(new IntPtr(999), 888);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 1);

        Assert.Empty(h.Text.Replaced);
        Assert.Equal(new[] { "Translated text" }, h.Text.Copied);
        Assert.Equal(new[] { "Translated text" }, h.FinalTexts);
        Assert.Equal(DictationOutcome.FocusChanged, h.Metrics[^1].Outcome);
    }

    /// <summary>#12: dedicated_hotkey 异步 L2 捕获期间松键 → generation 作废迟到回调，不产生孤儿录音。</summary>
    [Fact]
    public async Task Path12_AsyncL2CancelledByReleaseDropsStaleCallback()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.DedicatedHotkey;
            cfg.Assist.Hotkey.ModeValue = HotkeyMode.Hold;
        });
        var tcs = new TaskCompletionSource<SelectionCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Selection.DeferredAsyncTcs = tcs;

        h.Hotkey.Press(HotkeySlot.Assist);
        await WaitUntilAsync(() => h.Selection.AsyncCalls == 1);
        h.Hotkey.Release(HotkeySlot.Assist);

        // 模拟迟到回调（即使强行完成也绝不能产生孤儿录音）
        tcs.TrySetResult(SelectionCaptureResult.Captured(new SelectionContext("迟到选区", 4, SelectionSource.Clipboard, h.Text.CurrentTarget)));
        await Task.Delay(50);

        Assert.Equal(0, h.Audio.StartCount);
        Assert.False(h.Controller.HasActiveDictation);
    }

    /// <summary>#13: 只读选区同热键触发 → 透传 isReadOnly=true、绝不粘贴、自动暂存剪贴板、走 ResultCardReady 结果卡片与内存历史。</summary>
    [Fact]
    public async Task Path13_ReadOnlySelectionEmitsResultCardWithoutPastingOrTouchingClipboard()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        });
        var ctx = new SelectionContext("HTTP 429 Too Many Requests", 26, SelectionSource.UiAutomation, h.Text.CurrentTarget, IsReadOnly: true);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(ctx);
        h.Sessions.NextFinalText = "解释一下这段报错";
        h.Assistant.NextOutcome = AssistOutcome.Ok("请求触发频率限制，请稍后重试。", null, false);

        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 1);

        Assert.Equal(new[] { "请求触发频率限制，请稍后重试。" }, h.ResultCards);
        Assert.Equal(new[] { "请求触发频率限制，请稍后重试。" }, h.FinalTexts);
        Assert.Empty(h.Text.Replaced);
        Assert.Empty(h.Text.Inserted);
        Assert.Empty(h.Text.Copied);
        Assert.Single(h.Text.TemporaryCopies);
        Assert.Equal("请求触发频率限制，请稍后重试。", h.Text.TemporaryCopies[0].Text);
        Assert.Equal(TextInsertionService.ReadOnlyClipboardRestoreDelay, h.Text.TemporaryCopies[0].RestoreAfter);
        Assert.True(h.Assistant.LastIsReadOnly);
        Assert.Equal(DictationOutcome.ResultCard, h.Metrics[^1].Outcome);
        Assert.Equal(EditabilityConfidence.ReadOnly, h.Metrics[^1].SelectionConfidence);
        Assert.Contains("sel_conf=ro", h.Metrics[^1].SummaryLine());

        // 只读选区失败时：绝不弹结果卡片、不写剪贴板
        h.Assistant.NextOutcome = AssistOutcome.Fail(AssistFailureReason.Timeout);
        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 2);

        Assert.Single(h.ResultCards);
        Assert.Empty(h.Text.Copied);
        Assert.Single(h.Text.TemporaryCopies);
        Assert.Equal(DictationOutcome.AssistFailed, h.Metrics[^1].Outcome);
        Assert.Contains("请求超时，原文未修改", h.States[^1].Message ?? "");
    }

    /// 路径 14：配置个人词汇表后，改写 / 只读解读 / 生成均不再向 LLM 外发 &lt;glossary&gt;，仅保留本地口令别名替换。
    [Fact]
    public async Task Path14_RewriteReadOnlyAndGenerateDoNotForwardPersonalGlossaryToLlm()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.DedicatedHotkey;
            cfg.Assist.GenerateWithoutSelection = true;
            cfg.Vocabulary = new VocabularyConfig
            {
                BiasValue = VocabularyBias.Standard,
                Entries = new List<VocabularyEntry>
                {
                    new() { Term = "贺娜英", Aliases = new List<string> { "河南音" } },
                },
            };
        });

        var roCtx = new SelectionContext("这是一段网页说明", 8, SelectionSource.UiAutomation, h.Text.CurrentTarget, IsReadOnly: true);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(roCtx);
        h.Sessions.NextFinalText = "发给河南音看，帮我总结一下";
        h.Assistant.NextOutcome = AssistOutcome.Ok("核心摘要", null, false);
        h.Hotkey.Press(HotkeySlot.Assist);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Assist);
        await WaitUntilAsync(() => h.Metrics.Count == 1);
        Assert.Empty(h.Assistant.LastGlossary ?? Array.Empty<string>());
        Assert.Contains("贺娜英", h.Assistant.LastInstruction ?? "");

        h.Selection.SyncL1Result = SelectionCaptureResult.None;
        h.Selection.AsyncResult = SelectionCaptureResult.None;
        h.Sessions.NextFinalText = "帮我给河南音写个回复";
        h.Assistant.NextOutcome = AssistOutcome.Ok("你好贺娜英", null, false);
        h.Hotkey.Press(HotkeySlot.Assist);
        await WaitUntilAsync(() => h.Audio.StartCount == 2);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Assist);
        await WaitUntilAsync(() => h.Metrics.Count == 2);
        Assert.Empty(h.Assistant.LastGlossary ?? Array.Empty<string>());
        Assert.Contains("贺娜英", h.Assistant.LastInstruction ?? "");
    }

    /// 路径 15：shared_hotkey 下 L1 落空但命中条件安全 L2（如微信/Edge）时，在调用线程（STA）直接启动 CaptureAsync，
    /// 命中只读选区后进入解读浮卡，且 Start() 启用改写时预热 UIA。
    [Fact]
    public async Task Path15_SharedHotkeyConditionalL2RunsOnCallerThreadAndEntersReadOnlyExplain()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        });
        Assert.Equal(1, h.Selection.WarmupCalls);

        var callerThreadId = Environment.CurrentManagedThreadId;
        h.Selection.SyncL1Result = SelectionCaptureResult.Unavailable;
        h.Selection.SharedModeShouldFallback = true;
        var ctx = new SelectionContext("微信聊天记录选区", 8, SelectionSource.Clipboard, h.Text.CurrentTarget, IsReadOnly: true);
        h.Selection.AsyncResult = SelectionCaptureResult.Captured(ctx);
        h.Sessions.NextFinalText = "总结一下重点";
        h.Assistant.NextOutcome = AssistOutcome.Ok("要点总结", null, false);

        h.Hotkey.Press(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Controller.ActiveSessionIntent is VoiceTyperController.SessionIntent.Selection);

        Assert.Equal(1, h.Selection.SyncL1Calls);
        Assert.Equal(1, h.Selection.AsyncCalls);
        Assert.Equal(callerThreadId, h.Selection.LastAsyncCallerThreadId);
        Assert.True(h.Controller.ActiveSessionIntent.IsReadOnlySelection);

        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 1);

        Assert.Equal(new[] { "要点总结" }, h.ResultCards);
        Assert.Empty(h.Text.Replaced);
        Assert.Empty(h.Text.Inserted);
        Assert.True(h.Assistant.LastIsReadOnly);
    }

    /// 路径 16：shared_hotkey 条件 L2 等待期间松开主热键 → 作废迟到回调，不产生孤儿录音。
    [Fact]
    public async Task Path16_SharedHotkeyConditionalL2ReleaseCancelsStaleCallback()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
            cfg.Hotkey.ModeValue = HotkeyMode.Hold;
        });
        var tcs = new TaskCompletionSource<SelectionCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Selection.SyncL1Result = SelectionCaptureResult.Unavailable;
        h.Selection.SharedModeShouldFallback = true;
        h.Selection.DeferredAsyncTcs = tcs;

        h.Hotkey.Press(HotkeySlot.Dictation);
        Assert.Equal(1, h.Selection.AsyncCalls);
        h.Hotkey.Release(HotkeySlot.Dictation);

        tcs.TrySetResult(SelectionCaptureResult.Captured(new SelectionContext("迟到选区", 4, SelectionSource.Clipboard, h.Text.CurrentTarget)));
        await Task.Delay(50);

        Assert.Equal(0, h.Audio.StartCount);
        Assert.False(h.Controller.HasActiveDictation);
    }

    /// 路径 17：三档置信度 Uncertain 走安全浮卡（不带 readonly 标签、关卡后才启动 30s 恢复）；
    /// 可编辑直替则做写前选区内容复核（选区消失降级剪贴板）与首尾换行/CRLF 信封还原。
    [Fact]
    public async Task Path17_UncertainUsesCardWithDeferredRestoreAndEditableVerifiesSelectionAndRestoresEnvelope()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        });

        // (a) Uncertain 选区 → 不覆盖原文、走浮卡且 deferRestoreUntilDismiss=true，关闭卡片后启动 30s 倒计时
        var uncertainCtx = new SelectionContext(
            "微信自绘选区",
            6,
            SelectionSource.Clipboard,
            h.Text.CurrentTarget,
            Editability: EditabilityConfidence.Uncertain);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(uncertainCtx);
        h.Sessions.NextFinalText = "改委婉一点";
        h.Assistant.NextOutcome = AssistOutcome.Ok("委婉版本", null, false);

        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 1);

        Assert.False(h.Assistant.LastIsReadOnly);
        Assert.Empty(h.Text.Replaced);
        Assert.Equal(new[] { "委婉版本" }, h.ResultCards);
        Assert.Equal(new[] { true }, h.Text.DeferredTemporaryCopyFlags);
        Assert.Equal(EditabilityConfidence.Uncertain, h.Metrics[^1].SelectionConfidence);

        h.Controller.NotifyResultCardDismissed();
        Assert.Equal(new[] { TextInsertionService.ReadOnlyClipboardRestoreDelay }, h.Text.ScheduledDeferredRestores);

        // (b) Editable 选区（CRLF 段落）：替换时保留末尾 \r\n 并归一内部换行
        var editableCtx = new SelectionContext(
            "第一行\r\n第二行\r\n",
            8,
            SelectionSource.UiAutomation,
            h.Text.CurrentTarget,
            Editability: EditabilityConfidence.Editable);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(editableCtx);
        h.Selection.SelectionStillPresent = true;
        h.Sessions.NextFinalText = "翻译成英文";
        h.Assistant.NextOutcome = AssistOutcome.Ok("Line 1\nLine 2", null, false, AssistMode.Rewrite);

        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 2);

        Assert.Equal(new[] { "Line 1\r\nLine 2\r\n" }, h.Text.Replaced);
        Assert.Equal(EditabilityConfidence.Editable, h.Metrics[^1].SelectionConfidence);

        // (c) Editable 选区但在 LLM 等待期间选区已取消/变化 → 写前复核拦截并降级剪贴板，绝不覆盖新光标
        h.Selection.SelectionStillPresent = false;
        h.Sessions.NextFinalText = "润色";
        h.Assistant.NextOutcome = AssistOutcome.Ok("润色结果", null, false, AssistMode.Rewrite);

        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 3);

        Assert.Single(h.Text.Replaced); // 未增加新替换
        Assert.Contains("润色结果", h.Text.Copied);
        Assert.Equal(DictationOutcome.FocusChanged, h.Metrics[^1].Outcome);
    }

    /// 路径 18：可编辑选区 + 模型返回 Reply 模式 → 走结果卡片不覆写原文，历史记 (Reply, ResultCard)，度量记 as_mode=reply as_disp=card as_disp_by=mode。
    [Fact]
    public async Task Path18_EditableSelectionWithReplyModeRoutesToResultCardWithoutOverwriting()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        });
        var ctx = new SelectionContext("func foo() { return 42 }", 24, SelectionSource.UiAutomation, h.Text.CurrentTarget, Editability: EditabilityConfidence.Editable);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(ctx);
        h.Sessions.NextFinalText = "这个函数是干嘛的";
        h.Assistant.NextOutcome = AssistOutcome.Ok("该函数固定返回 42。", null, false, AssistMode.Reply, false);

        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 1);

        Assert.Empty(h.Text.Replaced);
        Assert.Empty(h.Text.Inserted);
        Assert.Single(h.ResultCardPresentations);
        var pres = h.ResultCardPresentations[0];
        Assert.Equal("该函数固定返回 42。", pres.Text);
        Assert.Equal(ResultCardTitleKind.ReplyCopied, pres.Plan.CardTitle);
        Assert.Equal(ResultCardKeycapKind.EnterOrEscClose, pres.Plan.CardKeycap);
        Assert.True(pres.Plan.EnterArmed);
        Assert.Equal(DictationOutcome.ResultCard, h.Metrics[^1].Outcome);
        var line = h.Metrics[^1].SummaryLine();
        Assert.Contains("as_mode=reply", line);
        Assert.Contains("as_disp=card", line);
        Assert.Contains("as_disp_by=mode", line);
        Assert.Contains(h.HistoryEntries, e => e.Source == RecognitionHistory.ResultSource.Reply && e.Kind == RecognitionHistory.ResultKind.ResultCard);
    }

    /// 路径 19：可编辑选区 + 模式缺失 + 提问指令 → 本地兜底判 Reply 走结果卡片，不覆写原文。
    [Fact]
    public async Task Path19_EditableSelectionMissingModeWithQuestionFallbackRoutesToCard()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        });
        var ctx = new SelectionContext("TimeoutError: 504", 17, SelectionSource.UiAutomation, h.Text.CurrentTarget, Editability: EditabilityConfidence.Editable);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(ctx);
        h.Sessions.NextFinalText = "这个报错是什么意思？";
        h.Assistant.NextOutcome = AssistOutcome.Ok("网关超时错误。", null, false, mode: null, isTruncated: false);

        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 1);

        Assert.Empty(h.Text.Replaced);
        Assert.Single(h.ResultCardPresentations);
        var line = h.Metrics[^1].SummaryLine();
        Assert.Contains("as_mode=missing", line);
        Assert.Contains("as_disp=card", line);
        Assert.Contains("as_disp_by=fallback", line);
    }

    /// 路径 20：可编辑选区 + Rewrite 模式 + 截断 → 拒绝覆写原文，降级为结果卡片并照常暂存剪贴板。
    [Fact]
    public async Task Path20_TruncatedEditableRewriteDegradesToCardAndStagesClipboard()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        });
        var ctx = new SelectionContext("长文原文", 4, SelectionSource.UiAutomation, h.Text.CurrentTarget, Editability: EditabilityConfidence.Editable);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(ctx);
        h.Sessions.NextFinalText = "翻译成英文";
        var truncatedBody = "Half translated" + LlmAssistant.TruncatedCardSuffix;
        h.Assistant.NextOutcome = AssistOutcome.Ok(truncatedBody, null, false, AssistMode.Rewrite, isTruncated: true);

        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 1);

        Assert.Empty(h.Text.Replaced);
        Assert.Single(h.ResultCardPresentations);
        var pres = h.ResultCardPresentations[0];
        Assert.Equal(ResultCardTitleKind.RewriteIncomplete, pres.Plan.CardTitle);
        Assert.Equal(ResultCardKeycapKind.PasteAndEscClose, pres.Plan.CardKeycap);
        Assert.False(pres.Plan.EnterArmed);
        Assert.True(pres.Telemetry.IsTruncated);
        Assert.Single(h.Text.TemporaryCopies);
        Assert.Equal(truncatedBody, h.Text.TemporaryCopies[0].Text);
        Assert.Contains(h.HistoryEntries, e => e.Source == RecognitionHistory.ResultSource.Rewrite && e.Kind == RecognitionHistory.ResultKind.ResultCard);
    }

    /// 路径 21：流式模式解析回调转发到 AssistModeResolved；只读选区 + Rewrite 模式 → 卡片标题「改写 · 已复制」+ 不拦截 Enter。
    [Fact]
    public async Task Path21_StreamingModeResolvedForwardedAndReadOnlyRewriteUsesPasteKeycap()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
            cfg.Assist.Llm.Stream = true;
        });
        var ctx = new SelectionContext("Read-only paragraph", 19, SelectionSource.UiAutomation, h.Text.CurrentTarget, Editability: EditabilityConfidence.ReadOnly);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(ctx);
        h.Sessions.NextFinalText = "翻译成中文";
        h.Assistant.StreamEmitMode = AssistMode.Rewrite;
        h.Assistant.NextOutcome = AssistOutcome.Ok("只读段落", null, false, AssistMode.Rewrite, isTruncated: false);

        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 1);

        Assert.Equal(new[] { AssistMode.Rewrite }, h.ResolvedModes);
        Assert.Single(h.ResultCardPresentations);
        var pres = h.ResultCardPresentations[0];
        Assert.Equal(ResultCardTitleKind.RewriteCopied, pres.Plan.CardTitle);
        Assert.Equal(ResultCardKeycapKind.PasteAndEscClose, pres.Plan.CardKeycap);
        Assert.False(pres.Plan.EnterArmed);
        Assert.Contains("as_disp_by=editability", h.Metrics[^1].SummaryLine());
    }

    /// 路径 22：开启改写与回复后，选区探测并行触发零指示灯音频预热（PrewarmForStart），同时拒止路径仍严格不开麦（StartCount == 0）。
    [Fact]
    public void Path22_SelectionProbePrewarmsAudioInParallelWithoutOpeningMicOnReject()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
            cfg.Assist.MaxSelectionChars = 8000;
        });
        h.Selection.SyncL1Result = SelectionCaptureResult.Oversized(12_000);

        h.Hotkey.Press(HotkeySlot.Dictation);

        Assert.Equal(1, h.Audio.PrewarmCount);
        Assert.Equal(0, h.Audio.StartCount);
        Assert.Single(h.Rejections);
        Assert.Equal(AssistRejectReason.SelectionTooLong, h.Rejections[0].Reason);
    }

    /// 路径 23：微信 4.x 输入框选区（L2 剪贴板来源，经系统光标确认可编辑）+ 改写 → 原地替换而非结果卡片；
    /// 等待期间光标消失（焦点离开输入框）时写前复核拦截，不粘贴。
    [Fact]
    public async Task Path23_CaretConfirmedClipboardSelectionReplacesInPlaceAndStopsWhenCaretGone()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        });
        h.Selection.SyncL1Result = SelectionCaptureResult.Unavailable;
        h.Selection.SharedModeShouldFallback = true;

        // (a) 输入框持有焦点：光标确认可编辑 → 改写结果原地替换，不出结果卡片
        var inputCtx = new SelectionContext(
            "微信输入框草稿",
            7,
            SelectionSource.Clipboard,
            h.Text.CurrentTarget,
            Editability: EditabilityConfidence.Editable,
            EditabilityBasis: EditabilityBasis.Caret);
        h.Selection.AsyncResult = SelectionCaptureResult.Captured(inputCtx);
        h.Sessions.NextFinalText = "翻译成英文";
        h.Assistant.NextOutcome = AssistOutcome.Ok("WeChat draft", null, false, AssistMode.Rewrite, false);

        h.Hotkey.Press(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Controller.ActiveSessionIntent is VoiceTyperController.SessionIntent.Selection);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 1);

        Assert.Empty(h.ResultCards);
        Assert.Empty(h.Text.Inserted);
        Assert.Equal(new[] { "WeChat draft" }, h.Text.Replaced);
        Assert.False(h.Assistant.LastIsReadOnly);
        Assert.Equal(EditabilityConfidence.Editable, h.Metrics[^1].SelectionConfidence);
        Assert.Equal(ResultDestination.ReplaceInPlace, h.Metrics[^1].AssistDisposition);
        Assert.Equal(DictationOutcome.Inserted, h.Metrics[^1].Outcome);
        Assert.Contains("as_disp=replace", h.Metrics[^1].SummaryLine());
        Assert.Contains(h.HistoryEntries, e => e.Source == RecognitionHistory.ResultSource.Rewrite && e.Kind == RecognitionHistory.ResultKind.Final);

        // (b) 同类选区，但 LLM 等待期间光标消失（用户点了聊天消息等区域）→ 写前复核拦截，结果复制到剪贴板
        h.Selection.AsyncResult = SelectionCaptureResult.Captured(inputCtx);
        h.Selection.SelectionStillPresent = false;
        h.Sessions.NextFinalText = "润色";
        h.Assistant.NextOutcome = AssistOutcome.Ok("润色结果", null, false, AssistMode.Rewrite, false);

        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 2);

        Assert.Single(h.Text.Replaced);
        Assert.Empty(h.ResultCards);
        Assert.Contains("润色结果", h.Text.Copied);
        Assert.Equal(DictationOutcome.FocusChanged, h.Metrics[^1].Outcome);
        Assert.Equal(SelectionVerification.Changed, h.Metrics[^1].Verification);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptionInvalidatesPendingSelectionAndAllowsNextPress(bool firstLevel)
    {
        using var h = CreateHarness(c => c.Assist.Enabled = true);
        var delayed = new TaskCompletionSource<SelectionCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (firstLevel) h.Selection.DeferredL1 = delayed;
        else
        {
            h.Selection.SharedModeShouldFallback = true;
            h.Selection.DeferredAsyncTcs = delayed;
        }
        h.Hotkey.Press(HotkeySlot.Dictation);
        Assert.True(h.Controller.HasActiveDictation);
        h.Controller.HandleSystemInterruption();
        Assert.False(h.Hotkey.AcceptsCancelWhenInactive);
        Assert.False(h.Controller.HasActiveDictation);
        delayed.TrySetResult(SelectionCaptureResult.None);
        await Task.Yield();
        Assert.Equal(0, h.Audio.StartCount);
        h.Selection.DeferredL1 = null;
        h.Selection.SharedModeShouldFallback = false;
        h.Hotkey.Press(HotkeySlot.Dictation);
        Assert.Equal(1, h.Audio.StartCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedSelectionChecksForegroundAndUsesOriginalPressTime(bool switchWindow)
    {
        Action? show = null;
        using var h = CreateHarness(c => c.Assist.Enabled = true, scheduled: (delay, action) =>
        {
            if (delay.TotalMilliseconds == 150) show = action;
        });
        var waiting = new List<bool>();
        int tooShort = 0;
        h.Controller.SelectionWaiting = waiting.Add;
        h.Controller.ReleasedBeforeReady = () => tooShort++;
        var delayed = h.Selection.DeferredL1 = new();
        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(180);
        Assert.NotNull(show);
        show();
        if (switchWindow) h.Text.CurrentTarget = new ForegroundTarget(new IntPtr(99), 11);
        delayed.SetResult(SelectionCaptureResult.Unavailable);
        await WaitUntilAsync(() => h.Audio.StartCount == 1 || h.CancelledCount == 1);
        Assert.Equal(new[] { true, false }, waiting);
        Assert.Equal(switchWindow ? 0 : 1, h.Audio.StartCount);
        if (switchWindow) return;
        Assert.Equal(0, h.Controller.HudDelayMs);
        Assert.True(Assert.IsType<VoiceTyperController.SessionIntent.Dictate>(h.Controller.ActiveSessionIntent).SelectionUnavailable);
        h.Clock.AdvanceMs(250);
        h.Hotkey.Release(HotkeySlot.Dictation);
        Assert.Equal(1, tooShort);
        Assert.Equal(DictationOutcome.NotReady, Assert.Single(h.Metrics).Outcome);
        Assert.Empty(h.Text.Inserted);
        Assert.Contains("sel_unavailable=1", h.Metrics[0].SummaryLine());
    }

    [Fact]
    public async Task ModifierChordAndOtherSlotLeaveAssistantRunning()
    {
        using var h = CreateHarness(c => c.Assist.Enabled = true);
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(new SelectionContext("旧文", 2, SelectionSource.UiAutomation, h.Text.CurrentTarget));
        h.Assistant.SuspendUntilCancelled = true;
        h.Sessions.NextFinalText = "改写一下";
        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await h.Assistant.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Hotkey.CancelGesture(HotkeySlot.Dictation);
        h.Hotkey.Press(HotkeySlot.Assist);
        h.Hotkey.Release(HotkeySlot.Assist);
        Assert.True(h.Controller.HasActiveDictation);
        Assert.Equal(0, h.CancelledCount);
        h.Hotkey.Cancel();
        Assert.Equal(1, h.CancelledCount);
    }

    [Theory]
    [InlineData("总结一下", null)]
    [InlineData("他想表达啥", null)]
    [InlineData("帮我回复他。", "rewrite")]
    [InlineData("解释一下", "reply")]
    public async Task UnsafeRewriteOrFailedCopyKeepsOriginalAndHistory(string instruction, string? tag)
    {
        using var h = CreateHarness(c => c.Assist.Enabled = true);
        h.Text.CanCopy = false;
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(new SelectionContext("旧文", 2, SelectionSource.UiAutomation, h.Text.CurrentTarget));
        h.Sessions.NextFinalText = instruction;
        AssistMode? mode = tag == "rewrite" ? AssistMode.Rewrite : tag == "reply" ? AssistMode.Reply : null;
        h.Assistant.NextOutcome = AssistOutcome.Ok("正文", mode: mode);
        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => h.Metrics.Count == 1);
        Assert.Empty(h.Text.Replaced);
        var card = Assert.Single(h.ResultCardPresentations);
        Assert.False(card.Copied);
        Assert.False(card.EnterArmed);
        Assert.Equal(ResultCardKeycapKind.EnterOrEscClose, card.Keycap);
        Assert.Equal("正文", Assert.Single(h.HistoryEntries).Text);
        h.Controller.NotifyResultCardDismissed();
        Assert.Empty(h.Text.ScheduledDeferredRestores);
    }

    [Fact]
    public async Task DeferredRewriteChecksSelectionAtCommitAndCoalescesPreview()
    {
        Action? retry = null;
        using var h = CreateHarness(c => c.Assist.Enabled = true, scheduled: (delay, action) =>
        {
            if (delay == VoiceTyperController.BackupPollInterval) retry = action;
        });
        var previews = new List<string>();
        h.Controller.PreviewUpdate = text => { if (text.Length > 0) previews.Add(text); };
        h.Assistant.StreamPreviews = ["新", "新文", "新文本"];
        h.Assistant.StreamEmitMode = AssistMode.Rewrite;
        h.Text.ReplaceResult = TextInsertionResult.BackupPending;
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(new SelectionContext("旧文", 2, SelectionSource.UiAutomation, h.Text.CurrentTarget));
        h.Sessions.NextFinalText = "把帮我回复他改得正式些";
        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        await WaitUntilAsync(() => retry is not null);
        Assert.Equal(new[] { "新", "新文本" }, previews);
        h.Text.ReplaceResult = TextInsertionResult.Inserted;
        h.Selection.SelectionStillPresent = false;
        Assert.NotNull(retry);
        retry();
        Assert.Empty(h.Text.Replaced);
        var metrics = Assert.Single(h.Metrics);
        Assert.Equal(DictationOutcome.FocusChanged, metrics.Outcome);
        Assert.Equal(SelectionVerification.Changed, metrics.Verification);
        Assert.NotNull(metrics.Timings.LlmStartedAt);
        Assert.NotNull(metrics.Timings.LlmCompletedAt);
        Assert.Contains("as_mode_ms=0 as_text_ms=0 sel_check=changed", metrics.SummaryLine());
    }

    [Fact]
    public void SynchronousFinalDoesNotOverwriteCompletion()
    {
        using var h = CreateHarness();
        h.Sessions.NextFinalText = "正文";
        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Clock.AdvanceMs(500);
        h.Hotkey.Release(HotkeySlot.Dictation);
        Assert.Single(h.Text.Inserted);
        Assert.Equal(AppState.Idle, h.States[^1].State);
    }

    [Fact]
    public void WatchdogReleaseDisarmsPendingHold()
    {
        using var h = CreateHarness(c => c.Assist.Enabled = true);
        var delayed = h.Selection.DeferredL1 = new();
        h.Hotkey.Press(HotkeySlot.Dictation);
        Assert.True(h.Controller.HasActiveDictation);
        h.Hotkey.OnSlotForcedRelease!(HotkeySlot.Dictation);
        Assert.False(h.Controller.HasActiveDictation);
        Assert.False(h.Hotkey.AcceptsCancelWhenInactive);
        delayed.TrySetResult(SelectionCaptureResult.None);
        Assert.Equal(0, h.Audio.StartCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingToggleCanBeCancelledBySecondTapOrEscape(bool escape)
    {
        using var h = CreateHarness(c =>
        {
            c.Assist.Enabled = true;
            c.Hotkey.ModeValue = HotkeyMode.Toggle;
        });
        var delayed = h.Selection.DeferredL1 = new();
        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Hotkey.Release(HotkeySlot.Dictation);
        Assert.True(h.Controller.HasActiveDictation);
        if (escape) h.Hotkey.Cancel();
        else
        {
            h.Hotkey.Press(HotkeySlot.Dictation);
            h.Hotkey.Release(HotkeySlot.Dictation);
        }
        Assert.False(h.Hotkey.AcceptsCancelWhenInactive);
        Assert.False(h.Controller.HasActiveDictation);
        delayed.TrySetResult(SelectionCaptureResult.None);
        Assert.Equal(0, h.Audio.StartCount);
    }

    [Fact]
    public void RepeatedHoldsCancellationsAndInterruptionsDoNotLeakState()
    {
        using var h = CreateHarness(c => c.Assist.Enabled = true);
        int ready = 0;
        h.Controller.MicrophoneReady = () => ready++;
        h.Sessions.NextFinalText = "短句";
        for (int i = 0; i < 1000; i++)
        {
            h.Hotkey.Press(HotkeySlot.Dictation);
            h.Audio.OnLevel!(0.01f);
            h.Audio.OnLevel!(0.02f);
            h.Clock.AdvanceMs(400);
            switch (i % 4)
            {
                case 0: h.Hotkey.Release(HotkeySlot.Dictation); break;
                case 1: h.Hotkey.Cancel(); break;
                case 2: h.Hotkey.CancelGesture(HotkeySlot.Dictation); break;
                case 3: h.Controller.HandleSystemInterruption(); break;
            }
            h.Audio.OnLevel!(0.8f);
            Assert.False(h.Controller.HasActiveDictation);
            Assert.False(h.Hotkey.AcceptsCancelWhenInactive);
            Assert.Null(h.Audio.OnChunk);
            Assert.Null(h.Audio.OnTailChunk);
        }
        Assert.Equal(1000, ready);
        Assert.Equal(250, h.Text.Inserted.Count);
    }

    [Fact]
    public async Task CancelDuringSelectionProbeAndAssistWait_ReleasesWarmSession()
    {
        // 1. 选区探测等待中按 Esc 取消：必须释放前一轮可能仍热保持的麦克风流
        var delayed = new TaskCompletionSource<SelectionCaptureResult>();
        using (var h = CreateHarness(c =>
        {
            c.Assist.Enabled = true;
            c.Assist.Trigger = "shared_hotkey";
        }))
        {
            h.Selection.DeferredL1 = delayed;
            h.Hotkey.Press(HotkeySlot.Dictation);
            Assert.Equal(0, h.Audio.ReleaseWarmCount);
            h.Hotkey.Cancel();
            Assert.Equal(1, h.Audio.ReleaseWarmCount);
            Assert.False(h.Controller.HasActiveDictation);
            delayed.TrySetResult(SelectionCaptureResult.None);
        }

        // 2. 改写 LLM 等待中按 Esc 取消：同样立即释放热保持流
        using (var h = CreateHarness(c =>
        {
            c.Assist.Enabled = true;
            c.Assist.Trigger = "shared_hotkey";
        }))
        {
            h.Selection.SyncL1Result = SelectionCaptureResult.Captured(new SelectionContext(
                "原文",
                2,
                SelectionSource.UiAutomation,
                h.Text.CurrentTarget));
            h.Sessions.NextFinalText = "改专业一点";
            h.Assistant.SuspendUntilCancelled = true;
            h.Hotkey.Press(HotkeySlot.Dictation);
            h.Clock.AdvanceMs(500);
            h.Hotkey.Release(HotkeySlot.Dictation);
            await h.Assistant.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, h.Audio.ReleaseWarmCount);
            h.Hotkey.Cancel();
            Assert.Equal(1, h.Audio.ReleaseWarmCount);
            Assert.False(h.Controller.HasActiveDictation);
        }
    }

    [Fact]
    public void AudioStreamStallDuringAssistInstruction_NeverAutoReplacesSelection()
    {
        var timers = new List<(TimeSpan Delay, Action Action)>();
        using var h = CreateHarness(
            c =>
            {
                c.Assist.Enabled = true;
                c.Assist.Trigger = "shared_hotkey";
                c.Hotkey.Modifiers = ["ctrl"];
                c.Hotkey.Key = "f2";
                c.Hotkey.Mode = "toggle";
            },
            scheduled: (delay, action) => timers.Add((delay, action)),
            watchdogs: VoiceTyperController.CaptureWatchdogOptions.Production);

        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(new SelectionContext(
            "原始重要文本", 6, SelectionSource.UiAutomation, h.Text.CurrentTarget));
        h.Sessions.NextFinalText = "删掉";

        h.Hotkey.Press(HotkeySlot.Dictation);
        h.Audio.OnLevel!(0.1f);
        h.Audio.OnChunk!(new byte[4800 * 4]);
        h.Clock.AdvanceMs(6_500);
        var progressTimer = timers.Last(t => t.Delay == VoiceTyperController.CaptureWatchdogOptions.Production.FirstAudioTimeout);
        progressTimer.Action();

        Assert.False(h.Controller.HasActiveDictation);
        Assert.Equal(1, h.Audio.StopWithoutResultCount);
        Assert.Equal(1, h.Audio.ReleaseWarmCount);
        Assert.Equal(0, h.Assistant.AssistCalls);
        Assert.Empty(h.Text.Replaced);
        Assert.Equal(DictationOutcome.Failed, Assert.Single(h.Metrics).Outcome);
    }

    [Fact]
    public void BusyChanged_NotifiesIdleAfterCancelledOrRejectedSelectionProbe_WithoutFalseIdleDuringHandoff()
    {
        // 1. 选区探测中松键或 Esc 取消：BusyChanged 依次触发 true -> false，保证待决暂停无需等到下一句收尾
        var delayed1 = new TaskCompletionSource<SelectionCaptureResult>();
        using (var h = CreateHarness(c =>
        {
            c.Assist.Enabled = true;
            c.Assist.Trigger = "shared_hotkey";
        }))
        {
            var transitions = new List<bool>();
            h.Controller.BusyChanged = transitions.Add;
            h.Selection.DeferredL1 = delayed1;

            h.Hotkey.Press(HotkeySlot.Dictation);
            Assert.Equal(new[] { true }, transitions);
            Assert.True(h.Controller.HasActiveDictation);

            h.Hotkey.Cancel();
            Assert.Equal(new[] { true, false }, transitions);
            Assert.False(h.Controller.HasActiveDictation);
            Assert.Empty(h.Metrics);
            delayed1.TrySetResult(SelectionCaptureResult.None);
            Assert.Equal(new[] { true, false }, transitions); // 迟到选区结果不触发多余通知
        }

        // 2. 选区探测直接转入正式录音：过渡期间绝不发出虚假的 false（空闲）通知
        var delayed2 = new TaskCompletionSource<SelectionCaptureResult>();
        using (var h = CreateHarness(c =>
        {
            c.Assist.Enabled = true;
            c.Assist.Trigger = "shared_hotkey";
        }))
        {
            var transitions = new List<bool>();
            h.Controller.BusyChanged = transitions.Add;
            h.Selection.DeferredL1 = delayed2;
            h.Sessions.NextFinalText = "你好";

            h.Hotkey.Press(HotkeySlot.Dictation);
            Assert.Equal(new[] { true }, transitions);

            delayed2.SetResult(SelectionCaptureResult.None);
            Assert.Equal(new[] { true }, transitions); // 仍为忙，未产生虚假空闲
            Assert.True(h.Controller.HasActiveDictation);

            h.Clock.AdvanceMs(500);
            h.Hotkey.Release(HotkeySlot.Dictation);
            Assert.Equal(new[] { true, false }, transitions);
            Assert.False(h.Controller.HasActiveDictation);
        }
    }

    [Fact]
    public async Task StreamingAssistDeltas_CoalescePendingUiPosts_WhileDeliveringFirstAndLatestSnapshot()
    {
        var queued = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        int postCount = 0;
        var config = new AppConfig();
        config.Assist.Enabled = true;
        config.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        config.Assist.Llm.Stream = true;

        var hotkey = new FakeDualHotkey();
        var audio = new FakeAudio();
        var text = new FakeText();
        var selection = new FakeSelectionCapture
        {
            SyncL1Result = SelectionCaptureResult.Captured(new SelectionContext(
                "原文", 2, SelectionSource.UiAutomation, text.CurrentTarget)),
        };
        var sessions = new FakeSessionFactory { NextFinalText = "改写" };
        var assistant = new FakeAssistant
        {
            StreamEmitMode = AssistMode.Rewrite,
            StreamPreviews = Enumerable.Range(1, 200).Select(i => new string('字', i)).ToArray(),
            NextOutcome = AssistOutcome.Ok(new string('字', 200), null, false, AssistMode.Rewrite),
        };
        var clock = new FakeClock();
        var previews = new List<string>();
        using var controller = new VoiceTyperController(
            config, sessions, hotkey, audio, text, llmCorrector: null,
            now: clock.Now,
            post: action => { Interlocked.Increment(ref postCount); queued.Enqueue(action); },
            schedule: (_, _) => new NoopDisposable(),
            releaseTailCapture: TimeSpan.Zero,
            selectionCapture: selection,
            llmAssistant: assistant);
        controller.PreviewUpdate = p => { if (!string.IsNullOrEmpty(p)) previews.Add(p); };
        controller.Start();

        hotkey.Press(HotkeySlot.Dictation);
        while (queued.TryDequeue(out var step)) step();
        clock.AdvanceMs(500);
        hotkey.Release(HotkeySlot.Dictation);
        while (queued.TryDequeue(out var step)) step();

        await assistant.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        // 等待后台任务把 200 片增量全部送完后再排空 UI 队列：投递次数应远小于 200。
        await Task.Delay(50);
        int postsBeforeDrain = Volatile.Read(ref postCount);
        while (queued.TryDequeue(out var step)) step();

        Assert.True(postsBeforeDrain < 20, $"200 片连续流式增量应被合并投递，实际投递 {postsBeforeDrain} 次");
        Assert.Equal(new string('字', 200), Assert.Single(text.Replaced));
    }

    [Fact]
    public void UnconfiguredSharedHotkey_SkipsL2ClipboardFallbackAndAllowsImmediateDictation()
    {
        using var h = CreateHarness(cfg =>
        {
            cfg.Assist.Enabled = true;
            cfg.Assist.TriggerValue = AssistTrigger.SharedHotkey;
        }, includeAssistant: false);
        h.Selection.SyncL1Result = SelectionCaptureResult.Unavailable;
        h.Selection.ShouldFallbackInSharedMode = true;

        h.Hotkey.Press(HotkeySlot.Dictation);
        Assert.Equal(1, h.Selection.SyncL1Calls);
        Assert.Equal(0, h.Selection.AsyncCaptureCalls);
        Assert.Equal(1, h.Audio.StartCount);
        Assert.IsType<VoiceTyperController.SessionIntent.Dictate>(h.Controller.ActiveSessionIntent);

        h.Hotkey.Cancel();

        // 若 L1 只读到有效选区，仍须安全拒止提示未配置 AI，防止误当听写覆盖原文
        h.Selection.SyncL1Result = SelectionCaptureResult.Captured(
            new SelectionContext("不要覆盖我", 5, SelectionSource.UiAutomation, h.Text.CurrentTarget));
        h.Hotkey.Press(HotkeySlot.Dictation);
        Assert.Equal(AssistRejectReason.AssistNotConfigured, Assert.Single(h.Rejections).Reason);
        Assert.Equal(1, h.Audio.StartCount);
    }
}
