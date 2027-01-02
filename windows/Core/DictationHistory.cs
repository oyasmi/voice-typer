using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace VoiceTyper.Core;

/// <summary>
/// 最近若干次听写的精简耗时记录与进程内零文本滚动统计，只放在内存里，供设置页「诊断与帮助」显示。
/// 内容来自 <see cref="DictationMetrics.BriefLine"/> 与 <see cref="DictationMetrics.SummaryLine"/>，
/// 只含数字与枚举，不含任何识别文本。只在 UI 线程使用。
/// </summary>
internal sealed class DictationHistory
{
    public const int Capacity = 20;
    private const int MaxLatencySamples = 500;

    internal sealed class TrackedRecentLines : List<string>
    {
        public string SummaryStats { get; }
        public IReadOnlyList<string> RawTelemetryNewestFirst { get; }

        public TrackedRecentLines(IEnumerable<string> briefLines, string summaryStats, IReadOnlyList<string> rawTelemetryNewestFirst)
            : base(briefLines)
        {
            SummaryStats = summaryStats;
            RawTelemetryNewestFirst = rawTelemetryNewestFirst;
        }
    }

    private readonly List<string> _lines = new();
    private readonly List<string> _rawSummaryLines = new();
    private readonly List<long> _releaseToDoneSamplesMs = new();

    public int TotalSessions { get; private set; }
    public int InsertedCount { get; private set; }
    public int ResultCardCount { get; private set; }
    public int FallbackCount { get; private set; }
    public int FailedCount { get; private set; }

    public long? ReleaseToDoneP50Ms => Percentile(_releaseToDoneSamplesMs, 0.50);
    public long? ReleaseToDoneP95Ms => Percentile(_releaseToDoneSamplesMs, 0.95);

    public void Add(DateTime localTime, DictationMetrics metrics)
    {
        _lines.Add(localTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + metrics.BriefLine());
        if (_lines.Count > Capacity) _lines.RemoveAt(0);

        _rawSummaryLines.Add(metrics.SummaryLine());
        if (_rawSummaryLines.Count > Capacity) _rawSummaryLines.RemoveAt(0);

        TotalSessions++;
        switch (metrics.Outcome)
        {
            case DictationOutcome.Inserted:
                InsertedCount++;
                break;
            case DictationOutcome.ResultCard:
                ResultCardCount++;
                break;
            case DictationOutcome.FocusChanged:
            case DictationOutcome.ModifiersHeld:
                FallbackCount++;
                break;
            case DictationOutcome.Failed:
            case DictationOutcome.StartFailed:
            case DictationOutcome.InsertFailed:
            case DictationOutcome.AssistFailed:
                FailedCount++;
                break;
        }
        if (metrics.Timings.LlmResult == AsrSessionTimings.LlmOutcome.FellBack
            && metrics.Outcome is not (DictationOutcome.FocusChanged or DictationOutcome.ModifiersHeld))
        {
            FallbackCount++;
        }

        bool isEffectiveCompletion = metrics.Outcome is not (
            DictationOutcome.Cancelled
            or DictationOutcome.Discarded
            or DictationOutcome.GestureCancelled
            or DictationOutcome.NotReady);
        if (isEffectiveCompletion && metrics.GetReleaseToDoneMs() is { } doneMs)
        {
            _releaseToDoneSamplesMs.Add(doneMs);
            if (_releaseToDoneSamplesMs.Count > MaxLatencySamples)
            {
                _releaseToDoneSamplesMs.RemoveRange(0, _releaseToDoneSamplesMs.Count - MaxLatencySamples);
            }
        }
    }

    public string SummaryStatsLine()
    {
        var inv = CultureInfo.InvariantCulture;
        var p50 = ReleaseToDoneP50Ms is { } v50 ? v50.ToString(inv) + "ms" : "-";
        var p95 = ReleaseToDoneP95Ms is { } v95 ? v95.ToString(inv) + "ms" : "-";
        return $"total={TotalSessions.ToString(inv)} inserted={InsertedCount.ToString(inv)} card={ResultCardCount.ToString(inv)} fallback={FallbackCount.ToString(inv)} failed={FailedCount.ToString(inv)} release_to_done_p50={p50} release_to_done_p95={p95}";
    }

    /// <summary>最近 20 条完整 <see cref="DictationMetrics.SummaryLine"/>，从新到旧。</summary>
    public IReadOnlyList<string> RawTelemetryNewestFirst()
    {
        var copy = new List<string>(_rawSummaryLines);
        copy.Reverse();
        return copy;
    }

    /// <summary>从新到旧（附带统计摘要与完整遥测快照供 <see cref="DiagnosticsReport.Build"/> 无缝消费）。</summary>
    public IReadOnlyList<string> NewestFirst()
    {
        var copy = new List<string>(_lines);
        copy.Reverse();
        if (TotalSessions == 0) return copy;
        return new TrackedRecentLines(copy, SummaryStatsLine(), RawTelemetryNewestFirst());
    }

    private static long? Percentile(List<long> values, double q)
    {
        if (values.Count == 0) return null;
        var sorted = new List<long>(values);
        sorted.Sort();
        int rank = Math.Max(1, (int)Math.Ceiling(sorted.Count * q));
        return sorted[Math.Min(sorted.Count - 1, rank - 1)];
    }
}

/// <summary>
/// 「复制诊断信息」的正文：环境事实 + 最近听写的耗时与零文本遥测。用于把真机上的表现一次性反馈出来，
/// 因此<b>绝不包含识别文本、API Key、设备名、文件路径</b>——调用方只传数字、布尔与枚举名。
/// </summary>
internal static class DiagnosticsReport
{
    public static string Build(IReadOnlyList<(string Key, string Value)> facts, IReadOnlyList<string> recentNewestFirst)
    {
        if (recentNewestFirst is DictationHistory.TrackedRecentLines tracked)
        {
            return Build(facts, recentNewestFirst, tracked.SummaryStats, tracked.RawTelemetryNewestFirst);
        }
        return Build(facts, recentNewestFirst, summaryStats: null, rawTelemetryNewestFirst: null);
    }

    public static string Build(
        IReadOnlyList<(string Key, string Value)> facts,
        IReadOnlyList<string> recentNewestFirst,
        string? summaryStats,
        IReadOnlyList<string>? rawTelemetryNewestFirst)
    {
        var text = new StringBuilder();
        text.AppendLine("VoiceTyper diagnostics");
        foreach (var (key, value) in facts) text.Append(key).Append(": ").AppendLine(value);
        text.AppendLine();
        text.AppendLine($"recent dictations (newest first, up to {DictationHistory.Capacity})");
        if (recentNewestFirst.Count == 0) text.AppendLine("(none)");
        foreach (var line in recentNewestFirst) text.AppendLine(line);
        if (!string.IsNullOrEmpty(summaryStats))
        {
            text.AppendLine();
            text.AppendLine("Summary Stats:");
            text.AppendLine("  " + summaryStats);
        }
        if (rawTelemetryNewestFirst is { Count: > 0 })
        {
            text.AppendLine();
            text.AppendLine("Raw Telemetry (eval_desktop compatible):");
            foreach (var line in rawTelemetryNewestFirst) text.AppendLine("  " + line);
        }
        return text.ToString();
    }
}
