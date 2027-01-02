using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using VoiceTyper.Asr.Hotword;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Services;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>耗时摘要（对应 macOS <c>DictationMetricsTests</c>）。</summary>
public class DictationMetricsTests
{
    private static long Ms(double milliseconds) => (long)(milliseconds * Stopwatch.Frequency / 1000.0);

    /// <summary>摘要会原样写进日志，因此这两个类型绝不能长出承载用户文本的字段。用反射钉死：
    /// 不存在 string 类型的公开字段 / 属性（枚举、数字、布尔才允许）。</summary>
    [Theory]
    [InlineData(typeof(DictationMetrics))]
    [InlineData(typeof(AsrSessionTimings))]
    [InlineData(typeof(AudioStartTimings))]
    public void HasNoStringCarryingMembers(Type type)
    {
        var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var stringFields = type.GetFields(flags).Where(f => f.FieldType == typeof(string)).Select(f => f.Name)
            .Concat(type.GetProperties(flags).Where(p => p.PropertyType == typeof(string)).Select(p => p.Name))
            .ToList();
        Assert.Empty(stringFields);
    }

    [Fact]
    public void SummaryLine_ComputesIntervals()
    {
        var metrics = new DictationMetrics
        {
            SessionId = 1,
            PressedAt = Ms(0),
            CaptureStartedAt = Ms(120),
            FirstBufferAt = Ms(180),
            ReleasedAt = Ms(3000),
            FinalizeCalledAt = Ms(3010),
            DoneAt = Ms(3600),
            InsertTicks = Ms(45),
            Outcome = DictationOutcome.Inserted,
            InputTransport = AudioTransport.Bluetooth,
            InputSwitchedByAuto = true,
            HookAt = Ms(-4),
            KeyEventLagMs = 2,
            AudioStart = new AudioStartTimings { QueueTicks = Ms(1), ResolveTicks = Ms(8), ActivateTicks = Ms(30), InitTicks = Ms(70), DeviceCached = true },
            HudShownAt = Ms(16),
            HudReadyAt = Ms(190),
        };
        metrics.Timings.ReceivedSamples = 16000 * 3;
        metrics.Timings.FinalizeStartedAt = Ms(3010);
        metrics.Timings.AsrCompletedAt = Ms(3410);
        metrics.Timings.LlmStartedAt = Ms(3410);
        metrics.Timings.LlmCompletedAt = Ms(3560);
        metrics.Timings.LlmResult = AsrSessionTimings.LlmOutcome.Corrected;
        metrics.Timings.LlmRetriedWithoutThinking = true;
        metrics.Timings.PreviewRuns = 4;
        metrics.Timings.PreviewSkipped = 2;
        metrics.Timings.PreviewMaxTicks = Ms(310);
        metrics.Timings.ColdAtStart = true;

        var line = metrics.SummaryLine();
        foreach (var expected in new[]
        {
            "outcome=inserted", "input=bluetooth*", "capture_start=120", "first_buffer=180", "audio=3.0s",
            "key_lag=2", "dispatch=4", "start_queue=1", "dev_resolve=8", "dev_cached=1", "activate=30", "init=70",
            "hud_shown=16", "hud_ready=190",
            "release_to_finalize=10", "engine_wait=0", "asr=400", "llm=150", "llm_result=corrected", "llm_retry=1",
            "insert=45", "release_to_done=600", "previews=4", "previews_skipped=2", "preview_max=310", "cold=1",
            "intent=dictate", "sel_src=-", "sel_chars=-", "sel_ms=-", "as_source=-", "as_fail=-", "sel_conf=-", "as_mode=-", "as_disp=-", "as_disp_by=-",
        })
        {
            Assert.Contains(expected, line);
        }
    }

    [Fact]
    public void SummaryLine_IncludesDecodeFieldsBeforeAsrHints()
    {
        var metrics = new DictationMetrics();
        Assert.Contains(
            " decode_mode=- vocab_hits=- decode_ms=- asr_hints=- ",
            metrics.SummaryLine(), StringComparison.Ordinal);

        metrics.Timings.DecodeMode = DecodeStats.DecodeMode.Beam;
        metrics.Timings.HotwordHits = 2;
        metrics.Timings.DecodeTicks = Ms(1.26);
        Assert.Contains(
            " decode_mode=beam vocab_hits=2 decode_ms=1.3 asr_hints=- ",
            metrics.SummaryLine(), StringComparison.Ordinal);
    }

    [Fact]
    public void SummaryLine_IncludesAssistFieldsAndOutcomes()
    {
        var metrics = new DictationMetrics
        {
            SessionId = 0x2a,
            Outcome = DictationOutcome.AssistFailed,
            Intent = DictationIntentKind.Selection,
            SelectionSource = SelectionSource.UiAutomation,
            SelectionCharCount = 128,
            SelectionProbeTicks = Ms(3),
            AssistSource = AssistSourceTag.Model,
            AssistFailure = AssistFailureReason.Timeout,
            SelectionConfidence = EditabilityConfidence.Editable,
            AssistMode = AssistModeTag.Rewrite,
            AssistDisposition = ResultDestination.ReplaceInPlace,
            AssistDispositionBy = AssistDispositionReason.Mode,
        };
        var line = metrics.SummaryLine();
        Assert.Contains("outcome=assist_failed", line);
        Assert.DoesNotContain("sel_ro=", line);
        Assert.EndsWith("intent=selection sel_src=uia sel_chars=128 sel_ms=3 as_source=model as_fail=timeout sel_conf=edit as_mode=rewrite as_disp=replace as_disp_by=mode", line, StringComparison.Ordinal);

        metrics.Outcome = DictationOutcome.ResultCard;
        metrics.AssistFailure = null;
        metrics.SelectionConfidence = EditabilityConfidence.ReadOnly;
        metrics.AssistMode = AssistModeTag.Reply;
        metrics.AssistDisposition = ResultDestination.ResultCard;
        metrics.AssistDispositionBy = AssistDispositionReason.Editability;
        var roLine = metrics.SummaryLine();
        Assert.Contains("outcome=result_card", roLine);
        Assert.EndsWith("intent=selection sel_src=uia sel_chars=128 sel_ms=3 as_source=model as_fail=- sel_conf=ro as_mode=reply as_disp=card as_disp_by=editability", roLine, StringComparison.Ordinal);

        metrics.SelectionConfidence = EditabilityConfidence.Uncertain;
        metrics.AssistMode = AssistModeTag.Missing;
        metrics.AssistDispositionBy = AssistDispositionReason.Fallback;
        var unkLine = metrics.SummaryLine();
        Assert.EndsWith("intent=selection sel_src=uia sel_chars=128 sel_ms=3 as_source=model as_fail=- sel_conf=unk as_mode=missing as_disp=card as_disp_by=fallback", unkLine, StringComparison.Ordinal);
    }

    [Fact]
    public void ResultCardTelemetry_FormatsZeroTextDismissedLine()
    {
        var start = Ms(1000);
        var telemetry = new ResultCardTelemetry(
            SessionId: 0x00ab,
            ShownAtTicks: start,
            ModeTag: AssistModeTag.Reply,
            Confidence: EditabilityConfidence.Editable,
            IsTruncated: true);
        var line = telemetry.FormatDismissedLine(ResultCardDismissReason.Paste, start + Ms(3420));
        Assert.Equal("result_card_dismissed session=00ab reason=paste dwell_ms=3420 as_mode=reply sel_conf=edit trunc=1", line);
    }


    [Fact]
    public void OptionalMilestonesUseIndependentOrigins()
    {
        var m = new DictationMetrics { PressedAt = Ms(100), FirstPreviewAt = Ms(505),
            AssistModeAt = Ms(1100), AssistTextAt = Ms(1320), AudioStart = new AudioStartTimings { WarmReused = true } };
        m.Timings.LlmStartedAt = Ms(1000);
        Assert.Contains("first_preview=405 as_mode_ms=100 as_text_ms=320 mic_path=warm", m.SummaryLine());
    }

    [Fact]
    public void SummaryLine_IncludesFinalizeTimeoutAndLlmFailWhenPresent()
    {
        var m = new DictationMetrics();
        Assert.DoesNotContain("finalize_timeout=", m.SummaryLine());
        Assert.DoesNotContain("llm_fail=", m.SummaryLine());

        m.Timings.FinalizeTimedOut = true;
        m.Timings.LlmFallback = AsrSessionTimings.LlmFallbackKind.Timeout;
        var line = m.SummaryLine();
        Assert.Contains("finalize_timeout=1", line);
        Assert.Contains("llm_fail=timeout", line);

        m.Timings.LlmFallback = AsrSessionTimings.LlmFallbackKind.Empty;
        Assert.Contains("llm_fail=empty", m.SummaryLine());
    }

    [Fact]
    public void ObservabilityV2_AudioBucketsBriefLineAndDiagnosticsReport()
    {
        Assert.Equal(AudioLevelBucket.Silent, AudioLevelBucketExtensions.Classify(0.001f));
        Assert.Equal(AudioLevelBucket.Low, AudioLevelBucketExtensions.Classify(0.01f));
        Assert.Equal(AudioLevelBucket.Normal, AudioLevelBucketExtensions.Classify(0.08f));
        Assert.Equal(AudioLevelBucket.High, AudioLevelBucketExtensions.Classify(0.25f));

        var m = new DictationMetrics
        {
            SessionId = 0x0042,
            Outcome = DictationOutcome.ResultCard,
            PressedAt = Ms(1000),
            ReleasedAt = Ms(2000),
            DoneAt = Ms(2620),
            SelectionProbeTicks = Ms(45),
            Intent = DictationIntentKind.Selection,
            AssistDisposition = ResultDestination.ResultCard,
            AssistDispositionBy = AssistDispositionReason.Editability,
            PeakLevel = AudioLevelBucket.Silent,
            NoiseFloor = AudioLevelBucket.Low,
            Scene = AppSceneCategory.Code,
            UipiElevated = true,
        };
        m.Timings.LlmStartedAt = Ms(2000);
        m.Timings.LlmCompletedAt = Ms(2620);

        var summary = m.SummaryLine();
        Assert.Contains("peak_lvl=silent", summary);
        Assert.Contains("noise_lvl=low", summary);
        Assert.Contains("scene=code", summary);
        Assert.Contains("uipi=1", summary);

        var brief = m.BriefLine();
        Assert.Contains("llm=620ms", brief);
        Assert.Contains("sel=45ms", brief);
        Assert.Contains("intent=selection", brief);
        Assert.Contains("disp=card(editability)", brief);
        Assert.Contains("peak=silent", brief);
        Assert.Contains("uipi=1", brief);

        var history = new DictationHistory();
        history.Add(new DateTime(2026, 1, 1, 12, 0, 0), m);
        var m2 = new DictationMetrics
        {
            SessionId = 0x0043,
            Outcome = DictationOutcome.Inserted,
            PressedAt = Ms(3000),
            ReleasedAt = Ms(4000),
            DoneAt = Ms(4200),
        };
        history.Add(new DateTime(2026, 1, 1, 12, 0, 5), m2);

        Assert.Equal(2, history.TotalSessions);
        Assert.Equal(1, history.InsertedCount);
        Assert.Equal(1, history.ResultCardCount);
        Assert.Equal(200, history.ReleaseToDoneP50Ms);
        Assert.Equal(620, history.ReleaseToDoneP95Ms);
        Assert.Equal(2, history.RawTelemetryNewestFirst().Count);

        // 保持既有 DiagnosticsReport.Build(facts, _history.NewestFirst()) 调用签名完全兼容
        var report = DiagnosticsReport.Build(new[] { ("version", "3.8.0") }, history.NewestFirst());
        Assert.Contains("Summary Stats:", report);
        Assert.Contains("total=2 inserted=1 card=1", report);
        Assert.Contains("Raw Telemetry (eval_desktop compatible):", report);
        Assert.Contains("dictation session=0042", report);
        Assert.Contains("dictation session=0043", report);
    }
}
