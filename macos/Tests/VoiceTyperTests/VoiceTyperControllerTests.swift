import XCTest
@testable import VoiceTyper

/// `VoiceTyperController` 状态机测试：覆盖会话所有权、设备切换、暂停监听与全链路生命周期，
/// 用协议假实现驱动"热键 → 录音 → finalize → 插入"整条链，不碰麦克风、AX 与剪贴板。
@MainActor
final class VoiceTyperControllerTests: XCTestCase {
    // MARK: - 假实现

    private final class FakeHotkeyService: HotkeyListening {
        var onPress: (() -> Void)?
        var onRelease: (() -> Void)?
        var onCancel: (() -> Void)?
        var onGestureCancelled: (() -> Void)?
        var acceptsCancelWhenInactive = false
        private(set) var startCallCount = 0
        private(set) var stopCallCount = 0
        private(set) var resetActiveStateCallCount = 0
        func resetActiveState() { resetActiveStateCallCount += 1 }
        /// 非 nil 时，下一次 `start` 抛出该错误（模拟 tap 创建失败/超时）。
        var startError: Error?

        func start(with hotkey: HotkeyConfig) throws {
            startCallCount += 1
            if let startError { throw startError }
        }
        func stop() {
            stopCallCount += 1
            acceptsCancelWhenInactive = false
        }
    }

    private final class FakeAudioCaptureService: AudioCapturing {
        var onChunk: (@Sendable ([Float]) -> Void)?
        var onTailChunk: (@Sendable ([Float]) -> Void)?
        var onLevel: ((Float) -> Void)?
        var onDeviceChanged: (() -> Void)?

        private(set) var startCallCount = 0
        private(set) var stopCallCount = 0
        private(set) var stopWithoutResultCallCount = 0
        private(set) var startedPolicies: [AudioInputPolicy] = []
        var startError: Error?
        var activeInputDevice: ActiveInputDevice?
        var onStart: (() -> Void)?

        func start(inputPolicy: AudioInputPolicy) throws {
            startCallCount += 1
            startedPolicies.append(inputPolicy)
            onStart?()
            if let startError { throw startError }
        }

        /// 与真实实现一致：`stop()` 同步把（可能为空的）尾音通过 `onTailChunk` 交出去。
        func stop() {
            stopCallCount += 1
            onTailChunk?([])
        }

        func stopWithoutResult() {
            stopWithoutResultCallCount += 1
        }

        /// 模拟设备变化：真实 `AudioCaptureService` 会先自行 `stop()`（触发 onTailChunk），
        /// 随后才触发 `onDeviceChanged`。
        func simulateDeviceChange() {
            stop()
            onDeviceChanged?()
        }
    }

    private final class FakeTextInsertionService: TextInserting {
        private(set) var insertedTexts: [String] = []
        private(set) var copiedTexts: [String] = []
        private(set) var prepareCount = 0
        private(set) var discardCount = 0
        var prepareResult: UInt64? = 5_000_000
        var verification: InsertionVerification?
        /// 为 true 时回读回调先攒着，由测试调用 `completeVerification()` 再送出（模拟真实的 50ms 延迟）。
        var defersVerification = false
        private var pendingVerification: ((InsertionVerification?) -> Void)?
        func verifyLastInsertion(_ completion: @escaping (InsertionVerification?) -> Void) {
            if defersVerification {
                pendingVerification = completion
            } else {
                completion(verification)
            }
        }
        func completeVerification() {
            pendingVerification?(verification)
            pendingVerification = nil
        }
        func prepareForInsert() -> UInt64? { prepareCount += 1; return prepareResult }
        func discardPreparedBackup() { discardCount += 1 }
        var result: TextInsertionResult = .inserted(.accessibility)
        /// 插入过程中触发，供测试推进假时钟。
        var onInsert: (() -> Void)?

        func insert(text: String, expectedFrontmostPID: pid_t?) -> TextInsertionResult {
            insertedTexts.append(text)
            onInsert?()
            return result
        }

        func copyToClipboard(text: String) -> Bool {
            copiedTexts.append(text)
            return true
        }
    }

    /// 可在测试中动态改写下一次 `recognize` 的返回文本/延迟/错误的假引擎。
    private final class ScriptedEngine: SenseVoiceRecognizing, @unchecked Sendable {
        private let lock = NSLock()
        private var text = ""
        private var delayNanoseconds: UInt64 = 0
        private var error: Error?

        func script(text: String = "", delayNanoseconds: UInt64 = 0, error: Error? = nil) {
            lock.lock()
            self.text = text
            self.delayNanoseconds = delayNanoseconds
            self.error = error
            lock.unlock()
        }

        func recognize(_ samples: [Float]) throws -> String {
            lock.lock()
            let (text, delay, error) = (self.text, self.delayNanoseconds, self.error)
            lock.unlock()
            if delay > 0 { Thread.sleep(forTimeInterval: Double(delay) / 1_000_000_000) }
            if let error { throw error }
            return text
        }
    }

    private final class FakeFocusInspector: FocusInspecting {
        var isSecure = false
        func isFocusedElementSecure() -> Bool { isSecure }
    }

    private final class FakeIdleScheduler: IdleUnloadScheduling {
        private(set) var scheduleCount = 0
        func schedule(afterSeconds interval: TimeInterval, _ handler: @escaping @Sendable () -> Void) { scheduleCount += 1 }
        func cancel() {}
    }

    private struct StubError: Error {}

    /// 只在测试显式推进时才前进的假单调时钟（毫秒粒度）。
    private final class FakeClock: @unchecked Sendable {
        private let lock = NSLock()
        private var nanos: UInt64 = 0
        func advance(ms: UInt64) { lock.lock(); nanos += ms * 1_000_000; lock.unlock() }
        var clock: MonotonicClock {
            { [self] in lock.lock(); defer { lock.unlock() }; return nanos }
        }
    }

    // MARK: - 测试装配

    private struct Harness {
        let controller: VoiceTyperController
        let hotkey: FakeHotkeyService
        let audio: FakeAudioCaptureService
        let textInsertion: FakeTextInsertionService
        let engine: ScriptedEngine
        let idleScheduler: FakeIdleScheduler
        let focus: FakeFocusInspector
        let recorder: Recorder

        var states: [AppState] { recorder.states }
        var warnings: [String] { recorder.warnings }
        var cancelledCount: Int { recorder.cancelledCount }
        var emptyRecognitionCount: Int { recorder.emptyRecognitionCount }
        var blockedReasons: [String] { recorder.blockedReasons }
        var metrics: [DictationMetrics] { recorder.metrics }
        var results: [(text: String, kind: DictationHistory.Kind)] { recorder.results }
        var notes: [VoiceTyperController.InsertionNote?] { recorder.notes }
        var secureRefusals: Int { recorder.secureRefusals }
        var previews: [String] { recorder.previews }
        var completions: [VoiceTyperController.Completion] { recorder.completions }
        var correctionStartedCount: Int { recorder.correctionStartedCount }
    }

    /// 引用类型：事件需要跨 `makeHarness()` 的返回边界持续可见的可变状态，
    /// 值类型的 `Harness` 本身做不到（闭包捕获的是局部变量的一份拷贝）。
    ///
    /// `states` 把事件折算成菜单栏会看到的状态序列：阶段变化原样记录，结局里除「已取消」外
    /// 都折算成 `.idle` / `.error`（「已取消」由 `cancelledCount` 单独记录）。
    private final class Recorder {
        var events: [String] = []
        var states: [AppState] = []
        var warnings: [String] = []
        var cancelledCount = 0
        var emptyRecognitionCount = 0
        var blockedReasons: [String] = []
        var metrics: [DictationMetrics] = []
        var results: [(text: String, kind: DictationHistory.Kind)] = []
        var notes: [VoiceTyperController.InsertionNote?] = []
        var secureRefusals = 0
        var previews: [String] = []
        var completions: [VoiceTyperController.Completion] = []
        var recognizedTexts: [String] = []
        var correctionStartedCount = 0
        var tapInvalidatedCount = 0

        func record(_ event: VoiceTyperController.Event) {
            switch event {
            case .phaseChanged(let phase):
                events.append("phase:\(phase)")
                states.append(phase.appState)
            case .preview(let text):
                previews.append(text)
            case .warning(let message):
                warnings.append(message)
            case .audioLevel:
                break
            case .correctionStarted:
                correctionStartedCount += 1
            case .selectionWaiting, .assistStarted, .assistModeResolved, .assistRejected:
                break
            case .engineWait:
                break
            case .blocked(let reason):
                blockedReasons.append(reason)
            case .secureFieldRefused:
                secureRefusals += 1
            case .resultAvailable(let text, let kind, _):
                events.append("result")
                results.append((text, kind))
            case .finished(let completion):
                events.append("finished")
                completions.append(completion)
                switch completion {
                case .inserted(let text, let note):
                    recognizedTexts.append(text)
                    notes.append(note)
                    states.append(.idle)
                case .resultCard(let presentation):
                    recognizedTexts.append(presentation.text)
                    states.append(.idle)
                case .empty:
                    emptyRecognitionCount += 1
                    states.append(.idle)
                case .cancelled:
                    cancelledCount += 1
                case .silent:
                    states.append(.idle)
                case .error(let message):
                    states.append(.error(message))
                }
            case .metrics(let value):
                events.append("metrics")
                metrics.append(value)
            case .hotkeyTapInvalidated:
                tapInvalidatedCount += 1
            }
        }
    }

    private final class IsolatedEmptySelectionCaptureService: SelectionCapturing {
        func captureSyncL1(maxChars: Int) -> SelectionCaptureResult { .none }
        func capture(allowClipboardFallback: Bool, maxChars: Int) async -> SelectionCaptureResult { .none }
    }

    private func makeHarness(
        config: AppConfig = AppConfig(),
        blockedReasonBeforeStart: String? = nil,
        clock: @escaping MonotonicClock = systemMonotonicClock,
        llmCorrector: LLMCorrector? = nil,
        watchdogTimeout: @escaping (Double) -> TimeInterval = VoiceTyperController.finalizeWatchdogTimeout(audioSeconds:),
        physicalFlags: @escaping () -> UInt64 = { 0x800000 },
        stuckKeyPollInterval: TimeInterval = 60,
        releaseTailCapture: TimeInterval = 0,
        silenceProbeDelays: [TimeInterval] = VoiceTyperController.silenceProbeDelays,
        captureWatchdogs: VoiceTyperController.CaptureWatchdogOptions = .disabled,
        configureAudio: (FakeAudioCaptureService) -> Void = { _ in }
    ) async -> Harness {
        let engine = ScriptedEngine()
        let scheduler = FakeIdleScheduler()
        let asrService = ASRService(
            idleScheduler: scheduler,
            modelLocate: { _ in
                let dummy = URL(fileURLWithPath: "/dev/null")
                return ModelBundle(
                    modelDir: dummy, onnxFileURL: dummy, tokensURL: dummy, cmvnURL: dummy,
                    quantized: true, fbankOptions: FbankOptions(), lfrM: 7, lfrN: 6
                )
            },
            engineFactory: { _, _, _ in engine }
        )
        asrService.updateConfig(ASRConfig(language: .auto, threads: 0, modelDir: "", idleUnloadMinutes: 1))
        await asrService.preload()

        let hotkey = FakeHotkeyService()
        let audio = FakeAudioCaptureService()
        configureAudio(audio)
        let textInsertion = FakeTextInsertionService()
        let focus = FakeFocusInspector()
        let controller = VoiceTyperController(
            config: config,
            asrService: asrService,
            hotkeyService: hotkey,
            audioCaptureService: audio,
            textInsertionService: textInsertion,
            selectionCaptureService: IsolatedEmptySelectionCaptureService(),
            focusInspector: focus,
            llmCorrectorOverride: llmCorrector,
            finalizeWatchdogTimeout: watchdogTimeout,
            releaseTailCapture: releaseTailCapture,
            silenceProbeDelays: silenceProbeDelays,
            captureWatchdogs: captureWatchdogs,
            physicalHotkeyFlags: physicalFlags,
            stuckKeyPollInterval: stuckKeyPollInterval,
            now: clock
        )

        let recorder = Recorder()
        controller.onEvent = { recorder.record($0) }
        controller.blockedReason = blockedReasonBeforeStart
        try? controller.start()

        return Harness(
            controller: controller, hotkey: hotkey, audio: audio,
            textInsertion: textInsertion, engine: engine, idleScheduler: scheduler, focus: focus, recorder: recorder
        )
    }

    /// 给控制器内部由热键回调派生出的 `Task { @MainActor in ... }` 一个运行机会。
    private func settle() async {
        try? await Task.sleep(nanoseconds: 50_000_000)
    }

    /// 按住超过 `VoiceTyperController.minimumRecordingNanos`（300ms），避免被短录音
    /// 过滤逻辑当成误触丢弃——测试里除非明确想验证短录音丢弃，否则按下后都要等这个。
    private func holdPastMinimumDuration() async {
        try? await Task.sleep(nanoseconds: 350_000_000)
    }

    // MARK: - 会话所有权与重叠听写

    func testOverlappingPressDuringRecognizingIsRejectedNotOverwritten() async {
        let harness = await makeHarness()
        harness.engine.script(text: "第一段", delayNanoseconds: 300_000_000)

        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?() // 进入 .recognizing，finalize 在飞
        await settle()
        XCTAssertEqual(harness.audio.startCallCount, 1)

        // 上一段还没识别完就再按热键：必须被拒绝，不能开始第二段采集。
        harness.hotkey.onPress?()
        await settle()

        XCTAssertEqual(harness.audio.startCallCount, 1, "识别中不应该开始第二段录音")
        XCTAssertEqual(harness.warnings.last, "上一段听写尚未完成")

        // 等第一段真正识别完，确认还是走完了它自己的流程。
        try? await Task.sleep(nanoseconds: 500_000_000)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["第一段"], "第一段结果必须上屏，不能被静默丢弃")
        XCTAssertEqual(harness.metrics.map(\.outcome), [.inserted], "被拒绝的重叠按键不产生第二条度量")
    }

    // MARK: - 录音中设备变化不应卡在 .inserting

    func testDeviceChangeAfterReleaseStillResolvesToIdle() async {
        let harness = await makeHarness()
        harness.engine.script(text: "已识别文本")

        harness.hotkey.onPress?()
        await settle()
        harness.audio.simulateDeviceChange() // 相当于 AudioCaptureService 自己 stop() 后通知设备变化
        await settle()

        XCTAssertEqual(harness.warnings.last, "输入设备已变化，本次录音已结束")
        XCTAssertEqual(harness.states.last, .idle, "设备切换后最终必须回到 idle，不能卡在 inserting/recognizing")
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["已识别文本"])
    }

    func testDeviceChangeDuringRecordingBeforeReleaseStillResolvesToIdle() async {
        let harness = await makeHarness()
        harness.engine.script(text: "已识别文本")

        harness.hotkey.onPress?()
        await settle()
        harness.audio.simulateDeviceChange()
        await settle()
        // 用户随后才松键：设备变化时录音已经结束，这次松键应当是无操作。
        harness.hotkey.onRelease?()
        await settle()

        XCTAssertEqual(harness.states.last, .idle)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["已识别文本"])
    }

    // MARK: - 各终止路径都恰好收尾一次，最终回到可再次录音的状态

    func testShortRecordingIsDiscardedAndReturnsToIdle() async {
        let harness = await makeHarness()
        let scheduleCountBefore = harness.idleScheduler.scheduleCount
        harness.hotkey.onPress?()
        await settle()
        harness.hotkey.onRelease?() // 立即松开，短于 300ms 阈值
        await settle()

        XCTAssertEqual(harness.states.last, .idle)
        XCTAssertEqual(harness.audio.stopWithoutResultCallCount, 1)
        XCTAssertEqual(
            harness.idleScheduler.scheduleCount - scheduleCountBefore, 1,
            "sessionEnded() 必须被调用且只调用一次"
        )
        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty)
        XCTAssertEqual(harness.textInsertion.prepareCount, 0, "被丢弃的短录音不应触碰剪贴板")
        XCTAssertEqual(harness.metrics.map(\.outcome), [.discarded])

        // 收尾后必须能立刻开始下一段录音，证明 active 已正确清空。
        harness.engine.script(text: "下一段")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 200_000_000)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["下一段"])
    }

    func testEscCancelDuringRecordingReturnsToIdleWithCancelledCallback() async {
        let harness = await makeHarness()
        harness.hotkey.onPress?()
        await settle()
        harness.hotkey.onCancel?()
        await settle()

        XCTAssertEqual(harness.cancelledCount, 1)
        XCTAssertEqual(harness.audio.stopWithoutResultCallCount, 1)
        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty)
        XCTAssertEqual(harness.metrics.map(\.outcome), [.cancelled])
    }

    func testAudioCaptureStartFailureEmitsErrorAndAllowsRetry() async {
        let harness = await makeHarness()
        harness.audio.startError = StubError()

        harness.hotkey.onPress?()
        await settle()

        guard case .error = harness.states.last else {
            XCTFail("采集启动失败必须以 .error 状态收尾，实际是 \(String(describing: harness.states.last))")
            return
        }
        XCTAssertEqual(harness.metrics.map(\.outcome), [.startFailed])

        // 收尾后必须能立刻重试。
        harness.audio.startError = nil
        harness.engine.script(text: "重试成功")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["重试成功"])
    }

    func testRecognitionErrorEmitsErrorStateOnce() async {
        let harness = await makeHarness()
        harness.engine.script(error: StubError())

        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        guard case .error = harness.states.last else {
            XCTFail("识别失败必须以 .error 状态收尾，实际是 \(String(describing: harness.states.last))")
            return
        }
        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty)
        XCTAssertEqual(harness.metrics.map(\.outcome), [.failed])

        // 收尾后必须能立刻开始下一段录音。
        harness.engine.script(text: "恢复正常")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["恢复正常"])
    }

    // MARK: - 恢复热键监听失败：isStarted 必须复位，不能"显示就绪但热键已死"

    func testResumeHotkeyListeningFailureResetsIsStarted() async {
        let harness = await makeHarness()
        XCTAssertTrue(harness.controller.isStarted)

        harness.controller.suspendHotkeyListening()
        harness.hotkey.startError = StubError()

        XCTAssertThrowsError(try harness.controller.resumeHotkeyListening())
        XCTAssertFalse(harness.controller.isStarted, "恢复失败后 isStarted 必须复位为 false，交由外层重试")

        // 恢复正常后，重新 start() 能把监听真正拉起。
        harness.hotkey.startError = nil
        XCTAssertNoThrow(try harness.controller.start())
        XCTAssertTrue(harness.controller.isStarted)
    }

    // MARK: - toggle 触发方式（按一次开始，再按一次结束）

    private var toggleConfig: AppConfig {
        var config = AppConfig()
        config.hotkey = HotkeyConfig(modifiers: [], key: "fn", mode: .toggle)
        return config
    }

    func testToggleModeStartsOnFirstPressAndFinishesOnSecondPress() async {
        let harness = await makeHarness(config: toggleConfig)
        harness.engine.script(text: "切换模式听写")

        harness.hotkey.onPress?()
        await settle()
        XCTAssertEqual(harness.audio.startCallCount, 1)
        XCTAssertEqual(harness.states.last, .recording)

        // toggle 模式下松开不是结束信号：必须仍在录音。
        harness.hotkey.onRelease?()
        await holdPastMinimumDuration()
        XCTAssertEqual(harness.audio.stopCallCount, 0, "toggle 模式下松开热键不应结束录音")
        XCTAssertEqual(harness.states.last, .recording)

        // 再按一次才结束。
        harness.hotkey.onPress?()
        try? await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertEqual(harness.audio.stopCallCount, 1)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["切换模式听写"])
        XCTAssertEqual(harness.states.last, .idle)
    }

    /// toggle 模式下的第二次按下只在"正在录音"时才是结束信号；识别阶段再按仍应被拒绝，
    /// 不能覆盖尚未收尾的上一段听写（会话所有权不变量在新模式下同样成立）。
    func testToggleModePressDuringRecognizingIsRejected() async {
        let harness = await makeHarness(config: toggleConfig)
        harness.engine.script(text: "第一段", delayNanoseconds: 300_000_000)

        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onPress?() // 结束录音，进入 .recognizing
        await settle()
        XCTAssertEqual(harness.states.last, .recognizing)

        harness.hotkey.onPress?() // 识别中再按
        await settle()
        XCTAssertEqual(harness.audio.startCallCount, 1, "识别中不应开始第二段录音")
        XCTAssertEqual(harness.warnings.last, "上一段听写尚未完成")

        try? await Task.sleep(nanoseconds: 500_000_000)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["第一段"])
    }

    // MARK: - 识别阶段（松手之后）按 Esc 取消

    func testEscDuringRecognizingCancelsAndSuppressesInsertion() async {
        let harness = await makeHarness()
        harness.engine.script(text: "不该上屏", delayNanoseconds: 400_000_000)

        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        await settle()
        XCTAssertEqual(harness.states.last, .recognizing)
        XCTAssertTrue(
            harness.hotkey.acceptsCancelWhenInactive,
            "进入识别阶段后必须打开 Esc 取消窗口，否则松手就再也没有反悔机会"
        )

        harness.hotkey.onCancel?()
        await settle()
        XCTAssertEqual(harness.cancelledCount, 1)
        XCTAssertFalse(harness.hotkey.acceptsCancelWhenInactive, "收尾后必须关闭取消窗口")

        // 等那次仍在飞的推理跑完，确认它的结果被丢弃而不是插入。
        try? await Task.sleep(nanoseconds: 600_000_000)
        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty, "取消后迟到的识别结果不应被插入")
    }

    // MARK: - 空识别结果

    func testEmptyRecognitionReportsExplicitlyAndInsertsNothing() async {
        let harness = await makeHarness()
        harness.engine.script(text: "   \n  ")

        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertEqual(harness.emptyRecognitionCount, 1, "空结果必须有显式回调，不能静默回 idle")
        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty)
        XCTAssertEqual(harness.states.last, .idle)
        XCTAssertEqual(harness.metrics.map(\.outcome), [.empty])
    }

    // MARK: - 静音探测

    private static let silenceWarning = "没有检测到声音，请检查麦克风与输入设备"

    /// 麦克风被静音 / 选错输入设备时，用户会对着一个什么都没录到的会话一直说，
    /// 直到松手才发现结果是空的。电平在第一秒就已经给出信号，不该等到那时才提示。
    func testSilentRecordingWarnsAboutInputDevice() async {
        let harness = await makeHarness(silenceProbeDelays: [0.06, 0.20])
        harness.hotkey.onPress?()
        await settle()

        try? await Task.sleep(nanoseconds: 120_000_000)
        XCTAssertTrue(
            harness.warnings.contains(Self.silenceWarning),
            "录音一直没有电平时必须主动提示，实际警告：\(harness.warnings)"
        )
        harness.hotkey.onRelease?()
        await settle()
    }

    func testAudibleRecordingDoesNotWarn() async {
        let harness = await makeHarness(silenceProbeDelays: [0.06, 0.20])
        harness.hotkey.onPress?()
        await settle()
        harness.audio.onLevel?(0.3)

        try? await Task.sleep(nanoseconds: 120_000_000)
        XCTAssertFalse(harness.warnings.contains(Self.silenceWarning))
        harness.hotkey.onRelease?()
        await settle()
    }

    /// 录音正常结束后探针必须作废：否则一次短听写会在之后莫名其妙地弹出"没有检测到声音"。
    func testSilenceProbeIsCancelledWhenRecordingEnds() async {
        let fake = FakeClock()
        let harness = await makeHarness(clock: fake.clock, silenceProbeDelays: [0.08, 0.20])
        harness.engine.script(text: "很短的一句")
        harness.hotkey.onPress?()
        await settle()
        fake.advance(ms: 350)
        harness.hotkey.onRelease?()

        try? await Task.sleep(nanoseconds: 140_000_000)
        XCTAssertFalse(harness.warnings.contains(Self.silenceWarning))
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["很短的一句"])
    }

    // MARK: - 门禁态：未就绪时按热键给出原因而不是毫无反应

    func testBlockedReasonRejectsRecordingAndReportsReason() async {
        let harness = await makeHarness()
        harness.controller.blockedReason = "还缺「麦克风」权限，暂时无法听写。"

        harness.hotkey.onPress?()
        await settle()

        XCTAssertEqual(harness.audio.startCallCount, 0, "门禁态不应开始录音")
        XCTAssertEqual(harness.blockedReasons, ["还缺「麦克风」权限，暂时无法听写。"])

        // 解除门禁后必须能立刻正常听写。
        harness.controller.blockedReason = nil
        harness.engine.script(text: "解除后可用")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["解除后可用"])
    }

    /// 门禁态下 `start()` 不能发 `.idle`：那会把协调器的"待授权/下载中"覆盖成"就绪"，
    /// 菜单栏显示与真实能力脱节。
    func testStartWhileBlockedDoesNotEmitIdle() async {
        let harness = await makeHarness(blockedReasonBeforeStart: "模型还在下载")
        XCTAssertTrue(harness.controller.isStarted)
        XCTAssertFalse(harness.states.contains(.idle), "门禁态启动不应发出 .idle")
    }

    /// stop()：控制器整体停止时若识别仍在飞，必须立刻收尾（不发额外状态变化），
    /// 且迟到的 `onFinal` 不能在 `close()` 之后还把文本插进去（幂等性验证）。
    func testStopWhileRecognitionInFlightTearsDownSessionSilently() async {
        let harness = await makeHarness()
        harness.engine.script(text: "不应该上屏", delayNanoseconds: 300_000_000)

        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?() // 触发 finalize，识别在飞（阻塞 asrQueue 300ms）
        await settle()
        XCTAssertEqual(harness.states.last, .recognizing)

        let stateCountBeforeStop = harness.states.count
        harness.controller.stop()

        XCTAssertEqual(harness.states.count, stateCountBeforeStop, "stop() 不应该额外发出状态变化")

        // 等已在飞的（迟到的）识别任务跑完，确认它的回调因 session 已 close() 而是空操作。
        try? await Task.sleep(nanoseconds: 500_000_000)
        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty, "stop() 之后迟到的识别结果不应该被插入")
    }

    // MARK: - 会话耗时度量

    func testNormalDictationReportsExactlyOneMetricsRecord() async {
        let fake = FakeClock()
        let harness = await makeHarness(clock: fake.clock)
        harness.engine.script(text: "你好")
        harness.textInsertion.onInsert = { fake.advance(ms: 50) }

        harness.hotkey.onPress?()
        await settle()
        fake.advance(ms: 120)
        harness.audio.onLevel?(0.2) // 首帧
        await settle()
        fake.advance(ms: 3_000)
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertEqual(harness.metrics.count, 1)
        let metrics = harness.metrics[0]
        XCTAssertEqual(metrics.outcome, .inserted)
        XCTAssertEqual(metrics.mode, .hold)
        XCTAssertEqual(metrics.hotkey, .fn)
        XCTAssertEqual(metrics.insertPath, .accessibility)
        XCTAssertEqual(metrics.insertNanos, 50_000_000)
        XCTAssertEqual(metrics.captureStartedAt, metrics.pressedAt)
        XCTAssertEqual(metrics.firstBufferAt.map { $0 - metrics.pressedAt }, 120_000_000)
        // 松手到上屏：假时钟只在插入期间前进了 50ms。
        XCTAssertEqual(metrics.doneAt.flatMap { done in metrics.releasedAt.map { done - $0 } }, 50_000_000)
        XCTAssertTrue(metrics.summaryLine().contains("release_to_done=50"))
        XCTAssertTrue(metrics.summaryLine().contains("first_buffer=120"))
        XCTAssertEqual(metrics.timings.llmResult, .off)
    }

    func testStopDoesNotReportMetrics() async {
        let harness = await makeHarness()
        harness.hotkey.onPress?()
        await settle()
        harness.controller.stop()
        await settle()

        XCTAssertTrue(harness.metrics.isEmpty, "stop() 不是一次完整听写，不应上报")
    }

    // MARK: - 输入设备策略

    func testControllerPassesConfiguredInputPolicyToCapture() async {
        var config = AppConfig()
        config.audio.inputDevice = "system"
        let harness = await makeHarness(config: config)
        harness.hotkey.onPress?()
        await settle()

        XCTAssertEqual(harness.audio.startedPolicies, [.systemDefault])
    }

    // MARK: - 单独修饰键手势

    private func modifierConfig(mode: HotkeyMode) -> AppConfig {
        var config = AppConfig()
        config.hotkey = HotkeyConfig(modifiers: [], key: "right_command", mode: mode)
        return config
    }

    /// hold：按住期间被用作组合快捷键 → 静默丢弃，不弹"已取消"，不插入。
    func testHoldGestureCancelSilentlyDiscardsRecording() async {
        let harness = await makeHarness(config: modifierConfig(mode: .hold))
        harness.engine.script(text: "不应上屏")

        harness.hotkey.onPress?()
        await settle()
        XCTAssertEqual(harness.states.last, .recording)

        harness.hotkey.onGestureCancelled?()
        await settle()

        XCTAssertEqual(harness.audio.stopWithoutResultCallCount, 1)
        XCTAssertEqual(harness.cancelledCount, 0, "组合快捷键不应显示\"已取消\"")
        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty)
        XCTAssertEqual(harness.states.last, .idle)
        XCTAssertEqual(harness.metrics.map(\.outcome), [.gestureCancelled])
        XCTAssertEqual(harness.metrics.first?.hotkey, .modifier)
    }

    func testHoldModifierStillRecordsAndInsertsOnCleanTap() async {
        let harness = await makeHarness(config: modifierConfig(mode: .hold))
        harness.engine.script(text: "干净单击")

        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertEqual(harness.textInsertion.insertedTexts, ["干净单击"])
    }

    /// toggle：按下不动作，干净的单击（松开）才切换。
    func testToggleModifierOnlyActsOnReleaseOfACleanTap() async {
        let harness = await makeHarness(config: modifierConfig(mode: .toggle))
        harness.engine.script(text: "单击切换")

        harness.hotkey.onPress?()
        await settle()
        XCTAssertEqual(harness.audio.startCallCount, 0, "按下不应开始录音")

        harness.hotkey.onRelease?()
        await settle()
        XCTAssertEqual(harness.audio.startCallCount, 1)
        XCTAssertEqual(harness.states.last, .recording)

        await holdPastMinimumDuration()
        harness.hotkey.onRelease?() // 第二次干净单击：结束
        try? await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["单击切换"])
    }

    func testToggleModifierGestureCancelDoesNothing() async {
        let harness = await makeHarness(config: modifierConfig(mode: .toggle))

        harness.hotkey.onRelease?()
        await settle()
        XCTAssertEqual(harness.states.last, .recording)

        // 录音中按住右 ⌘ 再按 C：手势作废，但不影响 toggle 录音。
        harness.hotkey.onPress?()
        harness.hotkey.onGestureCancelled?()
        await settle()

        XCTAssertEqual(harness.states.last, .recording)
        XCTAssertEqual(harness.audio.stopWithoutResultCallCount, 0)
        XCTAssertEqual(harness.audio.stopCallCount, 0)
    }

    /// 门禁态下作为组合快捷键使用的修饰键不该弹提示；干净的单击才说明原因。
    func testModifierHotkeyOnlyReportsBlockedReasonOnCleanTap() async {
        let harness = await makeHarness(config: modifierConfig(mode: .hold), blockedReasonBeforeStart: "模型还在下载")

        harness.hotkey.onPress?()
        await settle()
        XCTAssertTrue(harness.blockedReasons.isEmpty)

        harness.hotkey.onRelease?()
        await settle()
        XCTAssertEqual(harness.blockedReasons, ["模型还在下载"])
    }

    // MARK: - 上屏文本与预览统一格式化

    func testInsertedAndRecognizedTextAreFormatted() async {
        let harness = await makeHarness()
        harness.engine.script(text: "我用Python写代码")

        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertEqual(harness.textInsertion.insertedTexts, ["我用 Python 写代码"])
        XCTAssertEqual(harness.recorder.recognizedTexts, ["我用 Python 写代码"])
        XCTAssertEqual(harness.results.map(\.text), ["我用 Python 写代码"])
        XCTAssertEqual(harness.results.map(\.kind), [.inserted])
        XCTAssertFalse(harness.hotkey.acceptsCancelWhenInactive, "正常收尾后必须关闭 Esc 取消窗口")
        XCTAssertEqual(harness.notes.count, 1)
        XCTAssertNil(harness.notes[0], "无回落时不附带提示")
    }

    func testPreviewCallbackReceivesFormattedText() async {
        let harness = await makeHarness()
        harness.engine.script(text: "我用Python写代码")
        harness.hotkey.onPress?()
        await settle()
        harness.audio.onChunk?([Float](repeating: 0.3, count: 9_600))
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertTrue(harness.previews.contains("我用 Python 写代码"), "预览：\(harness.previews)")
        XCTAssertFalse(harness.previews.contains("我用Python写代码"))
        harness.hotkey.onCancel?()
        await settle()
    }

    // MARK: - 看门狗时长与失败兜底

    func testFinalizeWatchdogTimeoutScalesWithAudioLength() {
        XCTAssertEqual(VoiceTyperController.finalizeWatchdogTimeout(audioSeconds: 2), 30)
        XCTAssertEqual(VoiceTyperController.finalizeWatchdogTimeout(audioSeconds: 6), 30)
        XCTAssertEqual(VoiceTyperController.finalizeWatchdogTimeout(audioSeconds: 10), 50)
        XCTAssertEqual(VoiceTyperController.finalizeWatchdogTimeout(audioSeconds: 60), 300)
        XCTAssertEqual(VoiceTyperController.finalizeWatchdogTimeout(audioSeconds: 120), 300, "封顶 300s")
    }

    /// 录音期间先让预览出一次文字，再让终稿失败 / 挂起。
    private func recordWithPreview(_ harness: Harness, previewText: String) async {
        harness.engine.script(text: previewText)
        harness.hotkey.onPress?()
        await settle()
        harness.audio.onChunk?([Float](repeating: 0.3, count: 9_600))
        try? await Task.sleep(nanoseconds: 250_000_000)
    }

    func testFinalizeTimeoutWithPreviewCopiesPartialAndRecordsHistory() async {
        let harness = await makeHarness(watchdogTimeout: { _ in 0.15 })
        await recordWithPreview(harness, previewText: "已识别Python部分")
        harness.engine.script(text: "迟到", delayNanoseconds: 700_000_000)
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 500_000_000)

        XCTAssertEqual(harness.textInsertion.copiedTexts, ["已识别 Python 部分"])
        XCTAssertEqual(harness.results.map(\.kind), [.partialAfterTimeout])
        XCTAssertEqual(harness.results.map(\.text), ["已识别 Python 部分"])
        guard case .error(let message) = harness.states.last else { return XCTFail("应以 .error 收尾") }
        XCTAssertEqual(message, "识别超时，已把识别出的部分复制到剪贴板")
        XCTAssertTrue(harness.metrics.first?.summaryLine().contains("finalize_timeout=1") == true)
        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty)
    }

    func testOrdinaryFailureWithPreviewOnlyRecordsHistoryAndKeepsClipboard() async {
        let harness = await makeHarness()
        await recordWithPreview(harness, previewText: "已识别的部分")
        harness.engine.script(error: StubError())
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertTrue(harness.textInsertion.copiedTexts.isEmpty, "非超时失败不得覆盖用户剪贴板（R8-D-5）")
        XCTAssertEqual(harness.results.map(\.kind), [.partialAfterFailure])
        guard case .error(let message) = harness.states.last else { return XCTFail("应以 .error 收尾") }
        XCTAssertTrue(message.hasSuffix("可在菜单栏「最近结果」里找回已识别的部分"), message)
    }

    func testFailureWithoutPreviewRecordsNothingAndCopiesNothing() async {
        let harness = await makeHarness()
        harness.engine.script(error: StubError())
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertTrue(harness.results.isEmpty)
        XCTAssertTrue(harness.textInsertion.copiedTexts.isEmpty)
        guard case .error(let message) = harness.states.last else { return XCTFail("应以 .error 收尾") }
        XCTAssertFalse(message.contains("最近结果"))
    }

    // MARK: - 各结局是否进入「最近结果」

    func testFocusChangedAndInsertFailedAreRecordedWithTheirKinds() async {
        let harness = await makeHarness()
        harness.engine.script(text: "第一句")
        harness.textInsertion.result = .focusChanged
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        harness.engine.script(text: "第二句")
        harness.textInsertion.result = .failed
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertEqual(harness.results.map(\.kind), [.copiedFocusChanged, .copiedInsertFailed])
        XCTAssertEqual(harness.textInsertion.copiedTexts, ["第一句", "第二句"])
    }

    func testCancelWithPreviewIsRecordedAndCancelWithoutPreviewIsNot() async {
        let withPreview = await makeHarness()
        await recordWithPreview(withPreview, previewText: "说到一半")
        withPreview.hotkey.onCancel?()
        await settle()
        XCTAssertEqual(withPreview.results.map(\.kind), [.cancelled])
        XCTAssertEqual(withPreview.results.map(\.text), ["说到一半"])

        let withoutPreview = await makeHarness()
        withoutPreview.hotkey.onPress?()
        await settle()
        withoutPreview.hotkey.onCancel?()
        await settle()
        XCTAssertTrue(withoutPreview.results.isEmpty)
    }

    func testEmptyDiscardedAndGestureResultsAreNotRecorded() async {
        let harness = await makeHarness()
        harness.engine.script(text: "")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        harness.hotkey.onPress?()
        await settle()
        harness.hotkey.onRelease?() // 短录音丢弃
        await settle()
        XCTAssertTrue(harness.results.isEmpty)
    }

    // MARK: - 校对回落说明

    func testInsertionNoteMapsEachFallbackReason() {
        func note(_ reason: LLMCorrector.FallbackReason?) -> VoiceTyperController.InsertionNote? {
            var timings = ASRSessionTimings()
            timings.llmResult = .fellBack
            timings.llmFallbackReason = reason
            return VoiceTyperController.insertionNote(for: timings)
        }
        XCTAssertEqual(note(.timeout)?.message, "智能校对超时，已输入识别原文。")
        XCTAssertEqual(note(.network)?.message, "无法连接智能校对服务，已输入识别原文。")
        XCTAssertEqual(note(.auth)?.message, "智能校对鉴权失败，请到「设置 → 识别」检查 API Key。已输入识别原文。")
        XCTAssertEqual(note(.rateLimited)?.message, "智能校对请求过于频繁，已输入识别原文。")
        XCTAssertEqual(note(.server)?.message, "智能校对服务出错，已输入识别原文。")
        XCTAssertEqual(note(.emptyResult)?.message, "智能校对没有返回有效结果，已输入识别原文。")
        XCTAssertEqual(note(nil)?.message, "智能校对服务出错，已输入识别原文。")

        XCTAssertEqual(note(.auth)?.showsWhenHUDHidden, true, "鉴权失败是配置问题，浮窗不显示时也要提示")
        for reason in [LLMCorrector.FallbackReason.timeout, .network, .rateLimited, .server, .emptyResult] {
            XCTAssertEqual(note(reason)?.showsWhenHUDHidden, false, "\(reason)")
        }

        // 校对成功 / 未启用 / 没有结果：不附带任何提示。
        for result in [ASRSessionTimings.LLMResult.corrected, .off] {
            var timings = ASRSessionTimings()
            timings.llmResult = result
            XCTAssertNil(VoiceTyperController.insertionNote(for: timings))
        }
        XCTAssertNil(VoiceTyperController.insertionNote(for: ASRSessionTimings()))
    }

    // MARK: - 校对中再按热键跳过

    private func makeGatedCorrector(gate: DispatchSemaphore) -> LLMCorrector {
        StubURLProtocol.handler = { _ in
            _ = gate.wait(timeout: .now() + 5)
            return (200, #"{"choices":[{"message":{"content":"校对后的文本"},"finish_reason":"stop"}]}"#)
        }
        let sessionConfig = URLSessionConfiguration.ephemeral
        sessionConfig.protocolClasses = [StubURLProtocol.self]
        return LLMCorrector(
            config: LLMCorrector.Config(
                chatCompletionsURL: LLMEndpoint.chatCompletionsURL(from: "https://stub.invalid/v1")!,
                apiKey: "k", model: "m", temperature: 0, maxTokens: 800, timeout: 5
            ),
            urlSession: URLSession(configuration: sessionConfig)
        )
    }

    func testPressDuringCorrectionSkipsAndInsertsRawText() async {
        let gate = DispatchSemaphore(value: 0)
        defer { StubURLProtocol.handler = nil }
        let harness = await makeHarness(llmCorrector: makeGatedCorrector(gate: gate))
        harness.engine.script(text: "识别原文")

        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertEqual(harness.correctionStartedCount, 1)
        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty)

        harness.hotkey.onPress?() // 校对中再按：跳过
        await settle()
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["识别原文"])
        XCTAssertEqual(harness.audio.startCallCount, 1, "跳过校对不应开始新的录音")
        XCTAssertEqual(harness.notes.compactMap { $0?.message }, ["已跳过智能校对"])
        XCTAssertEqual(harness.metrics.first?.timings.llmResult, .skipped)

        harness.hotkey.onRelease?() // hold 模式随后到达的松开无效
        gate.signal()
        try? await Task.sleep(nanoseconds: 200_000_000)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["识别原文"], "迟到的校对结果被忽略")
    }

    func testModifierOnlyHotkeyOnlySkipsOnCleanTapRelease() async {
        let gate = DispatchSemaphore(value: 0)
        defer { StubURLProtocol.handler = nil }
        let harness = await makeHarness(
            config: modifierConfig(mode: .hold), llmCorrector: makeGatedCorrector(gate: gate)
        )
        harness.engine.script(text: "识别原文")

        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty, "校对中")

        harness.hotkey.onPress?() // 单独修饰键按下：可能是组合快捷键，不能跳过
        await settle()
        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty)
        XCTAssertFalse(harness.warnings.contains("上一段听写尚未完成"), "按下时不应骚扰")

        harness.hotkey.onRelease?() // 干净单击
        await settle()
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["识别原文"])
        gate.signal()
    }

    // MARK: - 密码框拒止

    func testSecureFieldRefusesRecordingAndReportsSecureFieldOutcome() async {
        let harness = await makeHarness()
        harness.focus.isSecure = true

        harness.hotkey.onPress?()
        await settle()

        XCTAssertEqual(harness.audio.startCallCount, 0, "密码框里不得开始录音")
        XCTAssertEqual(harness.secureRefusals, 1)
        XCTAssertEqual(harness.metrics.map(\.outcome), [.secureField])
        XCTAssertTrue(harness.metrics.first?.summaryLine().contains("outcome=secure_field") == true)

        // 离开密码框后立刻可以正常听写。
        harness.focus.isSecure = false
        harness.engine.script(text: "恢复")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["恢复"])
    }

    func testFocusMovingToSecureFieldBeforeInsertionCopiesInstead() async {
        let harness = await makeHarness()
        harness.engine.script(text: "不能插进密码框")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.focus.isSecure = true // 录音中途焦点移到了密码框
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty)
        XCTAssertEqual(harness.textInsertion.copiedTexts, ["不能插进密码框"])
        XCTAssertEqual(harness.results.map(\.kind), [.copiedFocusChanged])
        guard case .error(let message) = harness.states.last else { return XCTFail("应以 .error 收尾") }
        XCTAssertEqual(message, "目标是密码输入框，结果已复制到剪贴板")
    }

    // MARK: - 松键时仍在说话度量

    // MARK: - 剪贴板提前备份与回读度量

    func testClipboardBackupIsPreparedWhileRecognizingAndDiscardedAtEnd() async {
        let harness = await makeHarness()
        harness.engine.script(text: "有备份")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        XCTAssertEqual(harness.textInsertion.prepareCount, 0, "录音期间不备份")
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertEqual(harness.textInsertion.prepareCount, 1)
        XCTAssertGreaterThanOrEqual(harness.textInsertion.discardCount, 1, "收尾必须丢弃提前备份")
        XCTAssertEqual(harness.metrics.first?.clipBackupNanos, 5_000_000)
        XCTAssertTrue(harness.metrics.first?.summaryLine().contains("clip_backup=5") == true)
    }

    func testCancelDuringRecognizingDiscardsPreparedBackup() async {
        let harness = await makeHarness()
        harness.engine.script(text: "取消", delayNanoseconds: 400_000_000)
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        await settle()
        XCTAssertEqual(harness.textInsertion.prepareCount, 1)
        let before = harness.textInsertion.discardCount
        harness.hotkey.onCancel?()
        await settle()
        XCTAssertGreaterThan(harness.textInsertion.discardCount, before)
        try? await Task.sleep(nanoseconds: 500_000_000)
    }

    // MARK: - 卡键看门狗与锁屏 / 睡眠

    private final class FlagsBox: @unchecked Sendable {
        private let lock = NSLock()
        private var value: UInt64
        init(_ value: UInt64) { self.value = value }
        var current: UInt64 { lock.lock(); defer { lock.unlock() }; return value }
        func set(_ newValue: UInt64) { lock.lock(); value = newValue; lock.unlock() }
    }

    func testStuckKeyWatchdogFinishesRecordingAfterTwoReleasedPolls() async {
        let flags = FlagsBox(0x800000)
        let harness = await makeHarness(physicalFlags: { flags.current }, stuckKeyPollInterval: 0.05)
        harness.engine.script(text: "卡键后仍上屏")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration() // 期间观察到「按着」
        XCTAssertEqual(harness.audio.stopCallCount, 0)

        flags.set(0) // 物理上已松开，但松开事件丢了
        try? await Task.sleep(nanoseconds: 450_000_000)

        XCTAssertEqual(harness.audio.stopCallCount, 1)
        XCTAssertEqual(harness.hotkey.resetActiveStateCallCount, 1)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["卡键后仍上屏"])
    }

    /// 从没观察到过「按着」说明这条信号在当前机器上不可靠：绝不据此结束正常录音。
    func testStuckKeyWatchdogNeverActsWithoutObservingHeld() async {
        let harness = await makeHarness(physicalFlags: { 0 }, stuckKeyPollInterval: 0.05)
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        try? await Task.sleep(nanoseconds: 200_000_000)
        XCTAssertEqual(harness.audio.stopCallCount, 0)
        XCTAssertEqual(harness.states.last, .recording)
        harness.hotkey.onCancel?()
        await settle()
    }

    func testStuckKeyWatchdogDoesNotRunInToggleMode() async {
        let flags = FlagsBox(0x800000)
        let harness = await makeHarness(
            config: toggleConfig, physicalFlags: { flags.current }, stuckKeyPollInterval: 0.05
        )
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        flags.set(0)
        try? await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertEqual(harness.audio.stopCallCount, 0, "toggle 模式本来就不需要一直按着")
        harness.hotkey.onCancel?()
        await settle()
    }

    func testInterruptRecordingDiscardsSilentlyWithInterruptedOutcome() async {
        let harness = await makeHarness()
        harness.engine.script(text: "不应上屏")
        harness.hotkey.onPress?()
        await settle()
        harness.controller.interruptRecording()
        await settle()

        XCTAssertEqual(harness.audio.stopWithoutResultCallCount, 1)
        XCTAssertEqual(harness.cancelledCount, 0, "不弹「已取消」")
        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty)
        XCTAssertEqual(harness.states.last, .idle)
        XCTAssertEqual(harness.metrics.map(\.outcome), [.interrupted])
        XCTAssertTrue(harness.results.isEmpty)
    }

    func testInterruptDoesNotTouchRecognizingPhase() async {
        let harness = await makeHarness()
        harness.engine.script(text: "识别阶段不动", delayNanoseconds: 250_000_000)
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        await settle()
        harness.controller.interruptRecording()
        try? await Task.sleep(nanoseconds: 450_000_000)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["识别阶段不动"])
        XCTAssertEqual(harness.metrics.map(\.outcome), [.inserted])
    }

    // MARK: - 松键后补录

    func testReleaseTailCaptureAnnouncesRecognizingAtOnceAndStopsCaptureLater() async {
        let harness = await makeHarness(releaseTailCapture: 0.25)
        harness.engine.script(text: "补录之后")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        await settle()

        XCTAssertEqual(harness.states.last, .recognizing, "松键即切到「识别中」")
        XCTAssertEqual(harness.audio.stopCallCount, 0, "补录期间采集还没停")
        XCTAssertTrue(harness.hotkey.acceptsCancelWhenInactive, "补录期间 Esc 仍可取消")

        try? await Task.sleep(nanoseconds: 450_000_000)
        XCTAssertEqual(harness.audio.stopCallCount, 1)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["补录之后"])
        XCTAssertEqual(harness.states.filter { $0 == .recognizing }.count, 1, "「识别中」只宣布一次")
        XCTAssertEqual(harness.states.last, .idle)
    }

    func testEscDuringTailCaptureCancelsWithoutStoppingTwice() async {
        let harness = await makeHarness(releaseTailCapture: 0.25)
        harness.engine.script(text: "不该上屏")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        await settle()
        harness.hotkey.onCancel?()
        await settle()

        XCTAssertEqual(harness.cancelledCount, 1)
        XCTAssertEqual(harness.audio.stopWithoutResultCallCount, 1)
        try? await Task.sleep(nanoseconds: 350_000_000)
        XCTAssertEqual(harness.audio.stopCallCount, 0, "取消后延迟的 stop 必须作废")
        XCTAssertTrue(harness.textInsertion.insertedTexts.isEmpty)
    }

    func testSecondPressDuringTailCaptureIsIgnoredInToggleMode() async {
        let harness = await makeHarness(config: toggleConfig, releaseTailCapture: 0.25)
        harness.engine.script(text: "只停一次")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onPress?() // 结束，进入补录
        await settle()
        harness.hotkey.onPress?() // 补录期间再按：不能重复结束
        try? await Task.sleep(nanoseconds: 450_000_000)

        XCTAssertEqual(harness.audio.stopCallCount, 1)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["只停一次"])
    }

    func testDeviceChangeDuringTailCaptureStopsOnceAndKeepsRecognizing() async {
        let harness = await makeHarness(releaseTailCapture: 0.25)
        harness.engine.script(text: "设备变化也不丢")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        await settle()
        harness.audio.simulateDeviceChange() // 不补录：立即走 stop()
        try? await Task.sleep(nanoseconds: 450_000_000)

        XCTAssertEqual(harness.audio.stopCallCount, 1, "延迟的 stop 已被尾音到达作废，不会重复")
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["设备变化也不丢"])
    }

    func testStuckKeyWatchdogDoesNotCaptureTail() async {
        let flags = FlagsBox(0x800000)
        let harness = await makeHarness(
            physicalFlags: { flags.current }, stuckKeyPollInterval: 0.05, releaseTailCapture: 1.0
        )
        harness.engine.script(text: "卡键不补录")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        flags.set(0)
        try? await Task.sleep(nanoseconds: 400_000_000)

        XCTAssertEqual(harness.audio.stopCallCount, 1, "用户早已松手，不再等 1s 补录")
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["卡键不补录"])
    }

    func testShortRecordingIsStillDiscardedImmediatelyWithTailCapture() async {
        let harness = await makeHarness(releaseTailCapture: 0.25)
        harness.hotkey.onPress?()
        await settle()
        harness.hotkey.onRelease?()
        await settle()
        XCTAssertEqual(harness.audio.stopWithoutResultCallCount, 1)
        XCTAssertEqual(harness.audio.stopCallCount, 0)
        XCTAssertEqual(harness.metrics.map(\.outcome), [.discarded])
    }

    // MARK: - 事件出口、会话身份与关键路径

    /// 每段听写恰好一个结局：空结果只发 `.empty`，不再额外发一个会让浮窗立刻收起的「回到就绪」。
    func testEmptyRecognitionFinishesExactlyOnceWithEmpty() async {
        let harness = await makeHarness()
        harness.engine.script(text: "")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertEqual(harness.completions, [.empty])
        XCTAssertEqual(harness.states, [.recording, .recognizing, .idle])
    }

    /// 上一段被取消后，它迟到的尾音不能把新开始的这一段推进到「识别中」：
    /// 否则新录音的松键被忽略，麦克风一直开到 120 秒上限。
    func testStaleTailFromCancelledUtteranceDoesNotAffectNextRecording() async {
        let harness = await makeHarness()
        harness.engine.script(text: "第二段")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        let staleTail = harness.audio.onTailChunk
        harness.hotkey.onCancel?()
        harness.hotkey.onPress?()
        staleTail?([])
        await settle()

        XCTAssertEqual(harness.states.last, .recording, "迟到的尾音不属于当前这段听写")
        XCTAssertEqual(harness.audio.stopCallCount, 0)

        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertEqual(harness.audio.stopCallCount, 1)
        XCTAssertEqual(harness.textInsertion.insertedTexts, ["第二段"])
    }

    /// 松键后（补录期间）送来的音频不再发起预览：那次预览的结果反正会被丢弃，
    /// 却会占住 asrQueue，让终稿排在它后面。
    func testNoPreviewIsStartedAfterRelease() async {
        let harness = await makeHarness(releaseTailCapture: 0.25)
        harness.engine.script(text: "松键后不预览")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?() // 进入补录，采集还在继续
        harness.audio.onChunk?([Float](repeating: 0.3, count: 9_600))
        try? await Task.sleep(nanoseconds: 500_000_000)

        XCTAssertEqual(harness.textInsertion.insertedTexts, ["松键后不预览"])
        XCTAssertEqual(harness.metrics.first?.timings.previewRuns, 0)
        XCTAssertTrue(harness.previews.allSatisfy(\.isEmpty), "不应出现任何预览文字：\(harness.previews)")
    }

    /// AX 回读在插入之后异步完成：结局先到，度量随回读结果后到，且恰好一条。
    func testMetricsWaitForAsynchronousInsertVerification() async {
        let harness = await makeHarness()
        harness.engine.script(text: "回读")
        harness.textInsertion.defersVerification = true
        harness.textInsertion.verification = .ok
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertEqual(harness.completions, [.inserted(text: "回读", note: nil)])
        XCTAssertTrue(harness.metrics.isEmpty, "回读完成前不输出度量")

        harness.textInsertion.completeVerification()
        XCTAssertEqual(harness.metrics.count, 1)
        XCTAssertEqual(harness.metrics.first?.insertVerify, .ok)
        XCTAssertEqual(harness.recorder.events.suffix(2), ["finished", "metrics"])
    }

    /// AX 写入超时未确认：不能再粘贴一遍（目标应用随后处理完会出现两次），只复制到剪贴板并说明。
    func testUnconfirmedInsertionCopiesToClipboardWithoutRetrying() async {
        let harness = await makeHarness()
        harness.engine.script(text: "可能稍后出现")
        harness.textInsertion.result = .unconfirmed
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertEqual(harness.textInsertion.insertedTexts, ["可能稍后出现"], "只尝试插入一次")
        XCTAssertEqual(harness.textInsertion.copiedTexts, ["可能稍后出现"])
        XCTAssertEqual(harness.results.map(\.kind), [.copiedInsertFailed])
        XCTAssertEqual(harness.metrics.map(\.outcome), [.insertFailed])
        guard case .error(let message) = harness.states.last else { return XCTFail("应以 .error 收尾") }
        XCTAssertEqual(message, "目标应用响应太慢，文字可能稍后出现；结果已复制到剪贴板")
    }

    /// 松键进入 150ms 尾音补录期间收到迟到的 gestureCancelled 或系统中断，绝不能打断正在收尾的识别。
    func testTailCaptureIgnoresLateGestureCancelAndInterruptRecording() async {
        var config = AppConfig()
        config.hotkey = HotkeyConfig(modifiers: [], key: ModifierHotkey.rightCommand.rawValue, mode: .hold)
        let harness = await makeHarness(config: config, releaseTailCapture: 0.20)
        harness.engine.script(text: "尾音补录不丢")

        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?() // 进入 200ms 尾音补录窗口（isStoppingCapture == true）
        harness.hotkey.onGestureCancelled?()
        harness.controller.interruptRecording()
        try? await Task.sleep(nanoseconds: 450_000_000)

        XCTAssertEqual(harness.textInsertion.insertedTexts, ["尾音补录不丢"])
        XCTAssertEqual(harness.completions, [.inserted(text: "尾音补录不丢", note: nil)])
    }

    /// stop() 停机静默收尾时直接返回，不应向已关闭或正在重建的 UI 发送多余 `.preview("")`。
    func testStopDuringRecordingEmitsNoPreviewOrCompletion() async {
        let harness = await makeHarness()
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        let previewsBeforeStop = harness.previews.count

        harness.controller.stop()
        try? await Task.sleep(nanoseconds: 100_000_000)

        XCTAssertEqual(harness.previews.count, previewsBeforeStop, "shutdown 收尾不应再发送空预览事件")
        XCTAssertTrue(harness.completions.isEmpty)
    }

    /// 原地热更新麦克风策略与词汇表不重启热键监听（`startCallCount`/`stopCallCount` 不变），
    /// 新配置对下一段听写立即生效；仅热键配置本身改变时才重启 `HotkeyService`。
    func testHotUpdateAppliesAudioAndVocabularyWithoutRestartingHotkeyTap() async throws {
        let harness = await makeHarness()
        XCTAssertEqual(harness.hotkey.startCallCount, 1)
        XCTAssertEqual(harness.hotkey.stopCallCount, 0)

        var updated = AppConfig()
        updated.audio.inputDevice = "system"
        updated.vocabulary.entries = [VocabularyEntry(term: "VoiceTyper", aliases: ["沃斯太普"])]
        let scope = ConfigChangeScope.diff(from: AppConfig(), to: updated, llmAPIKeyChanged: false)
        try harness.controller.applyConfigInPlace(updated, llmAPIKey: nil, scope: scope)

        XCTAssertEqual(harness.hotkey.startCallCount, 1, "非热键变更不得重启 CGEventTap")
        XCTAssertEqual(harness.hotkey.stopCallCount, 0)

        // 下一段听写立刻用上新输入策略与新词汇替换。
        harness.engine.script(text: "我喜欢沃斯太普")
        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        try? await Task.sleep(nanoseconds: 300_000_000)

        XCTAssertEqual(harness.audio.startedPolicies.last, .systemDefault)
        XCTAssertEqual(harness.textInsertion.insertedTexts.last, "我喜欢 VoiceTyper")

        // 只有热键本身改变时才重启热键监听。
        var withNewHotkey = updated
        withNewHotkey.hotkey.mode = .toggle
        let hotkeyScope = ConfigChangeScope.diff(from: updated, to: withNewHotkey, llmAPIKeyChanged: false)
        try harness.controller.applyConfigInPlace(withNewHotkey, llmAPIKey: nil, scope: hotkeyScope)

        XCTAssertEqual(harness.hotkey.stopCallCount, 1)
        XCTAssertEqual(harness.hotkey.startCallCount, 2)
    }

    /// 正式开麦前必须先触发 `onWillStartAudioCapture`（用于先停掉设置页麦克风测试），再调用 `audioCaptureService.start`。
    func testOnWillStartAudioCaptureRunsStrictlyBeforeAudioStart() async {
        let harness = await makeHarness()
        var order: [String] = []
        harness.controller.onWillStartAudioCapture = {
            order.append("willStart")
        }
        harness.audio.onStart = {
            order.append("audioStart")
        }

        harness.hotkey.onPress?()
        XCTAssertEqual(order, ["willStart", "audioStart"])
        harness.controller.stop()
    }

    /// 松键后补录窗口遇到锁屏/睡眠中断：立即停麦并取消补录定时器，同时保留松键前已完成音频完成识别。
    func testInterruptRecordingDuringTailCaptureStopsMicImmediatelyWithoutExtraTailStop() async {
        let harness = await makeHarness(releaseTailCapture: 0.25)
        harness.engine.script(text: "松键前已说完")

        harness.hotkey.onPress?()
        await holdPastMinimumDuration()
        harness.hotkey.onRelease?()
        XCTAssertEqual(harness.audio.stopCallCount, 0, "进入补录窗口时麦克风尚未停止")

        harness.controller.interruptRecording()
        XCTAssertEqual(harness.audio.stopCallCount, 1, "系统中断必须立即停麦，不继续等待补录定时器")

        try? await Task.sleep(nanoseconds: 400_000_000)
        XCTAssertEqual(harness.audio.stopCallCount, 1, "补录定时器已取消，不得在恢复后再次停止或补采")
        XCTAssertEqual(harness.completions, [.inserted(text: "松键前已说完", note: nil)])
    }

    /// 启动成功但迟迟未收到首包音频：超时后停麦失败，不发起终稿或剪贴板备份。
    func testFirstAudioTimeoutStopsCaptureWithoutFinalizeOrClipboardBackup() async {
        let watchdogs = VoiceTyperController.CaptureWatchdogOptions(
            firstAudioTimeout: 0.08,
            stallTimeout: 0.20,
            maxRecordingDuration: 5.0,
            minFinalizeSamples: 4800
        )
        var config = AppConfig()
        config.hotkey = HotkeyConfig(modifiers: ["cmd"], key: "f2", mode: .toggle)
        let harness = await makeHarness(config: config, captureWatchdogs: watchdogs)

        harness.hotkey.onPress?()
        try? await Task.sleep(nanoseconds: 180_000_000)

        XCTAssertEqual(harness.audio.stopWithoutResultCallCount, 1)
        XCTAssertEqual(harness.textInsertion.prepareCount, 0)
        XCTAssertFalse(harness.controller.hasActiveSession)
        XCTAssertEqual(harness.metrics.map(\.outcome), [.failed])
    }

    /// 停口静音且已完成停口补刷后松手（非蓝牙）：智能跳过 150ms 补录等待直接停麦进终稿；
    /// 边说边松手或蓝牙输入仍保留补录窗口。
    func testSmartSkipReleaseTailCaptureAfterSilenceFlushAndKeepWhenSpeaking() async {
        // 1. 停口静音 + 完成补刷（非蓝牙）→ 立即跳过补录等待
        let skipped = await makeHarness(releaseTailCapture: 0.40) { audio in
            audio.activeInputDevice = ActiveInputDevice(name: "Built-in Mic", transport: .builtIn, switchedByAuto: false)
        }
        skipped.engine.script(text: "停口即出")
        skipped.hotkey.onPress?()
        skipped.audio.onChunk?([Float](repeating: 0.08, count: 8_000))
        skipped.audio.onLevel?(0.08)
        try? await Task.sleep(nanoseconds: 120_000_000)
        // 送入足够静音触发停口收尾刷新并等待刷新完成
        skipped.audio.onChunk?([Float](repeating: 0.0, count: 6_400))
        skipped.audio.onLevel?(0.001)
        try? await Task.sleep(nanoseconds: 250_000_000)
        skipped.audio.onLevel?(0.001)
        await settle()
        skipped.hotkey.onRelease?()
        XCTAssertEqual(skipped.audio.stopCallCount, 1, "停口补刷完成后松手应立即停麦跳过补录")
        try? await Task.sleep(nanoseconds: 250_000_000)
        XCTAssertEqual(skipped.metrics.first?.peakLevel, .normal)
        XCTAssertEqual(skipped.metrics.first?.noiseFloor, .silent)
        XCTAssertNotNil(skipped.metrics.first?.scene)

        // 2. 边说边松手（松键前 100ms 仍有语音）→ 保留补录窗口
        let speaking = await makeHarness(releaseTailCapture: 0.25) { audio in
            audio.activeInputDevice = ActiveInputDevice(name: "Built-in Mic", transport: .builtIn, switchedByAuto: false)
        }
        speaking.engine.script(text: "边说边松")
        speaking.hotkey.onPress?()
        await holdPastMinimumDuration()
        speaking.audio.onLevel?(0.09)
        await settle()
        speaking.hotkey.onRelease?()
        XCTAssertEqual(speaking.audio.stopCallCount, 0, "边说边松手必须保留 150ms 补录窗口")
        try? await Task.sleep(nanoseconds: 400_000_000)
        XCTAssertEqual(speaking.audio.stopCallCount, 1)
    }
}
