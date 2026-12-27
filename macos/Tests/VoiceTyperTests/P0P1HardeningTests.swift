import AppKit
import Foundation
import XCTest
@testable import VoiceTyper

/// 体验与可靠性加固专项回归测试：
/// 覆盖纯算法抗噪 VAD、跨段英文拼接、LLM 校对鲁棒性、声学备选增强、Fn 干净手势过滤、
/// 文本插入快速路径/超时判定、更新校验、设置页草稿脏检测与串行保存、HUD 无障碍与 120Hz 波形平滑。
final class P0P1HardeningTests: XCTestCase {

    // MARK: - 纯算法抗噪语音活动检测

    func testAdaptiveVoiceDetectorAdaptsToSteadyNoiseAndRejectsSingleKeyClick() {
        var detector = AdaptiveVoiceDetector()
        let steadyNoise = [Float](repeating: 0.01, count: 3_200) // 200ms 稳态空调底噪

        _ = detector.containsSpeech(steadyNoise)
        _ = detector.containsSpeech(steadyNoise)
        XCTAssertFalse(detector.containsSpeech(steadyNoise), "持续稳态底噪适应后应回落为静默")
        XCTAssertGreaterThan(detector.effectiveThreshold, 0.01)

        // 真正人声必须准确检出。
        let speech = [Float](repeating: 0.08, count: 3_200)
        XCTAssertTrue(detector.containsSpeech(speech))

        // 静默期孤立单发机械键盘敲击（单子窗极高波峰因数 >> 6.5）应被忽略。
        var keyClick = [Float](repeating: 0, count: 3_200)
        keyClick[100] = 0.60
        keyClick[101] = -0.50
        XCTAssertFalse(detector.containsSpeech(keyClick), "孤立高波峰因数脉冲应视为按键敲击忽略")

        // 连续两个子窗均有爆破能量时保守放行，避免误杀短促爆破音。
        var doubleBurst = [Float](repeating: 0, count: 3_200)
        doubleBurst[100] = 0.60
        doubleBurst[900] = 0.60
        XCTAssertTrue(detector.containsSpeech(doubleBurst))
    }

    func testAdaptiveVoiceDetectorPreservesSoftTailSyllable() {
        var detector = AdaptiveVoiceDetector()
        var chunk = [Float](repeating: 0, count: 3_200)
        for i in 0..<800 { chunk[i] = 0.006 }
        XCTAssertTrue(detector.containsSpeech(chunk), "50ms 子窗轻声尾音不应被静音稀释")
    }

    // MARK: - 预览英文跨段拼接

    func testRecognitionBufferJoinSegmentTextsOnlySpacesASCIIBoundaries() {
        XCTAssertEqual(RecognitionBuffer.joinSegmentTexts("hello", "world"), "hello world")
        XCTAssertEqual(RecognitionBuffer.joinSegmentTexts("Hello,", "world"), "Hello, world")
        XCTAssertEqual(RecognitionBuffer.joinSegmentTexts("Done.", "Next"), "Done. Next")
        XCTAssertEqual(RecognitionBuffer.joinSegmentTexts("第一句。", "第二句"), "第一句。第二句")
        XCTAssertEqual(RecognitionBuffer.joinSegmentTexts("你好", "world"), "你好world")
        XCTAssertEqual(RecognitionBuffer.joinSegmentTexts("", "hello"), "hello")
        XCTAssertEqual(RecognitionBuffer.joinSegmentTexts("hello", ""), "hello")
    }

    // MARK: - LLM 校对鲁棒性

    func testEffectiveTimeoutScalesWithTextLengthAndRespectsLargerUserConfig() {
        XCTAssertEqual(LLMCorrector.effectiveTimeout(for: "短句", configuredTimeout: 5.0), 5.0, accuracy: 1e-6)
        XCTAssertEqual(
            LLMCorrector.effectiveTimeout(for: String(repeating: "字", count: 200), configuredTimeout: 5.0),
            14.0,
            accuracy: 1e-6
        )
        XCTAssertEqual(
            LLMCorrector.effectiveTimeout(for: String(repeating: "字", count: 1000), configuredTimeout: 5.0),
            25.0,
            accuracy: 1e-6
        )
        XCTAssertEqual(
            LLMCorrector.effectiveTimeout(for: String(repeating: "字", count: 1000), configuredTimeout: 40.0),
            40.0,
            accuracy: 1e-6
        )
    }

    func testGlossarySanitizesAngleBracketsAndNewlines() {
        let msg = LLMCorrector.userMessage("测试", glossary: ["Vector<float>\nInject", "VoiceTyper"])
        XCTAssertTrue(msg.contains("<glossary>Vector＜float＞ Inject、VoiceTyper</glossary>"))
        XCTAssertFalse(msg.contains("Vector<float>"))
    }

    func testLLMCorrectorStripsThinkBlockAndFallsBackOnUnclosedOrAbnormalLength() async {
        final class StubProtocol: URLProtocol, @unchecked Sendable {
            private static let lock = NSLock()
            nonisolated(unsafe) static var handler: ((URLRequest) throws -> (HTTPURLResponse, Data))?

            override class func canInit(with request: URLRequest) -> Bool { true }
            override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
            override func startLoading() {
                Self.lock.lock()
                let handler = Self.handler
                Self.lock.unlock()
                guard let handler else { return }
                do {
                    let (response, data) = try handler(request)
                    client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
                    client?.urlProtocol(self, didLoad: data)
                    client?.urlProtocolDidFinishLoading(self)
                } catch {
                    client?.urlProtocol(self, didFailWithError: error)
                }
            }
            override func stopLoading() {}
        }

        final class InMemoryCapStore: LLMCapabilityStoring, @unchecked Sendable {
            private let lock = NSLock()
            private var unsupported: Set<String> = []
            func isThinkingParameterUnsupported(fingerprint: String) -> Bool {
                lock.lock(); defer { lock.unlock() }
                return unsupported.contains(fingerprint)
            }
            func setThinkingParameterUnsupported(_ isUnsupported: Bool, fingerprint: String) {
                lock.lock(); defer { lock.unlock() }
                if isUnsupported { unsupported.insert(fingerprint) } else { unsupported.remove(fingerprint) }
            }
        }

        let sessionConfig = URLSessionConfiguration.ephemeral
        sessionConfig.protocolClasses = [StubProtocol.self]
        let session = URLSession(configuration: sessionConfig)
        let url = URL(string: "https://example.invalid/v1/chat/completions")!
        let llmConfig = LLMCorrector.Config(
            chatCompletionsURL: url, apiKey: "k", model: "m", temperature: 0, maxTokens: 800, timeout: 5
        )
        let capStore = InMemoryCapStore()
        let corrector = LLMCorrector(config: llmConfig, urlSession: session, capabilityStore: capStore)

        func makeResponse(_ code: Int, _ json: String) -> (HTTPURLResponse, Data) {
            (
                HTTPURLResponse(url: url, statusCode: code, httpVersion: nil, headerFields: nil)!,
                Data(json.utf8)
            )
        }

        func isFellBack(_ outcome: LLMCorrector.CorrectionOutcome) -> Bool {
            if case .fellBack = outcome { return true }
            return false
        }

        // 1. 剥离 <think>...</think>
        StubProtocol.handler = { _ in
            makeResponse(200, #"{"choices":[{"message":{"content":"<think>先想一下</think>\n你好世界。"},"finish_reason":"stop"}]}"#)
        }
        let stripped = await corrector.correct("你好世界")
        XCTAssertFalse(isFellBack(stripped))
        XCTAssertEqual(stripped.text, "你好世界。")

        // 2. 未闭合 <think 回落原文
        StubProtocol.handler = { _ in
            makeResponse(200, #"{"choices":[{"message":{"content":"<think>半截思考"},"finish_reason":"stop"}]}"#)
        }
        let leaked = await corrector.correct("你好世界")
        XCTAssertTrue(isFellBack(leaked))
        XCTAssertEqual(leaked.text, "你好世界")

        // 3. 长度比熔断（过长对话回答与严重吞字）
        let longInput = "今天天气怎么样请问需要带伞吗"
        StubProtocol.handler = { _ in
            let runaway = String(repeating: "答", count: 120)
            return makeResponse(200, "{\"choices\":[{\"message\":{\"content\":\"\(runaway)\"},\"finish_reason\":\"stop\"}]}")
        }
        let chatty = await corrector.correct(longInput)
        XCTAssertTrue(isFellBack(chatty))
        XCTAssertEqual(chatty.text, longInput)

        StubProtocol.handler = { _ in
            makeResponse(200, #"{"choices":[{"message":{"content":"嗯"},"finish_reason":"stop"}]}"#)
        }
        let truncated = await corrector.correct(longInput)
        XCTAssertTrue(isFellBack(truncated))
        XCTAssertEqual(truncated.text, longInput)

        // 4. 422 extra_forbidden（正文不含 thinking 字样）也能触发降级重试并缓存
        final class Counter: @unchecked Sendable {
            private let lock = NSLock()
            var count = 0
            func inc() -> Int { lock.lock(); defer { lock.unlock() }; count += 1; return count }
        }
        let counter = Counter()
        StubProtocol.handler = { _ in
            if counter.inc() == 1 {
                return makeResponse(422, #"{"detail":[{"type":"extra_forbidden","msg":"Extra inputs are not permitted"}]}"#)
            }
            return makeResponse(200, #"{"choices":[{"message":{"content":"好的。"},"finish_reason":"stop"}]}"#)
        }
        let report = await corrector.correctWithReport("好的")
        XCTAssertFalse(isFellBack(report.outcome))
        XCTAssertEqual(report.outcome.text, "好的。")
        XCTAssertEqual(report.thinkingParameter, .rejectedThenOmitted)
        XCTAssertEqual(counter.count, 2)
    }

    // MARK: - 声学备选增强（ASCII 连接符 + 高置信度锚点 + 压缩 forcedAlign）

    func testAcousticHintExtractorMergesASCIIConnectorsAndPrioritizesHighConfidenceAnchor() {
        // 词表：0=blank, 1="▁GPT", 2="-", 3="4o", 4="40", 5=".", 6="甲", 7="乙", 8="丙", 9="丁"
        let tokens = ["<blank>", "▁GPT", "-", "4o", "40", ".", "甲", "乙", "丙", "丁"]
        let meta = AcousticHintExtractor.TokenMetadata(tokens: tokens)
        let vocabSize = tokens.count

        // 场景 A：GPT-4o. → 连接符 `-` 被归并入 `GPT-4o`，句尾 `.` 不被吞入。
        let framesA = 4
        var logitsA = [Float](repeating: -10, count: framesA * vocabSize)
        func set(_ buf: inout [Float], frame: Int, id: Int, val: Float) {
            buf[frame * vocabSize + id] = val
        }
        set(&logitsA, frame: 0, id: 1, val: 5.0)
        set(&logitsA, frame: 1, id: 2, val: 5.0)
        set(&logitsA, frame: 2, id: 3, val: 5.0)
        set(&logitsA, frame: 2, id: 4, val: 4.5) // 4o vs 40 低置信度
        set(&logitsA, frame: 3, id: 5, val: 5.0)

        let alignedA = [
            AlignedToken(id: 1, peakFrame: 0, protectedByHotword: false),
            AlignedToken(id: 2, peakFrame: 1, protectedByHotword: false),
            AlignedToken(id: 3, peakFrame: 2, protectedByHotword: false),
            AlignedToken(id: 5, peakFrame: 3, protectedByHotword: false),
        ]
        let hintsA = logitsA.withUnsafeBufferPointer { buf in
            AcousticHintExtractor.extract(
                logits: buf.baseAddress!,
                numFrames: framesA,
                vocabSize: vocabSize,
                aligned: alignedA,
                fullText: "GPT-4o.",
                metadata: meta
            )
        }
        XCTAssertEqual(hintsA.count, 1)
        XCTAssertEqual(hintsA[0].surface, "GPT-4o")
        XCTAssertEqual(hintsA[0].alternatives, ["GPT-40"])

        // 场景 B：压缩 backptr forcedAlign 正确对齐并跳过首部特殊帧。
        let graph = ContextGraph(sequences: [[6, 7]], perTokenBias: 1.0, maxScoredDepth: 4)
        let framesB = 4
        var logitsB = [Float](repeating: -8, count: framesB * vocabSize)
        set(&logitsB, frame: 0, id: 0, val: 2.0)
        set(&logitsB, frame: 1, id: 6, val: 4.0)
        set(&logitsB, frame: 2, id: 0, val: 2.0)
        set(&logitsB, frame: 3, id: 7, val: 4.5)
        let alignedB = logitsB.withUnsafeBufferPointer { buf in
            AcousticHintExtractor.forcedAlign(
                logits: buf.baseAddress!,
                numFrames: framesB,
                vocabSize: vocabSize,
                tokens: [6, 7],
                tokenStrings: tokens,
                graph: graph
            )
        }
        XCTAssertEqual(alignedB?.map(\.peakFrame), [1, 3])
    }

    // MARK: - Fn 干净手势过滤与 AppConfig 容错及 HIG 展示

    func testFnCombinationCancelsGestureInsteadOfTriggeringDictation() {
        var filter = HotkeyEventFilter(hotkey: HotkeyConfig(modifiers: [], key: "fn", mode: .hold))
        let fnMask = CGEventFlags.maskSecondaryFn.rawValue

        // 按下 Fn → 启动录音
        let press = filter.handle(.flagsChanged(keyCode: 63, flags: fnMask), acceptsCancelWhenInactive: false)
        XCTAssertEqual(press.actions, [.press])

        // 按住 Fn 期间按 Delete（Fn+Delete 前向删除）→ 立即作废本次手势，不吞键
        let del = filter.handle(.keyDown(keyCode: 51, flags: fnMask, isRepeat: false), acceptsCancelWhenInactive: false)
        XCTAssertEqual(del.actions, [.gestureCancelled])
        XCTAssertFalse(del.consume)

        // 松开 Fn → 不应再发 .release
        let release = filter.handle(.flagsChanged(keyCode: 63, flags: 0), acceptsCancelWhenInactive: false)
        XCTAssertTrue(release.actions.isEmpty)

        // 随后干净地按住并松开 Fn → 恢复正常工作
        let cleanPress = filter.handle(.flagsChanged(keyCode: 63, flags: fnMask), acceptsCancelWhenInactive: false)
        XCTAssertEqual(cleanPress.actions, [.press])
        let cleanRelease = filter.handle(.flagsChanged(keyCode: 63, flags: 0), acceptsCancelWhenInactive: false)
        XCTAssertEqual(cleanRelease.actions, [.release])
    }

    func testAppConfigLossyDecodePreservesHealthyFieldsAndUsesHIGSymbols() throws {
        // `llm.timeout` 类型损坏，但其余字段（hotkey / ui / vocabulary）应完整保留而非整份回落默认。
        let brokenYAML = """
        hotkey:
          modifiers:
            - ctrl
            - option
          key: space
          mode: toggle
        llm:
          enabled: true
          base_url: "https://api.example.com/v1"
          timeout: "not-a-number"
        ui:
          opacity: 0.72
          hud_position: bottom_right
        """
        let tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("voicetyper-lossy-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }
        let store = ConfigStore(baseDirectoryOverride: tempDir)
        try FileManager.default.createDirectory(at: store.configDirectoryURL, withIntermediateDirectories: true)
        try brokenYAML.write(to: store.configURL, atomically: true, encoding: .utf8)

        let loaded = try store.loadOrCreate()
        XCTAssertFalse(store.lastLoadFellBackToDefaults)
        XCTAssertEqual(loaded.hotkey.mode, .toggle)
        XCTAssertEqual(loaded.hotkey.displayString, "⌃⌥Space")
        XCTAssertEqual(loaded.ui.opacity, 0.72, accuracy: 1e-6)
        XCTAssertEqual(loaded.ui.hudPosition, .bottomRight)
        XCTAssertTrue(loaded.llm.enabled)
        XCTAssertEqual(loaded.llm.timeout, 5.0, accuracy: 1e-6)
    }

    // MARK: - 文本插入快速路径/超时判定、更新校验、校对日志无副作用清空

    func testTextInsertionFastPathAndCannotCompleteTimeoutClassification() {
        XCTAssertTrue(TextInsertionService.isPastePreferredBundleID("com.google.Chrome"))
        XCTAssertTrue(TextInsertionService.isPastePreferredBundleID("com.microsoft.VSCode"))
        XCTAssertTrue(TextInsertionService.isPastePreferredBundleID("com.jetbrains.intellij"))
        XCTAssertTrue(TextInsertionService.isPastePreferredBundleID("com.tencent.xinWeChat"))
        XCTAssertFalse(TextInsertionService.isPastePreferredBundleID("com.apple.TextEdit"))
        XCTAssertFalse(TextInsertionService.isPastePreferredBundleID(nil))

        // 瞬时 10ms 拒绝不属于超时（可安全回退粘贴）；耗时 >= 0.6 * timeout 才判为 unconfirmed。
        XCTAssertFalse(TextInsertionService.isCannotCompleteTimeout(elapsedSeconds: 0.01, timeout: 1.5))
        XCTAssertTrue(TextInsertionService.isCannotCompleteTimeout(elapsedSeconds: 1.10, timeout: 1.5))
    }

    func testUpdateCheckerValidatesHostAndComparesPrereleaseVersions() {
        XCTAssertNotNil(UpdateChecker.validatedReleaseURL(URL(string: "https://github.com/oyasmi/voice-typer/releases/tag/v3.6.7")))
        XCTAssertNil(UpdateChecker.validatedReleaseURL(URL(string: "https://github.com/owner/repo/releases/tag/v3.6.7")))
        XCTAssertNil(UpdateChecker.validatedReleaseURL(URL(string: "https://user@github.com/oyasmi/voice-typer/releases/tag/v3.6.7")))
        XCTAssertNil(UpdateChecker.validatedReleaseURL(URL(string: "https://evil.example.com/releases")))
        XCTAssertNil(UpdateChecker.validatedReleaseURL(URL(string: "http://github.com/oyasmi/voice-typer/releases")))

        XCTAssertEqual(UpdateChecker.compareVersionStrings("3.6.7", "3.6.7-beta.1"), .orderedDescending)
        XCTAssertEqual(UpdateChecker.compareVersionStrings("3.6.7-rc.1", "3.6.7-beta.2"), .orderedDescending)
        XCTAssertEqual(UpdateChecker.compareVersionStrings("v3.6.7", "3.6.7"), .orderedSame)
    }

    // MARK: - HUD 单次排版、无障碍映射与 120Hz 帧率无关平滑

    @MainActor
    func testHUDFitPreviewWithCaretMatchesLegacyAndSupportsAccessibilityOpacity() {
        let width: CGFloat = 380
        let sample = "今天下午三点在会议室讨论 VoiceTyper 架构设计方案"
        let unified = RecordingHUDController.fitPreviewWithCaret(sample, hudWidth: width)
        let legacy = RecordingHUDController.fitPreview(sample, hudWidth: width)
        let legacyCaret = RecordingHUDController.previewCaretFrame(
            for: legacy.text,
            hudWidth: width,
            clipHeight: RecordingHUDController.previewHeight(lineCount: legacy.lineCount)
        )

        XCTAssertEqual(unified.text, legacy.text)
        XCTAssertEqual(unified.lineCount, legacy.lineCount)
        XCTAssertEqual(unified.didScroll, legacy.didScroll)
        XCTAssertNotNil(unified.caretFrame)
        if let u = unified.caretFrame, let l = legacyCaret {
            XCTAssertEqual(u.minX, l.minX, accuracy: 0.5)
            XCTAssertEqual(u.minY, l.minY, accuracy: 0.5)
        }

        // 降低透明度与增强对比度映射
        let reduced = RecordingHUDController.opacityLayers(for: 0.4, reduceTransparency: true, increaseContrast: false)
        XCTAssertEqual(reduced.effectAlpha, 1.0, accuracy: 1e-6)
        XCTAssertGreaterThanOrEqual(reduced.dimOpacity, 0.90)

        let highContrast = RecordingHUDController.opacityLayers(for: 0.4, reduceTransparency: false, increaseContrast: true)
        XCTAssertGreaterThanOrEqual(highContrast.dimOpacity, 0.75)
    }

    func testRollingWaveformFrameRateIndependenceBetween60HzAnd120Hz() {
        var model60 = RollingWaveformModel()
        var model120 = RollingWaveformModel()
        model60.reset(to: .listening, now: 0)
        model120.reset(to: .listening, now: 0)
        model60.ingestLevel(0.25)
        model120.ingestLevel(0.25)

        // 先走一拍让中心能量进入 ringLevels[0]
        let t0 = RollingWaveformModel.rippleStepInterval
        _ = model60.step(dt: 1.0 / 60.0, now: t0, reduceMotion: false)
        _ = model120.step(dt: 1.0 / 120.0, now: t0, reduceMotion: false)
        _ = model120.step(dt: 1.0 / 120.0, now: t0 + 1.0 / 120.0, reduceMotion: false)

        // 接下来 1 帧 60Hz（1/60s）对比 2 帧 120Hz（2 × 1/120s），中心柱收敛高度应几乎一致。
        let h60 = model60.step(dt: 1.0 / 60.0, now: t0 + 1.0 / 60.0, reduceMotion: false)
        _ = model120.step(dt: 1.0 / 120.0, now: t0 + 1.0 / 60.0 + 1.0 / 120.0, reduceMotion: false)
        let h120 = model120.step(dt: 1.0 / 120.0, now: t0 + 2.0 / 60.0, reduceMotion: false)

        XCTAssertEqual(h60[4], h120[4], accuracy: 0.35, "120Hz 阻尼速度不应快于 60Hz 一倍")
    }

    // MARK: - 设置页草稿脏检测、预设、串行保存与词汇导入导出

    @MainActor
    func testSettingsViewModelDirtyDraftPresetsSerializedSavesAndVocabularyIO() async {
        let vm = SettingsViewModel()
        var savedConfigs: [AppConfig] = []
        vm.onSaveConfig = { config in
            // 轻微异步延迟模拟磁盘落盘，验证连点两次不会互相覆盖。
            try? await Task.sleep(nanoseconds: 25_000_000)
            savedConfigs.append(config)
        }

        XCTAssertFalse(vm.isLLMDraftDirty)
        vm.applyLLMPreset(.deepSeek)
        XCTAssertTrue(vm.llmEnabled)
        XCTAssertEqual(vm.llmBaseURL, "https://api.deepseek.com/v1")
        XCTAssertEqual(vm.llmModel, "deepseek-chat")
        XCTAssertTrue(vm.isLLMDraftDirty)

        vm.discardLLMDraft()
        XCTAssertFalse(vm.isLLMDraftDirty)
        XCTAssertFalse(vm.llmEnabled)

        // 快速连续提交两个不同配置项：后一个必须继承前一个的改动，不能互相覆盖。
        vm.hudOpacity = 0.70
        vm.commitHUDOpacity()
        vm.hudPosition = .bottomRight
        vm.commitHUDPosition()
        let deadline = Date().addingTimeInterval(2.0)
        while savedConfigs.count < 2, Date() < deadline {
            try? await Task.sleep(nanoseconds: 20_000_000)
        }

        XCTAssertEqual(savedConfigs.count, 2)
        XCTAssertEqual(savedConfigs.last?.ui.opacity ?? 0, 0.70, accuracy: 1e-6)
        XCTAssertEqual(savedConfigs.last?.ui.hudPosition, .bottomRight)

        // 词汇导入、筛选与导出往返。
        let summary = vm.importVocabulary(fromText: """
        # 注释行
        VoiceTyper, 语音打字机
        SenseVoice, 森斯语音
        VoiceTyper, 语音输入
        """)
        XCTAssertEqual(summary.added, 2)
        XCTAssertEqual(summary.merged, 1)

        vm.vocabularySearchQuery = "sense"
        XCTAssertEqual(vm.filteredVocabularyRows.count, 1)
        XCTAssertEqual(vm.filteredVocabularyRows.first?.term, "SenseVoice")

        let exported = vm.exportVocabularyText()
        XCTAssertTrue(exported.contains("VoiceTyper, 语音打字机, 语音输入"))
        XCTAssertTrue(exported.contains("SenseVoice, 森斯语音"))
    }
}
