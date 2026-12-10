import XCTest
@testable import VoiceTyper

/// 覆盖 `REWRITE_MODE_PLAN.md §3.3` 全部 12 条控制器核心路径与 INV-2 故障安全不变量。
@MainActor
final class RewriteControllerTests: XCTestCase {
    // MARK: - 测试替身

    private final class FakeDualHotkeyService: HotkeyListening {
        var onPress: (() -> Void)?
        var onRelease: (() -> Void)?
        var onCancel: (() -> Void)?
        var onGestureCancelled: (() -> Void)?
        var onSlotPress: ((HotkeySlot) -> Void)?
        var onSlotRelease: ((HotkeySlot) -> Void)?
        var onSlotGestureCancelled: ((HotkeySlot) -> Void)?
        var acceptsCancelWhenInactive = false
        private(set) var startedPrimary: HotkeyConfig?
        private(set) var startedSecondary: HotkeyConfig?
        private(set) var stopCount = 0

        func start(with hotkey: HotkeyConfig) throws {
            startedPrimary = hotkey
        }

        func start(primary: HotkeyConfig, secondary: HotkeyConfig?) throws {
            startedPrimary = primary
            startedSecondary = secondary
        }

        func stop() {
            stopCount += 1
            acceptsCancelWhenInactive = false
        }

        func resetActiveState() {}

        func press(_ slot: HotkeySlot) {
            onSlotPress?(slot)
        }

        func release(_ slot: HotkeySlot) {
            onSlotRelease?(slot)
        }

        func cancel() {
            onCancel?()
        }

        func cancelGesture(_ slot: HotkeySlot) {
            onSlotGestureCancelled?(slot)
        }
    }

    private final class FakeAudioCaptureService: AudioCapturing {
        var onChunk: (@Sendable ([Float]) -> Void)?
        var onTailChunk: (@Sendable ([Float]) -> Void)?
        var onLevel: ((Float) -> Void)?
        var onDeviceChanged: (() -> Void)?
        var activeInputDevice: ActiveInputDevice?
        private(set) var startCallCount = 0
        private(set) var stopCallCount = 0
        private(set) var stopWithoutResultCallCount = 0

        func start(inputPolicy: AudioInputPolicy) throws {
            startCallCount += 1
        }

        func stop() {
            stopCallCount += 1
            onTailChunk?([])
        }

        func stopWithoutResult() {
            stopWithoutResultCallCount += 1
        }
    }

    private final class FakeTextInsertionService: TextInserting {
        private(set) var insertedTexts: [String] = []
        private(set) var replacedTexts: [String] = []
        private(set) var copiedTexts: [String] = []
        private(set) var temporaryCopies: [(text: String, restoreAfter: TimeInterval)] = []
        private(set) var deferredTemporaryCopyFlags: [Bool] = []
        private(set) var scheduledDeferredRestoreDelays: [TimeInterval] = []
        var insertResult: TextInsertionResult = .inserted(.accessibility)
        var replaceResult: TextInsertionResult = .inserted(.paste)

        func insert(text: String, expectedFrontmostPID: pid_t?) -> TextInsertionResult {
            insertedTexts.append(text)
            return insertResult
        }

        func replaceSelection(text: String, expectedFrontmostPID: pid_t?) -> TextInsertionResult {
            replacedTexts.append(text)
            return replaceResult
        }

        func copyToClipboard(text: String) {
            copiedTexts.append(text)
        }

        @discardableResult
        func copyTemporarilyToClipboard(text: String, restoreAfter: TimeInterval) -> Bool {
            temporaryCopies.append((text, restoreAfter))
            return true
        }

        @discardableResult
        func copyTemporarilyToClipboard(
            text: String,
            restoreAfter: TimeInterval,
            deferRestoreUntilDismiss: Bool
        ) -> Bool {
            temporaryCopies.append((text, restoreAfter))
            deferredTemporaryCopyFlags.append(deferRestoreUntilDismiss)
            return true
        }

        func scheduleDeferredClipboardRestore(after delay: TimeInterval) {
            scheduledDeferredRestoreDelays.append(delay)
        }
    }

    private final class FakeSelectionCaptureService: SelectionCapturing {
        private(set) var syncL1Calls = 0
        private(set) var asyncCaptureCalls = 0
        var syncL1Result: SelectionCaptureResult = .none
        var asyncResult: SelectionCaptureResult = .none
        var shouldFallbackInSharedMode = false
        var selectionStillPresent = true
        /// 为 true 时异步捕获暂停，待测试手动恢复（用于覆盖路径 #12）。
        var deferAsyncContinuation = false
        private var pendingContinuation: CheckedContinuation<SelectionCaptureResult, Never>?

        func captureSyncL1(maxChars: Int) -> SelectionCaptureResult {
            syncL1Calls += 1
            return syncL1Result
        }

        func shouldFallbackToClipboardInSharedMode(after l1Result: SelectionCaptureResult) -> Bool {
            shouldFallbackInSharedMode
        }

        func capture(allowClipboardFallback: Bool, maxChars: Int) async -> SelectionCaptureResult {
            asyncCaptureCalls += 1
            if deferAsyncContinuation {
                return await withCheckedContinuation { continuation in
                    self.pendingContinuation = continuation
                }
            }
            return asyncResult
        }

        func completeDeferredCapture(with result: SelectionCaptureResult) {
            let cont = pendingContinuation
            pendingContinuation = nil
            cont?.resume(returning: result)
        }

        func isSelectionStillPresent(for context: SelectionContext) -> Bool {
            selectionStillPresent
        }
    }

    private final class FakeFocusInspector: FocusInspecting {
        var isSecure = false
        func isFocusedElementSecure() -> Bool { isSecure }
    }

    private final class ScriptedEngine: SenseVoiceRecognizing, @unchecked Sendable {
        private let lock = NSLock()
        private var text = ""

        func setText(_ value: String) {
            lock.lock()
            text = value
            lock.unlock()
        }

        func recognize(_ samples: [Float]) throws -> String {
            lock.lock()
            defer { lock.unlock() }
            return text
        }
    }

    private actor FakeRewriter: RewriteExecuting {
        private(set) var rewriteCalls: [(selected: String, instruction: String, glossary: [String], scene: AppSceneCategory, isReadOnly: Bool)] = []
        private(set) var generateCalls: [(instruction: String, glossary: [String], scene: AppSceneCategory)] = []
        var outcome: RewriteOutcome = .succeeded(text: "rewritten", usage: nil, retriedWithoutThinking: false)
        var suspendUntilCancelled = false
        private var startedContinuation: CheckedContinuation<Void, Never>?

        nonisolated var sourceTag: DictationMetrics.RewriteSourceTag { .reuse }

        func setOutcome(_ newOutcome: RewriteOutcome) {
            outcome = newOutcome
        }

        func setSuspendUntilCancelled(_ value: Bool) {
            suspendUntilCancelled = value
        }

        func waitUntilStarted(minCalls: Int = 1) async {
            if rewriteCalls.count + generateCalls.count >= minCalls { return }
            await withCheckedContinuation { cont in
                startedContinuation = cont
            }
        }

        func rewrite(
            selectedText: String,
            instruction: String,
            glossary: [String],
            scene: AppSceneCategory,
            isReadOnly: Bool,
            onDelta: (@Sendable (String) -> Void)?
        ) async -> RewriteOutcome {
            rewriteCalls.append((selectedText, instruction, glossary, scene, isReadOnly))
            let waiter = startedContinuation
            startedContinuation = nil
            waiter?.resume()

            if suspendUntilCancelled {
                while !Task.isCancelled {
                    try? await Task.sleep(nanoseconds: 10_000_000)
                }
                return .failed(reason: .cancelled)
            }
            return outcome
        }

        func generate(
            instruction: String,
            glossary: [String],
            scene: AppSceneCategory,
            onDelta: (@Sendable (String) -> Void)?
        ) async -> RewriteOutcome {
            generateCalls.append((instruction, glossary, scene))
            let waiter = startedContinuation
            startedContinuation = nil
            waiter?.resume()

            if suspendUntilCancelled {
                while !Task.isCancelled {
                    try? await Task.sleep(nanoseconds: 10_000_000)
                }
                return .failed(reason: .cancelled)
            }
            return outcome
        }

        func callCounts() -> (rewrite: Int, generate: Int) {
            (rewriteCalls.count, generateCalls.count)
        }
    }

    private final class FakeIdleScheduler: IdleUnloadScheduling {
        func schedule(afterSeconds interval: TimeInterval, _ handler: @escaping @Sendable () -> Void) {}
        func cancel() {}
    }

    private final class FakeClock: @unchecked Sendable {
        private let lock = NSLock()
        private var nanos: UInt64 = 1_000_000_000

        func advance(ms: UInt64) {
            lock.lock()
            nanos += ms * 1_000_000
            lock.unlock()
        }

        var clock: MonotonicClock {
            { [self] in
                lock.lock()
                defer { lock.unlock() }
                return nanos
            }
        }
    }

    // MARK: - 夹具装配

    private struct Harness {
        let controller: VoiceTyperController
        let hotkey: FakeDualHotkeyService
        let audio: FakeAudioCaptureService
        let insertion: FakeTextInsertionService
        let selection: FakeSelectionCaptureService
        let focus: FakeFocusInspector
        let engine: ScriptedEngine
        let rewriter: FakeRewriter
        let recorder: EventRecorder
        let clock: FakeClock
    }

    @MainActor
    private final class EventRecorder {
        var events: [VoiceTyperController.Event] = []
        var completions: [VoiceTyperController.Completion] = []
        var metrics: [DictationMetrics] = []
        var rejections: [(RewriteRouteDecision.RejectReason, String)] = []
        var historyRecorded: [(String, DictationHistory.Kind)] = []
        var rewritingStartedModes: [RewriteMode] = []

        func record(_ event: VoiceTyperController.Event) {
            events.append(event)
            switch event {
            case .finished(let completion):
                completions.append(completion)
            case .metrics(let m):
                metrics.append(m)
            case .rewriteRejected(let reason, let detail):
                rejections.append((reason, detail))
            case .resultAvailable(let text, let kind):
                historyRecorded.append((text, kind))
            case .rewritingStarted(let mode):
                rewritingStartedModes.append(mode)
            default:
                break
            }
        }
    }

    private func makeHarness(
        configure: (inout AppConfig) -> Void = { _ in },
        injectRewriter: Bool = true
    ) async throws -> Harness {
        var config = AppConfig()
        configure(&config)
        let engine = ScriptedEngine()
        let asr = ASRService(
            idleScheduler: FakeIdleScheduler(),
            modelLocate: { _ in
                let dummy = URL(fileURLWithPath: "/dev/null")
                return ModelBundle(
                    modelDir: dummy, onnxFileURL: dummy, tokensURL: dummy, cmvnURL: dummy,
                    quantized: true, fbankOptions: FbankOptions(), lfrM: 7, lfrN: 6
                )
            },
            engineFactory: { _, _, _ in engine }
        )
        asr.updateConfig(ASRConfig(language: .auto, threads: 0, modelDir: "", idleUnloadMinutes: 1))
        await asr.preload()

        let hotkey = FakeDualHotkeyService()
        let audio = FakeAudioCaptureService()
        let insertion = FakeTextInsertionService()
        let selection = FakeSelectionCaptureService()
        let focus = FakeFocusInspector()
        let rewriter = FakeRewriter()
        let recorder = EventRecorder()
        let fakeClock = FakeClock()

        let controller = VoiceTyperController(
            config: config,
            asrService: asr,
            hotkeyService: hotkey,
            audioCaptureService: audio,
            textInsertionService: insertion,
            selectionCaptureService: selection,
            focusInspector: focus,
            llmAPIKey: injectRewriter ? "sk-test" : "",
            rewriteAPIKey: injectRewriter ? "sk-rewrite" : "",
            llmRewriterOverride: injectRewriter ? rewriter : nil,
            releaseTailCapture: 0,
            now: fakeClock.clock
        )
        controller.onEvent = { recorder.record($0) }
        try controller.start()

        return Harness(
            controller: controller,
            hotkey: hotkey,
            audio: audio,
            insertion: insertion,
            selection: selection,
            focus: focus,
            engine: engine,
            rewriter: rewriter,
            recorder: recorder,
            clock: fakeClock
        )
    }

    /// 推送语音样本并推进假时钟（默认 500ms，超过 300ms 误触丢弃阈值）。
    private func feedSpeech(_ h: Harness, durationMs: UInt64 = 500) {
        let samplesCount = Int(durationMs * 16)
        h.audio.onChunk?(Array(repeating: 0.1 as Float, count: samplesCount))
        h.clock.advance(ms: durationMs)
    }

    private func waitForCondition(
        timeoutSeconds: TimeInterval = 2.0,
        _ predicate: @MainActor () -> Bool
    ) async {
        let deadline = Date().addingTimeInterval(timeoutSeconds)
        while !predicate(), Date() < deadline {
            try? await Task.sleep(nanoseconds: 10_000_000)
        }
    }

    // MARK: - Plan §3.3 12 条必测路径

    /// #1: rewrite.enabled == false 按主热键 → 0 次调用 SelectionCapturing，正常进入 .dictate
    func test01_DisabledRewriteNeverCallsSelectionCaptureAndDictatesNormally() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = false
        }
        h.engine.setText("你好世界")

        h.hotkey.press(.dictation)
        XCTAssertEqual(h.selection.syncL1Calls, 0)
        XCTAssertEqual(h.selection.asyncCaptureCalls, 0)
        XCTAssertEqual(h.controller.activeSessionIntent, .dictate)

        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { !h.recorder.completions.isEmpty }

        XCTAssertEqual(h.insertion.insertedTexts, ["你好世界"])
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)
        let counts = await h.rewriter.callCounts()
        XCTAssertEqual(counts.rewrite, 0)
    }

    /// #2: shared_hotkey + L1 无选区 → 平稳进入 .dictate（不提示「请先选中文本」）
    func test02_SharedHotkeyWithNoSelectionFallsBackSmoothlyToDictate() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .sharedHotkey
        }
        h.selection.syncL1Result = .none
        h.engine.setText("普通听写内容")

        h.hotkey.press(.dictation)
        XCTAssertEqual(h.selection.syncL1Calls, 1)
        XCTAssertEqual(h.selection.asyncCaptureCalls, 0)
        XCTAssertEqual(h.controller.activeSessionIntent, .dictate)
        XCTAssertTrue(h.recorder.rejections.isEmpty)

        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { !h.recorder.completions.isEmpty }

        XCTAssertEqual(h.insertion.insertedTexts, ["普通听写内容"])
        let counts = await h.rewriter.callCounts()
        XCTAssertEqual(counts.rewrite, 0)
    }

    /// #3: shared_hotkey + L1 有效选区 → 进入 .rewrite，走 replaceSelection（不经 OutputFormatter），记历史
    func test03_SharedHotkeyWithValidSelectionRewritesAndReplacesAtomically() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .sharedHotkey
        }
        let ctx = SelectionContext(text: "hello", source: .accessibility, frontmostPID: 123)
        h.selection.syncL1Result = .captured(ctx)
        h.engine.setText("改成中文注释")
        // 故意返回带「中文English」紧邻的结果，验证改写跳过 OutputFormatter（不被强插中英空格）
        await h.rewriter.setOutcome(.succeeded(text: "// 你好World", usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        XCTAssertEqual(h.controller.activeSessionIntent, .rewrite(ctx))

        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { !h.recorder.completions.isEmpty }

        let counts = await h.rewriter.callCounts()
        XCTAssertEqual(counts.rewrite, 1)
        XCTAssertEqual(h.recorder.rewritingStartedModes, [.rewrite])
        XCTAssertEqual(h.insertion.replacedTexts, ["// 你好World"], "改写结果必须跳过 OutputFormatter 并经 replaceSelection 写回")
        XCTAssertTrue(h.insertion.insertedTexts.isEmpty)
        XCTAssertEqual(h.recorder.historyRecorded.last?.0, "// 你好World")
        XCTAssertEqual(h.recorder.completions.last, .inserted(text: "// 你好World", note: nil))
    }

    /// #4: INV-5 shared_hotkey + L1 超限选区 → 不开麦、不退回 .dictate、不插入，outcome == selection_too_long
    func test04_SharedHotkeyTooLongSelectionRejectsWithoutOpeningMicOrDictating() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .sharedHotkey
            cfg.rewrite.maxSelectionChars = 8000
        }
        h.selection.syncL1Result = .oversized(charCount: 12_500)

        h.hotkey.press(.dictation)

        XCTAssertEqual(h.audio.startCallCount, 0, "INV-5: 超限选区绝不能开麦")
        XCTAssertFalse(h.controller.hasActiveSession)
        XCTAssertEqual(h.recorder.rejections.first?.0, .selectionTooLong)
        XCTAssertEqual(h.recorder.metrics.last?.outcome, .selectionTooLong)
        XCTAssertTrue(h.insertion.insertedTexts.isEmpty)
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)
    }

    /// #5: shared_hotkey + L1 有效选区 + LLM 未配置 → 不开麦、不退回 .dictate，outcome == rewrite_not_configured
    func test05_SharedHotkeyUnconfiguredLLMRejectsWithoutDictating() async throws {
        let h = try await makeHarness(configure: { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .sharedHotkey
            cfg.llm.baseURL = ""
            cfg.rewrite.llmSource = .reuseCorrection
        }, injectRewriter: false)

        let ctx = SelectionContext(text: "一段原文", source: .accessibility, frontmostPID: 42)
        h.selection.syncL1Result = .captured(ctx)

        h.hotkey.press(.dictation)

        XCTAssertEqual(h.audio.startCallCount, 0)
        XCTAssertFalse(h.controller.hasActiveSession)
        XCTAssertEqual(h.recorder.rejections.first?.0, .rewriteNotConfigured)
        XCTAssertEqual(h.recorder.metrics.last?.outcome, .rewriteNotConfigured)
    }

    /// #6: RW-D4 dedicated_hotkey + 无选区 + allow_without_selection == false → 不开麦，outcome == no_selection
    func test06_DedicatedHotkeyNoSelectionWithoutAllowRejects() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .dedicatedHotkey
            cfg.rewrite.allowWithoutSelection = false
        }
        h.selection.asyncResult = .none

        h.hotkey.press(.rewrite)
        await waitForCondition { !h.recorder.rejections.isEmpty }

        XCTAssertEqual(h.audio.startCallCount, 0)
        let counts = await h.rewriter.callCounts()
        XCTAssertEqual(counts.rewrite, 0)
        XCTAssertEqual(counts.generate, 0)
        XCTAssertEqual(h.recorder.rejections.first?.0, .noSelection)
        XCTAssertEqual(h.recorder.metrics.last?.outcome, .noSelection)
    }

    /// #7: dedicated_hotkey + 无选区 + allow_without_selection == true → 进入 .generate 并写回
    func test07_DedicatedHotkeyNoSelectionWithAllowGeneratesAndInserts() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .dedicatedHotkey
            cfg.rewrite.allowWithoutSelection = true
        }
        h.selection.asyncResult = .none
        h.engine.setText("写一个查找大文件的命令")
        await h.rewriter.setOutcome(.succeeded(text: "find . -size +100M", usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.rewrite)
        await waitForCondition { h.controller.activeSessionIntent == .generate }

        feedSpeech(h)
        h.hotkey.release(.rewrite)
        await waitForCondition { !h.recorder.completions.isEmpty }

        let counts = await h.rewriter.callCounts()
        XCTAssertEqual(counts.generate, 1)
        XCTAssertEqual(h.recorder.rewritingStartedModes, [.generate])
        XCTAssertEqual(h.insertion.insertedTexts, ["find . -size +100M"])
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)
        XCTAssertEqual(h.recorder.completions.last, .inserted(text: "find . -size +100M", note: nil))
    }

    /// #8: INV-2 改写中 ASR 口令为空 / 录音 <300ms / 手势取消 → 0 次调用 LLMRewriter、0 次调用插入
    func test08_EmptyInstructionOrShortAudioOrGestureCancelNeverTouchesSelection() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .sharedHotkey
        }
        let ctx = SelectionContext(text: "珍贵选区", source: .accessibility, frontmostPID: 10)
        h.selection.syncL1Result = .captured(ctx)

        // (a) 空口令
        h.engine.setText("")
        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 1 }
        XCTAssertEqual(h.recorder.completions.last, .empty)
        var counts = await h.rewriter.callCounts()
        XCTAssertEqual(counts.rewrite, 0)
        XCTAssertTrue(h.insertion.insertedTexts.isEmpty)
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)

        // (b) 录音 < 300ms（1600 samples = 100ms）
        h.engine.setText("翻译成英文")
        h.hotkey.press(.dictation)
        feedSpeech(h, durationMs: 100)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 2 }
        XCTAssertEqual(h.recorder.completions.last, .silent)
        counts = await h.rewriter.callCounts()
        XCTAssertEqual(counts.rewrite, 0)
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)

        // (c) 手势取消
        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.cancelGesture(.dictation)
        await waitForCondition { h.recorder.completions.count == 3 }
        XCTAssertEqual(h.recorder.completions.last, .silent)
        counts = await h.rewriter.callCounts()
        XCTAssertEqual(counts.rewrite, 0)
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)
    }

    /// #9: INV-2 LLMRewriter 返回各类失败原因 → 0 次调用插入/替换（绝不写入口令原文！），outcome == rewrite_failed
    func test09_RewriteFailuresNeverWriteInstructionOrTouchSelection() async throws {
        let reasons: [RewriteFailureReason] = [
            .timeout, .httpError, .auth, .truncated, .tagLeak, .emptyResponse, .degenerateLoop,
        ]
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .sharedHotkey
        }
        let ctx = SelectionContext(text: "原始段落", source: .accessibility, frontmostPID: 10)
        h.selection.syncL1Result = .captured(ctx)
        h.engine.setText("翻译成英文")

        for (index, reason) in reasons.enumerated() {
            await h.rewriter.setOutcome(.failed(reason: reason))
            h.hotkey.press(.dictation)
            feedSpeech(h)
            h.hotkey.release(.dictation)
            await waitForCondition { h.recorder.completions.count == index + 1 }

            guard case .error = h.recorder.completions.last else {
                return XCTFail("原因 \(reason) 应返回 .error 结局")
            }
            XCTAssertEqual(h.recorder.metrics.last?.outcome, .rewriteFailed)
            XCTAssertEqual(h.recorder.metrics.last?.rewriteFailure, reason)
            XCTAssertTrue(h.insertion.insertedTexts.isEmpty, "INV-2: 失败 \(reason) 严禁写入口令原文")
            XCTAssertTrue(h.insertion.replacedTexts.isEmpty, "INV-2: 失败 \(reason) 严禁修改选区")
        }
    }

    /// #10: INV-2 & RW-D10 改写等待 LLM 期间按 Esc 或再按热键 → 取消在飞请求，0 次插入/替换
    func test10_CancelOrPressHotkeyDuringRewriteCancelsWithoutInsertingInstruction() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .sharedHotkey
        }
        let ctx = SelectionContext(text: "等待中原文", source: .accessibility, frontmostPID: 10)
        h.selection.syncL1Result = .captured(ctx)
        h.engine.setText("润色一下")
        await h.rewriter.setSuspendUntilCancelled(true)

        // (a) 等待期按 Esc
        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await h.rewriter.waitUntilStarted(minCalls: 1)
        h.hotkey.cancel()
        await waitForCondition { h.recorder.completions.count == 1 }
        XCTAssertEqual(h.recorder.completions.last, .cancelled)
        XCTAssertTrue(h.insertion.insertedTexts.isEmpty)
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)

        // (b) 等待期再按热键（RW-D10：一律取消，绝不跳过上屏口令）
        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await h.rewriter.waitUntilStarted(minCalls: 2)
        h.hotkey.press(.dictation)
        await waitForCondition { h.recorder.completions.count == 2 }
        XCTAssertEqual(h.recorder.completions.last, .cancelled)
        XCTAssertTrue(h.insertion.insertedTexts.isEmpty)
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)
    }

    /// #11: INV-4 改写完成时选区存活复核返回 false 或焦点窗口切换 → 不调用 replaceSelection，改为复制 + 历史 + 提示
    func test11_SelectionLostOrFocusChangedDegradesToClipboardWithoutReplacing() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .sharedHotkey
        }
        let ctx = SelectionContext(text: "会被取消的选区", source: .accessibility, frontmostPID: 99)
        h.selection.syncL1Result = .captured(ctx)
        h.selection.selectionStillPresent = false
        h.engine.setText("改成英文")
        await h.rewriter.setOutcome(.succeeded(text: "Selection that was cleared", usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 1 }

        XCTAssertTrue(h.insertion.replacedTexts.isEmpty, "INV-4: 选区已丢失时绝不能盲目粘贴")
        XCTAssertEqual(h.insertion.copiedTexts, ["Selection that was cleared"])
        XCTAssertEqual(h.recorder.historyRecorded.last?.0, "Selection that was cleared")
        if case .error(let msg) = h.recorder.completions.last {
            XCTAssertTrue(msg.contains("剪贴板"))
        } else {
            XCTFail("应降级为剪贴板提示错误")
        }

        // (b) 选区存活但 replaceSelection 返回 focusChanged
        h.selection.selectionStillPresent = true
        h.insertion.replaceResult = .focusChanged
        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 2 }
        XCTAssertEqual(h.recorder.historyRecorded.last?.1, .copiedFocusChanged)
    }

    /// #12: dedicated_hotkey 异步 L2 捕获期间用户已松键或按 Esc → 通过 generation 作废迟到回调，不产生孤儿录音
    func test12_AsyncL2CancelledByReleaseOrEscDropsStaleCallbackWithoutOrphanRecording() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .dedicatedHotkey
            cfg.rewrite.hotkey.mode = .hold
        }
        h.selection.deferAsyncContinuation = true

        h.hotkey.press(.rewrite)
        await waitForCondition { h.selection.asyncCaptureCalls == 1 }
        // 在 L2 返回前松开热键
        h.hotkey.release(.rewrite)

        // L2 迟到返回有效选区：必须被 generation 门禁丢弃，绝不开启孤儿录音
        let lateCtx = SelectionContext(text: "迟到的选区", source: .clipboard, frontmostPID: 10)
        h.selection.completeDeferredCapture(with: .captured(lateCtx))
        try? await Task.sleep(nanoseconds: 50_000_000)

        XCTAssertEqual(h.audio.startCallCount, 0, "迟到 L2 回调必须被 generation 作废，不得启动孤儿录音")
        XCTAssertFalse(h.controller.hasActiveSession)
    }

    /// #13: P0-1 只读选区同热键触发 → 透传 isReadOnly=true、绝不粘贴、自动 30s 暂存剪贴板、发出 .readOnlyCard 与内存历史
    func test13_ReadOnlySelectionEmitsResultCardWithoutPastingOrTouchingClipboard() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .sharedHotkey
        }
        let ctx = SelectionContext(text: "HTTP 429 Too Many Requests", source: .accessibility, frontmostPID: 42, isReadOnly: true)
        h.selection.syncL1Result = .captured(ctx)
        h.engine.setText("这是什么意思")
        await h.rewriter.setOutcome(.succeeded(text: "请求触发频率限制，请稍后重试。", usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 1 }

        XCTAssertEqual(h.recorder.completions.last, .readOnlyCard(text: "请求触发频率限制，请稍后重试。"))
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty, "只读选区绝不能执行粘贴覆盖")
        XCTAssertTrue(h.insertion.insertedTexts.isEmpty, "只读选区绝不能执行普通插入")
        XCTAssertTrue(h.insertion.copiedTexts.isEmpty, "只读选区应走 30s 临时暂存而非永久覆盖剪贴板")
        XCTAssertEqual(h.insertion.temporaryCopies.count, 1)
        XCTAssertEqual(h.insertion.temporaryCopies.first?.text, "请求触发频率限制，请稍后重试。")
        XCTAssertEqual(h.insertion.temporaryCopies.first?.restoreAfter, TextInsertionService.readOnlyClipboardRestoreDelay)
        XCTAssertEqual(h.recorder.historyRecorded.last?.0, "请求触发频率限制，请稍后重试。")
        XCTAssertEqual(h.recorder.historyRecorded.last?.1, .readOnlyResult)
        let calls = await h.rewriter.rewriteCalls
        XCTAssertEqual(calls.count, 1)
        XCTAssertEqual(calls.first?.isReadOnly, true)
        XCTAssertEqual(h.recorder.metrics.last?.outcome, .readOnlyCard)
        XCTAssertEqual(h.recorder.metrics.last?.selectionReadOnly, true)
        XCTAssertTrue(h.recorder.metrics.last?.summaryLine().contains("sel_ro=1") == true)

        // 只读选区失败时（INV-2）：绝不弹结果浮卡、不写剪贴板
        await h.rewriter.setOutcome(.failed(reason: .timeout))
        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 2 }
        if case .error(let msg) = h.recorder.completions.last {
            XCTAssertTrue(msg.contains("解读超时"))
        } else {
            XCTFail("只读选区失败应返回 .error，实际：\(String(describing: h.recorder.completions.last))")
        }
        XCTAssertTrue(h.insertion.copiedTexts.isEmpty)
        XCTAssertEqual(h.insertion.temporaryCopies.count, 1)
    }

    /// #14: shared_hotkey 条件 L2 兜底（微信 4.x / 网页菜单栏 Copy 门控）：
    /// - 命中只读选区 → 顺利进入只读解读浮卡；
    /// - 未抓到选区 → 平稳回落常规听写；
    /// - 捕获期间松开主热键 → 通过 generation + pendingCaptureSlot 作废迟到回调，绝不启动孤儿录音。
    func test14_SharedHotkeyConditionalL2FallbackSupportsReadOnlyDictateAndReleaseCancel() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .sharedHotkey
            cfg.hotkey.mode = .hold
        }
        h.selection.syncL1Result = .unavailable
        h.selection.shouldFallbackInSharedMode = true

        // (a) 条件 L2 捕获到微信/网页只读选区 → 自动进入只读解读模式
        let roCtx = SelectionContext(text: "周六下午去爬山吗？", source: .clipboard, frontmostPID: 77, isReadOnly: true)
        h.selection.asyncResult = .captured(roCtx)
        h.engine.setText("委婉拒绝他")
        await h.rewriter.setOutcome(.succeeded(text: "谢谢邀请，周六有点事去不了啦。", usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        await waitForCondition { h.audio.startCallCount == 1 }
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 1 }

        XCTAssertEqual(h.recorder.completions.last, .readOnlyCard(text: "谢谢邀请，周六有点事去不了啦。"))
        XCTAssertEqual(h.recorder.metrics.last?.selectionSource, .clipboard)
        XCTAssertEqual(h.recorder.metrics.last?.selectionReadOnly, true)
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)

        // (b) 条件 L2 未读到选区 → 平稳回落常规听写
        h.selection.asyncResult = .none
        h.engine.setText("正常听写内容")
        h.hotkey.press(.dictation)
        await waitForCondition { h.audio.startCallCount == 2 }
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 2 }

        XCTAssertEqual(h.insertion.insertedTexts, ["正常听写内容"])
        XCTAssertEqual(h.recorder.metrics.last?.intent, .dictate)

        // (c) 条件 L2 异步等待期松开主热键（hold）→ 作废迟到回调，不产生孤儿录音
        h.selection.deferAsyncContinuation = true
        h.hotkey.press(.dictation)
        await waitForCondition { h.selection.asyncCaptureCalls == 3 }
        h.hotkey.release(.dictation)
        h.selection.completeDeferredCapture(with: .captured(roCtx))
        try? await Task.sleep(nanoseconds: 50_000_000)

        XCTAssertEqual(h.audio.startCallCount, 2, "shared_hotkey 条件 L2 期间松键必须作废迟到回调")
        XCTAssertFalse(h.controller.hasActiveSession)
    }

    /// #15: 即使配置了自定义词汇表，改写 / 只读解读 / 生成模式均不再向 LLM 外发 `<glossary>`，
    /// 口令中涉及的别名仍已在本地 ASR 后的 `VocabularyReplacer` 阶段完成替换。
    func test15_RewriteReadOnlyAndGenerateDoNotForwardPersonalGlossaryToLLM() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .dedicatedHotkey
            cfg.rewrite.allowWithoutSelection = true
            cfg.vocabulary = VocabularyConfig(
                bias: .standard,
                entries: [
                    VocabularyEntry(term: "贺娜英", aliases: ["河南音"]),
                    VocabularyEntry(term: "Amy", aliases: ["艾米"]),
                ]
            )
        }

        // (a) 只读解读模式
        let roCtx = SelectionContext(text: "这是一段网页说明", source: .accessibility, frontmostPID: 42, isReadOnly: true)
        h.selection.syncL1Result = .captured(roCtx)
        h.engine.setText("发给河南音看，帮我总结一下")
        await h.rewriter.setOutcome(.succeeded(text: "核心摘要", usage: nil, retriedWithoutThinking: false))
        h.hotkey.press(.rewrite)
        feedSpeech(h)
        h.hotkey.release(.rewrite)
        await waitForCondition { h.recorder.completions.count == 1 }

        // (b) 可编辑改写模式
        let rwCtx = SelectionContext(text: "旧文案", source: .accessibility, frontmostPID: 42, isReadOnly: false)
        h.selection.syncL1Result = .captured(rwCtx)
        h.engine.setText("改成发给艾米的语气")
        await h.rewriter.setOutcome(.succeeded(text: "新文案", usage: nil, retriedWithoutThinking: false))
        h.hotkey.press(.rewrite)
        feedSpeech(h)
        h.hotkey.release(.rewrite)
        await waitForCondition { h.recorder.completions.count == 2 }

        // (c) 无选区生成模式
        h.selection.syncL1Result = .none
        h.selection.asyncResult = .none
        h.engine.setText("帮我给河南音写个回复")
        await h.rewriter.setOutcome(.succeeded(text: "你好贺娜英", usage: nil, retriedWithoutThinking: false))
        h.hotkey.press(.rewrite)
        await waitForCondition { h.audio.startCallCount == 3 }
        feedSpeech(h)
        h.hotkey.release(.rewrite)
        await waitForCondition { h.recorder.completions.count == 3 }

        let rewriteCalls = await h.rewriter.rewriteCalls
        let generateCalls = await h.rewriter.generateCalls
        XCTAssertEqual(rewriteCalls.count, 2)
        XCTAssertTrue(rewriteCalls[0].glossary.isEmpty, "只读解读绝不向 LLM 传递个人词汇表")
        XCTAssertTrue(rewriteCalls[0].instruction.contains("贺娜英"), "本地 VocabularyReplacer 应已完成口令别名替换")
        XCTAssertTrue(rewriteCalls[1].glossary.isEmpty, "可编辑改写绝不向 LLM 传递个人词汇表")
        XCTAssertTrue(rewriteCalls[1].instruction.contains("Amy"), "本地 VocabularyReplacer 应已完成口令别名替换")
        XCTAssertEqual(generateCalls.count, 1)
        XCTAssertTrue(generateCalls[0].glossary.isEmpty, "指令生成绝不向 LLM 传递个人词汇表")
        XCTAssertTrue(generateCalls[0].instruction.contains("贺娜英"))
    }

    /// #16: 三档置信度 `.uncertain` 走安全浮卡（不带 readonly 标记、延迟至关闭后启动 30s 恢复）；
    /// 可编辑直替则通过 `restoreSelectionEnvelope` 还原原选区尾部换行（RW-D18 / RW-D19）。
    func test16_UncertainConfidenceUsesResultCardWithDeferredRestoreAndEditableRestoresEnvelope() async throws {
        let h = try await makeHarness { cfg in
            cfg.rewrite.enabled = true
            cfg.rewrite.trigger = .sharedHotkey
        }

        // (a) uncertain 选区：不粘贴，走浮卡且 deferRestoreUntilDismiss == true，关闭卡片后启动 30s 倒计时
        let uncertainCtx = SelectionContext(
            text: "发给客户的一段话",
            source: .clipboard,
            frontmostPID: 88,
            editability: .uncertain
        )
        h.selection.syncL1Result = .captured(uncertainCtx)
        h.engine.setText("改委婉一点")
        await h.rewriter.setOutcome(.succeeded(text: "委婉版本", usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 1 }

        let callsAfterUncertain = await h.rewriter.rewriteCalls
        XCTAssertEqual(callsAfterUncertain.first?.isReadOnly, false, "uncertain 不应向 LLM 发送 readonly 标签")
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty, "uncertain 绝不盲目覆盖原文")
        XCTAssertEqual(h.recorder.completions.last, .readOnlyCard(text: "委婉版本"))
        XCTAssertEqual(h.insertion.deferredTemporaryCopyFlags.last, true)
        XCTAssertEqual(h.recorder.metrics.last?.selectionConfidence, .uncertain)

        h.controller.notifyResultCardDismissed()
        XCTAssertEqual(h.insertion.scheduledDeferredRestoreDelays, [TextInsertionService.readOnlyClipboardRestoreDelay])

        // (b) editable 选区含尾部换行：直接替换并还原末尾 \n
        let editableCtx = SelectionContext(
            text: "这是一段正文。\n",
            source: .accessibility,
            frontmostPID: 88,
            expectedRangeLocation: 0,
            expectedRangeLength: 8,
            editability: .editable
        )
        h.selection.syncL1Result = .captured(editableCtx)
        h.engine.setText("翻译成英文")
        await h.rewriter.setOutcome(.succeeded(text: "This is a paragraph.", usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 2 }

        XCTAssertEqual(h.insertion.replacedTexts, ["This is a paragraph.\n"])
        XCTAssertEqual(h.recorder.metrics.last?.selectionConfidence, .editable)
    }
}
