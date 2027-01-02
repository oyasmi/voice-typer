import XCTest
@testable import VoiceTyper

/// 耗时摘要是排障与后续优化的实测依据：格式要稳定，且绝不能带用户文本。
final class DictationMetricsTests: XCTestCase {
    private let ms: UInt64 = 1_000_000

    func testSummaryLineWithAllFields() {
        let pressed: UInt64 = 1_000 * ms
        var metrics = DictationMetrics(sessionID: 0x7f3a, mode: .hold, hotkey: .fn, pressedAt: pressed)
        metrics.outcome = .inserted
        metrics.captureStartedAt = pressed + 41 * ms
        metrics.firstBufferAt = pressed + 162 * ms
        metrics.releasedAt = pressed + 4_300 * ms
        metrics.finalizeCalledAt = pressed + 4_303 * ms
        metrics.doneAt = pressed + 4_300 * ms + 921 * ms
        metrics.insertNanos = 34 * ms
        metrics.insertPath = .accessibility
        metrics.inputTransport = .builtIn
        metrics.inputSwitchedByAuto = true
        metrics.timings.receivedSamples = 67_200
        metrics.timings.finalizeStartedAt = 5_000 * ms
        metrics.timings.asrCompletedAt = 5_071 * ms
        metrics.timings.llmStartedAt = 5_071 * ms
        metrics.timings.llmCompletedAt = 5_071 * ms + 812 * ms
        metrics.timings.llmResult = .corrected
        metrics.timings.previewRuns = 7
        metrics.timings.previewSkipped = 3
        metrics.timings.previewMaxNanos = 88 * ms

        XCTAssertEqual(
            metrics.summaryLine(),
            "dictation session=7f3a outcome=inserted mode=hold hotkey=fn input=builtin* capture_start=41 "
                + "first_buffer=162 audio=4.2s release_to_finalize=3 engine_wait=0 asr=71 llm=812 "
                + "llm_result=corrected llm_retry=0 insert=34 insert_path=ax release_to_done=921 "
                + "previews=7 previews_skipped=3 preview_max=88 cold=0 finalize_timeout=0 llm_fail=- preview_avg=- final_wait=- tail_speech=- insert_verify=- clip_backup=- "
                + "decode_mode=- vocab_hits=- decode_ms=- asr_hints=0 "
                + "intent=dictate sel_src=- sel_chars=- sel_ms=- as_source=- as_fail=- sel_conf=- "
                + "as_mode=- as_disp=- as_disp_by=-"
        )
    }

    /// 终稿解码字段与改写与回复扩展字段按顺序追加在末尾；耗时保留一位小数。
    func testDecodeFieldsAppendedAtEnd() {
        var metrics = DictationMetrics(sessionID: 3, mode: .hold, hotkey: .fn, pressedAt: 0)
        metrics.timings.decodeMode = .beam
        metrics.timings.hotwordHits = 2
        metrics.timings.decodeNanos = 1_260_000
        XCTAssertTrue(metrics.summaryLine().hasSuffix(
            "clip_backup=- decode_mode=beam vocab_hits=2 decode_ms=1.3 asr_hints=- intent=dictate sel_src=- sel_chars=- sel_ms=- as_source=- as_fail=- sel_conf=- as_mode=- as_disp=- as_disp_by=-"
        ))

        metrics.timings.decodeMode = .greedy
        metrics.timings.hotwordHits = 0
        metrics.timings.decodeNanos = 300_000
        XCTAssertTrue(metrics.summaryLine().hasSuffix(
            "decode_mode=greedy vocab_hits=0 decode_ms=0.3 asr_hints=- intent=dictate sel_src=- sel_chars=- sel_ms=- as_source=- as_fail=- sel_conf=- as_mode=- as_disp=- as_disp_by=-"
        ))
    }

    func testAssistMetricsFieldsAndOutcomes() {
        var metrics = DictationMetrics(sessionID: 0x2a, mode: .hold, hotkey: .combo, pressedAt: 0)
        metrics.outcome = .assistFailed
        metrics.intent = .selection
        metrics.selectionSource = .accessibility
        metrics.selectionCharCount = 128
        metrics.selectionProbeNanos = 3 * ms
        metrics.assistSource = .model
        metrics.assistFailure = .timeout
        metrics.selectionConfidence = .editable
        metrics.assistMode = .rewrite
        metrics.assistDisposition = .replaceInPlace
        metrics.assistDispositionBy = .mode
        let line = metrics.summaryLine()
        XCTAssertTrue(line.contains("outcome=assist_failed"))
        XCTAssertFalse(line.contains("sel_ro="))
        XCTAssertTrue(line.hasSuffix("intent=selection sel_src=ax sel_chars=128 sel_ms=3 as_source=model as_fail=timeout sel_conf=edit as_mode=rewrite as_disp=replace as_disp_by=mode"))

        metrics.outcome = .resultCard
        metrics.assistFailure = nil
        metrics.selectionConfidence = .readOnly
        metrics.assistMode = .reply
        metrics.assistDisposition = .resultCard
        metrics.assistDispositionBy = .editability
        let roLine = metrics.summaryLine()
        XCTAssertTrue(roLine.contains("outcome=result_card"))
        XCTAssertTrue(roLine.hasSuffix("intent=selection sel_src=ax sel_chars=128 sel_ms=3 as_source=model as_fail=- sel_conf=ro as_mode=reply as_disp=card as_disp_by=editability"))

        metrics.selectionConfidence = .uncertain
        metrics.assistMode = .missing
        metrics.assistDispositionBy = .fallback
        let unkLine = metrics.summaryLine()
        XCTAssertTrue(unkLine.hasSuffix("intent=selection sel_src=ax sel_chars=128 sel_ms=3 as_source=model as_fail=- sel_conf=unk as_mode=missing as_disp=card as_disp_by=fallback"))
    }

    func testResultCardTelemetryFormatsZeroTextDismissedLine() {
        let start: UInt64 = 1_000 * ms
        let telemetry = ResultCardTelemetry(
            sessionID: 0x00ab,
            shownAtNanos: start,
            modeTag: .reply,
            confidence: .editable,
            isTruncated: true
        )
        let line = telemetry.formatDismissedLine(reason: .paste, dismissedAtNanos: start + 3_420 * ms)
        XCTAssertEqual(line, "result_card_dismissed session=00ab reason=paste dwell_ms=3420 as_mode=reply sel_conf=edit trunc=1")
    }

    func testIntervalNeverGoesNegative() {
        // 上一段会话迟到的首帧时间早于本次按下：必须显示 `-` 而不是下溢成一个巨大的数。
        var metrics = DictationMetrics(sessionID: 2, mode: .hold, hotkey: .combo, pressedAt: 500 * ms)
        metrics.firstBufferAt = 100 * ms
        XCTAssertTrue(metrics.summaryLine().contains("first_buffer=-"))
    }

    /// 钉死"不记文本"：摘要以 `.public` 写入系统日志，结构体里不允许出现任何 String 存储属性
    /// （包括 Optional<String>），只能是数字、布尔与枚举。
    func testMetricsContainNoStringStoredProperties() {
        func assertNoStrings(_ value: Any, path: String) {
            for child in Mirror(reflecting: value).children {
                let label = "\(path).\(child.label ?? "?")"
                let typeName = String(describing: type(of: child.value))
                XCTAssertFalse(typeName.contains("String"), "\(label) 是 \(typeName)，不允许承载文本")
                if child.value is ASRSessionTimings { assertNoStrings(child.value, path: label) }
            }
        }
        assertNoStrings(DictationMetrics(sessionID: 1, mode: .hold, hotkey: .fn, pressedAt: 0), path: "metrics")
        assertNoStrings(ASRSessionTimings(), path: "timings")
    }

    func testOptionalMilestonesUseIndependentOrigins() {
        var m = DictationMetrics(sessionID: 1, mode: .hold, hotkey: .fn, pressedAt: 100_000_000)
        m.firstPreviewAt = 505_000_000
        m.timings.llmStartedAt = 1_000_000_000
        m.assistModeAt = 1_100_000_000
        m.assistTextAt = 1_320_000_000
        XCTAssertTrue(m.summaryLine().hasSuffix("first_preview=405 as_mode_ms=100 as_text_ms=320"))
    }

    @MainActor
    func testObservabilityV2AudioBucketsBriefLineAndDiagnosticsReport() {
        XCTAssertEqual(AudioLevelBucket.classify(rms: 0.001), .silent)
        XCTAssertEqual(AudioLevelBucket.classify(rms: 0.01), .low)
        XCTAssertEqual(AudioLevelBucket.classify(rms: 0.08), .normal)
        XCTAssertEqual(AudioLevelBucket.classify(rms: 0.25), .high)

        var m = DictationMetrics(sessionID: 0x0042, mode: .hold, hotkey: .fn, pressedAt: 1_000 * ms)
        m.outcome = .resultCard
        m.releasedAt = 2_000 * ms
        m.doneAt = 2_620 * ms
        m.timings.llmStartedAt = 2_000 * ms
        m.timings.llmCompletedAt = 2_620 * ms
        m.selectionProbeNanos = 45 * ms
        m.intent = .selection
        m.assistDisposition = .resultCard
        m.assistDispositionBy = .editability
        m.insertVerify = .unchanged
        m.peakLevel = .silent
        m.noiseFloor = .low
        m.scene = .code

        let summary = m.summaryLine()
        XCTAssertTrue(summary.contains("peak_lvl=silent"))
        XCTAssertTrue(summary.contains("noise_lvl=low"))
        XCTAssertTrue(summary.contains("scene=code"))

        let brief = m.briefLine()
        XCTAssertTrue(brief.contains("llm=620ms"))
        XCTAssertTrue(brief.contains("sel=45ms"))
        XCTAssertTrue(brief.contains("intent=selection"))
        XCTAssertTrue(brief.contains("disp=card(editability)"))
        XCTAssertTrue(brief.contains("verify=unchanged"))
        XCTAssertTrue(brief.contains("peak=silent"))

        let history = RecentMetricsHistory()
        history.record(m)
        var m2 = DictationMetrics(sessionID: 0x0043, mode: .hold, hotkey: .fn, pressedAt: 3_000 * ms)
        m2.outcome = .inserted
        m2.releasedAt = 4_000 * ms
        m2.doneAt = 4_200 * ms
        history.record(m2)

        XCTAssertEqual(history.totalSessions, 2)
        XCTAssertEqual(history.insertedCount, 1)
        XCTAssertEqual(history.resultCardCount, 1)
        XCTAssertEqual(history.releaseToDoneP50Ms, 200)
        XCTAssertEqual(history.releaseToDoneP95Ms, 620)
        XCTAssertEqual(history.rawSummaryLines.count, 2)

        // 保持既有 DiagnosticsReport.build 调用签名不变，同时自动附带 Summary Stats 与 Raw Telemetry
        let report = DiagnosticsReport.build(
            appVersion: "3.8.0",
            osVersion: "macOS 15",
            hotkeyDisplay: "Fn",
            hotkeyMode: .hold,
            engineStatus: "ready",
            language: .auto,
            llmEnabled: false,
            assistEnabled: true,
            recentLines: history.lines
        )
        XCTAssertTrue(report.contains("Summary Stats:"))
        XCTAssertTrue(report.contains("total=2 inserted=1 card=1"))
        XCTAssertTrue(report.contains("Raw Telemetry (eval_desktop compatible):"))
        XCTAssertTrue(report.contains("dictation session=0042"))
        XCTAssertTrue(report.contains("dictation session=0043"))
    }
}
