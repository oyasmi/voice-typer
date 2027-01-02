import Foundation

/// 单调时钟（纳秒）。可注入，测试用假时钟；会在音频线程与 asrQueue 上被调用，必须线程安全。
typealias MonotonicClock = @Sendable () -> UInt64

let systemMonotonicClock: MonotonicClock = { DispatchTime.now().uptimeNanoseconds }

/// `LocalASRSession` 侧的分阶段打点，会话收尾时由控制器并入 `DictationMetrics`。
struct ASRSessionTimings: Equatable {
    enum LLMResult: String {
        case corrected
        case fellBack = "fell_back"
        case off
        /// 校对中用户再按热键，直接上屏识别原文。
        case skipped
    }

    /// 会话实际接受的样本数（16kHz 单声道）。
    var receivedSamples = 0
    /// 会话开始收音时引擎是否尚未就绪。
    var coldAtStart = false
    /// finalize 时等待引擎加载的时长；引擎已就绪则为 0。
    var engineWaitNanos: UInt64 = 0
    var finalizeStartedAt: UInt64?
    var asrCompletedAt: UInt64?
    var llmStartedAt: UInt64?
    var llmCompletedAt: UInt64?
    var llmResult: LLMResult?
    /// 是否因服务拒绝 `thinking` 字段而重发过。
    var llmRetriedWithoutThinking = false
    var previewRuns = 0
    var previewSkipped = 0
    var previewMaxNanos: UInt64 = 0
    /// 松键或取消时是否中止过仍在执行的预览推理。
    var previewAborted = false
    /// 终稿看门狗是否触发过。
    var finalizeTimedOut = false
    /// 校对回落原文的原因；仅 `llmResult == .fellBack` 时有值。
    var llmFallbackReason: LLMCorrector.FallbackReason?
    /// 预览从发起到文字送达主线程的累计耗时与送达次数（求平均用）。
    var previewDeliveredNanos: UInt64 = 0
    var previewDeliveredCount = 0
    /// `finalize` 派发到 asrQueue 的时刻，与推理真正开始/结束的时刻（用于拆解排队、纯推理与回主线程耗时）。
    var finalizeDispatchedAt: UInt64?
    var finalizeInferenceStartedAt: UInt64?
    var finalizeInferenceCompletedAt: UInt64?
    /// 终稿的解码方式、最优路径上的热词命中次数与解码耗时；没有终稿推理为 nil / 0。
    var decodeMode: DecodeStats.Mode?
    var hotwordHits = 0
    var decodeNanos: UInt64 = 0
    /// 经词汇表一致性过滤后、实际发给 LLM 的 `<asr_hints>` 条数。
    var asrHintCount = 0
}

/// 量化音频电平 / 环境底噪四档分桶（严格零文本枚举，与 Windows `AudioLevelBucket` 对齐）。
enum AudioLevelBucket: String, Equatable, Sendable {
    case silent
    case low
    case normal
    case high

    nonisolated static func classify(rms: Float) -> AudioLevelBucket {
        if rms < AppConstants.silenceRMSThreshold { return .silent }
        if rms < 0.02 { return .low }
        if rms < 0.15 { return .normal }
        return .high
    }
}

/// 一次听写的耗时与结果摘要，收尾时以一行日志输出（`summaryLine()`）。
///
/// **本结构体禁止新增任何承载用户文本的字段**（识别文本、LLM 输出、窗口标题等）：
/// 摘要以 `.public` 隐私级别写入系统日志，只允许数字、布尔与枚举。
/// `DictationMetricsTests` 会用反射钉死"不存在 String 类型的存储属性"。
struct DictationMetrics {
    enum Outcome: String {
        case inserted
        case focusChanged = "focus_changed"
        case insertFailed = "insert_failed"
        case empty
        case cancelled
        case discarded
        case gestureCancelled = "gesture_cancelled"
        case failed
        case startFailed = "start_failed"
        /// 焦点在密码输入框，拒绝开始听写。
        case secureField = "secure_field"
        /// 锁屏 / 睡眠 / 切换用户打断了录音：静默丢弃，不弹「已取消」。
        case interrupted
        /// 专属热键触发时未检测到选中文本，或被终端/敏感剪贴板拦截。
        case noSelection = "no_selection"
        /// 选区字数超出 `assist.max_selection_chars` 上限。
        case selectionTooLong = "selection_too_long"
        /// 触发改写与回复/生成但模型配置不完整。
        case assistNotConfigured = "assist_not_configured"
        /// 改写与回复/生成 LLM 调用失败或未通过安全校验，原文保持未动。
        case assistFailed = "assist_failed"
        /// 结果已通过结果卡片展示并暂存剪贴板。
        case resultCard = "result_card"
    }

    enum IntentKind: String {
        case dictate
        case selection
        case generate
    }

    enum AssistModeTag: String, Equatable, Sendable {
        case rewrite
        case reply
        case missing
    }

    enum ResultDestination: String, Equatable, Sendable {
        case replaceInPlace = "replace"
        case resultCard = "card"
        case insertAtCursor = "insert"
    }

    enum AssistDispositionReason: String, Equatable, Sendable {
        case mode
        case fallback
        case editability
    }

    enum AssistSourceTag: String {
        case reuse
        case model
        case custom

        init(source: AssistLLMSource) {
            switch source {
            case .reuseCorrection: self = .reuse
            case .sameProviderModel: self = .model
            case .custom: self = .custom
            }
        }
    }

    enum HotkeyKind: String {
        case fn
        case combo
        case modifier
    }

    /// 会话短 ID（4 位十六进制），仅用于把同一次听写的多行日志关联起来。
    var sessionID: UInt16
    var outcome: Outcome = .failed
    var mode: HotkeyMode
    var hotkey: HotkeyKind

    var pressedAt: UInt64
    var captureStartedAt: UInt64?
    var firstBufferAt: UInt64?
    var firstPreviewAt: UInt64?
    var selectionUnavailable = false
    var assistModeAt: UInt64?
    var assistTextAt: UInt64?
    var releasedAt: UInt64?
    var finalizeCalledAt: UInt64?
    var doneAt: UInt64?

    var insertNanos: UInt64?
    var insertPath: InsertionPath?
    var timings = ASRSessionTimings()

    /// 实际使用的输入设备类型；`inputSwitchedByAuto` 表示由「自动」策略从系统默认输入切换而来。
    var inputTransport: AudioTransport?
    var inputSwitchedByAuto = false

    /// 松键时用户是否仍在说话（最后 100ms 内有高于静音阈值的电平）；未测量（设备变化、达到上限等
    /// 没有「松键」的路径）为 nil。
    var tailSpeech: Bool?
    /// AX 插入后的回读判定；粘贴路径或未走 AX 为 nil。
    var insertVerify: InsertionVerification?
    /// 提前备份剪贴板的耗时；没有提前备份为 nil。
    var clipBackupNanos: UInt64?

    // MARK: - 改写与回复零文本度量字段（严禁任何 String 存储属性）
    var intent: IntentKind = .dictate
    var selectionSource: SelectionSource?
    var selectionCharCount: Int?
    var selectionProbeNanos: UInt64?
    var assistSource: AssistSourceTag?
    var assistFailure: AssistFailureReason?
    /// 选区可编辑性三档置信度（严格零 String）。
    var selectionConfidence: EditabilityConfidence?
    /// 模型解析出的使用模式。
    var assistMode: AssistModeTag?
    /// 最终结果去向。
    var assistDisposition: ResultDestination?
    /// 结果去向裁决依据。
    var assistDispositionBy: AssistDispositionReason?
    /// 录音峰值电平分桶与环境底噪分桶（严格零文本枚举）。
    var peakLevel: AudioLevelBucket?
    var noiseFloor: AudioLevelBucket?
    /// 零隐私粗粒度前台应用语境分类。
    var scene: AppSceneCategory?

    init(sessionID: UInt16, mode: HotkeyMode, hotkey: HotkeyKind, pressedAt: UInt64) {
        self.sessionID = sessionID
        self.mode = mode
        self.hotkey = hotkey
        self.pressedAt = pressedAt
    }

    /// 单行摘要：字段顺序固定，缺失值输出 `-`。
    func summaryLine() -> String {
        let posix = Locale(identifier: "en_US_POSIX")
        let audioSeconds = String(format: "%.1f", locale: posix, Double(timings.receivedSamples) / 16000.0)
        let asrNanos = Self.interval(timings.finalizeStartedAt, timings.asrCompletedAt)
        let llmNanos = Self.interval(timings.llmStartedAt, timings.llmCompletedAt)
        let input = inputTransport.map { $0.rawValue + (inputSwitchedByAuto ? "*" : "") } ?? "-"

        var fields: [(String, String)] = [
            ("session", String(format: "%04x", sessionID)),
            ("outcome", outcome.rawValue),
            ("mode", mode.rawValue),
            ("hotkey", hotkey.rawValue),
            ("input", input),
            ("capture_start", Self.ms(Self.interval(pressedAt, captureStartedAt))),
            ("first_buffer", Self.ms(Self.interval(pressedAt, firstBufferAt))),
            ("audio", audioSeconds + "s"),
            ("release_to_finalize", Self.ms(Self.interval(releasedAt, finalizeCalledAt))),
            ("engine_wait", Self.ms(timings.finalizeStartedAt == nil ? nil : timings.engineWaitNanos)),
            ("asr", Self.ms(asrNanos)),
            ("llm", Self.ms(llmNanos)),
            ("llm_result", timings.llmResult?.rawValue ?? "-"),
            ("llm_retry", timings.llmResult == nil ? "-" : (timings.llmRetriedWithoutThinking ? "1" : "0")),
            ("insert", Self.ms(insertNanos)),
            ("insert_path", insertPath?.rawValue ?? "-"),
            ("release_to_done", Self.ms(Self.interval(releasedAt, doneAt))),
            ("previews", String(timings.previewRuns)),
            ("previews_skipped", String(timings.previewSkipped)),
            ("preview_max", timings.previewRuns == 0 ? "-" : Self.ms(timings.previewMaxNanos)),
            ("cold", timings.coldAtStart ? "1" : "0"),
            // 新增扩展字段一律追加在末尾，不打乱既有字段顺序。
            ("finalize_timeout", timings.finalizeTimedOut ? "1" : "0"),
            ("llm_fail", timings.llmFallbackReason?.rawValue ?? "-"),
            ("preview_avg", timings.previewDeliveredCount == 0
                ? "-" : Self.ms(timings.previewDeliveredNanos / UInt64(timings.previewDeliveredCount))),
            ("final_wait", Self.ms(Self.interval(timings.finalizeStartedAt, timings.finalizeInferenceStartedAt))),
            ("tail_speech", tailSpeech.map { $0 ? "1" : "0" } ?? "-"),
            ("insert_verify", insertVerify?.rawValue ?? "-"),
            ("clip_backup", Self.ms(clipBackupNanos)),
            // 解码耗时通常不足 1ms，保留一位小数。
            ("decode_mode", timings.decodeMode?.rawValue ?? "-"),
            ("vocab_hits", timings.decodeMode == nil ? "-" : String(timings.hotwordHits)),
            ("decode_ms", timings.decodeMode == nil
                ? "-" : String(format: "%.1f", locale: posix, Double(timings.decodeNanos) / 1_000_000)),
            // 未启用校对时输出 `-`，启用校对时输出非负整数。
            ("asr_hints", (timings.llmResult == nil || timings.llmResult == .off)
                ? "-" : String(timings.asrHintCount)),
            // 改写与回复字段追加在末尾，保持既有字段顺序不变。
            ("intent", intent.rawValue),
            ("sel_src", selectionSource?.rawValue ?? "-"),
            ("sel_chars", selectionCharCount.map(String.init) ?? "-"),
            ("sel_ms", Self.ms(selectionProbeNanos)),
            ("as_source", assistSource?.rawValue ?? "-"),
            ("as_fail", assistFailure?.rawValue ?? "-"),
            ("sel_conf", selectionConfidence?.rawValue ?? "-"),
            ("as_mode", assistMode?.rawValue ?? "-"),
            ("as_disp", assistDisposition?.rawValue ?? "-"),
            ("as_disp_by", assistDispositionBy?.rawValue ?? "-"),
        ]
        if selectionUnavailable { fields.append(("sel_unavailable", "1")) }
        if let firstPreviewAt { fields.append(("first_preview", Self.ms(Self.interval(pressedAt, firstPreviewAt)))) }
        if let assistModeAt { fields.append(("as_mode_ms", Self.ms(Self.interval(timings.llmStartedAt, assistModeAt)))) }
        if let assistTextAt { fields.append(("as_text_ms", Self.ms(Self.interval(timings.llmStartedAt, assistTextAt)))) }
        if let finalQueue = Self.interval(timings.finalizeDispatchedAt, timings.finalizeInferenceStartedAt) {
            fields.append(("final_queue", Self.ms(finalQueue)))
        }
        if let asrInfer = Self.interval(timings.finalizeInferenceStartedAt, timings.finalizeInferenceCompletedAt) {
            fields.append(("asr_infer", Self.ms(asrInfer)))
        }
        if let asrUi = Self.interval(timings.finalizeInferenceCompletedAt, timings.asrCompletedAt) {
            fields.append(("asr_ui", Self.ms(asrUi)))
        }
        if timings.previewAborted {
            fields.append(("preview_abort", "1"))
        }
        if let peakLevel {
            fields.append(("peak_lvl", peakLevel.rawValue))
        }
        if let noiseFloor {
            fields.append(("noise_lvl", noiseFloor.rawValue))
        }
        if let scene {
            fields.append(("scene", scene.rawValue))
        }
        return "dictation " + fields.map { "\($0.0)=\($0.1)" }.joined(separator: " ")
    }

    /// 有效 `release_to_done` 耗时（毫秒）；用于进程内滚动 P50/P95 统计。
    var releaseToDoneMs: UInt64? {
        guard let nanos = Self.interval(releasedAt, doneAt) else { return nil }
        return nanos / 1_000_000
    }

    private static func interval(_ from: UInt64?, _ to: UInt64?) -> UInt64? {
        guard let from, let to, to >= from else { return nil }
        return to - from
    }

    private static func ms(_ nanos: UInt64?) -> String {
        guard let nanos else { return "-" }
        return String(nanos / 1_000_000)
    }

    /// 供设置页「诊断与最近耗时」展示的零文本单行摘要（仅数字与枚举，与 Windows `BriefLine` 对齐）。
    func briefLine(at timestamp: Date = Date()) -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "HH:mm:ss"
        let ready = Self.ms(Self.interval(pressedAt, firstBufferAt))
        let done = Self.ms(Self.interval(releasedAt, doneAt))
        let asr = Self.ms(Self.interval(timings.finalizeStartedAt, timings.asrCompletedAt))
        let queue = Self.ms(Self.interval(timings.finalizeDispatchedAt, timings.finalizeInferenceStartedAt))
        let preview = timings.previewDeliveredCount == 0
            ? "-" : Self.ms(timings.previewDeliveredNanos / UInt64(timings.previewDeliveredCount))
        let audio = String(format: "%.1fs", locale: Locale(identifier: "en_US_POSIX"), Double(timings.receivedSamples) / 16_000.0)
        var parts = [
            "\(formatter.string(from: timestamp))  [\(outcome.rawValue)]  audio=\(audio) ready=\(ready)ms done=\(done)ms asr=\(asr)ms wait=\(queue)ms preview=\(preview)ms"
        ]
        if let llmNanos = Self.interval(timings.llmStartedAt, timings.llmCompletedAt) {
            parts.append("llm=\(Self.ms(llmNanos))ms")
        }
        if let llmFail = timings.llmFallbackReason {
            parts.append("llm_fail=\(llmFail.rawValue)")
        }
        if let selNanos = selectionProbeNanos {
            parts.append("sel=\(Self.ms(selNanos))ms")
        }
        if intent != .dictate {
            parts.append("intent=\(intent.rawValue)")
        }
        if let disp = assistDisposition {
            if let by = assistDispositionBy {
                parts.append("disp=\(disp.rawValue)(\(by.rawValue))")
            } else {
                parts.append("disp=\(disp.rawValue)")
            }
        }
        if let fail = assistFailure {
            parts.append("as_fail=\(fail.rawValue)")
        }
        if let verify = insertVerify, verify != .ok {
            parts.append("verify=\(verify.rawValue)")
        }
        if let peakLevel, peakLevel == .silent || (outcome == .empty && peakLevel == .low) {
            parts.append("peak=\(peakLevel.rawValue)")
        }
        if let noiseFloor, noiseFloor == .high {
            parts.append("noise=\(noiseFloor.rawValue)")
        }
        return parts.joined(separator: " ")
    }
}

/// 内存最近 20 条零文本耗时记录与进程内滚动健康统计，供设置页诊断面板查看与一键复制（绝不记录任何识别或选区文本）。
@MainActor
final class RecentMetricsHistory {
    static let capacity = 20
    private static let maxLatencySamples = 500

    private struct CachedSnapshot: Sendable {
        let lines: [String]
        let summaryStats: String
        let rawTelemetryLines: [String]
    }

    private nonisolated static let cacheLock = NSLock()
    private nonisolated(unsafe) static var latestSnapshot: CachedSnapshot?

    private(set) var lines: [String] = []
    private(set) var rawSummaryLines: [String] = []
    private(set) var totalSessions = 0
    private(set) var insertedCount = 0
    private(set) var resultCardCount = 0
    private(set) var fallbackCount = 0
    private(set) var failedCount = 0
    private var releaseToDoneSamplesMs: [UInt64] = []

    var releaseToDoneP50Ms: UInt64? {
        Self.percentile(releaseToDoneSamplesMs, q: 0.50)
    }

    var releaseToDoneP95Ms: UInt64? {
        Self.percentile(releaseToDoneSamplesMs, q: 0.95)
    }

    func record(_ metrics: DictationMetrics, at timestamp: Date = Date()) {
        lines.insert(metrics.briefLine(at: timestamp), at: 0)
        if lines.count > Self.capacity {
            lines.removeLast(lines.count - Self.capacity)
        }
        rawSummaryLines.insert(metrics.summaryLine(), at: 0)
        if rawSummaryLines.count > Self.capacity {
            rawSummaryLines.removeLast(rawSummaryLines.count - Self.capacity)
        }

        totalSessions += 1
        switch metrics.outcome {
        case .inserted:
            insertedCount += 1
        case .resultCard:
            resultCardCount += 1
        case .focusChanged:
            fallbackCount += 1
        case .failed, .startFailed, .insertFailed, .assistFailed:
            failedCount += 1
        default:
            break
        }
        if metrics.timings.llmResult == .fellBack, metrics.outcome != .focusChanged {
            fallbackCount += 1
        }

        let isEffectiveCompletion: Bool
        switch metrics.outcome {
        case .cancelled, .discarded, .gestureCancelled, .interrupted:
            isEffectiveCompletion = false
        default:
            isEffectiveCompletion = true
        }
        if isEffectiveCompletion, let doneMs = metrics.releaseToDoneMs {
            releaseToDoneSamplesMs.append(doneMs)
            if releaseToDoneSamplesMs.count > Self.maxLatencySamples {
                releaseToDoneSamplesMs.removeFirst(releaseToDoneSamplesMs.count - Self.maxLatencySamples)
            }
        }

        let snapshot = CachedSnapshot(
            lines: lines,
            summaryStats: summaryStatsLine(),
            rawTelemetryLines: rawSummaryLines
        )
        Self.cacheLock.lock()
        Self.latestSnapshot = snapshot
        Self.cacheLock.unlock()
    }

    func summaryStatsLine() -> String {
        let p50 = releaseToDoneP50Ms.map { "\($0)ms" } ?? "-"
        let p95 = releaseToDoneP95Ms.map { "\($0)ms" } ?? "-"
        return "total=\(totalSessions) inserted=\(insertedCount) card=\(resultCardCount) fallback=\(fallbackCount) failed=\(failedCount) release_to_done_p50=\(p50) release_to_done_p95=\(p95)"
    }

    nonisolated fileprivate static func cachedTelemetry(matching recentLines: [String]) -> (summaryStats: String, rawTelemetryLines: [String])? {
        guard !recentLines.isEmpty else { return nil }
        cacheLock.lock()
        let cached = latestSnapshot
        cacheLock.unlock()
        guard let cached, cached.lines == recentLines else { return nil }
        return (cached.summaryStats, cached.rawTelemetryLines)
    }

    private static func percentile(_ values: [UInt64], q: Double) -> UInt64? {
        guard !values.isEmpty else { return nil }
        let sorted = values.sorted()
        let rank = max(1, Int(ceil(Double(sorted.count) * q)))
        return sorted[min(sorted.count - 1, rank - 1)]
    }
}

/// 脱敏诊断信息生成（仅环境版本、配置枚举与最近耗时，绝不含 API Key、词表或任何用户文本）。
enum DiagnosticsReport {
    static func build(
        appVersion: String,
        osVersion: String,
        hotkeyDisplay: String,
        hotkeyMode: HotkeyMode,
        engineStatus: String,
        language: ASRLanguage,
        llmEnabled: Bool,
        assistEnabled: Bool,
        recentLines: [String],
        summaryStats: String? = nil,
        rawTelemetryLines: [String] = []
    ) -> String {
        let resolvedCache = (summaryStats == nil && rawTelemetryLines.isEmpty)
            ? RecentMetricsHistory.cachedTelemetry(matching: recentLines)
            : nil
        let effectiveStats = summaryStats ?? resolvedCache?.summaryStats
        let effectiveRawLines = rawTelemetryLines.isEmpty ? (resolvedCache?.rawTelemetryLines ?? []) : rawTelemetryLines

        var rows = [
            "VoiceTyper macOS \(appVersion)",
            "OS: \(osVersion)",
            "Hotkey: \(hotkeyDisplay) (\(hotkeyMode.rawValue))",
            "Engine: \(engineStatus)",
            "Language: \(language.rawValue)",
            "LLM Correction: \(llmEnabled ? "on" : "off") | Assist: \(assistEnabled ? "on" : "off")",
            "Recent Dictations (\(recentLines.count)):",
        ]
        if recentLines.isEmpty {
            rows.append("  (none)")
        } else {
            for line in recentLines {
                rows.append("  \(line)")
            }
        }
        if let effectiveStats, !effectiveStats.isEmpty {
            rows.append("Summary Stats:")
            rows.append("  \(effectiveStats)")
        }
        if !effectiveRawLines.isEmpty {
            rows.append("Raw Telemetry (eval_desktop compatible):")
            for line in effectiveRawLines {
                rows.append("  \(line)")
            }
        }
        return rows.joined(separator: "\n")
    }
}

/// 结果卡片关闭原因（独立零文本事件 `result_card_dismissed`）。
enum ResultCardDismissReason: String, Equatable, Sendable {
    case paste
    case esc
    case enter
    case close
    case superseded
    case shutdown
}

/// 结果卡片关闭时的独立零文本埋点（靠 4 位 `session` ID 关联原 `dictation` 摘要，不阻塞会话收尾）。
struct ResultCardTelemetry: Equatable, Sendable {
    let sessionID: UInt16
    let shownAtNanos: UInt64
    let modeTag: DictationMetrics.AssistModeTag
    let confidence: EditabilityConfidence
    let isTruncated: Bool

    func formatDismissedLine(reason: ResultCardDismissReason, dismissedAtNanos: UInt64) -> String {
        let dwellMs: UInt64 = dismissedAtNanos >= shownAtNanos ? (dismissedAtNanos - shownAtNanos) / 1_000_000 : 0
        let sessionHex = String(format: "%04x", sessionID)
        return "result_card_dismissed session=\(sessionHex) reason=\(reason.rawValue) dwell_ms=\(dwellMs) as_mode=\(modeTag.rawValue) sel_conf=\(confidence.rawValue) trunc=\(isTruncated ? "1" : "0")"
    }
}
