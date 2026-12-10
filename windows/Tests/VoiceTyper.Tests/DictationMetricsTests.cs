using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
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
            "intent=dictate", "sel_src=-", "sel_chars=-", "sel_ms=-", "rw_source=-", "rw_fail=-", "sel_ro=-", "sel_conf=-",
        })
        {
            Assert.Contains(expected, line);
        }
    }

    [Fact]
    public void SummaryLine_IncludesRewriteFieldsAndOutcomes()
    {
        var metrics = new DictationMetrics
        {
            SessionId = 0x2a,
            Outcome = DictationOutcome.RewriteFailed,
            Intent = DictationIntentKind.Rewrite,
            SelectionSource = SelectionSource.UiAutomation,
            SelectionCharCount = 128,
            SelectionProbeTicks = Ms(3),
            RewriteSource = RewriteSourceTag.Model,
            RewriteFailure = RewriteFailureReason.Timeout,
            SelectionReadOnly = false,
            SelectionConfidence = EditabilityConfidence.Editable,
        };
        var line = metrics.SummaryLine();
        Assert.Contains("outcome=rewrite_failed", line);
        Assert.EndsWith("intent=rewrite sel_src=uia sel_chars=128 sel_ms=3 rw_source=model rw_fail=timeout sel_ro=0 sel_conf=edit", line, StringComparison.Ordinal);

        metrics.Outcome = DictationOutcome.ReadOnlyCard;
        metrics.RewriteFailure = null;
        metrics.SelectionReadOnly = true;
        metrics.SelectionConfidence = EditabilityConfidence.ReadOnly;
        var roLine = metrics.SummaryLine();
        Assert.Contains("outcome=read_only_card", roLine);
        Assert.EndsWith("intent=rewrite sel_src=uia sel_chars=128 sel_ms=3 rw_source=model rw_fail=- sel_ro=1 sel_conf=ro", roLine, StringComparison.Ordinal);

        metrics.SelectionReadOnly = false;
        metrics.SelectionConfidence = EditabilityConfidence.Uncertain;
        var unkLine = metrics.SummaryLine();
        Assert.EndsWith("intent=rewrite sel_src=uia sel_chars=128 sel_ms=3 rw_source=model rw_fail=- sel_ro=0 sel_conf=unk", unkLine, StringComparison.Ordinal);
    }

}
