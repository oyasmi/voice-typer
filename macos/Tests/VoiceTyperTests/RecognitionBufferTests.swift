import XCTest
@testable import VoiceTyper

/// 用假引擎（不加载真实模型）验证 RecognitionBuffer 的滑窗调度、停顿零推理固化、
/// 前导静音裁剪与 finalize 整段重跑行为。
final class RecognitionBufferTests: XCTestCase {
    private final class FakeEngine: SenseVoiceRecognizing, @unchecked Sendable {
        private let lock = NSLock()
        private(set) var callLengths: [Int] = []

        func recognize(_ samples: [Float]) throws -> String {
            lock.lock()
            let idx = callLengths.count
            callLengths.append(samples.count)
            lock.unlock()
            return "[call\(idx):\(samples.count)]"
        }
    }

    func testPreviewBelowWindowDoesNotRoll() throws {
        let engine = FakeEngine()
        let buffer = RecognitionBuffer(engine: engine)
        buffer.append([Float](repeating: 0, count: 5000))

        let text = try buffer.preview()

        XCTAssertEqual(engine.callLengths, [5000], "未超窗口时只应对全部累积音频识别一次")
        XCTAssertEqual(text, "[call0:5000]")
    }

    func testPreviewAboveWindowRollsOnceAndRetainsShortTail() throws {
        let engine = FakeEngine()
        let buffer = RecognitionBuffer(engine: engine)
        let totalSamples = RecognitionBuffer.previewWindowSamples + 10_000 // 154_000 > 144_000 (9s)
        buffer.append([Float](repeating: 0, count: totalSamples))

        let text = try buffer.preview()

        // 全零音频下，findSeam 的能量比较全等，第一个候选点获胜：
        // target = previewWindowSamples - fallbackRetainSamples = 96_000，
        // seamSearchRadius = 8_000，故 lo = 88_000，剩余尾段 = 66_000（约 4.1s）。
        XCTAssertEqual(engine.callLengths, [88_000, 66_000])
        XCTAssertEqual(text, "[call0:88000][call1:66000]", "预览文本应是已固化前缀 + 窗口内识别结果")
        XCTAssertEqual(buffer.committedSampleCount, 88_000)
    }

    /// VAD 会跳过"整段静音"的预览，于是两次预览之间可能积累了**超过一个窗口**的音频。
    /// 那时必须连续滚动直到窗口右侧回到阈值以内——只滚一次的话，窗口会持续超长，
    /// 每次预览的推理耗时随录音时长一路涨上去。
    func testPreviewRollsRepeatedlyWhenBacklogExceedsMultipleWindows() throws {
        let engine = FakeEngine()
        let buffer = RecognitionBuffer(engine: engine)
        // 一次性灌入约 3 个窗口的音频，模拟长时间没有触发预览之后突然恢复。
        buffer.append([Float](repeating: 0, count: RecognitionBuffer.previewWindowSamples * 3))

        _ = try buffer.preview()

        XCTAssertGreaterThan(engine.callLengths.count, 2, "积压超过一个窗口时应连续滚动，而不是只滚一次")
        // 最后一次调用是窗口内的识别，长度必须已经回落到窗口以内。
        XCTAssertLessThanOrEqual(
            engine.callLengths.last ?? .max,
            RecognitionBuffer.previewWindowSamples,
            "滚动结束后窗口右侧不应再超过窗口长度"
        )
    }

    func testSecondPreviewAfterRollDoesNotRollAgainImmediately() throws {
        let engine = FakeEngine()
        let buffer = RecognitionBuffer(engine: engine)
        let totalSamples = RecognitionBuffer.previewWindowSamples + 10_000
        buffer.append([Float](repeating: 0, count: totalSamples))
        _ = try buffer.preview() // 触发一次滚动

        _ = try buffer.preview() // 音频没有新增，窗口内仍在阈值以下，不应再滚动

        XCTAssertEqual(engine.callLengths, [88_000, 66_000, 66_000], "第二次 preview 只重跑窗口内未固化部分")
    }

    func testCommitCachedPreviewCommitsWithoutExtraInference() throws {
        let engine = FakeEngine()
        let buffer = RecognitionBuffer(engine: engine)
        let firstSentence = 40_000 // 2.5s >= pauseCommitMinimumSamples (2.0s)
        buffer.append([Float](repeating: 0, count: firstSentence))

        let outcome = try buffer.previewWithMetadata()
        XCTAssertEqual(outcome.coveredSampleCount, firstSentence)
        XCTAssertEqual(engine.callLengths, [firstSentence])

        // 零推理固化：不增加 engine.recognize 调用，游标推进到 firstSentence。
        XCTAssertTrue(buffer.commitCachedPreview(expectedEndSample: firstSentence))
        XCTAssertEqual(engine.callLengths, [firstSentence], "停顿固化必须复用缓存，不得额外调用推理")
        XCTAssertEqual(buffer.committedSampleCount, firstSentence)

        // 下一句只需对新样本推理。
        let secondSentence = 8_000
        buffer.append([Float](repeating: 0, count: secondSentence))
        let next = try buffer.preview()
        XCTAssertEqual(engine.callLengths, [firstSentence, secondSentence])
        XCTAssertEqual(next, "[call0:40000][call1:8000]")

        // finalize 依然对完整音频整段重跑。
        let finalText = try buffer.finalize()
        XCTAssertEqual(engine.callLengths.last, firstSentence + secondSentence)
        XCTAssertEqual(finalText, "[call2:48000]")
    }

    func testCommitCachedPreviewRejectsShortSegmentOrMismatchedSample() throws {
        let engine = FakeEngine()
        let buffer = RecognitionBuffer(engine: engine)
        let shortSegment = 16_000 // 1.0s < pauseCommitMinimumSamples (2.0s)
        buffer.append([Float](repeating: 0, count: shortSegment))

        _ = try buffer.previewWithMetadata()
        XCTAssertFalse(buffer.commitCachedPreview(expectedEndSample: shortSegment), "过短片段不应提前固化")
        XCTAssertEqual(buffer.committedSampleCount, 0)

        buffer.append([Float](repeating: 0, count: 24_000)) // 合计 40_000
        let outcome = try buffer.previewWithMetadata()
        XCTAssertEqual(outcome.coveredSampleCount, 40_000)
        XCTAssertFalse(
            buffer.commitCachedPreview(expectedEndSample: 43_200),
            "样本终点与缓存不一致时不应固化"
        )
        XCTAssertEqual(buffer.committedSampleCount, 0)
    }

    func testTrimSilenceRangeOnlyAdvancesFromCommittedCursor() throws {
        let engine1 = FakeEngine()
        let buffer1 = RecognitionBuffer(engine: engine1)
        buffer1.append([Float](repeating: 0, count: 64_000))

        // 游标在 0，区间起点 0 <= committedN：安全跳过前导静音，仅识别尾段 3_200 样本。
        _ = try buffer1.previewWithMetadata(trimSilenceRange: 0..<60_800)
        XCTAssertEqual(buffer1.committedSampleCount, 60_800)
        XCTAssertEqual(engine1.callLengths, [3_200])

        let engine2 = FakeEngine()
        let buffer2 = RecognitionBuffer(engine: engine2)
        buffer2.append([Float](repeating: 0, count: 64_000))

        // 游标在 0，区间起点 16_000 > committedN：前面仍有未固化音频，绝不能跳过。
        _ = try buffer2.previewWithMetadata(trimSilenceRange: 16_000..<48_000)
        XCTAssertEqual(buffer2.committedSampleCount, 0)
        XCTAssertEqual(engine2.callLengths, [64_000])
    }

    func testFinalizeAlwaysRecognizesFullAudioIndependentOfPreview() throws {
        let engine = FakeEngine()
        let buffer = RecognitionBuffer(engine: engine)
        let totalSamples = RecognitionBuffer.previewWindowSamples + 10_000
        buffer.append([Float](repeating: 0, count: totalSamples))
        _ = try buffer.preview() // 产生固化前缀，finalize 不应复用它

        let finalText = try buffer.finalize()

        XCTAssertEqual(engine.callLengths.last, totalSamples, "finalize 必须对完整音频整段重跑")
        XCTAssertEqual(finalText, "[call2:\(totalSamples)]")
    }
}
