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
                + "intent=dictate sel_src=- sel_chars=- sel_ms=- rw_source=- rw_fail=- sel_ro=- sel_conf=-"
        )
    }

    /// VOC-10 / HINT-7 / RW-8：终稿解码字段与改写扩展字段按顺序追加在末尾；耗时保留一位小数。
    func testDecodeFieldsAppendedAtEnd() {
        var metrics = DictationMetrics(sessionID: 3, mode: .hold, hotkey: .fn, pressedAt: 0)
        metrics.timings.decodeMode = .beam
        metrics.timings.hotwordHits = 2
        metrics.timings.decodeNanos = 1_260_000
        XCTAssertTrue(metrics.summaryLine().hasSuffix(
            "clip_backup=- decode_mode=beam vocab_hits=2 decode_ms=1.3 asr_hints=- intent=dictate sel_src=- sel_chars=- sel_ms=- rw_source=- rw_fail=- sel_ro=- sel_conf=-"
        ))

        metrics.timings.decodeMode = .greedy
        metrics.timings.hotwordHits = 0
        metrics.timings.decodeNanos = 300_000
        XCTAssertTrue(metrics.summaryLine().hasSuffix(
            "decode_mode=greedy vocab_hits=0 decode_ms=0.3 asr_hints=- intent=dictate sel_src=- sel_chars=- sel_ms=- rw_source=- rw_fail=- sel_ro=- sel_conf=-"
        ))
    }

    func testRewriteMetricsFieldsAndOutcomes() {
        var metrics = DictationMetrics(sessionID: 0x2a, mode: .hold, hotkey: .combo, pressedAt: 0)
        metrics.outcome = .rewriteFailed
        metrics.intent = .rewrite
        metrics.selectionSource = .accessibility
        metrics.selectionCharCount = 128
        metrics.selectionProbeNanos = 3 * ms
        metrics.rewriteSource = .model
        metrics.rewriteFailure = .timeout
        metrics.selectionReadOnly = false
        metrics.selectionConfidence = .editable
        let line = metrics.summaryLine()
        XCTAssertTrue(line.contains("outcome=rewrite_failed"))
        XCTAssertTrue(line.hasSuffix("intent=rewrite sel_src=ax sel_chars=128 sel_ms=3 rw_source=model rw_fail=timeout sel_ro=0 sel_conf=edit"))

        metrics.outcome = .readOnlyCard
        metrics.rewriteFailure = nil
        metrics.selectionReadOnly = true
        metrics.selectionConfidence = .readOnly
        let roLine = metrics.summaryLine()
        XCTAssertTrue(roLine.contains("outcome=read_only_card"))
        XCTAssertTrue(roLine.hasSuffix("intent=rewrite sel_src=ax sel_chars=128 sel_ms=3 rw_source=model rw_fail=- sel_ro=1 sel_conf=ro"))

        metrics.selectionReadOnly = false
        metrics.selectionConfidence = .uncertain
        let unkLine = metrics.summaryLine()
        XCTAssertTrue(unkLine.hasSuffix("intent=rewrite sel_src=ax sel_chars=128 sel_ms=3 rw_source=model rw_fail=- sel_ro=0 sel_conf=unk"))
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
}
