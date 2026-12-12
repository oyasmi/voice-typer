import XCTest
@testable import VoiceTyper

/// 完整识别链路（fbank → LFR/CMVN → 真实 ONNX 推理 → CTC 解码 → 文本后处理）
/// 对真实语音样本的金标准校验（比对 `Fixtures/speech_zh_en_mixed.reference.txt`）。
/// 需要本机已下载 SenseVoice 模型。无模型时跳过；`VOICETYPER_REQUIRE_MODEL=1` 时失败。
/// 语音夹具在仓库里，缺失直接失败。
final class EndToEndRecognitionTests: XCTestCase {
    func testMatchesPythonReferenceOnRealSpeech() throws {
        let bundle_ = try TestRequirements.requireModel(
            ModelLocator.locate(explicitDir: ""),
            "本机未找到 SenseVoice 模型，跳过端到端识别测试"
        )

        let testBundle = Bundle(for: Self.self)
        let wavURL = try XCTUnwrap(
            testBundle.url(forResource: "speech_zh_en_mixed", withExtension: "wav"),
            "缺少语音夹具，先运行 macos/scripts/dump_reference_fixtures.py"
        )
        let refURL = try XCTUnwrap(
            testBundle.url(forResource: "speech_zh_en_mixed.reference", withExtension: "txt"),
            "缺少语音夹具，先运行 macos/scripts/dump_reference_fixtures.py"
        )

        let (samples, sampleRate) = try WavLoader.loadMonoFloat32(wavURL)
        XCTAssertEqual(sampleRate, 16000)

        let referenceText = try String(contentsOf: refURL, encoding: .utf8)
            .trimmingCharacters(in: .whitespacesAndNewlines)

        let engine = try SenseVoiceEngine(bundle: bundle_, language: .auto, threads: 4)
        let decoded = try engine.recognize(samples)

        // 不要求逐字节相等：已定位到 Swift 的 fbank/LFR/CMVN 特征与 Python 参考的
        // 最大逐点误差仅 2.9e-4（远低于 FbankParityTests 的 1e-3 阈值），且把 Swift
        // 算出的特征直接喂给 Python 的 ORT session 会解码出与纯 Python 管线完全相同的
        // 文本——这证明特征提取环节是正确的。差异来自 ONNX Runtime 本身：Python wheel
        // 与 iOS/macOS xcframework 是两套不同编译的二进制，50 层 transformer 编码器内部
        // 的浮点求和顺序不保证跨构建一致，在个别真正模棱两可的 token（这里是单词大小写
        // "i"/"I"）上可能翻转 argmax 决策。这是良性的跨平台浮点不确定性，不是逻辑 bug，
        // 因此改用编辑距离容忍度做验收：允许极少量字符级差异，而不是字节级相等。
        let distance = levenshteinDistance(decoded, referenceText)
        XCTAssertLessThanOrEqual(
            distance, 2,
            "编辑距离应 ≤ 2（允许个别 token 因跨平台 ORT 浮点非确定性产生大小写等细微差异）；"
            + "实际: swift=\(decoded) python=\(referenceText)"
        )
    }

    /// 50 条与音频内容无关的词汇、最强档：无热词命中时，输出与同一引擎的贪心结果逐字相同。
    /// 比较对象是本机贪心而非 Python 参考，避免跨构建 ORT 的浮点差异混进来。
    func testIrrelevantVocabularyKeepsOutputIdentical() throws {
        let bundle = try TestRequirements.requireModel(
            ModelLocator.locate(explicitDir: ""),
            "本机未找到 SenseVoice 模型，跳过端到端识别测试"
        )
        let testBundle = Bundle(for: Self.self)
        let wavURL = try XCTUnwrap(
            testBundle.url(forResource: "speech_zh_en_mixed", withExtension: "wav"),
            "缺少语音夹具"
        )
        let (samples, _) = try WavLoader.loadMonoFloat32(wavURL)
        let engine = try SenseVoiceEngine(bundle: bundle, language: .auto, threads: 4)

        let greedy = try engine.recognize(samples)
        XCTAssertEqual(engine.lastDecodeStats.mode, .greedy)

        let report = engine.setVocabulary(VocabularyConfig(bias: .strong, entries: Self.irrelevantTerms.map {
            VocabularyEntry(term: $0)
        }))
        XCTAssertEqual(report?.entries.count, 50)
        let biased = try engine.recognize(samples)
        XCTAssertEqual(engine.lastDecodeStats.mode, .beam)
        XCTAssertEqual(engine.lastDecodeStats.hotwordHits, 0)
        XCTAssertEqual(biased, greedy)

        // 清空词汇后回到贪心。
        _ = engine.setVocabulary(VocabularyConfig())
        XCTAssertEqual(try engine.recognize(samples), greedy)
        XCTAssertEqual(engine.lastDecodeStats.mode, .greedy)
    }

    private static let irrelevantTerms = [
        "张三丰", "李四光", "王小波", "飞书", "钉钉", "企业微信", "Kubernetes", "PostgreSQL", "Redis", "Grafana",
        "Prometheus", "TensorFlow", "PyTorch", "Claude Code", "Anthropic", "OpenAI", "ChatGPT", "Gemini", "Copilot", "Cursor",
        "VSCode", "JetBrains", "IntelliJ", "Xcode", "SwiftUI", "AppKit", "WinForms", "ONNX", "SenseVoice", "Paraformer",
        "克劳德", "乔布斯", "马斯克", "黄仁勋", "雷军", "字节跳动", "阿里巴巴", "腾讯会议", "小红书", "哔哩哔哩",
        "深度求索", "通义千问", "文心一言", "豆包", "Kimi", "月之暗面", "智谱清言", "讯飞", "搜狗", "百度网盘",
    ]

    private func levenshteinDistance(_ a: String, _ b: String) -> Int {
        let a = Array(a), b = Array(b)
        var previous = Array(0...b.count)
        var current = [Int](repeating: 0, count: b.count + 1)
        for i in 1...max(a.count, 1) where a.count > 0 {
            current[0] = i
            for j in 1...max(b.count, 1) where b.count > 0 {
                let cost = a[i - 1] == b[j - 1] ? 0 : 1
                current[j] = Swift.min(previous[j] + 1, current[j - 1] + 1, previous[j - 1] + cost)
            }
            previous = current
        }
        return b.isEmpty ? a.count : previous[b.count]
    }
}

/// 进程内听写管线：200ms 分块进真实 `LocalASRSession`，再经控制器的假采集 / 假插入。
/// 不打开麦克风、不注册热键、不碰剪贴板。比对象是同一引擎的整段贪心，避开跨 ORT 构建的浮点差。
@MainActor
final class StreamingRecognitionTests: XCTestCase {
    private static let chunkSamples = 3200

    func testChunkedSessionPreviewAndFinalMatchWholeRecognition() async throws {
        let (engine, samples, replacer, greedy) = try loadFixture()
        let replaced = replacer.apply(greedy)
        XCTAssertNotEqual(replaced, greedy, "词汇替换应改写识别文本，否则没有覆盖替换层")

        let session = LocalASRSession(
            asrQueue: DispatchQueue(label: "test.streaming.session.\(UUID().uuidString)"),
            engineAccessor: { engine },
            llmCorrector: nil,
            vocabulary: replacer
        )
        var partials: [String] = []
        var finalText: String?
        session.onPartial = { if !$0.isEmpty { partials.append($0) } }
        session.onFinal = { finalText = $0 }

        for chunk in Self.chunks(samples) {
            session.sendAudio(chunk)
        }
        await poll { !partials.isEmpty }
        XCTAssertFalse(partials.isEmpty, "分块送入后应至少出现一次预览")

        session.finalize(timeout: 120)
        await poll { finalText != nil }
        XCTAssertEqual(finalText, replaced, "终稿应是同一引擎整段贪心再经过词汇替换的结果")
        XCTAssertEqual(
            OutputFormatter.formatForOutput(finalText ?? "", vocabulary: replacer),
            OutputFormatter.formatForOutput(replaced, vocabulary: replacer)
        )
        session.close()
    }

    func testControllerInsertsFormattedTextFromRealSession() async throws {
        let (engine, samples, replacer, greedy) = try loadFixture()
        let replaced = replacer.apply(greedy)
        let expected = OutputFormatter.formatForOutput(replaced, vocabulary: replacer)

        let asr = ASRService(
            modelLocate: { _ in ModelLocator.locate(explicitDir: "") },
            engineFactory: { _, _, _ in engine }
        )
        await asr.preload()
        guard asr.state == .ready else {
            XCTFail("预加载后引擎应为就绪，实际 \(asr.state)")
            return
        }

        let hotkey = PipeHotkey()
        let audio = PipeAudio()
        let insertion = PipeInsertion()
        let controller = VoiceTyperController(
            config: AppConfig(vocabulary: VocabularyConfig(entries: [
                VocabularyEntry(term: "VT", aliases: [String(greedy.prefix(2))]),
            ])),
            asrService: asr,
            hotkeyService: hotkey,
            audioCaptureService: audio,
            textInsertionService: insertion,
            focusInspector: OpenFocus(),
            finalizeWatchdogTimeout: { _ in 120 },
            releaseTailCapture: 0,
            silenceProbeDelays: [],
            physicalHotkeyFlags: { 0x800000 },
            stuckKeyPollInterval: 60
        )
        var previews: [String] = []
        controller.onEvent = { event in
            if case .preview(let text) = event, !text.isEmpty { previews.append(text) }
        }
        try controller.start()

        hotkey.onPress?()
        try await Task.sleep(nanoseconds: 50_000_000)
        for chunk in Self.chunks(samples) {
            audio.onChunk?(chunk)
        }
        // onChunk 再投递回主队列；先排空这些块，再等预览，避免松键时音频还在队列里被终稿丢弃。
        try await Task.sleep(nanoseconds: 500_000_000)
        await poll { !previews.isEmpty }
        XCTAssertFalse(previews.isEmpty, "录音中应至少收到一次格式化预览")

        hotkey.onRelease?()
        await poll { !insertion.inserted.isEmpty }
        XCTAssertEqual(insertion.inserted, [expected])
        controller.stop()
    }

    private func loadFixture() throws -> (
        SenseVoiceEngine, [Float], VocabularyReplacer, String
    ) {
        let bundle = try TestRequirements.requireModel(
            ModelLocator.locate(explicitDir: ""),
            "本机未找到 SenseVoice 模型"
        )
        let wavURL = try XCTUnwrap(
            Bundle(for: Self.self).url(forResource: "speech_zh_en_mixed", withExtension: "wav"),
            "缺少语音夹具 speech_zh_en_mixed.wav"
        )
        let (samples, sampleRate) = try WavLoader.loadMonoFloat32(wavURL)
        XCTAssertEqual(sampleRate, 16000)
        XCTAssertGreaterThan(samples.count, Self.chunkSamples)

        let engine = try SenseVoiceEngine(bundle: bundle, language: .auto, threads: 4)
        let greedy = try engine.recognize(samples)
        XCTAssertGreaterThanOrEqual(greedy.count, 2, "夹具识别结果过短，无法构造替换别名")
        let replacer = VocabularyReplacer(VocabularyConfig(entries: [
            VocabularyEntry(term: "VT", aliases: [String(greedy.prefix(2))]),
        ]))
        return (engine, samples, replacer, greedy)
    }

    private static func chunks(_ samples: [Float]) -> [[Float]] {
        var offset = 0
        var pieces: [[Float]] = []
        while offset < samples.count {
            let end = min(offset + chunkSamples, samples.count)
            pieces.append(Array(samples[offset..<end]))
            offset = end
        }
        return pieces
    }

    private func poll(timeout: TimeInterval = 180, _ condition: () -> Bool) async {
        let deadline = Date().addingTimeInterval(timeout)
        while !condition(), Date() < deadline {
            try? await Task.sleep(nanoseconds: 20_000_000)
        }
    }

    private final class OpenFocus: FocusInspecting {
        func isFocusedElementSecure() -> Bool { false }
    }

    private final class PipeHotkey: HotkeyListening {
        var onPress: (() -> Void)?
        var onRelease: (() -> Void)?
        var onCancel: (() -> Void)?
        var onGestureCancelled: (() -> Void)?
        var acceptsCancelWhenInactive = false
        func start(with hotkey: HotkeyConfig) throws {}
        func stop() { acceptsCancelWhenInactive = false }
        func resetActiveState() {}
    }

    private final class PipeAudio: AudioCapturing {
        var onChunk: (@Sendable ([Float]) -> Void)?
        var onTailChunk: (@Sendable ([Float]) -> Void)?
        var onLevel: ((Float) -> Void)?
        var onDeviceChanged: (() -> Void)?
        var activeInputDevice: ActiveInputDevice? { nil }
        func start(inputPolicy: AudioInputPolicy) throws {}
        func stop() { onTailChunk?([]) }
        func stopWithoutResult() {}
    }

    private final class PipeInsertion: TextInserting {
        private(set) var inserted: [String] = []
        func insert(text: String, expectedFrontmostPID: pid_t?) -> TextInsertionResult {
            inserted.append(text)
            return .inserted(.accessibility)
        }
        func copyToClipboard(text: String) -> Bool { true }
        func verifyLastInsertion(_ completion: @escaping (InsertionVerification?) -> Void) { completion(nil) }
        func prepareForInsert() -> UInt64? { nil }
        func discardPreparedBackup() {}
    }
}
