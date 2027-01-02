using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using VoiceTyper.Asr.Hotword;
using VoiceTyper.Llm;
using VoiceTyper.Services;
using VoiceTyper.Support;

namespace VoiceTyper.Core;

/// <summary><see cref="Asr.LocalAsrSession"/> 侧的分阶段打点，会话收尾时由控制器并入 <see cref="DictationMetrics"/>。</summary>
internal sealed class AsrSessionTimings
{
    /// <summary>Skipped：用户在等待纠错时再次按下热键，放弃等待、直接使用识别原文（不算纠错失败）。</summary>
    public enum LlmOutcome { Off, Corrected, FellBack, Skipped }

    /// <summary>会话实际接受的样本数（16kHz 单声道）。</summary>
    public int ReceivedSamples;
    /// <summary>会话开始收音时引擎是否尚未就绪。</summary>
    public bool ColdAtStart;
    /// <summary>finalize 时等待引擎加载的时长（Stopwatch tick）；引擎已就绪则为 0。</summary>
    public long EngineWaitTicks;
    public long? FinalizeStartedAt;
    public long? AsrCompletedAt;
    public long? LlmStartedAt;
    public long? LlmCompletedAt;
    public LlmOutcome? LlmResult;
    /// <summary>是否因服务拒绝 <c>thinking</c> 字段而去掉字段重发过。</summary>
    public bool LlmRetriedWithoutThinking;
    public int PreviewRuns;
    public int PreviewSkipped;
    public long PreviewMaxTicks;
    /// <summary>各次预览从发起到文字送达 UI 线程的耗时之和（含排队），除以 <see cref="PreviewRuns"/> 即平均。</summary>
    public long PreviewTotalTicks;
    /// <summary>松键时是否中止了一次仍在跑的预览。</summary>
    public bool PreviewAborted;
    /// <summary>finalize 派发到 AsrPump 的时刻（不含引擎冷加载等待），与 <see cref="FinalizeRunStartedAt"/> 之差为纯排队耗时。</summary>
    public long? FinalizeDispatchedAt;
    /// <summary>终稿推理真正开始的时刻；与 <see cref="FinalizeStartedAt"/> 的差是历史 <c>final_wait</c> 口径。</summary>
    public long? FinalizeRunStartedAt;
    /// <summary>终稿推理在 AsrPump 上刚完成的时刻；与 <see cref="FinalizeRunStartedAt"/> 之差为纯推理耗时，与 <see cref="AsrCompletedAt"/> 之差为回 UI 调度耗时。</summary>
    public long? FinalizeRunCompletedAt;
    /// <summary>终稿推理是否触发了看门狗超时。控制器据此在报错的同时把已识别的预览文本兜底复制到剪贴板，
    /// 不让说了很久的话一个字都找不回来。</summary>
    public bool FinalizeTimedOut;
    /// <summary>松键前最后 100ms 是否仍有语音能量；缓冲区尚未建立（引擎未就绪）时为 null。</summary>
    public bool? TailSpeech;
    /// <summary>终稿的解码方式、最优路径上的热词命中次数与解码耗时；没有终稿推理为 null / 0。</summary>
    public DecodeStats.DecodeMode? DecodeMode;
    internal enum LlmFallbackKind { None, Auth, Timeout, RateLimited, Network, Empty, Server }
    public LlmFallbackKind LlmFallback;
    public int HotwordHits;
    public long DecodeTicks;
    /// <summary>经词汇表一致性过滤后、实际发给 LLM 的 <c>&lt;asr_hints&gt;</c> 条数。</summary>
    public int AsrHintCount;
}

internal enum DictationOutcome
{
    Inserted,
    FocusChanged,
    ModifiersHeld,
    InsertFailed,
    Empty,
    Cancelled,
    Discarded,
    GestureCancelled,
    Failed,
    StartFailed,
    /// <summary>麦克风还没启动完成就松开了热键：没有录到任何音频。</summary>
    NotReady,
    /// <summary>改写与回复独立热键触发时未检测到选中文本，或被终端/敏感剪贴板拦截。</summary>
    NoSelection,
    /// <summary>选区字数超出 <c>assist.max_selection_chars</c> 上限。</summary>
    SelectionTooLong,
    /// <summary>触发改写与回复/生成但改写与回复 LLM 配置不完整。</summary>
    AssistNotConfigured,
    /// <summary>改写与回复/生成 LLM 调用失败或未通过安全校验，原选区保持未动。</summary>
    AssistFailed,
    /// <summary>结果已通过结果卡片展示（回复 / 只读 / 不确定 / 截断改写，并暂存剪贴板）。</summary>
    ResultCard,
}

internal enum DictationIntentKind
{
    Dictate,
    Selection,
    Generate,
}

internal enum AssistSourceTag
{
    Reuse,
    Model,
    Custom,
}

/// <summary>模型解析出的使用模式标签（严格零文本枚举）。</summary>
internal enum AssistModeTag
{
    Rewrite,
    Reply,
    Missing,
}

/// <summary>结果去向枚举。</summary>
internal enum ResultDestination
{
    ReplaceInPlace,
    ResultCard,
    InsertAtCursor,
}

/// <summary>结果去向裁决依据枚举。</summary>
internal enum AssistDispositionReason
{
    Mode,
    Fallback,
    Editability,
}

/// <summary>结果卡片关闭原因（独立零文本事件 <c>result_card_dismissed</c>）。</summary>
internal enum ResultCardDismissReason
{
    Paste,
    Esc,
    Enter,
    Close,
    Superseded,
    Shutdown,
}

/// <summary>结果卡片关闭时的独立零文本埋点（靠 4 位 <c>session</c> ID 关联原 <c>dictation</c> 摘要，不阻塞会话收尾）。</summary>
internal readonly record struct ResultCardTelemetry(
    ushort SessionId,
    long ShownAtTicks,
    AssistModeTag ModeTag,
    EditabilityConfidence Confidence,
    bool IsTruncated)
{
    public string FormatDismissedLine(ResultCardDismissReason reason, long dismissedAtTicks)
    {
        var inv = CultureInfo.InvariantCulture;
        long dwellMs = dismissedAtTicks >= ShownAtTicks
            ? (long)((dismissedAtTicks - ShownAtTicks) * 1000.0 / Stopwatch.Frequency)
            : 0;
        return string.Join(" ",
            "result_card_dismissed",
            "session=" + SessionId.ToString("x4", inv),
            "reason=" + reason.ToLogValue(),
            "dwell_ms=" + dwellMs.ToString(inv),
            "as_mode=" + ModeTag.ToLogValue(),
            "sel_conf=" + Confidence.ToMetricsTag(),
            "trunc=" + (IsTruncated ? "1" : "0"));
    }
}

internal static class AssistMetricsTags
{
    public static AssistSourceTag FromSource(AssistLlmSource source) => source switch
    {
        AssistLlmSource.SameProviderModel => AssistSourceTag.Model,
        AssistLlmSource.Custom => AssistSourceTag.Custom,
        _ => AssistSourceTag.Reuse,
    };

    public static string ToLogValue(this DictationIntentKind intent) => intent switch
    {
        DictationIntentKind.Selection => "selection",
        DictationIntentKind.Generate => "generate",
        _ => "dictate",
    };

    public static string ToLogValue(this AssistSourceTag tag) => tag switch
    {
        AssistSourceTag.Model => "model",
        AssistSourceTag.Custom => "custom",
        _ => "reuse",
    };

    public static string ToLogValue(this AssistModeTag tag) => tag switch
    {
        AssistModeTag.Rewrite => "rewrite",
        AssistModeTag.Reply => "reply",
        _ => "missing",
    };

    public static string ToLogValue(this ResultDestination disp) => disp switch
    {
        ResultDestination.ReplaceInPlace => "replace",
        ResultDestination.ResultCard => "card",
        _ => "insert",
    };

    public static string ToLogValue(this AssistDispositionReason reason) => reason switch
    {
        AssistDispositionReason.Mode => "mode",
        AssistDispositionReason.Fallback => "fallback",
        _ => "editability",
    };

    public static string ToLogValue(this ResultCardDismissReason reason) => reason switch
    {
        ResultCardDismissReason.Paste => "paste",
        ResultCardDismissReason.Esc => "esc",
        ResultCardDismissReason.Enter => "enter",
        ResultCardDismissReason.Close => "close",
        ResultCardDismissReason.Superseded => "superseded",
        _ => "shutdown",
    };
}

internal enum HotkeyKind { Combo, Modifier }

/// <summary>量化音频电平 / 环境底噪四档分桶（严格零文本枚举，对齐 macOS <c>AudioLevelBucket</c>）。</summary>
internal enum AudioLevelBucket
{
    Silent,
    Low,
    Normal,
    High,
}

internal static class AudioLevelBucketExtensions
{
    public static AudioLevelBucket Classify(float rms)
    {
        if (rms < AppConstants.SilenceRmsThreshold) return AudioLevelBucket.Silent;
        if (rms < 0.02f) return AudioLevelBucket.Low;
        if (rms < 0.15f) return AudioLevelBucket.Normal;
        return AudioLevelBucket.High;
    }

    public static string ToLogValue(this AudioLevelBucket bucket) => bucket switch
    {
        AudioLevelBucket.Silent => "silent",
        AudioLevelBucket.Low => "low",
        AudioLevelBucket.Normal => "normal",
        AudioLevelBucket.High => "high",
        _ => "silent",
    };
}

/// <summary>
/// 一次听写的耗时与结果摘要，收尾时以一行日志输出（<see cref="SummaryLine"/>）。对应 macOS 的
/// <c>DictationMetrics</c>。
///
/// <b>本类型禁止新增任何承载用户文本的字段</b>（识别文本、LLM 输出、窗口标题、设备名等）：
/// 摘要会原样写入日志，只允许数字、布尔与枚举。<c>DictationMetricsTests</c> 会用反射钉死
/// "不存在 string 类型的公开字段/属性"。所有时间戳均为 <see cref="Stopwatch.GetTimestamp"/> tick。
/// </summary>
internal sealed class DictationMetrics
{
    public ushort SessionId;
    public DictationOutcome Outcome = DictationOutcome.Failed;
    public HotkeyMode Mode;
    public HotkeyKind Hotkey;

    /// <summary>控制器开始处理热键的时刻；下列"距按下"的耗时都以它为起点。</summary>
    public long PressedAt;
    /// <summary>钩子回调收到这次按键的时刻（早于 <see cref="PressedAt"/>，差值是投递到 UI 线程的排队时间）。</summary>
    public long? HookAt;
    /// <summary>系统按键事件时间戳到钩子回调的毫秒数。</summary>
    public int? KeyEventLagMs;
    /// <summary>麦克风启动完成（采集已开始）的时刻；启动在采集服务的控制线程上异步进行。</summary>
    public long? CaptureStartedAt;
    public long? FirstBufferAt;
    public long? FirstPreviewAt;
    public long? AssistModeAt;
    public long? AssistTextAt;
    public SelectionVerification? Verification;
    public long? VerificationTicks;
    public bool SelectionUnavailable;
    /// <summary>打开麦克风的分段耗时，见 <see cref="AudioStartTimings"/>。</summary>
    public AudioStartTimings? AudioStart;
    /// <summary>HUD 第一次画到屏幕上（"麦克风启动中"或直接"录音中"）的时刻。</summary>
    public long? HudShownAt;
    /// <summary>HUD 第一次画出"录音中"（用户可以开口）的时刻。</summary>
    public long? HudReadyAt;
    public long? ReleasedAt;
    public long? FinalizeCalledAt;
    public long? DoneAt;

    public long? InsertTicks;
    /// <summary>识别完成后因 Alt/Shift/Win 仍被按住而推迟插入所等待的时长（Stopwatch tick）；没有等待为 0。</summary>
    public long ModifierWaitTicks;
    /// <summary>插入时剪贴板备份尚未就绪、轮询等待的时长（Stopwatch tick）；没有等待为 0。</summary>
    public long BackupWaitTicks;
    public AsrSessionTimings Timings = new();

    /// <summary>实际使用的输入设备类型；<see cref="InputSwitchedByAuto"/> 表示由「自动」策略从系统默认输入切换而来。</summary>
    public AudioTransport? InputTransport;
    public bool InputSwitchedByAuto;
    /// <summary>本进程是否已成功退出 EcoQoS 节流（见 <see cref="Support.PowerThrottling"/>）。</summary>
    public bool? EcoQosOptedOut;

    // ─── 改写与回复零文本度量字段（严禁任何 string 字段）────────────
    public DictationIntentKind Intent = DictationIntentKind.Dictate;
    public SelectionSource? SelectionSource;
    public int? SelectionCharCount;
    public long? SelectionProbeTicks;
    public AssistSourceTag? AssistSource;
    public AssistFailureReason? AssistFailure;
    /// <summary>选区可编辑性三档置信度（严格零 string）。</summary>
    public EditabilityConfidence? SelectionConfidence;
    /// <summary>模型解析出的使用模式。</summary>
    public AssistModeTag? AssistMode;
    /// <summary>最终结果去向。</summary>
    public ResultDestination? AssistDisposition;
    /// <summary>结果去向裁决依据。</summary>
    public AssistDispositionReason? AssistDispositionBy;
    /// <summary>录音峰值电平分桶与环境底噪分桶（严格零文本枚举）。</summary>
    public AudioLevelBucket? PeakLevel;
    public AudioLevelBucket? NoiseFloor;
    /// <summary>零隐私粗粒度前台应用语境分类。</summary>
    public AppSceneCategory? Scene;
    /// <summary>是否因目标窗口以管理员提权运行触发 UIPI 输入注入拦截。</summary>
    public bool UipiElevated;

    private static long? Interval(long? from, long? to) => from is { } f && to is { } t && t >= f ? t - f : null;

    internal long? GetReleaseToDoneMs() =>
        Interval(ReleasedAt, DoneAt) is { } ticks ? (long)(ticks * 1000.0 / Stopwatch.Frequency) : null;

    private static string SceneLogName(AppSceneCategory scene) => scene switch
    {
        AppSceneCategory.Code => "code",
        AppSceneCategory.Chat => "chat",
        AppSceneCategory.Document => "document",
        _ => "general",
    };

    private static string LlmFallbackName(AsrSessionTimings.LlmFallbackKind kind) => kind switch
    {
        AsrSessionTimings.LlmFallbackKind.Auth => "auth",
        AsrSessionTimings.LlmFallbackKind.Timeout => "timeout",
        AsrSessionTimings.LlmFallbackKind.RateLimited => "rate_limited",
        AsrSessionTimings.LlmFallbackKind.Network => "network",
        AsrSessionTimings.LlmFallbackKind.Empty => "empty",
        AsrSessionTimings.LlmFallbackKind.Server => "server",
        _ => "other",
    };

    private static string Ms(long? ticks) =>
        ticks is { } t ? ((long)(t * 1000.0 / Stopwatch.Frequency)).ToString(CultureInfo.InvariantCulture) : "-";

    private static string OutcomeName(DictationOutcome outcome) => outcome switch
    {
        DictationOutcome.Inserted => "inserted",
        DictationOutcome.FocusChanged => "focus_changed",
        DictationOutcome.ModifiersHeld => "modifiers_held",
        DictationOutcome.InsertFailed => "insert_failed",
        DictationOutcome.Empty => "empty",
        DictationOutcome.Cancelled => "cancelled",
        DictationOutcome.Discarded => "discarded",
        DictationOutcome.GestureCancelled => "gesture_cancelled",
        DictationOutcome.StartFailed => "start_failed",
        DictationOutcome.NotReady => "not_ready",
        DictationOutcome.NoSelection => "no_selection",
        DictationOutcome.SelectionTooLong => "selection_too_long",
        DictationOutcome.AssistNotConfigured => "assist_not_configured",
        DictationOutcome.AssistFailed => "assist_failed",
        DictationOutcome.ResultCard => "result_card",
        _ => "failed",
    };

    /// <summary>
    /// 诊断页用的精简一行：只留最能说明"跟不跟手"的几个数。含义同 <see cref="SummaryLine"/> 的同名字段
    /// （<c>ready</c> = <c>hud_ready</c>，<c>done</c> = <c>release_to_done</c>，<c>wait</c> = <c>final_wait</c>，
    /// <c>preview</c> = <c>preview_avg</c>）。同样只含数字与枚举。
    /// </summary>
    public string BriefLine()
    {
        var inv = CultureInfo.InvariantCulture;
        var asr = Interval(Timings.FinalizeStartedAt, Timings.AsrCompletedAt);
        var preview = Timings.PreviewRuns == 0 ? "-" : Ms(Timings.PreviewTotalTicks / Timings.PreviewRuns);
        var parts = new List<string>(14)
        {
            OutcomeName(Outcome).PadRight(14),
            "audio=" + (Timings.ReceivedSamples / 16000.0).ToString("F1", inv) + "s",
            "ready=" + Ms(Interval(PressedAt, HudReadyAt)),
            "done=" + Ms(Interval(ReleasedAt, DoneAt)),
            "asr=" + Ms(asr),
            "wait=" + Ms(Interval(Timings.FinalizeStartedAt, Timings.FinalizeRunStartedAt)),
            "preview=" + preview,
        };
        if (Interval(Timings.LlmStartedAt, Timings.LlmCompletedAt) is { } llmTicks)
        {
            parts.Add("llm=" + Ms(llmTicks) + "ms");
        }
        if (Timings.LlmFallback != AsrSessionTimings.LlmFallbackKind.None)
        {
            parts.Add("llm_fail=" + LlmFallbackName(Timings.LlmFallback));
        }
        if (SelectionProbeTicks is { } selTicks)
        {
            parts.Add("sel=" + Ms(selTicks) + "ms");
        }
        if (Intent != DictationIntentKind.Dictate)
        {
            parts.Add("intent=" + Intent.ToLogValue());
        }
        if (AssistDisposition is { } disp)
        {
            parts.Add(AssistDispositionBy is { } by
                ? $"disp={disp.ToLogValue()}({by.ToLogValue()})"
                : $"disp={disp.ToLogValue()}");
        }
        if (AssistFailure is { } asFail && asFail != AssistFailureReason.None)
        {
            parts.Add("as_fail=" + asFail.ToCode());
        }
        if (PeakLevel is { } peak && (peak == AudioLevelBucket.Silent || (Outcome == DictationOutcome.Empty && peak == AudioLevelBucket.Low)))
        {
            parts.Add("peak=" + peak.ToLogValue());
        }
        if (NoiseFloor == AudioLevelBucket.High)
        {
            parts.Add("noise=high");
        }
        if (UipiElevated)
        {
            parts.Add("uipi=1");
        }
        return string.Join(" ", parts);
    }

    /// <summary>单行摘要：字段顺序固定，缺失值输出 <c>-</c>。</summary>
    public string SummaryLine()
    {
        var inv = CultureInfo.InvariantCulture;
        var audioSeconds = (Timings.ReceivedSamples / 16000.0).ToString("F1", inv);
        var asr = Interval(Timings.FinalizeStartedAt, Timings.AsrCompletedAt);
        var llm = Interval(Timings.LlmStartedAt, Timings.LlmCompletedAt);
        var input = InputTransport is { } transport ? transport.LogName() + (InputSwitchedByAuto ? "*" : "") : "-";
        var llmResult = Timings.LlmResult switch
        {
            AsrSessionTimings.LlmOutcome.Corrected => "corrected",
            AsrSessionTimings.LlmOutcome.FellBack => "fell_back",
            AsrSessionTimings.LlmOutcome.Skipped => "skipped",
            AsrSessionTimings.LlmOutcome.Off => "off",
            _ => "-",
        };

        var fields = new List<(string Key, string Value)>
        {
            ("session", SessionId.ToString("x4", inv)),
            ("outcome", OutcomeName(Outcome)),
            ("mode", Mode.ToYamlValue()),
            ("hotkey", Hotkey == HotkeyKind.Modifier ? "modifier" : "combo"),
            ("input", input),
            ("capture_start", Ms(Interval(PressedAt, CaptureStartedAt))),
            ("first_buffer", Ms(Interval(PressedAt, FirstBufferAt))),
            ("key_lag", KeyEventLagMs is { } lag ? lag.ToString(inv) : "-"),
            ("dispatch", Ms(Interval(HookAt, PressedAt))),
            ("start_queue", Ms(AudioStart?.QueueTicks)),
            ("dev_resolve", Ms(AudioStart?.ResolveTicks)),
            ("dev_cached", AudioStart is null ? "-" : (AudioStart.DeviceCached ? "1" : "0")),
            ("activate", Ms(AudioStart?.ActivateTicks)),
            ("init", Ms(AudioStart?.InitTicks)),
            ("hud_shown", Ms(Interval(PressedAt, HudShownAt))),
            ("hud_ready", Ms(Interval(PressedAt, HudReadyAt))),
            ("audio", audioSeconds + "s"),
            ("release_to_finalize", Ms(Interval(ReleasedAt, FinalizeCalledAt))),
            ("engine_wait", Ms(Timings.FinalizeStartedAt is null ? null : Timings.EngineWaitTicks)),
            ("final_wait", Ms(Interval(Timings.FinalizeStartedAt, Timings.FinalizeRunStartedAt))),
            ("asr", Ms(asr)),
            ("llm", Ms(llm)),
            ("llm_result", llmResult),
            ("llm_retry", Timings.LlmResult is null ? "-" : (Timings.LlmRetriedWithoutThinking ? "1" : "0")),
            ("insert", Ms(InsertTicks)),
            ("mod_wait", Ms(ModifierWaitTicks)),
            ("backup_wait", Ms(BackupWaitTicks)),
            ("release_to_done", Ms(Interval(ReleasedAt, DoneAt))),
            ("previews", Timings.PreviewRuns.ToString(inv)),
            ("previews_skipped", Timings.PreviewSkipped.ToString(inv)),
            ("preview_max", Timings.PreviewRuns == 0 ? "-" : Ms(Timings.PreviewMaxTicks)),
            ("preview_avg", Timings.PreviewRuns == 0 ? "-" : Ms(Timings.PreviewTotalTicks / Timings.PreviewRuns)),
            ("preview_abort", Timings.PreviewAborted ? "1" : "0"),
            ("tail_speech", Timings.TailSpeech is { } tail ? (tail ? "1" : "0") : "-"),
            ("qos", EcoQosOptedOut is { } qos ? (qos ? "1" : "0") : "-"),
            ("cold", Timings.ColdAtStart ? "1" : "0"),
            // 解码统计追加在末尾；解码耗时通常不足 1ms，保留一位小数。
            ("decode_mode", Timings.DecodeMode switch
            {
                DecodeStats.DecodeMode.Beam => "beam",
                DecodeStats.DecodeMode.Greedy => "greedy",
                _ => "-",
            }),
            ("vocab_hits", Timings.DecodeMode is null ? "-" : Timings.HotwordHits.ToString(inv)),
            ("decode_ms", Timings.DecodeMode is null
                ? "-" : Stopwatch.GetElapsedTime(0, Timings.DecodeTicks).TotalMilliseconds.ToString("F1", inv)),
            // 局部声学备选条数：未启用校对时输出 -，启用校对时输出非负整数。
            ("asr_hints", Timings.LlmResult is null or AsrSessionTimings.LlmOutcome.Off
                ? "-" : Timings.AsrHintCount.ToString(inv)),
            // 改写与回复零文本扩展字段，追加在末尾。
            ("intent", Intent.ToLogValue()),
            ("sel_src", SelectionSource is { } selSrc ? selSrc.ToMetricsTag() : "-"),
            ("sel_chars", SelectionCharCount is { } selChars ? selChars.ToString(inv) : "-"),
            ("sel_ms", Ms(SelectionProbeTicks)),
            ("as_source", AssistSource is { } asSrc ? asSrc.ToLogValue() : "-"),
            ("as_fail", AssistFailure is { } asFail && asFail != AssistFailureReason.None
                ? asFail.ToCode() : "-"),
            ("sel_conf", SelectionConfidence is { } selConf ? selConf.ToMetricsTag() : "-"),
            ("as_mode", AssistMode is { } asMode ? asMode.ToLogValue() : "-"),
            ("as_disp", AssistDisposition is { } asDisp ? asDisp.ToLogValue() : "-"),
            ("as_disp_by", AssistDispositionBy is { } asDispBy ? asDispBy.ToLogValue() : "-"),
        };
        if (SelectionUnavailable) fields.Add(("sel_unavailable", "1"));
        if (FirstPreviewAt.HasValue) fields.Add(("first_preview", Ms(Interval(PressedAt, FirstPreviewAt))));
        if (AssistModeAt.HasValue) fields.Add(("as_mode_ms", Ms(Interval(Timings.LlmStartedAt, AssistModeAt))));
        if (AssistTextAt.HasValue) fields.Add(("as_text_ms", Ms(Interval(Timings.LlmStartedAt, AssistTextAt))));
        if (Verification is { } check) fields.Add(("sel_check", check switch
        {
            SelectionVerification.Match => "match",
            SelectionVerification.Changed => "changed",
            _ => "unknown",
        }));
        if (AudioStart is { } start)
            fields.Add(("mic_path", start.WarmReused ? "warm" : start.PrewarmedActivated ? "prepared" : "open"));
        if (VerificationTicks is { } ticks) fields.Add(("sel_check_ms", Ms(ticks)));
        if (Interval(Timings.FinalizeDispatchedAt, Timings.FinalizeRunStartedAt) is { } finalQueue)
            fields.Add(("final_queue", Ms(finalQueue)));
        if (Interval(Timings.FinalizeRunStartedAt, Timings.FinalizeRunCompletedAt) is { } asrInfer)
            fields.Add(("asr_infer", Ms(asrInfer)));
        if (Interval(Timings.FinalizeRunCompletedAt, Timings.AsrCompletedAt) is { } asrUi)
            fields.Add(("asr_ui", Ms(asrUi)));
        if (Timings.FinalizeTimedOut) fields.Add(("finalize_timeout", "1"));
        if (Timings.LlmFallback != AsrSessionTimings.LlmFallbackKind.None)
        {
            fields.Add(("llm_fail", LlmFallbackName(Timings.LlmFallback)));
        }
        if (PeakLevel is { } peakLvl) fields.Add(("peak_lvl", peakLvl.ToLogValue()));
        if (NoiseFloor is { } noiseLvl) fields.Add(("noise_lvl", noiseLvl.ToLogValue()));
        if (Scene is { } scene) fields.Add(("scene", SceneLogName(scene)));
        if (UipiElevated) fields.Add(("uipi", "1"));
        return "dictation " + string.Join(" ", fields.ConvertAll(f => f.Key + "=" + f.Value));
    }
}
