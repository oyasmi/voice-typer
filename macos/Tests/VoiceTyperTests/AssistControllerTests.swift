import XCTest
@testable import VoiceTyper

/// 覆盖改写与回复控制器核心路径与故障安全不变量（失败时不修改原选区、不将口令写入正文或剪贴板）。
@MainActor
final class AssistControllerTests: XCTestCase {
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
        private var hasDeferredCopyPending = false
        var insertResult: TextInsertionResult = .inserted(.accessibility)
        var replaceResult: TextInsertionResult = .inserted(.paste)
        var canCopy = true

        func insert(text: String, expectedFrontmostPID: pid_t?) -> TextInsertionResult {
            insertedTexts.append(text)
            return insertResult
        }

        func replaceSelection(text: String, expectedFrontmostPID: pid_t?) -> TextInsertionResult {
            replacedTexts.append(text)
            return replaceResult
        }

        func copyToClipboard(text: String) -> Bool {
            copiedTexts.append(text)
            return true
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
            hasDeferredCopyPending = canCopy && deferRestoreUntilDismiss
            return canCopy
        }

        func scheduleDeferredClipboardRestore(after delay: TimeInterval) {
            // 与真实 TextInsertionService 幂等守卫保持一致：仅当延迟恢复快照存在且尚未启动时才登记。
            guard hasDeferredCopyPending else { return }
            hasDeferredCopyPending = false
            scheduledDeferredRestoreDelays.append(delay)
        }
    }

    private final class FakeSelectionCaptureService: SelectionCapturing {
        private(set) var syncL1Calls = 0
        private(set) var asyncCaptureCalls = 0
        var activationPending = false
        private(set) var retryCount = 0

        func retryActivatedSelection(maxChars: Int) async -> SelectionCaptureResult {
            activationPending = false
            retryCount += 1
            return await withCheckedContinuation { pendingContinuation = $0 }
        }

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

    private actor FakeAssistant: AssistExecuting {
        private(set) var assistCalls: [(selected: String, instruction: String, glossary: [String], scene: AppSceneCategory, editability: EditabilityConfidence)] = []
        private(set) var generateCalls: [(instruction: String, glossary: [String], scene: AppSceneCategory)] = []
        var outcome: AssistOutcome = .succeeded(text: "rewritten", mode: .rewrite, isTruncated: false, usage: nil, retriedWithoutThinking: false)
        var streamEmitMode: AssistMode?
        var suspendUntilCancelled = false
        private var startedContinuation: CheckedContinuation<Void, Never>?

        nonisolated var sourceTag: DictationMetrics.AssistSourceTag { .reuse }

        func setOutcome(_ newOutcome: AssistOutcome) {
            outcome = newOutcome
        }

        func setStreamEmitMode(_ mode: AssistMode?) {
            streamEmitMode = mode
        }

        func setSuspendUntilCancelled(_ value: Bool) {
            suspendUntilCancelled = value
        }

        func waitUntilStarted(minCalls: Int = 1) async {
            if assistCalls.count + generateCalls.count >= minCalls { return }
            await withCheckedContinuation { cont in
                startedContinuation = cont
            }
        }

        func assist(
            selectedText: String,
            instruction: String,
            glossary: [String],
            scene: AppSceneCategory,
            editability: EditabilityConfidence,
            onModeResolved: (@Sendable (AssistMode) -> Void)?,
            onDelta: (@Sendable (String) -> Void)?
        ) async -> AssistOutcome {
            assistCalls.append((selectedText, instruction, glossary, scene, editability))
            let waiter = startedContinuation
            startedContinuation = nil
            waiter?.resume()

            if let resolved = streamEmitMode {
                onModeResolved?(resolved)
            }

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
        ) async -> AssistOutcome {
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

        func callCounts() -> (assist: Int, generate: Int) {
            (assistCalls.count, generateCalls.count)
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
        let assistant: FakeAssistant
        let recorder: EventRecorder
        let clock: FakeClock
    }

    @MainActor
    private final class EventRecorder {
        var events: [VoiceTyperController.Event] = []
        var completions: [VoiceTyperController.Completion] = []
        var metrics: [DictationMetrics] = []
        var rejections: [(AssistRouteDecision.RejectReason, String)] = []
        var historyRecorded: [(String, DictationHistory.Kind, DictationHistory.Source)] = []
        var assistStartedTasks: [AssistTask] = []
        var resolvedModes: [AssistMode] = []
        var waitingEvents: [Bool] = []

        func record(_ event: VoiceTyperController.Event) {
            events.append(event)
            switch event {
            case .selectionWaiting(let visible):
                waitingEvents.append(visible)
            case .finished(let completion):
                completions.append(completion)
            case .metrics(let m):
                metrics.append(m)
            case .assistRejected(let reason, let detail):
                rejections.append((reason, detail))
            case .resultAvailable(let text, let kind, let source):
                historyRecorded.append((text, kind, source))
            case .assistStarted(let mode):
                assistStartedTasks.append(mode)
            case .assistModeResolved(let mode):
                resolvedModes.append(mode)
            default:
                break
            }
        }
    }

    private func makeHarness(
        configure: (inout AppConfig) -> Void = { _ in },
        injectAssistant: Bool = true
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
        let assistant = FakeAssistant()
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
            llmAPIKey: injectAssistant ? "sk-test" : "",
            assistAPIKey: injectAssistant ? "sk-rewrite" : "",
            llmAssistantOverride: injectAssistant ? assistant : nil,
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
            assistant: assistant,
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

    // MARK: - 改写与回复核心路径

    /// #1: assist.enabled == false 按主热键 → 0 次调用 SelectionCapturing，正常进入 .dictate
    func test01_DisabledRewriteNeverCallsSelectionCaptureAndDictatesNormally() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = false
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
        let counts = await h.assistant.callCounts()
        XCTAssertEqual(counts.assist, 0)
    }

    /// #2: shared_hotkey + L1 无选区 → 平稳进入 .dictate（不提示「请先选中文本」）
    func test02_SharedHotkeyWithNoSelectionFallsBackSmoothlyToDictate() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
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
        let counts = await h.assistant.callCounts()
        XCTAssertEqual(counts.assist, 0)
    }

    /// #3: shared_hotkey + L1 有效选区 → 进入改写与回复（.selection），走 replaceSelection（不经 OutputFormatter），记历史
    func test03_SharedHotkeyWithValidSelectionRewritesAndReplacesAtomically() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
        }
        let ctx = SelectionContext(text: "hello", source: .accessibility, frontmostPID: 123)
        h.selection.syncL1Result = .captured(ctx)
        h.engine.setText("改成中文注释")
        // 故意返回带「中文English」紧邻的结果，验证改写跳过 OutputFormatter（不被强插中英空格）
        await h.assistant.setOutcome(.succeeded(text: "// 你好World", mode: .rewrite, isTruncated: false, usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        XCTAssertEqual(h.controller.activeSessionIntent, .selection(ctx))

        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { !h.recorder.completions.isEmpty }

        let counts = await h.assistant.callCounts()
        XCTAssertEqual(counts.assist, 1)
        XCTAssertEqual(h.recorder.assistStartedTasks, [.selection])
        XCTAssertEqual(h.insertion.replacedTexts, ["// 你好World"], "改写结果必须跳过 OutputFormatter 并经 replaceSelection 写回")
        XCTAssertTrue(h.insertion.insertedTexts.isEmpty)
        XCTAssertEqual(h.recorder.historyRecorded.last?.0, "// 你好World")
        XCTAssertEqual(h.recorder.completions.last, .inserted(text: "// 你好World", note: nil))
    }

    /// #4: shared_hotkey + L1 超限选区 → 不开麦、不退回 .dictate、不插入，outcome == selection_too_long
    func test04_SharedHotkeyTooLongSelectionRejectsWithoutOpeningMicOrDictating() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
            cfg.assist.maxSelectionChars = 8000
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

    /// #5: shared_hotkey + L1 有效选区 + LLM 未配置 → 不开麦、不退回 .dictate，outcome == assist_not_configured
    func test05_SharedHotkeyUnconfiguredLLMRejectsWithoutDictating() async throws {
        let h = try await makeHarness(configure: { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
            cfg.llm.baseURL = ""
            cfg.assist.llmSource = .reuseCorrection
        }, injectAssistant: false)

        let ctx = SelectionContext(text: "一段原文", source: .accessibility, frontmostPID: 42)
        h.selection.syncL1Result = .captured(ctx)

        h.hotkey.press(.dictation)

        XCTAssertEqual(h.audio.startCallCount, 0)
        XCTAssertFalse(h.controller.hasActiveSession)
        XCTAssertEqual(h.recorder.rejections.first?.0, .assistNotConfigured)
        XCTAssertEqual(h.recorder.metrics.last?.outcome, .assistNotConfigured)
    }

    /// #6: dedicated_hotkey + 无选区 + generate_without_selection == false → 不开麦，outcome == no_selection
    func test06_DedicatedHotkeyNoSelectionWithoutAllowRejects() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .dedicatedHotkey
            cfg.assist.generateWithoutSelection = false
        }
        h.selection.asyncResult = .none

        h.hotkey.press(.assist)
        await waitForCondition { !h.recorder.rejections.isEmpty }

        XCTAssertEqual(h.audio.startCallCount, 0)
        let counts = await h.assistant.callCounts()
        XCTAssertEqual(counts.assist, 0)
        XCTAssertEqual(counts.generate, 0)
        XCTAssertEqual(h.recorder.rejections.first?.0, .noSelection)
        XCTAssertEqual(h.recorder.metrics.last?.outcome, .noSelection)
    }

    /// #7: dedicated_hotkey + 无选区 + generate_without_selection == true → 进入 .generate 并写回
    func test07_DedicatedHotkeyNoSelectionWithAllowGeneratesAndInserts() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .dedicatedHotkey
            cfg.assist.generateWithoutSelection = true
        }
        h.selection.asyncResult = .none
        h.engine.setText("写一个查找大文件的命令")
        await h.assistant.setOutcome(.succeeded(text: "find . -size +100M", mode: nil, isTruncated: false, usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.assist)
        await waitForCondition { h.controller.activeSessionIntent == .generate }

        feedSpeech(h)
        h.hotkey.release(.assist)
        await waitForCondition { !h.recorder.completions.isEmpty }

        let counts = await h.assistant.callCounts()
        XCTAssertEqual(counts.generate, 1)
        XCTAssertEqual(h.recorder.assistStartedTasks, [.generate])
        XCTAssertEqual(h.insertion.insertedTexts, ["find . -size +100M"])
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)
        XCTAssertEqual(h.recorder.completions.last, .inserted(text: "find . -size +100M", note: nil))
    }

    /// #8: 改写与回复中 ASR 口令为空 / 录音 <300ms / 手势取消 → 0 次调用 LLMAssistant、0 次调用插入
    func test08_EmptyInstructionOrShortAudioOrGestureCancelNeverTouchesSelection() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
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
        var counts = await h.assistant.callCounts()
        XCTAssertEqual(counts.assist, 0)
        XCTAssertTrue(h.insertion.insertedTexts.isEmpty)
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)

        // (b) 录音 < 300ms（1600 samples = 100ms）
        h.engine.setText("翻译成英文")
        h.hotkey.press(.dictation)
        feedSpeech(h, durationMs: 100)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 2 }
        XCTAssertEqual(h.recorder.completions.last, .silent)
        counts = await h.assistant.callCounts()
        XCTAssertEqual(counts.assist, 0)
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)

        // (c) 手势取消
        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.cancelGesture(.dictation)
        await waitForCondition { h.recorder.completions.count == 3 }
        XCTAssertEqual(h.recorder.completions.last, .silent)
        counts = await h.assistant.callCounts()
        XCTAssertEqual(counts.assist, 0)
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)
    }

    /// #9: LLMAssistant 返回各类失败原因 → 0 次调用插入/替换（绝不写入口令原文！），outcome == assist_failed
    func test09_RewriteFailuresNeverWriteInstructionOrTouchSelection() async throws {
        let reasons: [AssistFailureReason] = [
            .timeout, .httpError, .auth, .truncated, .tagLeak, .emptyResponse, .degenerateLoop,
        ]
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
        }
        let ctx = SelectionContext(text: "原始段落", source: .accessibility, frontmostPID: 10)
        h.selection.syncL1Result = .captured(ctx)
        h.engine.setText("翻译成英文")

        for (index, reason) in reasons.enumerated() {
            await h.assistant.setOutcome(.failed(reason: reason))
            h.hotkey.press(.dictation)
            feedSpeech(h)
            h.hotkey.release(.dictation)
            await waitForCondition { h.recorder.completions.count == index + 1 }

            guard case .error = h.recorder.completions.last else {
                return XCTFail("原因 \(reason) 应返回 .error 结局")
            }
            XCTAssertEqual(h.recorder.metrics.last?.outcome, .assistFailed)
            XCTAssertEqual(h.recorder.metrics.last?.assistFailure, reason)
            XCTAssertTrue(h.insertion.insertedTexts.isEmpty, "INV-2: 失败 \(reason) 严禁写入口令原文")
            XCTAssertTrue(h.insertion.replacedTexts.isEmpty, "INV-2: 失败 \(reason) 严禁修改选区")
        }
    }

    /// #10: 改写与回复等待 LLM 期间按 Esc 或再按热键 → 取消在飞请求，0 次插入/替换
    func test10_CancelOrPressHotkeyDuringRewriteCancelsWithoutInsertingInstruction() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
        }
        let ctx = SelectionContext(text: "等待中原文", source: .accessibility, frontmostPID: 10)
        h.selection.syncL1Result = .captured(ctx)
        h.engine.setText("润色一下")
        await h.assistant.setSuspendUntilCancelled(true)

        // (a) 等待期按 Esc
        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await h.assistant.waitUntilStarted(minCalls: 1)
        h.hotkey.cancel()
        await waitForCondition { h.recorder.completions.count == 1 }
        XCTAssertEqual(h.recorder.completions.last, .cancelled)
        XCTAssertTrue(h.insertion.insertedTexts.isEmpty)
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)

        // (b) 等待期再按热键（一律取消，绝不跳过上屏口令）
        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await h.assistant.waitUntilStarted(minCalls: 2)
        h.hotkey.press(.dictation)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 2 }
        XCTAssertEqual(h.recorder.completions.last, .cancelled)
        XCTAssertTrue(h.insertion.insertedTexts.isEmpty)
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)
    }

    /// #11: 改写完成时选区存活复核返回 false 或焦点窗口切换 → 不调用 replaceSelection，改为复制 + 历史 + 提示
    func test11_SelectionLostOrFocusChangedDegradesToClipboardWithoutReplacing() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
        }
        let ctx = SelectionContext(text: "会被取消的选区", source: .accessibility, frontmostPID: 99)
        h.selection.syncL1Result = .captured(ctx)
        h.selection.selectionStillPresent = false
        h.engine.setText("改成英文")
        await h.assistant.setOutcome(.succeeded(text: "Selection that was cleared", mode: .rewrite, isTruncated: false, usage: nil, retriedWithoutThinking: false))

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
            cfg.assist.enabled = true
            cfg.assist.trigger = .dedicatedHotkey
            cfg.assist.hotkey.mode = .hold
        }
        h.selection.deferAsyncContinuation = true

        h.hotkey.press(.assist)
        await waitForCondition { h.selection.asyncCaptureCalls == 1 }
        // 在 L2 返回前松开热键
        h.hotkey.release(.assist)

        // L2 迟到返回有效选区：必须被 generation 门禁丢弃，绝不开启孤儿录音
        let lateCtx = SelectionContext(text: "迟到的选区", source: .clipboard, frontmostPID: 10)
        h.selection.completeDeferredCapture(with: .captured(lateCtx))
        try? await Task.sleep(nanoseconds: 50_000_000)

        XCTAssertEqual(h.audio.startCallCount, 0, "迟到 L2 回调必须被 generation 作废，不得启动孤儿录音")
        XCTAssertFalse(h.controller.hasActiveSession)
    }

    /// #13: 只读选区同热键触发 → 透传 editability == .readOnly、绝不粘贴、自动 30s 暂存剪贴板、发出 .resultCard 与内存历史
    func test13_ReadOnlySelectionEmitsResultCardWithoutPastingOrTouchingClipboard() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
        }
        let ctx = SelectionContext(text: "HTTP 429 Too Many Requests", source: .accessibility, frontmostPID: 42, isReadOnly: true)
        h.selection.syncL1Result = .captured(ctx)
        h.engine.setText("这是什么意思")
        await h.assistant.setOutcome(.succeeded(text: "请求触发频率限制，请稍后重试。", mode: .reply, isTruncated: false, usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 1 }

        if case .resultCard(let presentation) = h.recorder.completions.last {
            XCTAssertEqual(presentation.text, "请求触发频率限制，请稍后重试。")
            XCTAssertEqual(presentation.plan.cardTitle, .replyCopied)
            XCTAssertTrue(presentation.plan.enterArmed)
        } else {
            XCTFail("应返回 .resultCard，实际：\(String(describing: h.recorder.completions.last))")
        }
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty, "只读选区绝不能执行粘贴覆盖")
        XCTAssertTrue(h.insertion.insertedTexts.isEmpty, "只读选区绝不能执行普通插入")
        XCTAssertTrue(h.insertion.copiedTexts.isEmpty, "只读选区应走 30s 临时暂存而非永久覆盖剪贴板")
        XCTAssertEqual(h.insertion.temporaryCopies.count, 1)
        XCTAssertEqual(h.insertion.temporaryCopies.first?.text, "请求触发频率限制，请稍后重试。")
        XCTAssertEqual(h.insertion.temporaryCopies.first?.restoreAfter, TextInsertionService.readOnlyClipboardRestoreDelay)
        XCTAssertEqual(h.recorder.historyRecorded.last?.0, "请求触发频率限制，请稍后重试。")
        XCTAssertEqual(h.recorder.historyRecorded.last?.1, .resultCard)
        XCTAssertEqual(h.recorder.historyRecorded.last?.2, .reply)
        let calls = await h.assistant.assistCalls
        XCTAssertEqual(calls.count, 1)
        XCTAssertEqual(calls.first?.editability, .readOnly)
        XCTAssertEqual(h.recorder.metrics.last?.outcome, .resultCard)
        XCTAssertEqual(h.recorder.metrics.last?.selectionConfidence, .readOnly)
        XCTAssertTrue(h.recorder.metrics.last?.summaryLine().contains("sel_conf=ro") == true)

        // 只读选区失败时：绝不弹结果卡片、不写剪贴板
        await h.assistant.setOutcome(.failed(reason: .timeout))
        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 2 }
        if case .error(let msg) = h.recorder.completions.last {
            XCTAssertTrue(msg.contains("请求超时，原文未修改"))
        } else {
            XCTFail("只读选区失败应返回 .error，实际：\(String(describing: h.recorder.completions.last))")
        }
        XCTAssertTrue(h.insertion.copiedTexts.isEmpty)
        XCTAssertEqual(h.insertion.temporaryCopies.count, 1)
    }

    /// #14: shared_hotkey 条件 L2 兜底（微信 4.x / 网页菜单栏 Copy 门控）：
    /// - 命中只读选区 → 顺利进入结果卡片；
    /// - 未抓到选区 → 平稳回落常规听写；
    /// - 捕获期间松开主热键 → 通过 generation + pendingCaptureSlot 作废迟到回调，绝不启动孤儿录音。
    func test14_SharedHotkeyConditionalL2FallbackSupportsReadOnlyDictateAndReleaseCancel() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
            cfg.hotkey.mode = .hold
        }
        h.selection.syncL1Result = .unavailable
        h.selection.shouldFallbackInSharedMode = true

        // (a) 条件 L2 捕获到微信/网页只读选区 → 自动进入结果卡片回复路径
        let roCtx = SelectionContext(text: "周六下午去爬山吗？", source: .clipboard, frontmostPID: 77, isReadOnly: true)
        h.selection.asyncResult = .captured(roCtx)
        h.engine.setText("委婉拒绝他")
        await h.assistant.setOutcome(.succeeded(text: "谢谢邀请，周六有点事去不了啦。", mode: .reply, isTruncated: false, usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        await waitForCondition { h.audio.startCallCount == 1 }
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 1 }

        if case .resultCard(let presentation) = h.recorder.completions.last {
            XCTAssertEqual(presentation.text, "谢谢邀请，周六有点事去不了啦。")
        } else {
            XCTFail("期望 .resultCard")
        }
        XCTAssertEqual(h.recorder.metrics.last?.selectionSource, .clipboard)
        XCTAssertEqual(h.recorder.metrics.last?.selectionConfidence, .readOnly)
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

    /// #15: 即使配置了自定义词汇表，改写与回复 / 生成模式均不再向 LLM 外发 `<glossary>`，
    /// 口令中涉及的别名仍已在本地 ASR 后的 `VocabularyReplacer` 阶段完成替换。
    func test15_RewriteReadOnlyAndGenerateDoNotForwardPersonalGlossaryToLLM() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .dedicatedHotkey
            cfg.assist.generateWithoutSelection = true
            cfg.vocabulary = VocabularyConfig(
                bias: .standard,
                entries: [
                    VocabularyEntry(term: "贺娜英", aliases: ["河南音"]),
                    VocabularyEntry(term: "Amy", aliases: ["艾米"]),
                ]
            )
        }

        // (a) 只读选区回复路径
        let roCtx = SelectionContext(text: "这是一段网页说明", source: .accessibility, frontmostPID: 42, isReadOnly: true)
        h.selection.syncL1Result = .captured(roCtx)
        h.engine.setText("发给河南音看，帮我总结一下")
        await h.assistant.setOutcome(.succeeded(text: "核心摘要", mode: .reply, isTruncated: false, usage: nil, retriedWithoutThinking: false))
        h.hotkey.press(.assist)
        feedSpeech(h)
        h.hotkey.release(.assist)
        await waitForCondition { h.recorder.completions.count == 1 }

        // (b) 可编辑改写模式
        let rwCtx = SelectionContext(text: "旧文案", source: .accessibility, frontmostPID: 42, isReadOnly: false)
        h.selection.syncL1Result = .captured(rwCtx)
        h.engine.setText("改成发给艾米的语气")
        await h.assistant.setOutcome(.succeeded(text: "新文案", mode: .rewrite, isTruncated: false, usage: nil, retriedWithoutThinking: false))
        h.hotkey.press(.assist)
        feedSpeech(h)
        h.hotkey.release(.assist)
        await waitForCondition { h.recorder.completions.count == 2 }

        // (c) 无选区生成模式
        h.selection.syncL1Result = .none
        h.selection.asyncResult = .none
        h.engine.setText("帮我给河南音写个回复")
        await h.assistant.setOutcome(.succeeded(text: "你好贺娜英", mode: nil, isTruncated: false, usage: nil, retriedWithoutThinking: false))
        h.hotkey.press(.assist)
        await waitForCondition { h.audio.startCallCount == 3 }
        feedSpeech(h)
        h.hotkey.release(.assist)
        await waitForCondition { h.recorder.completions.count == 3 }

        let assistCalls = await h.assistant.assistCalls
        let generateCalls = await h.assistant.generateCalls
        XCTAssertEqual(assistCalls.count, 2)
        XCTAssertTrue(assistCalls[0].glossary.isEmpty, "只读解读绝不向 LLM 传递个人词汇表")
        XCTAssertTrue(assistCalls[0].instruction.contains("贺娜英"), "本地 VocabularyReplacer 应已完成口令别名替换")
        XCTAssertTrue(assistCalls[1].glossary.isEmpty, "可编辑改写绝不向 LLM 传递个人词汇表")
        XCTAssertTrue(assistCalls[1].instruction.contains("Amy"), "本地 VocabularyReplacer 应已完成口令别名替换")
        XCTAssertEqual(generateCalls.count, 1)
        XCTAssertTrue(generateCalls[0].glossary.isEmpty, "指令生成绝不向 LLM 传递个人词汇表")
        XCTAssertTrue(generateCalls[0].instruction.contains("贺娜英"))
    }

    /// #16: 三档置信度 `.uncertain` 走安全浮卡（不带 readonly 标记、延迟至关闭后启动 30s 恢复）；
    /// 可编辑直替则通过 `restoreSelectionEnvelope` 还原原选区尾部换行。
    func test16_UncertainConfidenceUsesResultCardWithDeferredRestoreAndEditableRestoresEnvelope() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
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
        await h.assistant.setOutcome(.succeeded(text: "委婉版本", mode: .rewrite, isTruncated: false, usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 1 }

        let callsAfterUncertain = await h.assistant.assistCalls
        XCTAssertEqual(callsAfterUncertain.first?.editability, .uncertain, "uncertain 不应向 LLM 发送 readonly 标签")
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty, "uncertain 绝不盲目覆盖原文")
        if case .resultCard(let presentation) = h.recorder.completions.last {
            XCTAssertEqual(presentation.text, "委婉版本")
            XCTAssertEqual(presentation.plan.cardTitle, .rewriteCopied)
            XCTAssertEqual(presentation.plan.cardKeycap, .replaceAndEscClose)
            XCTAssertFalse(presentation.plan.enterArmed)
        } else {
            XCTFail("期望 .resultCard")
        }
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
        await h.assistant.setOutcome(.succeeded(text: "This is a paragraph.", mode: .rewrite, isTruncated: false, usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 2 }

        XCTAssertEqual(h.insertion.replacedTexts, ["This is a paragraph.\n"])
        XCTAssertEqual(h.recorder.metrics.last?.selectionConfidence, .editable)
    }

    /// #17: 可编辑选区 + Reply 模式 → 走结果卡片不覆写原文，历史记 (.resultCard, .reply)，度量记 as_mode=reply as_disp=card as_disp_by=mode。
    func test17_EditableSelectionWithReplyModeRoutesToResultCardWithoutOverwriting() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
        }
        let ctx = SelectionContext(text: "func foo() -> Int { 42 }", source: .accessibility, frontmostPID: 42, editability: .editable)
        h.selection.syncL1Result = .captured(ctx)
        h.engine.setText("这个函数是干嘛的")
        await h.assistant.setOutcome(.succeeded(text: "该函数固定返回 42。", mode: .reply, isTruncated: false, usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 1 }

        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)
        if case .resultCard(let presentation) = h.recorder.completions.last {
            XCTAssertEqual(presentation.text, "该函数固定返回 42。")
            XCTAssertEqual(presentation.plan.cardTitle, .replyCopied)
            XCTAssertEqual(presentation.plan.cardKeycap, .enterOrEscClose)
            XCTAssertTrue(presentation.plan.enterArmed)
        } else {
            XCTFail("期望 .resultCard")
        }
        let line = h.recorder.metrics.last?.summaryLine() ?? ""
        XCTAssertTrue(line.contains("as_mode=reply"))
        XCTAssertTrue(line.contains("as_disp=card"))
        XCTAssertTrue(line.contains("as_disp_by=mode"))
        XCTAssertEqual(h.recorder.historyRecorded.last?.1, .resultCard)
        XCTAssertEqual(h.recorder.historyRecorded.last?.2, .reply)
    }

    /// #18: 可编辑选区 + 模式缺失 + 提问指令 → 本地兜底判 Reply 走结果卡片，不覆写原文。
    func test18_EditableSelectionMissingModeWithQuestionFallbackRoutesToCard() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
        }
        let ctx = SelectionContext(text: "TimeoutError: 504", source: .accessibility, frontmostPID: 42, editability: .editable)
        h.selection.syncL1Result = .captured(ctx)
        h.engine.setText("这个报错是什么意思？")
        await h.assistant.setOutcome(.succeeded(text: "网关超时错误。", mode: nil, isTruncated: false, usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 1 }

        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)
        let line = h.recorder.metrics.last?.summaryLine() ?? ""
        XCTAssertTrue(line.contains("as_mode=missing"))
        XCTAssertTrue(line.contains("as_disp=card"))
        XCTAssertTrue(line.contains("as_disp_by=fallback"))
    }

    /// #19: 可编辑选区 + 截断 → 拒绝覆写原文，降级结果卡片并暂存剪贴板；流式模式回调转发到 .assistModeResolved。
    func test19_TruncatedEditableRewriteDegradesToCardAndForwardsStreamingMode() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
            cfg.assist.llm.stream = true
        }
        let ctx = SelectionContext(text: "长文原文", source: .accessibility, frontmostPID: 42, editability: .editable)
        h.selection.syncL1Result = .captured(ctx)
        h.engine.setText("翻译成英文")
        let truncatedText = "Half translated" + LLMAssistant.truncatedCardSuffix
        await h.assistant.setStreamEmitMode(.rewrite)
        await h.assistant.setOutcome(.succeeded(text: truncatedText, mode: .rewrite, isTruncated: true, usage: nil, retriedWithoutThinking: false))

        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 1 }

        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)
        XCTAssertEqual(h.recorder.resolvedModes, [.rewrite])
        if case .resultCard(let presentation) = h.recorder.completions.last {
            XCTAssertEqual(presentation.plan.cardTitle, .rewriteIncomplete)
            XCTAssertEqual(presentation.plan.cardKeycap, .pasteAndEscClose)
            XCTAssertFalse(presentation.plan.enterArmed)
            XCTAssertTrue(presentation.telemetry.isTruncated)
        } else {
            XCTFail("期望 .resultCard")
        }
        XCTAssertEqual(h.insertion.temporaryCopies.last?.text, truncatedText)
    }

    func testInterruptionCancelsPendingSelection() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
        }
        h.selection.shouldFallbackInSharedMode = true
        h.selection.deferAsyncContinuation = true
        h.hotkey.press(.dictation)
        await waitForCondition { h.selection.asyncCaptureCalls == 1 }
        XCTAssertTrue(h.controller.hasActiveSession)
        XCTAssertTrue(h.hotkey.acceptsCancelWhenInactive)
        h.controller.interruptRecording()
        h.selection.completeDeferredCapture(with: .none)
        await Task.yield()
        XCTAssertFalse(h.hotkey.acceptsCancelWhenInactive)
        XCTAssertFalse(h.controller.hasActiveSession)
        XCTAssertEqual(h.audio.startCallCount, 0)
    }

    func testFailedCardCopyRetainsHistoryWithoutArmingKeys() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
        }
        h.insertion.canCopy = false
        h.selection.syncL1Result = .captured(SelectionContext(
            text: "旧文", source: .accessibility, frontmostPID: 42, editability: .editable
        ))
        h.engine.setText("总结一下")
        await h.assistant.setOutcome(.succeeded(text: "摘要", mode: nil, isTruncated: false, usage: nil, retriedWithoutThinking: false))
        h.hotkey.press(.dictation)
        feedSpeech(h)
        h.hotkey.release(.dictation)
        await waitForCondition { h.recorder.completions.count == 1 }
        guard case .resultCard(let card) = h.recorder.completions.last else {
            return XCTFail("缺标签的结果必须保留在卡片")
        }
        XCTAssertFalse(card.copied)
        XCTAssertFalse(card.enterArmed)
        XCTAssertEqual(card.keycap, .enterOrEscClose)
        XCTAssertTrue(h.insertion.replacedTexts.isEmpty)
        XCTAssertEqual(h.recorder.historyRecorded.last?.1, .resultCard)
        h.controller.notifyResultCardDismissed()
        XCTAssertTrue(h.insertion.scheduledDeferredRestoreDelays.isEmpty)
    }

    func testCommitProtectsExplicitRepliesWithoutMatchingQuotedWords() {
        for instruction in ["帮我回复他。", "Reply to her!", "回复她"] {
            let plan = ResultDisposition.decideForCommit(
                editability: .editable, mode: .rewrite, instruction: instruction, isTruncated: false
            )
            XCTAssertEqual(plan.destination, .resultCard)
        }
        let rewrite = ResultDisposition.decideForCommit(
            editability: .editable, mode: .rewrite, instruction: "把帮我回复他改得正式些", isTruncated: false
        )
        XCTAssertEqual(rewrite.destination, .replaceInPlace)
    }

    func testSecondToggleCancelsPendingSelection() async throws {
        let h = try await makeHarness { cfg in
            cfg.assist.enabled = true
            cfg.assist.trigger = .sharedHotkey
            cfg.hotkey.mode = .toggle
        }
        h.selection.shouldFallbackInSharedMode = true
        h.selection.deferAsyncContinuation = true
        h.hotkey.press(.dictation)
        h.hotkey.release(.dictation)
        await waitForCondition { h.selection.asyncCaptureCalls == 1 }
        h.hotkey.press(.dictation)
        h.hotkey.release(.dictation)
        XCTAssertFalse(h.controller.hasActiveSession)
        XCTAssertFalse(h.hotkey.acceptsCancelWhenInactive)
        h.selection.completeDeferredCapture(with: .none)
        await Task.yield()
        XCTAssertEqual(h.audio.startCallCount, 0)
    }

    func testReleaseWhileActivatingClearsNoticeAndIgnoresLateSelection() async throws {
        let h = try await makeHarness {
            $0.assist.enabled = true
            $0.assist.trigger = .sharedHotkey
            $0.hotkey.mode = .hold
        }
        h.selection.activationPending = true
        h.hotkey.press(.dictation)
        await waitForCondition { h.recorder.waitingEvents == [true] && h.selection.retryCount == 1 }
        XCTAssertEqual(h.audio.startCallCount, 0)
        XCTAssertTrue(h.hotkey.acceptsCancelWhenInactive)
        h.hotkey.release(.dictation)
        h.selection.completeDeferredCapture(with: .captured(SelectionContext(text: "测试", source: .accessibility)))
        await Task.yield()
        XCTAssertEqual(h.recorder.waitingEvents, [true, false])
        XCTAssertFalse(h.controller.hasActiveSession)
        XCTAssertFalse(h.hotkey.acceptsCancelWhenInactive)
        XCTAssertEqual(h.selection.asyncCaptureCalls, 0)
        XCTAssertEqual(h.audio.startCallCount, 0)
    }

    func testActivationHitSkipsClipboardAndCountsAgainstHUDDelay() async throws {
        let h = try await makeHarness {
            $0.assist.enabled = true
            $0.assist.trigger = .sharedHotkey
            $0.hotkey.mode = .hold
        }
        h.selection.activationPending = true
        h.selection.shouldFallbackInSharedMode = true
        h.hotkey.press(.dictation)
        await waitForCondition { h.selection.retryCount == 1 }
        h.clock.advance(ms: 180)
        h.selection.completeDeferredCapture(with: .captured(SelectionContext(text: "测试", source: .accessibility)))
        await waitForCondition { h.audio.startCallCount == 1 }
        XCTAssertEqual(h.audio.startCallCount, 1)
        XCTAssertEqual(h.selection.asyncCaptureCalls, 0)
        XCTAssertEqual(h.controller.remainingModifierHUDDelay, 0)
        guard case .selection = h.controller.activeSessionIntent else { return XCTFail("应使用激活后选区") }
        h.controller.interruptRecording()
    }

    func testActivationConflictStopsBeforeClipboardOrMicrophone() async throws {
        let h = try await makeHarness {
            $0.assist.enabled = true
            $0.assist.trigger = .sharedHotkey
            $0.hotkey.mode = .hold
        }
        h.selection.activationPending = true
        h.selection.shouldFallbackInSharedMode = true
        h.hotkey.press(.dictation)
        await waitForCondition { h.selection.retryCount == 1 }
        h.selection.completeDeferredCapture(with: .conflict)
        await waitForCondition { !h.controller.hasActiveSession }
        XCTAssertEqual(h.selection.retryCount, 1)
        XCTAssertFalse(h.controller.hasActiveSession)
        XCTAssertEqual(h.selection.asyncCaptureCalls, 0)
        XCTAssertEqual(h.audio.startCallCount, 0)
        XCTAssertFalse(h.hotkey.acceptsCancelWhenInactive)
    }

    func testUnconfiguredSharedHotkeySkipsSlowActivationAndL2ClipboardFallback() async throws {
        // 未配置 AI 时，共享热键在无选区下绝不触发慢激活重试或 L2 剪贴板复制兜底，直接零等待进听写
        let h = try await makeHarness(configure: {
            $0.assist.enabled = true
            $0.assist.trigger = .sharedHotkey
            $0.hotkey.mode = .hold
        }, injectAssistant: false)
        h.selection.syncL1Result = .unavailable
        h.selection.activationPending = true
        h.selection.shouldFallbackInSharedMode = true

        h.hotkey.press(.dictation)
        XCTAssertEqual(h.selection.syncL1Calls, 1)
        XCTAssertEqual(h.selection.retryCount, 0, "未配置 AI 时严禁触发慢激活重试")
        XCTAssertEqual(h.selection.asyncCaptureCalls, 0, "未配置 AI 时严禁触发 L2 剪贴板兜底")
        XCTAssertEqual(h.audio.startCallCount, 1, "无选区时应同步直接开麦听写")
        XCTAssertEqual(h.controller.activeSessionIntent, .dictate)
        h.controller.interruptRecording()

        // 但若 L1 快速只读到有效选区，仍须安全拒止提示未配置 AI，绝不误当听写覆盖原文
        h.selection.syncL1Result = .captured(SelectionContext(text: "不要覆盖我", source: .accessibility))
        h.hotkey.press(.dictation)
        XCTAssertEqual(h.recorder.rejections.last?.0, .assistNotConfigured)
        XCTAssertEqual(h.audio.startCallCount, 1)
    }
}
