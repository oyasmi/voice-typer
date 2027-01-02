import AppKit
import Foundation

/// 结果卡片展示载荷（文本 + 结果去向计划 + 零文本关闭遥测）。
struct ResultCardPresentation: Equatable, Sendable {
    let text: String
    let plan: DispositionPlan
    let telemetry: ResultCardTelemetry
    let copied: Bool

    var enterArmed: Bool { copied && plan.enterArmed }
    var keycap: ResultCardKeycapKind { copied ? (plan.cardKeycap ?? .enterOrEscClose) : .enterOrEscClose }
}

/// 流式预览跨线程投递合并器：后台 SSE 解析高频到达时只保留最新一份全量快照，
/// 最多向主队列排队 1 次刷新，避免单字分片淹没主线程；首段立即送达，取消后清空。
private final class StreamPreviewCoalescer: @unchecked Sendable {
    private let lock = NSLock()
    private var latest: String?
    private var scheduled = false

    func enqueue(_ preview: String) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        latest = preview
        if scheduled { return false }
        scheduled = true
        return true
    }

    func drain() -> String? {
        lock.lock()
        defer { lock.unlock() }
        let value = latest
        latest = nil
        scheduled = false
        return value
    }

    func clear() {
        lock.lock()
        latest = nil
        scheduled = false
        lock.unlock()
    }
}

@MainActor
final class VoiceTyperController {
    /// 当前会话意图。
    enum SessionIntent: Equatable, Sendable {
        case dictate
        case selection(SelectionContext)
        case generate

        var metricsIntent: DictationMetrics.IntentKind {
            switch self {
            case .dictate: return .dictate
            case .selection: return .selection
            case .generate: return .generate
            }
        }

        var usesAssistant: Bool {
            switch self {
            case .dictate: return false
            case .selection, .generate: return true
            }
        }

        /// 当前会话是否针对只读选区。
        var isReadOnlySelection: Bool {
            if case .selection(let ctx) = self { return ctx.isReadOnly }
            return false
        }
    }

    /// 一段听写的结局，随 `Event.finished` 恰好发出一次（`stop()` 收尾的除外）。
    enum Completion: Equatable {
        /// 已上屏。`note` 是校对回落 / 被跳过的说明，`nil` 表示一切正常。
        case inserted(text: String, note: InsertionNote?)
        /// 结果需由结果卡片展示：已暂存剪贴板（关卡后 30 秒自动恢复），由结果卡片呈现。
        case resultCard(ResultCardPresentation)
        /// 识别链路跑通但一个字都没有：几乎总是没说话、麦克风静音或选错输入设备。
        case empty
        /// 用户按 Esc 主动取消。
        case cancelled
        /// 静默结束：短录音误触、单独修饰键被用作组合快捷键、锁屏 / 睡眠打断。
        case silent
        /// 失败或没能输入；参数是给用户看的说明（例如「目标窗口已变化，结果已复制到剪贴板」）。
        case error(String)
    }

    /// 控制器对外的全部通知，经唯一出口 `onEvent` 按发生顺序在主线程送达。
    ///
    /// 一段听写的事件序列：`phaseChanged(.recording)` → 过程事件 → `phaseChanged(.recognizing)`
    /// →（可能）`phaseChanged(.inserting)` →（可能）`resultAvailable` → `finished` → `metrics`。
    /// 结局要用到的信息（上屏文本、校对说明）都在 `finished` 里，消费方不必依赖事件之间的先后约定。
    enum Event {
        case phaseChanged(DictationPhase)
        /// 预览：上屏用的格式化全量文本，整体替换；空串表示清空。
        case preview(String)
        /// 非致命提示（预览失败、设备变化、上一段尚未完成…），不打断录音。
        case warning(String)
        /// 录音期间的实时音量电平（0…1 量级），供浮窗波形显示。
        case audioLevel(Float)
        /// 本地识别已出结果、开始等 LLM 校对：浮窗据此把「识别中」改成「校对中」。
        case correctionStarted
        /// 慢路径读取选区，尚未开始录音。
        case selectionWaiting(Bool)
        /// 改写与回复/生成指令已识别完毕、开始调用 `LLMAssistant`。
        case assistStarted(AssistTask)
        /// 流式首行 `<mode>` 标签解析完成时触发，供 HUD 从「处理中…」实时切换为「改写中…」/「回复中…」。
        case assistModeResolved(AssistMode)
        /// 改写与回复前置门禁拒止（无选区 / 超限 / 未配置 / 敏感剪贴板）。
        case assistRejected(AssistRouteDecision.RejectReason, String)
        /// 引擎未就绪而用户在等待。
        case engineWait(EngineWaitStage)
        /// 未就绪时按下热键，参数是 `blockedReason`。
        case blocked(String)
        /// 焦点在密码输入框，已拒绝开始听写。
        case secureFieldRefused
        /// 值得留存的结果：已输入、结果卡片、没输进去（已复制）、被取消但有预览、失败 / 超时但有已识别部分。
        /// 携带正交来源 `source` 与送达态 `kind`。
        case resultAvailable(String, DictationHistory.Kind, DictationHistory.Source)
        case finished(Completion)
        /// 每段听写恰好一次（`stop()` 收尾的除外），只含数字与枚举。走 AX 插入时要等回读，
        /// 会比 `finished` 晚约 50ms。
        case metrics(DictationMetrics)
        /// 底层热键事件 tap 被系统禁用且无法恢复（如权限被撤销），需协调器重新评估。
        case hotkeyTapInvalidated
    }

    /// 采集生命周期看门狗与尾包样本门槛；生产默认开启，单测可按需注入或关闭。
    struct CaptureWatchdogOptions: Equatable, Sendable {
        let firstAudioTimeout: TimeInterval
        let stallTimeout: TimeInterval
        let maxRecordingDuration: TimeInterval
        let minFinalizeSamples: Int

        static let production = CaptureWatchdogOptions(
            firstAudioTimeout: 6,
            stallTimeout: 6,
            maxRecordingDuration: 122,
            minFinalizeSamples: VoiceTyperController.defaultMinFinalizeSamples
        )

        static let disabled = CaptureWatchdogOptions(
            firstAudioTimeout: 0,
            stallTimeout: 0,
            maxRecordingDuration: 0,
            minFinalizeSamples: 0
        )
    }

    nonisolated static let defaultMinFinalizeSamples = 4800

    /// 一次听写的全部状态。控制器是它的唯一强持有者：一旦被下一段听写覆盖，
    /// 旧值必须先经过 `finish(_:)` 收尾，绝不能被静默替换。
    ///
    /// 只属于这一段听写的东西（预览兜底文本、电平、定时器）都放在这里：新的一段天然从干净状态开始，
    /// 迟到的回调凭 `id` 判断自己是否还属于当前听写。
    @MainActor
    private final class Utterance {
        let id: UInt64
        let session: LocalASRSession
        let intent: SessionIntent
        let slot: HotkeySlot
        let hotkeyConfig: HotkeyConfig
        let scene: AppSceneCategory
        /// 录音开始时的前台应用 pid；插入前据此判断焦点是否已变化。
        let expectedFrontmostPID: pid_t?
        /// 只会是 `.recording` 或 `.recognizing`：插入在 `finish(_:)` 里同步完成。
        var phase: DictationPhase = .recording
        var metrics: DictationMetrics
        /// 是否正在等待 `LLMAssistant` 返回（此时再按热键或 Esc 一律取消，绝不上屏口令）。
        var isAssisting = false
        var assistTask: Task<Void, Never>?
        /// 松键后的补录窗口：音频仍在采集，但用户视角已经进入「识别中」。
        var isStoppingCapture = false
        /// 「识别中」状态是否已经对外宣布过（补录时松键即宣布，尾音到达时不再重复）。
        var announcedRecognizing = false
        var pendingStop: DispatchWorkItem?
        /// 最近一次预览的原始文本（未格式化）：识别失败 / 取消时用户唯一能找回的内容。
        var previewText = ""
        /// 本次录音出现过的最大线性 RMS 电平（静音探测用）。
        var peakLevel: Float = 0
        var hasObservedLevels = false
        var observedLevels: [Float] = []
        /// 最近 150ms 的带时间戳电平样本，松键时据此判断用户是否仍在说话。
        var recentLevels: [(at: UInt64, level: Float)] = []
        var silenceProbes: [DispatchWorkItem] = []
        var audioProgressTimer: DispatchWorkItem?
        var maxDurationTimer: DispatchWorkItem?
        var lastAudioProgressAt: UInt64?
        var deliveredSamples = 0
        /// 卡键看门狗：按住模式录音期间定期读热键的物理状态。
        var stuckKeyTimer: Timer?
        var stuckKeyReleasedPolls = 0
        /// 本次录音是否至少有一次观察到「物理上按着」。
        var stuckKeyObservedHeld = false

        init(
            id: UInt64,
            session: LocalASRSession,
            intent: SessionIntent = .dictate,
            slot: HotkeySlot = .dictation,
            hotkeyConfig: HotkeyConfig,
            scene: AppSceneCategory = .general,
            expectedFrontmostPID: pid_t?,
            metrics: DictationMetrics
        ) {
            self.id = id
            self.session = session
            self.intent = intent
            self.slot = slot
            self.hotkeyConfig = hotkeyConfig
            self.scene = scene
            self.expectedFrontmostPID = expectedFrontmostPID
            self.metrics = metrics
        }

        func stopStuckKeyWatchdog() {
            stuckKeyTimer?.invalidate()
            stuckKeyTimer = nil
            stuckKeyReleasedPolls = 0
        }

        func cancelSilenceProbes() {
            silenceProbes.forEach { $0.cancel() }
            silenceProbes.removeAll()
        }

        func cancelCaptureTimers() {
            audioProgressTimer?.cancel()
            audioProgressTimer = nil
            maxDurationTimer?.cancel()
            maxDurationTimer = nil
        }

        /// 收尾时撤掉这段听写挂着的全部定时器与在飞改写请求。
        func cancelTimers() {
            pendingStop?.cancel()
            pendingStop = nil
            cancelSilenceProbes()
            cancelCaptureTimers()
            stopStuckKeyWatchdog()
            assistTask?.cancel()
            assistTask = nil
        }
    }

    private enum Outcome {
        case text(String)
        case assistSucceeded(String, AssistTask, AssistMode?, Bool, String)
        case assistFailed(AssistFailureReason)
        case failed(String)
        case cancelled
        case discarded
        /// 单独修饰键被用作组合快捷键：静默丢弃，不弹"已取消"。
        case gestureDiscarded
        /// stop()：控制器整体停止，不发任何事件。
        case shutdown
        /// 锁屏 / 睡眠 / 切换用户打断了录音：静默丢弃，不弹「已取消」。
        case interrupted
    }

    private var config: AppConfig
    private let asrService: ASRService
    private var llmCorrector: LLMCorrector?
    /// 仅供单测注入外部打桩校对器；非 nil 时热更新不会覆盖该测试桩。
    private let hasLLMCorrectorOverride: Bool
    private var llmAssistant: (any AssistExecuting)?
    private let hasLLMAssistantOverride: Bool
    /// 独立本机校对效果诊断记录器；仅在 `config.llm.traceLog == true` 时启用。
    private let traceLogger: CorrectionTraceLogger?
    /// 由 `config.vocabulary` 编译；词汇变化时通过 `applyConfigInPlace` 原地热更新，无需重启热键监听。
    private var vocabularyReplacer: VocabularyReplacer
    private let hotkeyService: HotkeyListening
    private let audioCaptureService: AudioCapturing
    /// 内部可见仅为测试断言「协调器重建控制器后仍是同一个插入服务」。
    let textInsertionService: TextInserting
    private let selectionCaptureService: SelectionCapturing
    private let focusInspector: FocusInspecting
    private let finalizeWatchdogTimeoutProvider: (Double) -> TimeInterval
    private let releaseTailCapture: TimeInterval
    private let silenceProbeDelays: [TimeInterval]
    private let captureWatchdogs: CaptureWatchdogOptions
    private let physicalHotkeyFlags: () -> UInt64
    private let stuckKeyPollInterval: TimeInterval
    private let now: MonotonicClock

    private var active: Utterance?
    private var nextUtteranceID: UInt64 = 0
    private var isRunning = false
    /// 单独修饰键（hold）按下时确因焦点在密码框而跳过录音的标记，供干净单击松开时定向提示。
    private var pendingModifierSecureRefusal = false
    /// 仅当识别/校对/改写等待期收到一次新鲜的单独修饰键按下时登记，防止录音因上限/断流/换设备
    /// 自动结束之后，用户松开仍按住的修饰键误取消改写或误跳过校对。
    private var pendingPostRecordingActionSlot: HotkeySlot?
    /// 异步 L2 选区捕获代号与触发槽位：捕获期间松键 / 按 Esc / 手势作废时递增代号以作废迟到回调。
    private var pendingCaptureGeneration: UInt64 = 0
    private var pendingCaptureSlot: HotkeySlot?
    private var pendingCaptureTask: Task<Void, Never>?
    private var waitingNoticeTask: Task<Void, Never>?
    private var showingSelectionNotice = false
    private var wasSessionActive = false
    private var isCapturingSelection: Bool { pendingCaptureTask != nil }

    /// 当前活跃会话的意图与对应热键配置，供 `AppCoordinator` 驱动紫光 HUD。
    var activeSessionIntent: SessionIntent { active?.intent ?? .dictate }
    var activeSelectionUnavailable: Bool { active?.metrics.selectionUnavailable ?? false }
    var remainingModifierHUDDelay: TimeInterval {
        guard let start = active?.metrics.pressedAt else { return 0 }
        let current = now()
        let elapsed = current > start ? current - start : 0
        return max(0, 0.15 - Double(elapsed) / 1_000_000_000)
    }
    var activeHotkeyConfig: HotkeyConfig { active?.hotkeyConfig ?? config.hotkey }
    /// 是否存在进行中的会话（听写、改写或生成）。
    var hasActiveSession: Bool { active != nil || isCapturingSelection }
    /// 即将正式打开麦克风前回调（用于先停掉设置页麦克风测试，避免双路抢占设备）。
    var onWillStartAudioCapture: (() -> Void)?
    /// 会话忙闲状态变化回调（覆盖异步选区探测与活跃听写，供协调器同步设置页门禁与恢复后重装热键）。
    var onSessionActivityChanged: ((Bool) -> Void)?

    private func notifySessionActivityIfChanged() {
        let isActive = hasActiveSession
        guard isActive != wasSessionActive else { return }
        wasSessionActive = isActive
        onSessionActivityChanged?(isActive)
    }
    /// 供 `AppCoordinator` 在 `activateReadyState()` 中判断门禁态启动的 `.listenOnly` tap 是否需升级为主动 tap。
    var isUsingActiveTap: Bool { hotkeyService.isActiveTap }

    /// 非 nil 表示"热键监听已启动，但现在还不能听写"，字符串是给用户看的原因
    /// （缺权限、模型还在下载…）。只要输入监控权限具备，热键就照常监听，按下时把缺什么明确说出来。
    var blockedReason: String? {
        didSet {
            // 门禁期间不可能有进行中的听写，顺手关掉识别阶段的 Esc 取消窗口。
            if blockedReason != nil { hotkeyService.acceptsCancelWhenInactive = false }
        }
    }

    /// 派生自 `active`：不支持重叠听写，同一时刻只可能有一段录音在进行。
    private var isRecording: Bool { active?.phase == .recording }

    /// 录音时长低于此阈值的会话直接丢弃，避免处理误触产生的无意义音频（按下到松开，单调时钟）。
    private static let minimumRecordingNanos: UInt64 = 300_000_000

    /// 录音开始后的两次"是不是根本没采到声音"探测时刻（秒）。
    ///
    /// 1.5s 足以越过 CoreAudio 的启动延迟（实测 150~170ms）和用户按下热键后的起始停顿；
    /// 4.5s 再补一次，因为 HUD 的警告闪现只有 1.2s，一次很容易被没在看屏幕的人错过。
    /// 只探两次：真正静音说明设备有问题，多提示无益；正常说话时第一次探测就会被
    /// 电平否掉，不会打扰。
    static let silenceProbeDelays: [TimeInterval] = [1.5, 4.5]

    /// 正常松键后再补录这么久：按键到嘴停之间用户往往还在说最后半个字，`tail_speech` 度量就是为量化这件事。
    /// 设为 0 即关闭补录、松键立即停止采集（回到 3.5.1 的行为）。
    /// 设备变化、达到上限、卡键看门狗触发的收尾不补录；补录期间 Esc 仍可取消。
    nonisolated static let defaultReleaseTailCapture: TimeInterval = 0.15

    private static let recentLevelWindowNanos: UInt64 = 150_000_000
    private nonisolated static let tailSpeechWindowNanos: UInt64 = 100_000_000

    /// 全部事件的唯一出口（见 `Event`），保证在主线程触发。
    var onEvent: ((Event) -> Void)?
    /// 结果卡片全局键控回调。
    var onResultCardDismissRequested: ((ResultCardDismissReason) -> Void)?
    var onResultCardEnterDisarmed: (() -> Void)?

    /// 同步结果卡片的全局键控状态；展示卡片时在主线程刷新当前键盘布局粘贴键码供后台事件 tap 使用。
    func setResultCardKeyState(visible: Bool, enterArmed: Bool, dismissOnPaste: Bool = true) {
        if visible {
            _ = PasteKeyResolver.currentPasteKeyCode()
        }
        hotkeyService.setResultCardKeyState(visible: visible, enterArmed: enterArmed, dismissOnPaste: dismissOnPaste)
    }

    /// 结果卡片关闭收口：解除全局键控拦截，并从关闭时刻起启动 30 秒剪贴板延迟恢复倒计时。
    /// 幂等守卫由应用级 `textInsertionService.scheduleDeferredClipboardRestore` 统一承担，避免控制器重建后孤立恢复任务。
    func notifyResultCardDismissed() {
        hotkeyService.setResultCardKeyState(visible: false, enterArmed: false, dismissOnPaste: false)
        textInsertionService.scheduleDeferredClipboardRestore(after: TextInsertionService.readOnlyClipboardRestoreDelay)
    }
    var isStarted: Bool { isRunning }

    /// 「已输入」之后的附加说明。
    struct InsertionNote: Equatable {
        let message: String
        /// 浮窗设为「不显示」时是否仍要提示（配置类问题，例如 API Key 失效，每次都会失败）。
        let showsWhenHUDHidden: Bool
    }

    /// 终稿看门狗时长：随录音时长放大，慢机上长录音不会被误判超时；真卡死仍会被发现。
    nonisolated static func finalizeWatchdogTimeout(audioSeconds: Double) -> TimeInterval {
        min(max(audioSeconds * 5, 30), 300)
    }

    /// 校对回落原因 → 给用户的一句话。
    static func insertionNote(for timings: ASRSessionTimings) -> InsertionNote? {
        if timings.llmResult == .skipped {
            return InsertionNote(message: L("已跳过智能校对"), showsWhenHUDHidden: false)
        }
        guard timings.llmResult == .fellBack else { return nil }
        let message: String
        switch timings.llmFallbackReason {
        case .timeout: message = L("智能校对超时，已输入识别原文。")
        case .network: message = L("无法连接智能校对服务，已输入识别原文。")
        case .auth: message = L("智能校对鉴权失败，请到「设置 → 识别」检查 API Key。已输入识别原文。")
        case .rateLimited: message = L("智能校对请求过于频繁，已输入识别原文。")
        case .emptyResult: message = L("智能校对没有返回有效结果，已输入识别原文。")
        case .server, .none: message = L("智能校对服务出错，已输入识别原文。")
        }
        return InsertionNote(message: message, showsWhenHUDHidden: timings.llmFallbackReason == .auth)
    }

    /// 当前录音实际使用的输入设备信息（含是否蓝牙自动切换），供 HUD 按需展示；`start` 成功后才有值。
    var recordingInputDevice: ActiveInputDevice? {
        audioCaptureService.activeInputDevice
    }

    /// 当前录音实际使用的输入设备名，供 HUD 显示；`start` 成功后才有值。
    var recordingInputDeviceName: String? {
        guard let name = audioCaptureService.activeInputDevice?.name.trimmingCharacters(in: .whitespacesAndNewlines),
              !name.isEmpty else { return nil }
        return name
    }

    /// - Parameter llmAPIKey: 校对用的 API Key。传 nil 时从 Keychain 读取；协调器传入它读到的值，
    ///   以便之后判断 Key 是否被改过（只改 Key 也要重建控制器才能生效）。
    init(
        config: AppConfig,
        asrService: ASRService,
        hotkeyService: HotkeyListening = HotkeyService(),
        audioCaptureService: AudioCapturing = AudioCaptureService(),
        textInsertionService: TextInserting = TextInsertionService(),
        selectionCaptureService: SelectionCapturing? = nil,
        focusInspector: FocusInspecting = AXFocusInspector(),
        llmAPIKey: String? = nil,
        assistAPIKey: String? = nil,
        llmCorrectorOverride: LLMCorrector? = nil,
        llmAssistantOverride: (any AssistExecuting)? = nil,
        traceLogger: CorrectionTraceLogger? = nil,
        finalizeWatchdogTimeout: @escaping (Double) -> TimeInterval = VoiceTyperController.finalizeWatchdogTimeout(audioSeconds:),
        releaseTailCapture: TimeInterval = VoiceTyperController.defaultReleaseTailCapture,
        silenceProbeDelays: [TimeInterval] = VoiceTyperController.silenceProbeDelays,
        captureWatchdogs: CaptureWatchdogOptions = .disabled,
        physicalHotkeyFlags: @escaping () -> UInt64 = HotkeyPhysicalState.currentFlags,
        stuckKeyPollInterval: TimeInterval = 0.25,
        now: @escaping MonotonicClock = systemMonotonicClock
    ) {
        self.now = now
        self.releaseTailCapture = releaseTailCapture
        self.silenceProbeDelays = silenceProbeDelays
        self.captureWatchdogs = captureWatchdogs
        self.physicalHotkeyFlags = physicalHotkeyFlags
        self.stuckKeyPollInterval = stuckKeyPollInterval
        self.focusInspector = focusInspector
        self.finalizeWatchdogTimeoutProvider = finalizeWatchdogTimeout
        self.config = config
        self.vocabularyReplacer = VocabularyReplacer(config.vocabulary)
        self.asrService = asrService
        self.hotkeyService = hotkeyService
        self.audioCaptureService = audioCaptureService
        self.textInsertionService = textInsertionService
        if let selectionCaptureService {
            self.selectionCaptureService = selectionCaptureService
        } else if let realInsertion = textInsertionService as? TextInsertionService {
            self.selectionCaptureService = SelectionCaptureService(
                focusInspector: focusInspector,
                textInsertionService: realInsertion
            )
        } else {
            self.selectionCaptureService = SelectionCaptureService(
                focusInspector: focusInspector,
                textInsertionService: TextInsertionService()
            )
        }
        self.traceLogger = traceLogger

        if let llmCorrectorOverride {
            self.llmCorrector = llmCorrectorOverride
            self.hasLLMCorrectorOverride = true
        } else {
            self.hasLLMCorrectorOverride = false
            self.llmCorrector = Self.makeLLMCorrector(from: config, apiKey: llmAPIKey)
        }

        if let llmAssistantOverride {
            self.llmAssistant = llmAssistantOverride
            self.hasLLMAssistantOverride = true
        } else {
            self.hasLLMAssistantOverride = false
            self.llmAssistant = Self.makeLLMAssistant(
                from: config,
                correctionKey: llmAPIKey,
                assistKey: assistAPIKey
            )
        }
    }

    private static func makeLLMCorrector(from config: AppConfig, apiKey: String?) -> LLMCorrector? {
        guard config.llm.enabled else { return nil }
        guard let chatURL = LLMEndpoint.chatCompletionsURL(from: config.llm.baseURL) else {
            AppLog.llm.error("LLM Base URL 无法解析为合法请求地址，本次运行禁用智能校对")
            return nil
        }
        return LLMCorrector(config: LLMCorrector.Config(
            chatCompletionsURL: chatURL,
            apiKey: apiKey ?? KeychainStore.loadLLMAPIKey(),
            model: config.llm.model,
            temperature: config.llm.temperature,
            maxTokens: config.llm.maxTokens,
            timeout: config.llm.timeout,
            stream: config.llm.stream
        ))
    }

    private static func makeLLMAssistant(
        from config: AppConfig,
        correctionKey: String?,
        assistKey: String?
    ) -> LLMAssistant? {
        guard config.assist.enabled else { return nil }
        let effectiveCorrectionKey = correctionKey ?? KeychainStore.loadAPIKey(slot: .llmCorrection)
        let effectiveAssistKey = assistKey ?? KeychainStore.loadAPIKey(slot: .llmAssist)
        switch AssistLLMResolver.resolve(
            correction: config.llm,
            correctionKey: effectiveCorrectionKey,
            assist: config.assist,
            assistKey: effectiveAssistKey
        ) {
        case .success(let resolved):
            return LLMAssistant(config: resolved)
        case .failure:
            return nil
        }
    }

    private var secondaryHotkeyConfig: HotkeyConfig? {
        (config.assist.enabled && config.assist.trigger == .dedicatedHotkey) ? config.assist.hotkey : nil
    }

    private func hotkeyConfig(for slot: HotkeySlot) -> HotkeyConfig {
        slot == .assist ? config.assist.hotkey : config.hotkey
    }

    /// 原地热更新运行期配置：
    /// - 修改音频策略、ASR 语言/卸载参数、自定义词汇、校对或改写 LLM 参数/API Key 时原地生效，**绝不重启 `CGEventTap`**；
    /// - 仅在 `scope.requiresHotkeyRestart` 且当前处于监听态时重启 `hotkeyService`。
    func applyConfigInPlace(
        _ newConfig: AppConfig,
        llmAPIKey: String?,
        assistAPIKey: String? = nil,
        scope: ConfigChangeScope
    ) throws {
        let validated = newConfig.validated()
        config = validated
        if scope.contains(.vocabulary) {
            vocabularyReplacer = VocabularyReplacer(validated.vocabulary)
        }
        if scope.contains(.llm), !hasLLMCorrectorOverride {
            llmCorrector = Self.makeLLMCorrector(from: validated, apiKey: llmAPIKey)
        }
        if scope.contains(.assist), !hasLLMAssistantOverride {
            llmAssistant = Self.makeLLMAssistant(
                from: validated,
                correctionKey: llmAPIKey,
                assistKey: assistAPIKey
            )
        }
        if scope.requiresHotkeyRestart, isRunning {
            hotkeyService.stop()
            do {
                try hotkeyService.start(primary: validated.hotkey, secondary: secondaryHotkeyConfig)
            } catch {
                isRunning = false
                throw error
            }
        }
    }

    func start() throws {
        guard !isRunning else { return }

        // 同时绑定单槽（兼容旧单测替身）与双槽回调（实机 HotkeyService 仅触发 onSlot*，不双发）。
        hotkeyService.onPress = { [weak self] in
            MainActor.assumeIsolated { self?.handleHotkeyPress(slot: .dictation) }
        }
        hotkeyService.onRelease = { [weak self] in
            MainActor.assumeIsolated { self?.handleHotkeyRelease(slot: .dictation) }
        }
        hotkeyService.onGestureCancelled = { [weak self] in
            MainActor.assumeIsolated { self?.discardByGesture(slot: .dictation) }
        }
        hotkeyService.onSlotPress = { [weak self] slot in
            MainActor.assumeIsolated { self?.handleHotkeyPress(slot: slot) }
        }
        hotkeyService.onSlotRelease = { [weak self] slot in
            MainActor.assumeIsolated { self?.handleHotkeyRelease(slot: slot) }
        }
        hotkeyService.onSlotGestureCancelled = { [weak self] slot in
            MainActor.assumeIsolated { self?.discardByGesture(slot: slot) }
        }
        hotkeyService.onCancel = { [weak self] in
            MainActor.assumeIsolated { self?.cancelByUser() }
        }
        hotkeyService.onTapInvalidated = { [weak self] in
            MainActor.assumeIsolated { self?.emit(.hotkeyTapInvalidated) }
        }
        hotkeyService.onResultCardDismiss = { [weak self] reason in
            MainActor.assumeIsolated { self?.onResultCardDismissRequested?(reason) }
        }
        hotkeyService.onResultCardEnterDisarmed = { [weak self] in
            MainActor.assumeIsolated { self?.onResultCardEnterDisarmed?() }
        }
        let clock = now
        audioCaptureService.onLevel = { [weak self] level in
            let receivedAt = clock()
            DispatchQueue.main.async { [weak self] in
                MainActor.assumeIsolated { self?.handleLevel(level, receivedAt: receivedAt) }
            }
        }
        audioCaptureService.onDeviceChanged = { [weak self] in
            MainActor.assumeIsolated { self?.handleDeviceChanged() }
        }
        try hotkeyService.start(primary: config.hotkey, secondary: secondaryHotkeyConfig)
        isRunning = true
    }

    func stop() {
        pendingPostRecordingActionSlot = nil
        cancelPendingSelectionCapture()
        hotkeyService.acceptsCancelWhenInactive = false
        hotkeyService.setResultCardKeyState(visible: false, enterArmed: false, dismissOnPaste: false)
        hotkeyService.stop()
        audioCaptureService.stopWithoutResult()
        if active != nil {
            finish(.shutdown)
        }
        isRunning = false
    }

    private func clearSelectionNotice() {
        waitingNoticeTask?.cancel()
        waitingNoticeTask = nil
        if showingSelectionNotice {
            showingSelectionNotice = false
            emit(.selectionWaiting(false))
        }
    }

    private func cancelPendingSelectionCapture() {
        clearSelectionNotice()
        if isCapturingSelection { hotkeyService.acceptsCancelWhenInactive = false }
        pendingCaptureGeneration &+= 1
        pendingCaptureSlot = nil
        pendingCaptureTask?.cancel()
        pendingCaptureTask = nil
        notifySessionActivityIfChanged()
    }

    /// 暂停全局热键监听但不销毁进行中的听写。
    func suspendHotkeyListening() {
        hotkeyService.stop()
    }

    func resumeHotkeyListening() throws {
        guard isRunning else { return }
        do {
            try hotkeyService.start(primary: config.hotkey, secondary: secondaryHotkeyConfig)
        } catch {
            isRunning = false
            throw error
        }
    }

    private func emit(_ event: Event) {
        onEvent?(event)
    }

    /// `id` 仍是当前这段听写时返回它；迟到的回调凭此判断，不能作用到下一段听写上。
    private func activeUtterance(_ id: UInt64) -> Utterance? {
        guard let utterance = active, utterance.id == id else { return nil }
        return utterance
    }

    // MARK: - 录音流程

    /// 热键按下的唯一入口，按槽位与对应 `hotkey.mode` 分发。
    private func handleHotkeyPress(slot: HotkeySlot) {
        let pressedAt = now()
        guard isRunning else { return }
        let slotHotkey = hotkeyConfig(for: slot)
        if active == nil, let blockedReason {
            if !slotHotkey.isModifierOnly { emit(.blocked(blockedReason)) }
            return
        }

        // 若有活跃会话，另一槽位按下直接忽略（单会话独占）。
        if let utterance = active, utterance.slot != slot {
            return
        }

        // 等待 LLM 期间再按触发它的热键：
        // - 常规听写校对中 = 跳过校对直接上屏识别原文；
        // - 改写与回复/生成 LLM 等待期 = 取消本次请求，原选区保持不变（严禁上屏口令！）。
        if let utterance = active, utterance.phase == .recognizing {
            if utterance.isAssisting {
                if slotHotkey.isModifierOnly {
                    pendingPostRecordingActionSlot = slot
                } else {
                    cancelByUser()
                }
                return
            }
            if utterance.session.isCorrecting {
                if slotHotkey.isModifierOnly {
                    pendingPostRecordingActionSlot = slot
                } else {
                    skipCorrectionByUser()
                }
                return
            }
        }

        switch slotHotkey.mode {
        case .hold:
            beginRecording(slot: slot, pressedAt: pressedAt, announcesRefusal: !slotHotkey.isModifierOnly)
        case .toggle:
            if slotHotkey.isModifierOnly { return }
            if isCapturingSelection, slot == pendingCaptureSlot {
                cancelPendingSelectionCapture()
                return
            }
            if isRecording {
                finishRecording()
            } else {
                beginRecording(slot: slot, pressedAt: pressedAt)
            }
        }
    }

    /// 热键松开。仅 `.hold` 模式与单独修饰键的 `.toggle` 模式有意义。
    private func handleHotkeyRelease(slot: HotkeySlot) {
        guard isRunning else { return }
        let slotHotkey = hotkeyConfig(for: slot)
        if let blockedReason {
            if slotHotkey.isModifierOnly { emit(.blocked(blockedReason)) }
            return
        }

        // 按住模式松手或单修饰键切换模式再次单击时，作废尚未完成的捕获。
        if isCapturingSelection, slot == pendingCaptureSlot, slotHotkey.mode == .hold || slotHotkey.isModifierOnly {
            cancelPendingSelectionCapture()
            return
        }

        if let utterance = active, utterance.slot != slot {
            return
        }

        if pendingPostRecordingActionSlot == slot {
            pendingPostRecordingActionSlot = nil
            if let utterance = active, utterance.phase == .recognizing, utterance.slot == slot {
                if utterance.isAssisting {
                    cancelByUser()
                } else if utterance.session.isCorrecting {
                    skipCorrectionByUser()
                }
            }
            return
        }

        if slotHotkey.isModifierOnly, let utterance = active, utterance.phase == .recognizing {
            // 仅响应本次等待期间新鲜按下产生的动作，忽略录音自动收尾后仍按住的旧修饰键松开事件。
            return
        }

        switch slotHotkey.mode {
        case .hold:
            if active == nil, slotHotkey.isModifierOnly, pendingModifierSecureRefusal {
                pendingModifierSecureRefusal = false
                _ = refuseIfFocusIsSecure(slot: slot, pressedAt: now(), alreadyChecked: true)
            } else {
                pendingModifierSecureRefusal = false
                finishRecording()
            }
        case .toggle:
            guard slotHotkey.isModifierOnly else { return }
            if isRecording {
                finishRecording()
            } else {
                beginRecording(slot: slot, pressedAt: now())
            }
        }
    }

    /// 单独修饰键（hold 模式）或 Fn 在按住期间被用作组合快捷键：静默丢弃本次录音，不弹任何提示。
    private func discardByGesture(slot: HotkeySlot) {
        pendingModifierSecureRefusal = false
        if pendingPostRecordingActionSlot == slot {
            pendingPostRecordingActionSlot = nil
        }
        if isCapturingSelection, slot == pendingCaptureSlot {
            cancelPendingSelectionCapture()
            return
        }
        let slotHotkey = hotkeyConfig(for: slot)
        let acceptsDiscard = (slotHotkey.mode == .hold) || (slotHotkey.kind == .fn)
        guard acceptsDiscard,
              let utterance = active,
              utterance.slot == slot,
              utterance.phase == .recording,
              !utterance.isStoppingCapture else { return }
        audioCaptureService.stopWithoutResult()
        finish(.gestureDiscarded)
    }

    private func beginRecording(slot: HotkeySlot, pressedAt: UInt64, announcesRefusal: Bool = true) {
        pendingModifierSecureRefusal = false
        guard isRunning else { return }
        guard active == nil, !isCapturingSelection else {
            if announcesRefusal { emit(.warning(L("上一段听写尚未完成"))) }
            return
        }
        let slotHotkey = hotkeyConfig(for: slot)
        let isSecure = focusInspector.isFocusedElementSecure()

        // 关闭改写与回复或独立热键模式下按主热键：0 次选区探测。
        let needsSelectionProbe = config.assist.enabled
            && (slot == .assist || config.assist.trigger == .sharedHotkey)

        if !needsSelectionProbe {
            let decision = AssistTriggerRouter.route(
                assistEnabled: config.assist.enabled,
                trigger: config.assist.trigger,
                slot: slot,
                isSecureField: isSecure,
                probe: .none,
                generateWithoutSelection: config.assist.generateWithoutSelection,
                llmConfigured: llmAssistant != nil
            )
            applyRouteDecision(
                decision,
                slot: slot,
                captureResult: .none,
                probeNanos: nil,
                pressedAt: pressedAt,
                announcesRefusal: announcesRefusal
            )
            return
        }

        if isSecure {
            if announcesRefusal {
                _ = refuseIfFocusIsSecure(slot: slot, pressedAt: pressedAt, alreadyChecked: true)
            } else if slotHotkey.isModifierOnly {
                pendingModifierSecureRefusal = true
            }
            return
        }

        let probeStartedAt = now()
        let targetPID = NSWorkspace.shared.frontmostApplication?.processIdentifier
        let maxChars = config.assist.maxSelectionChars
        let probe = selectionCaptureService.captureSyncL1(maxChars: maxChars)
        guard NSWorkspace.shared.frontmostApplication?.processIdentifier == targetPID else { return }
        // 共享热键在未配置 AI 服务时仅执行快速只读 L1（防止有选区时误覆写原文），
        // 绝不进入慢激活异步重试或 L2 剪贴板复制兜底，保证无选区日常听写零额外延迟与零剪贴板触碰。
        let allowSlowProbe = slot == .assist || llmAssistant != nil
        let retry = allowSlowProbe && selectionCaptureService.activationPending
        guard retry || (allowSlowProbe && needsClipboard(after: probe, slot: slot)) else {
            completeSelection(probe, slot: slot, probeStartedAt: probeStartedAt, isSecure: isSecure,
                              pressedAt: pressedAt, announcesRefusal: announcesRefusal)
            return
        }

        pendingCaptureGeneration &+= 1
        let generation = pendingCaptureGeneration
        pendingCaptureSlot = slot
        hotkeyService.acceptsCancelWhenInactive = true
        let threshold: UInt64 = slotHotkey.isModifierOnly ? 150_000_000 : 80_000_000
        let delay = threshold - min(threshold, now() &- pressedAt)
        waitingNoticeTask = Task { @MainActor [weak self] in
            do { try await Task.sleep(nanoseconds: delay) } catch { return }
            guard let self, !Task.isCancelled, self.pendingCaptureGeneration == generation,
                  self.isCapturingSelection else { return }
            self.showingSelectionNotice = true
            self.emit(.selectionWaiting(true))
        }
        pendingCaptureTask = Task { @MainActor [weak self] in
            guard let self, !Task.isCancelled, self.pendingCaptureGeneration == generation else { return }
            var result = probe
            if retry {
                result = await self.selectionCaptureService.retryActivatedSelection(maxChars: maxChars)
                guard !Task.isCancelled, self.pendingCaptureGeneration == generation else { return }
            }
            if NSWorkspace.shared.frontmostApplication?.processIdentifier == targetPID,
               !retry || self.needsClipboard(after: result, slot: slot) {
                result = await self.selectionCaptureService.capture(allowClipboardFallback: true, maxChars: maxChars)
            }
            guard self.pendingCaptureGeneration == generation else { return }
            self.pendingCaptureSlot = nil
            self.pendingCaptureTask = nil
            self.hotkeyService.acceptsCancelWhenInactive = false
            self.clearSelectionNotice()
            guard self.isRunning, self.active == nil, self.blockedReason == nil,
                  NSWorkspace.shared.frontmostApplication?.processIdentifier == targetPID else {
                self.notifySessionActivityIfChanged()
                return
            }
            self.completeSelection(result, slot: slot, probeStartedAt: probeStartedAt,
                                   isSecure: self.focusInspector.isFocusedElementSecure(),
                                   pressedAt: pressedAt, announcesRefusal: announcesRefusal)
            self.notifySessionActivityIfChanged()
        }
        notifySessionActivityIfChanged()
    }

    private func needsClipboard(after probe: SelectionCaptureResult, slot: HotkeySlot) -> Bool {
        switch probe {
        case .none, .unavailable, .whitespaceOnly:
            if slot == .assist { return true }
            guard llmAssistant != nil else { return false }
            return selectionCaptureService.shouldFallbackToClipboardInSharedMode(after: probe)
        case .captured, .oversized, .conflict, .secureField, .blockedSensitiveClipboard:
            return false
        }
    }

    private func completeSelection(_ result: SelectionCaptureResult, slot: HotkeySlot,
                                   probeStartedAt: UInt64, isSecure: Bool, pressedAt: UInt64, announcesRefusal: Bool) {
        let decision = AssistTriggerRouter.route(
            assistEnabled: config.assist.enabled, trigger: config.assist.trigger, slot: slot,
            isSecureField: isSecure, probe: result.probeOutcome,
            generateWithoutSelection: config.assist.generateWithoutSelection, llmConfigured: llmAssistant != nil
        )
        applyRouteDecision(decision, slot: slot, captureResult: result,
                           probeNanos: now() &- probeStartedAt, pressedAt: pressedAt,
                           announcesRefusal: announcesRefusal)
    }

    private func applyRouteDecision(
        _ decision: AssistRouteDecision,
        slot: HotkeySlot,
        captureResult: SelectionCaptureResult,
        probeNanos: UInt64?,
        pressedAt: UInt64,
        announcesRefusal: Bool
    ) {
        let slotHotkey = hotkeyConfig(for: slot)
        switch decision {
        case .dictate:
            beginDictationSession(
                slot: slot,
                intent: .dictate,
                selectionUnavailable: captureResult == .unavailable,
                probeNanos: probeNanos,
                pressedAt: pressedAt
            )
        case .selection:
            guard case .captured(let ctx) = captureResult else { return }
            beginDictationSession(
                slot: slot,
                intent: .selection(ctx),
                probeNanos: probeNanos,
                pressedAt: pressedAt
            )
        case .generate:
            beginDictationSession(
                slot: slot,
                intent: .generate,
                probeNanos: probeNanos,
                pressedAt: pressedAt
            )
        case .reject(let reason):
            if reason == .secureField {
                if announcesRefusal {
                    _ = refuseIfFocusIsSecure(slot: slot, pressedAt: pressedAt, alreadyChecked: true)
                } else if slotHotkey.isModifierOnly {
                    pendingModifierSecureRefusal = true
                }
                return
            }
            emitAssistRejection(
                reason,
                slot: slot,
                captureResult: captureResult,
                probeNanos: probeNanos,
                pressedAt: pressedAt
            )
        }
    }

    private func emitAssistRejection(
        _ reason: AssistRouteDecision.RejectReason,
        slot: HotkeySlot,
        captureResult: SelectionCaptureResult,
        probeNanos: UInt64?,
        pressedAt: UInt64
    ) {
        let slotHotkey = hotkeyConfig(for: slot)
        var metrics = DictationMetrics(
            sessionID: UInt16.random(in: .min ... .max),
            mode: slotHotkey.mode,
            hotkey: slotHotkey.kind,
            pressedAt: pressedAt
        )
        metrics.intent = .selection
        metrics.selectionProbeNanos = probeNanos
        metrics.selectionSource = captureResult.source
        if case .oversized(let count) = captureResult {
            metrics.selectionCharCount = count
        } else if case .captured(let ctx) = captureResult {
            metrics.selectionCharCount = ctx.charCount
        }

        let detail: String
        switch reason {
        case .conflict:
            metrics.outcome = .noSelection
            detail = L("选区无法确认，请重新选择文字")
        case .noSelection:
            metrics.outcome = .noSelection
            detail = L("请先选中文字")
        case .sensitiveClipboard:
            metrics.outcome = .noSelection
            detail = L("当前剪贴板含受保护内容，已跳过")
        case .terminalBlocked:
            metrics.outcome = .noSelection
            detail = L("请先选中文字")
        case .selectionTooLong:
            metrics.outcome = .selectionTooLong
            detail = LF("选中的文字超过 %d 字，已跳过", config.assist.maxSelectionChars)
        case .assistNotConfigured:
            metrics.outcome = .assistNotConfigured
            detail = L("请先在「改写与回复」设置中配置模型与 API Key")
        case .secureField:
            metrics.outcome = .secureField
            detail = L("当前是密码输入框，VoiceTyper 不会在这里听写")
        }
        metrics.doneAt = now()
        emit(.assistRejected(reason, detail))
        emit(.metrics(metrics))
    }

    /// 焦点在密码框时拒绝听写并说明原因，度量照常上报一行。返回是否拒绝。
    private func refuseIfFocusIsSecure(slot: HotkeySlot = .dictation, pressedAt: UInt64, alreadyChecked: Bool = false) -> Bool {
        guard alreadyChecked || focusInspector.isFocusedElementSecure() else { return false }
        let slotHotkey = hotkeyConfig(for: slot)
        var metrics = DictationMetrics(
            sessionID: UInt16.random(in: .min ... .max),
            mode: slotHotkey.mode,
            hotkey: slotHotkey.kind,
            pressedAt: pressedAt
        )
        metrics.outcome = .secureField
        metrics.doneAt = now()
        AppLog.app.info("焦点在密码输入框，拒绝开始听写")
        emit(.secureFieldRefused)
        emit(.metrics(metrics))
        return true
    }

    private func skipCorrectionByUser() {
        guard let session = active?.session, session.skipCorrection() else { return }
        AppLog.llm.info("用户跳过了智能校对")
    }

    /// - Parameter captureTail: 是否在松键后补录 `releaseTailCapture`。卡键看门狗触发时用户早已松手，不补录。
    private func finishRecording(captureTail: Bool = true) {
        guard let utterance = active, utterance.phase == .recording, !utterance.isStoppingCapture else { return }
        let releasedAt = now()
        utterance.metrics.releasedAt = releasedAt
        utterance.stopStuckKeyWatchdog()
        // 只采数据：松键时是否仍在说话。
        let tailSpeech = Self.tailSpeechDetected(
            levels: utterance.recentLevels, releasedAt: releasedAt, threshold: AppConstants.silenceRMSThreshold
        )
        utterance.metrics.tailSpeech = tailSpeech

        // 短录音过滤：低于阈值的录音视为误触，立即取消。
        let pressedAt = utterance.metrics.pressedAt
        if releasedAt >= pressedAt, releasedAt - pressedAt < Self.minimumRecordingNanos {
            AppLog.audio.info("录音时长低于阈值，已丢弃")
            audioCaptureService.stopWithoutResult()
            finish(.discarded)
            return
        }

        // 先读取会话停口静音补刷状态，再停预览：非蓝牙输入在松键前 100ms 已无声且会话已完成停口补刷时，
        // 直接跳过 150ms 补录等待立即进终稿。
        let canSkipTail = utterance.metrics.inputTransport != .bluetooth
            && !tailSpeech
            && utterance.session.canSkipReleaseTailCapture

        // 松键之后发起的预览，结果反正会被丢弃，却会占住串行的 asrQueue、让终稿排在它后面。
        utterance.session.stopPreviews()

        if captureTail, releaseTailCapture > 0, !canSkipTail {
            beginTailCapture(for: utterance)
            return
        }

        // stop() 触发 onTailChunk → handleCaptureEnded：phase 在那里推进到 .recognizing 并 finalize。
        audioCaptureService.stop()
    }

    /// 松键后补录一小段：浮窗立即切到「识别中」，采集延后 `releaseTailCapture` 再停。
    /// 期间 phase 仍是 `.recording`（Esc 走「录音中取消」那条路，丢弃采集），到点或设备变化 / 达到上限
    /// 触发的 `stop()` 才把 phase 推进到 `.recognizing` 并 finalize。
    private func beginTailCapture(for utterance: Utterance) {
        utterance.isStoppingCapture = true
        utterance.announcedRecognizing = true
        // 已对外切入「识别中」，立即撤掉静音探针与录制看门狗避免补录窗口内误报。
        utterance.cancelSilenceProbes()
        utterance.cancelCaptureTimers()
        hotkeyService.acceptsCancelWhenInactive = true
        emit(.phaseChanged(.recognizing))
        let item = DispatchWorkItem { [weak self, weak utterance] in
            guard let self, let utterance, self.active === utterance,
                  utterance.isStoppingCapture, utterance.phase == .recording else { return }
            self.audioCaptureService.stop()
        }
        utterance.pendingStop = item
        DispatchQueue.main.asyncAfter(deadline: .now() + releaseTailCapture, execute: item)
    }

    /// 锁屏 / 睡眠 / 切换用户时由协调器调用：录音阶段静默丢弃（没有人在听，也不弹「已取消」）；
    /// 松键后的补录窗口立即取消补录定时器并停麦，保留松键前已完成音频继续识别、禁止恢复后继续补采；
    /// 已进入识别阶段的任务沿用现有焦点与目标复核。
    func interruptRecording() {
        pendingPostRecordingActionSlot = nil
        if isCapturingSelection { cancelPendingSelectionCapture() }
        guard let utterance = active, utterance.phase == .recording else { return }
        if utterance.isStoppingCapture {
            utterance.pendingStop?.cancel()
            utterance.pendingStop = nil
            audioCaptureService.stop()
            return
        }
        audioCaptureService.stopWithoutResult()
        finish(.interrupted)
    }

    /// 松键前 100ms 内是否出现过高于静音阈值的电平。
    nonisolated static func tailSpeechDetected(
        levels: [(at: UInt64, level: Float)], releasedAt: UInt64, threshold: Float
    ) -> Bool {
        levels.contains { sample in
            sample.at <= releasedAt && releasedAt &- sample.at <= tailSpeechWindowNanos && sample.level >= threshold
        }
    }

    /// 从会话观察到的 RMS 电平序列估算环境底噪（取 15 分位）。
    nonisolated static func estimateNoiseFloor(_ levels: [Float]) -> Float {
        guard !levels.isEmpty else { return 0 }
        let sorted = levels.sorted()
        let index = min(sorted.count - 1, max(0, Int(Double(sorted.count - 1) * 0.15)))
        return sorted[index]
    }

    private func handleLevel(_ level: Float, receivedAt: UInt64) {
        // 过滤非录音阶段或上一段听写残留在主队列中的迟到电平，避免跨会话污染 peakLevel。
        guard let utterance = active,
              utterance.phase == .recording,
              receivedAt >= utterance.metrics.pressedAt else { return }
        if utterance.metrics.firstBufferAt == nil {
            utterance.metrics.firstBufferAt = receivedAt
        }
        // 持续全零 PCM 同样会推进最后音频活动时间，避免把正常安静误判成收音断流。
        utterance.lastAudioProgressAt = receivedAt
        utterance.hasObservedLevels = true
        utterance.peakLevel = max(utterance.peakLevel, level)
        if utterance.observedLevels.count < 2400 {
            utterance.observedLevels.append(level)
        }
        utterance.recentLevels.append((receivedAt, level))
        utterance.recentLevels.removeAll { receivedAt &- $0.at > Self.recentLevelWindowNanos && receivedAt >= $0.at }
        emit(.audioLevel(level))
    }

    // MARK: 卡键看门狗

    private func startStuckKeyWatchdog(for utterance: Utterance) {
        guard utterance.hotkeyConfig.mode == .hold else { return }
        // 在同步开麦返回后立即采样一次物理按键态，避免首轮 250ms 轮询前丢事件导致看门狗永久失活。
        if HotkeyPhysicalState.isHeld(utterance.hotkeyConfig, flags: physicalHotkeyFlags()) {
            utterance.stuckKeyObservedHeld = true
        }
        let id = utterance.id
        let timer = Timer(timeInterval: stuckKeyPollInterval, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.pollHotkeyPhysicalState(utteranceID: id) }
        }
        // common 模式：菜单栏菜单展开（事件跟踪）期间也照常轮询。
        RunLoop.main.add(timer, forMode: .common)
        utterance.stuckKeyTimer = timer
    }

    private func pollHotkeyPhysicalState(utteranceID: UInt64) {
        guard let utterance = activeUtterance(utteranceID), utterance.phase == .recording,
              !utterance.isStoppingCapture else { return }
        if HotkeyPhysicalState.isHeld(utterance.hotkeyConfig, flags: physicalHotkeyFlags()) {
            utterance.stuckKeyObservedHeld = true
            utterance.stuckKeyReleasedPolls = 0
            return
        }
        guard utterance.stuckKeyObservedHeld else { return }
        utterance.stuckKeyReleasedPolls += 1
        guard utterance.stuckKeyReleasedPolls >= 2 else { return }
        // 连续两次判定已松开：松键事件丢了。按松键处理，并让热键服务复位，避免下一次按下被当成重复。
        AppLog.hotkey.warning("热键物理上已松开但没收到松开事件，按松键处理")
        utterance.stopStuckKeyWatchdog()
        hotkeyService.resetActiveState()
        finishRecording(captureTail: false)
    }

    /// 用户按 Esc 主动取消（录音中、识别中、改写与回复等待期、L2 捕获期均受理）。
    private func cancelByUser() {
        pendingPostRecordingActionSlot = nil
        if isCapturingSelection {
            cancelPendingSelectionCapture()
            return
        }
        guard let utterance = active else { return }
        if utterance.phase == .recording {
            audioCaptureService.stopWithoutResult()
        }
        finish(.cancelled)
    }

    /// 录音期间输入设备变化：`AudioCaptureService` 已自行走过 `stop()` → `onTailChunk`
    /// 把已采到的音频交给当前会话继续识别，这里只需要把"设备变了"这件事明确告知用户。
    private func handleDeviceChanged() {
        guard active != nil else { return }
        emit(.warning(L("输入设备已变化，本次录音已结束")))
    }

    /// 会话达到单段录音上限：不能任由用户继续说下去而内容被静默丢弃，主动走一次与
    /// 松键相同的收尾路径——`audioCaptureService.stop()` 会触发 `onTailChunk`，
    /// 把已录到的内容正常推进到 `.recognizing` 并 finalize 上屏。
    private func handleSessionCapped(utteranceID: UInt64) {
        guard activeUtterance(utteranceID)?.phase == .recording else { return }
        audioCaptureService.stop()
    }

    // MARK: - 识别路径

    private func beginDictationSession(
        slot: HotkeySlot,
        intent: SessionIntent,
        selectionUnavailable: Bool = false,
        probeNanos: UInt64?,
        pressedAt: UInt64
    ) {
        let frontmostApp = NSWorkspace.shared.frontmostApplication
        let scene = AppSceneCategory.from(bundleIdentifier: frontmostApp?.bundleIdentifier)
        let isRewrite = intent.usesAssistant
        // 改写与回复/生成模式下跳过日常校对 LLM、不提取 <asr_hints>、不写校对诊断日志。
        let sessionCorrector: LLMCorrector? = isRewrite ? nil : llmCorrector
        let traceEnabled = !isRewrite && config.llm.traceLog && traceLogger != nil
        let session = asrService.makeSession(
            llmCorrector: sessionCorrector,
            vocabulary: vocabularyReplacer,
            scene: isRewrite ? .general : scene,
            traceEnabled: traceEnabled,
            canRunCorrection: { [weak self] in
                guard let self else { return false }
                return !self.focusInspector.isFocusedElementSecure()
            },
            now: now
        )
        if isRewrite {
            llmAssistant?.warmUp()
        } else {
            llmCorrector?.warmUp()
        }
        let slotHotkey = hotkeyConfig(for: slot)
        nextUtteranceID &+= 1
        let id = nextUtteranceID
        var initialMetrics = DictationMetrics(
            sessionID: UInt16.random(in: .min ... .max),
            mode: slotHotkey.mode,
            hotkey: slotHotkey.kind,
            pressedAt: pressedAt
        )
        initialMetrics.intent = intent.metricsIntent
        initialMetrics.scene = scene
        initialMetrics.selectionProbeNanos = probeNanos
        initialMetrics.selectionUnavailable = selectionUnavailable
        if case .selection(let ctx) = intent {
            initialMetrics.selectionSource = ctx.source
            initialMetrics.selectionCharCount = ctx.charCount
            initialMetrics.selectionConfidence = ctx.editability
        }
        if isRewrite {
            initialMetrics.assistSource = llmAssistant?.sourceTag
        }

        let expectedPID: pid_t?
        if case .selection(let ctx) = intent, let capturedPID = ctx.frontmostPID {
            expectedPID = capturedPID
        } else {
            expectedPID = frontmostApp?.processIdentifier
        }

        let utterance = Utterance(
            id: id,
            session: session,
            intent: intent,
            slot: slot,
            hotkeyConfig: slotHotkey,
            scene: scene,
            expectedFrontmostPID: expectedPID,
            metrics: initialMetrics
        )

        session.onPartial = { [weak self] text in
            guard let self, let utterance = self.activeUtterance(id) else { return }
            utterance.previewText = text
            if utterance.phase == .recording, !utterance.isStoppingCapture,
               utterance.metrics.firstPreviewAt == nil, !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                utterance.metrics.firstPreviewAt = self.now()
            }
            self.emit(.preview(OutputFormatter.formatForOutput(text, vocabulary: self.vocabularyReplacer)))
        }
        session.onCorrectionPartial = { [weak self] text in
            guard let self, self.activeUtterance(id) != nil else { return }
            self.emit(.preview(OutputFormatter.formatForOutput(text, vocabulary: self.vocabularyReplacer)))
        }
        session.onFinal = { [weak self] text in
            guard let self, let utterance = self.activeUtterance(id) else { return }
            if utterance.intent.usesAssistant {
                self.beginAssistPhase(utterance: utterance, instructionText: text)
            } else {
                self.finish(.text(text))
            }
        }
        session.onWarning = { [weak self] message in
            guard let self, self.activeUtterance(id) != nil else { return }
            self.emit(.warning(message))
        }
        session.onError = { [weak self] message in
            // 具体识别异常已由 LocalASRSession 在产生错误的位置记录；这里只负责
            // 把错误转换为统一的会话收尾，避免同一故障重复写入系统日志。
            guard let self, self.activeUtterance(id) != nil else { return }
            self.finish(.failed(message))
        }
        session.onSessionCapped = { [weak self] in
            self?.handleSessionCapped(utteranceID: id)
        }
        session.onCorrectionStarted = { [weak self] in
            guard let self, self.activeUtterance(id) != nil else { return }
            self.emit(.correctionStarted)
        }
        session.onEngineWait = { [weak self] stage in
            guard let self, self.activeUtterance(id) != nil else { return }
            self.emit(.engineWait(stage))
        }

        // 采集回调来自音频投递队列：按序投递到主线程（DispatchQueue.main 严格先进先出），
        // 样本顺序与尾音在最后都由此保证。
        let clock = self.now
        audioCaptureService.onChunk = { [weak self, weak session] samples in
            let chunkAt = clock()
            DispatchQueue.main.async { [weak self, weak session] in
                MainActor.assumeIsolated {
                    if let self, let current = self.activeUtterance(id), !samples.isEmpty {
                        if current.metrics.firstBufferAt == nil {
                            current.metrics.firstBufferAt = chunkAt
                        }
                        current.lastAudioProgressAt = chunkAt
                        current.deliveredSamples += samples.count
                    }
                    session?.sendAudio(samples)
                }
            }
        }
        audioCaptureService.onTailChunk = { [weak self] samples in
            DispatchQueue.main.async { [weak self] in
                MainActor.assumeIsolated { self?.handleCaptureEnded(utteranceID: id, tail: samples) }
            }
        }

        // 正式开麦前先停掉设置页麦克风测试，避免两路采集重叠占用设备。
        onWillStartAudioCapture?()
        do {
            try audioCaptureService.start(inputPolicy: AudioInputPolicy(configValue: config.audio.inputDevice))
        } catch {
            AppLog.audio.error("开始录音失败: \(error.localizedDescription, privacy: .public)")
            session.close()
            asrService.sessionEnded()
            audioCaptureService.onChunk = nil
            audioCaptureService.onTailChunk = nil
            var failed = utterance.metrics
            failed.outcome = .startFailed
            failed.doneAt = now()
            emit(.finished(.error(L("开始录音失败"))))
            emit(.metrics(failed))
            return
        }

        utterance.metrics.captureStartedAt = now()
        if let device = audioCaptureService.activeInputDevice {
            utterance.metrics.inputTransport = device.transport
            utterance.metrics.inputSwitchedByAuto = device.switchedByAuto
        }
        active = utterance
        notifySessionActivityIfChanged()
        scheduleSilenceProbes(for: utterance)
        startRecordingWatchdogs(for: utterance)
        startStuckKeyWatchdog(for: utterance)
        emit(.phaseChanged(.recording))
    }

    /// 采集结束（松键、补录到点、设备变化、达到上限）：送入尾音，进入识别阶段并 finalize。
    private func handleCaptureEnded(utteranceID: UInt64, tail: [Float]) {
        guard let utterance = activeUtterance(utteranceID), utterance.phase == .recording else { return }
        let session = utterance.session
        utterance.pendingStop?.cancel()
        utterance.pendingStop = nil
        utterance.stopStuckKeyWatchdog()
        utterance.cancelSilenceProbes()
        utterance.cancelCaptureTimers()
        // 先停预览再送尾音：送入尾音会触发一次预览调度，排在终稿前面只会拖慢出字。
        session.stopPreviews()
        if !tail.isEmpty {
            utterance.deliveredSamples += tail.count
            session.sendAudio(tail)
        }
        if captureWatchdogs.minFinalizeSamples > 0, utterance.deliveredSamples < captureWatchdogs.minFinalizeSamples {
            let minSamples = captureWatchdogs.minFinalizeSamples
            AppLog.audio.info("尾包汇齐后实际样本不足（\(utterance.deliveredSamples, privacy: .public) < \(minSamples, privacy: .public)），跳过终稿识别")
            if utterance.deliveredSamples == 0 {
                finish(.failed(L("未采集到麦克风音频，请检查输入设备")))
            } else {
                finish(.discarded)
            }
            return
        }
        utterance.phase = .recognizing
        // 设备变化 / 达到会话上限时没有"松手"，以尾音到达的时刻作为收音结束点。
        let tailAt = now()
        if utterance.metrics.releasedAt == nil { utterance.metrics.releasedAt = tailAt }
        utterance.metrics.finalizeCalledAt = tailAt
        // 松手之后到结果上屏之前，Esc 仍可取消（HotkeyService 默认只在按住期间受理 Esc）。
        // 收尾时由 finish(_:) 统一关闭这个窗口。
        hotkeyService.acceptsCancelWhenInactive = true
        // 本地推理没有网络往返，但仍设看门狗防止模型卡死导致 HUD 永久停在"识别中"。
        // 时长随录音长度放大。
        let audioSeconds = Double(session.timings.receivedSamples) / 16_000
        session.finalize(timeout: finalizeWatchdogTimeoutProvider(audioSeconds))
        // 与 asrQueue 上的推理并行，不在「松键 → 出字」的关键路径上。
        utterance.metrics.clipBackupNanos = textInsertionService.prepareForInsert()
        if !utterance.announcedRecognizing {
            utterance.announcedRecognizing = true
            emit(.phaseChanged(.recognizing))
        }
    }

    /// 录音开始后若迟迟采不到声音，主动提示检查输入设备。
    ///
    /// 麦克风被静音、系统选中了错误的输入设备、蓝牙耳机走了错误的输入端——这几种情况下
    /// 用户会对着一个什么都没录到的会话一直说，直到松手才发现结果是空的。这段录音时间
    /// 是白花的，而信号（电平一直为 0）在第一秒就已经有了。
    private func scheduleSilenceProbes(for utterance: Utterance) {
        for delay in silenceProbeDelays {
            let item = DispatchWorkItem { [weak self, weak utterance] in
                guard let self, let utterance, self.active === utterance, utterance.phase == .recording else { return }
                guard utterance.peakLevel < AppConstants.silenceRMSThreshold else { return }
                AppLog.audio.warning("录音已进行 \(delay, privacy: .public)s 仍未检测到声音")
                self.emit(.warning(L("没有检测到声音，请检查麦克风与输入设备")))
            }
            utterance.silenceProbes.append(item)
            DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: item)
        }
    }

    private func startRecordingWatchdogs(for utterance: Utterance) {
        if captureWatchdogs.maxRecordingDuration > 0 {
            let item = DispatchWorkItem { [weak self, weak utterance] in
                MainActor.assumeIsolated {
                    guard let self, let utterance else { return }
                    self.handleMaxRecordingDurationTimeout(for: utterance)
                }
            }
            utterance.maxDurationTimer = item
            DispatchQueue.main.asyncAfter(deadline: .now() + captureWatchdogs.maxRecordingDuration, execute: item)
        }
        let initialCheck = utterance.metrics.firstBufferAt == nil && captureWatchdogs.firstAudioTimeout > 0
            ? captureWatchdogs.firstAudioTimeout
            : captureWatchdogs.stallTimeout
        if initialCheck > 0 {
            scheduleAudioProgressCheck(for: utterance, after: initialCheck)
        }
    }

    private func scheduleAudioProgressCheck(for utterance: Utterance, after delay: TimeInterval) {
        utterance.audioProgressTimer?.cancel()
        let item = DispatchWorkItem { [weak self, weak utterance] in
            MainActor.assumeIsolated {
                guard let self, let utterance else { return }
                self.handleAudioProgressCheck(for: utterance)
            }
        }
        utterance.audioProgressTimer = item
        DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: item)
    }

    private func handleAudioProgressCheck(for utterance: Utterance) {
        guard active === utterance, utterance.phase == .recording, !utterance.isStoppingCapture else { return }
        utterance.audioProgressTimer = nil

        guard let firstAt = utterance.metrics.firstBufferAt else {
            AppLog.audio.warning("麦克风启动后迟迟未收到音频数据，已停止本次录音")
            audioCaptureService.stopWithoutResult()
            finish(.failed(L("未采集到麦克风音频，请检查输入设备")))
            return
        }

        guard captureWatchdogs.stallTimeout > 0 else { return }
        let lastAt = utterance.lastAudioProgressAt ?? firstAt
        let current = now()
        let idleSeconds = current > lastAt ? Double(current - lastAt) / 1_000_000_000 : 0
        if idleSeconds < captureWatchdogs.stallTimeout {
            let remaining = max(0.05, captureWatchdogs.stallTimeout - idleSeconds)
            scheduleAudioProgressCheck(for: utterance, after: remaining)
            return
        }

        handleAudioStreamStalled(for: utterance)
    }

    private func handleAudioStreamStalled(for utterance: Utterance) {
        AppLog.audio.warning("麦克风音频流长时间无新数据，已结束本次录音 samples=\(utterance.deliveredSamples, privacy: .public)")
        if utterance.deliveredSamples == 0 {
            audioCaptureService.stopWithoutResult()
            finish(.failed(L("未采集到麦克风音频，请检查输入设备")))
            return
        }
        if utterance.intent.usesAssistant {
            // 残缺的改写/回复/生成口令绝不能自动替换选区或触发云端请求。
            audioCaptureService.stopWithoutResult()
            finish(.failed(L("麦克风音频中断，原文未修改")))
            return
        }
        if captureWatchdogs.minFinalizeSamples > 0, utterance.deliveredSamples < captureWatchdogs.minFinalizeSamples {
            audioCaptureService.stopWithoutResult()
            finish(.failed(L("麦克风音频中断，已结束本次录音")))
            return
        }
        emit(.warning(L("麦克风音频中断，已结束本次录音")))
        audioCaptureService.stop()
    }

    private func handleMaxRecordingDurationTimeout(for utterance: Utterance) {
        guard active === utterance, utterance.phase == .recording, !utterance.isStoppingCapture else { return }
        if utterance.metrics.firstBufferAt == nil || utterance.deliveredSamples == 0 {
            AppLog.audio.warning("录音达到时钟上限但未收到有效音频，已结束本次录音")
            audioCaptureService.stopWithoutResult()
            finish(.failed(L("未采集到麦克风音频，请检查输入设备")))
            return
        }
        AppLog.audio.warning("录音达到单调时钟兜底上限，主动结束本次听写")
        handleSessionCapped(utteranceID: utterance.id)
    }

    // MARK: - 改写与回复 / 生成 LLM 阶段

    private func beginAssistPhase(utterance: Utterance, instructionText: String) {
        let instruction = instructionText.trimmingCharacters(in: .whitespacesAndNewlines)
        // 口令为空时绝不调用 LLM，也绝不覆写选区。
        guard !instruction.isEmpty else {
            AppLog.asr.info("改写口令为空，保持原选区未修改")
            finish(.text(""))
            return
        }
        guard let assistant = llmAssistant else {
            finish(.assistFailed(.auth))
            return
        }
        // 送入云端前再次核验安全输入/密码框。
        if focusInspector.isFocusedElementSecure() {
            finish(.cancelled)
            return
        }

        let mode: AssistTask
        let selectedText: String?
        let editability: EditabilityConfidence
        switch utterance.intent {
        case .selection(let ctx):
            mode = .selection
            selectedText = ctx.text
            editability = ctx.editability
        case .generate:
            mode = .generate
            selectedText = nil
            editability = .editable
        case .dictate:
            return
        }

        utterance.isAssisting = true
        utterance.metrics.assistSource = assistant.sourceTag
        utterance.metrics.timings.llmStartedAt = now()
        hotkeyService.acceptsCancelWhenInactive = true
        emit(.assistStarted(mode))

        let id = utterance.id
        // 指令识别阶段已走完本地 ASR 热词偏置与 `VocabularyReplacer` 别名替换；
        // 不再向改写与回复/生成 LLM 附带个人听写词库 `<glossary>`，避免干扰输出或外发无关个人词条。
        let glossary: [String] = []
        let scene = utterance.scene
        let streamEnabled = config.assist.llm.stream

        utterance.assistTask = Task { @MainActor [weak self] in
            guard let self else { return }
            let onModeResolved: (@Sendable (AssistMode) -> Void)? = streamEnabled && mode == .selection
                ? { @Sendable [weak self] resolvedMode in
                    DispatchQueue.main.async { [weak self] in
                        MainActor.assumeIsolated {
                            guard let self, let current = self.activeUtterance(id), current.isAssisting else { return }
                            if current.metrics.assistModeAt == nil { current.metrics.assistModeAt = self.now() }
                            self.emit(.assistModeResolved(resolvedMode))
                        }
                    }
                }
                : nil
            let coalescer = StreamPreviewCoalescer()
            let onDelta: (@Sendable (String) -> Void)? = streamEnabled
                ? { @Sendable [weak self] preview in
                    guard coalescer.enqueue(preview) else { return }
                    DispatchQueue.main.async { [weak self] in
                        MainActor.assumeIsolated {
                            guard let latest = coalescer.drain() else { return }
                            guard let self, let current = self.activeUtterance(id), current.isAssisting else {
                                coalescer.clear()
                                return
                            }
                            // 改写与回复流式预览原样展示，不经 OutputFormatter 强加空格。
                            if current.metrics.assistTextAt == nil, !latest.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                                current.metrics.assistTextAt = self.now()
                            }
                            self.emit(.preview(latest))
                        }
                    }
                }
                : nil

            let outcome: AssistOutcome
            if let selectedText {
                outcome = await assistant.assist(
                    selectedText: selectedText,
                    instruction: instruction,
                    glossary: glossary,
                    scene: scene,
                    editability: editability,
                    onModeResolved: onModeResolved,
                    onDelta: onDelta
                )
            } else {
                outcome = await assistant.generate(
                    instruction: instruction,
                    glossary: glossary,
                    scene: scene,
                    onDelta: onDelta
                )
            }

            guard let current = self.activeUtterance(id) else { return }
            current.isAssisting = false
            current.metrics.timings.llmCompletedAt = self.now()
            switch outcome {
            case .succeeded(let finalText, let parsedMode, let isTruncated, _, let retried):
                current.metrics.timings.llmRetriedWithoutThinking = retried
                self.finish(.assistSucceeded(finalText, mode, parsedMode, isTruncated, instruction))
            case .failed(let reason):
                if reason == .cancelled {
                    self.finish(.cancelled)
                } else {
                    self.finish(.assistFailed(reason))
                }
            }
        }
    }

    // MARK: - 唯一收尾入口

    /// 所有终止路径（onFinal、onError、Esc 取消、短录音丢弃、stop()）都只调用这里。
    /// 靠"先取走 active 再处理"保证幂等：任何重复到达直接返回，不会二次收尾。
    private func finish(_ outcome: Outcome) {
        guard let utterance = active else { return }
        active = nil
        pendingPostRecordingActionSlot = nil
        defer { notifySessionActivityIfChanged() }
        utterance.cancelTimers()
        hotkeyService.acceptsCancelWhenInactive = false
        // 必须在 close() 之前取：这是会话内分阶段打点的唯一读取点。
        var metrics = utterance.metrics
        let sessionTimings = utterance.session.timings
        // 保留改写阶段的 llmStartedAt/llmCompletedAt/llmRetriedWithoutThinking 打点。
        let savedLlmStart = metrics.timings.llmStartedAt
        let savedLlmEnd = metrics.timings.llmCompletedAt
        let savedLlmRetry = metrics.timings.llmRetriedWithoutThinking
        metrics.timings = sessionTimings
        if utterance.intent.usesAssistant {
            metrics.timings.llmStartedAt = savedLlmStart
            metrics.timings.llmCompletedAt = savedLlmEnd
            metrics.timings.llmRetriedWithoutThinking = savedLlmRetry
        }
        if utterance.hasObservedLevels {
            metrics.peakLevel = AudioLevelBucket.classify(rms: utterance.peakLevel)
            metrics.noiseFloor = AudioLevelBucket.classify(rms: Self.estimateNoiseFloor(utterance.observedLevels))
        }
        let traceDraft = utterance.session.traceDraft
        utterance.session.close()
        asrService.sessionEnded()
        audioCaptureService.onChunk = nil
        audioCaptureService.onTailChunk = nil
        if case .shutdown = outcome {
            textInsertionService.discardPreparedBackup()
            return
        }
        let partial = utterance.previewText.trimmingCharacters(in: .whitespacesAndNewlines)
        emit(.preview(""))

        let result: DictationMetrics.Outcome
        switch outcome {
        case .text(let text):
            result = handleFinalText(
                text,
                expectedFrontmostPID: utterance.expectedFrontmostPID,
                traceDraft: traceDraft,
                metrics: &metrics
            )
        case .assistSucceeded(let finalText, let task, let parsedMode, let isTruncated, let instruction):
            result = handleAssistSuccess(
                finalText,
                task: task,
                parsedMode: parsedMode,
                isTruncated: isTruncated,
                instruction: instruction,
                utterance: utterance,
                metrics: &metrics
            )
        case .assistFailed(let reason):
            // 改写与回复失败绝不写入选区或把指令原文送入剪贴板。
            metrics.assistFailure = reason
            emit(.finished(.error(Self.assistFailureMessage(for: reason))))
            result = .assistFailed
        case .failed(let message):
            if utterance.intent.usesAssistant {
                // 改写与回复指令识别失败时绝不把指令片段粘贴或当成正文；保留明确的麦克风/采集错误提示。
                let preservedMicMessages: Set<String> = [
                    L("麦克风音频中断，原文未修改"),
                    L("麦克风音频中断，已结束本次录音"),
                    L("开始录音失败"),
                ]
                let safeMessage = preservedMicMessages.contains(message)
                    ? message
                    : L("处理失败，原文未修改")
                emit(.finished(.error(safeMessage)))
            } else {
                handleRecognitionFailure(message, partial: partial, timedOut: metrics.timings.finalizeTimedOut)
            }
            result = .failed
        case .cancelled:
            if isRunning {
                AppLog.audio.info("用户取消录音")
                if !utterance.intent.usesAssistant, !partial.isEmpty {
                    emit(.resultAvailable(OutputFormatter.formatForOutput(partial, vocabulary: vocabularyReplacer), .cancelled, .dictate))
                }
                emit(.finished(.cancelled))
            }
            result = .cancelled
        case .discarded:
            if isRunning { emit(.finished(.silent)) }
            result = .discarded
        case .gestureDiscarded:
            if isRunning { emit(.finished(.silent)) }
            result = .gestureCancelled
        case .interrupted:
            if isRunning {
                AppLog.audio.info("系统锁屏 / 睡眠，已静默丢弃录音")
                emit(.finished(.silent))
            }
            result = .interrupted
        case .shutdown:
            return
        }
        textInsertionService.discardPreparedBackup()

        metrics.outcome = result
        metrics.doneAt = now()
        guard result == .inserted, metrics.insertPath == .accessibility else {
            emit(.metrics(metrics))
            return
        }
        let sink = onEvent
        let reported = metrics
        textInsertionService.verifyLastInsertion { verification in
            var completed = reported
            completed.insertVerify = verification
            sink?(.metrics(completed))
        }
    }

    private static func assistFailureMessage(for reason: AssistFailureReason) -> String {
        switch reason {
        case .auth:
            return L("API Key 无效，原文未修改")
        case .timeout:
            return L("请求超时，原文未修改")
        case .truncated:
            return L("输出不完整，原文未修改")
        case .rateLimited:
            return L("请求过于频繁，原文未修改")
        default:
            return L("处理失败，原文未修改")
        }
    }

    /// 改写与回复 / 生成成功后的安全写回：
    /// - 绝不经 `OutputFormatter` 强加空格；
    /// - 选区任务由 `ResultDisposition.decide` 统一裁决去向：结果卡片暂存剪贴板（关卡后 30 秒自动恢复），原文不动；
    /// - 原地替换写回前复核密码框、前台 PID 与选区存活，并走 `replaceSelection` 保证单步 `⌘Z` 撤销。
    private func handleAssistSuccess(
        _ finalText: String,
        task: AssistTask,
        parsedMode: AssistMode?,
        isTruncated: Bool,
        instruction: String,
        utterance: Utterance,
        metrics: inout DictationMetrics
    ) -> DictationMetrics.Outcome {
        guard isRunning else { return .discarded }

        if task == .selection, case .selection(let ctx) = utterance.intent {
            let plan = ResultDisposition.decideForCommit(
                editability: ctx.editability,
                mode: parsedMode,
                instruction: instruction,
                isTruncated: isTruncated,
                original: ctx.text,
                output: finalText
            )
            let modeTag: DictationMetrics.AssistModeTag
            switch parsedMode {
            case .rewrite: modeTag = .rewrite
            case .reply: modeTag = .reply
            case nil: modeTag = .missing
            }
            metrics.assistMode = modeTag
            metrics.assistDisposition = plan.destination
            metrics.assistDispositionBy = plan.decisionReason

            if plan.destination == .resultCard {
                let historySource: DictationHistory.Source = plan.effectiveModeForHistory == .reply ? .reply : .rewrite
                let copied = textInsertionService.copyTemporarilyToClipboard(
                    text: finalText,
                    restoreAfter: TextInsertionService.readOnlyClipboardRestoreDelay,
                    deferRestoreUntilDismiss: true
                )
                emit(.resultAvailable(finalText, .resultCard, historySource))
                let telemetry = ResultCardTelemetry(
                    sessionID: metrics.sessionID,
                    shownAtNanos: now(),
                    modeTag: modeTag,
                    confidence: ctx.editability,
                    isTruncated: isTruncated
                )
                emit(.finished(.resultCard(ResultCardPresentation(text: finalText, plan: plan, telemetry: telemetry, copied: copied))))
                return .resultCard
            }

            if focusInspector.isFocusedElementSecure() {
                copyFallback(finalText, kind: .copiedFocusChanged, source: .rewrite, success: L("目标是密码输入框，结果已复制到剪贴板"))
                return .focusChanged
            }

            textInsertionService.prepareForReplacement()
            if !selectionCaptureService.isSelectionStillPresent(for: ctx) {
                copyFallback(finalText, kind: .copiedFocusChanged, source: .rewrite, success: L("选区已变化，结果已复制到剪贴板"))
                return .focusChanged
            }

            let insertionText = LLMAssistant.restoreSelectionEnvelope(finalText, original: ctx.text)
            emit(.phaseChanged(.inserting))
            let insertStartedAt = now()
            let insertResult = textInsertionService.replaceSelection(
                text: insertionText,
                expectedFrontmostPID: utterance.expectedFrontmostPID
            )
            metrics.insertNanos = now() &- insertStartedAt

            switch insertResult {
            case .inserted(let path):
                metrics.insertPath = path
                emit(.resultAvailable(finalText, .inserted, .rewrite))
                emit(.finished(.inserted(text: finalText, note: nil)))
                return .inserted
            case .focusChanged:
                copyFallback(finalText, kind: .copiedFocusChanged, source: .rewrite, success: L("目标窗口已切换，结果已复制到剪贴板"))
                return .focusChanged
            case .unconfirmed:
                copyFallback(finalText, kind: .copiedInsertFailed, source: .rewrite, success: L("目标应用响应太慢，文字可能稍后出现；结果已复制到剪贴板"))
                return .insertFailed
            case .failed:
                copyFallback(finalText, kind: .copiedInsertFailed, source: .rewrite, success: L("插入失败，已复制到剪贴板，可手动粘贴"))
                return .insertFailed
            }
        }

        // 无选区生成（.generate）
        metrics.assistDisposition = .insertAtCursor
        if focusInspector.isFocusedElementSecure() {
            copyFallback(finalText, kind: .copiedFocusChanged, source: .generate, success: L("目标是密码输入框，结果已复制到剪贴板"))
            return .focusChanged
        }

        emit(.phaseChanged(.inserting))
        let insertStartedAt = now()
        let insertResult = textInsertionService.insert(
            text: finalText,
            expectedFrontmostPID: utterance.expectedFrontmostPID
        )
        metrics.insertNanos = now() &- insertStartedAt

        switch insertResult {
        case .inserted(let path):
            metrics.insertPath = path
            emit(.resultAvailable(finalText, .inserted, .generate))
            emit(.finished(.inserted(text: finalText, note: nil)))
            return .inserted
        case .focusChanged:
            copyFallback(finalText, kind: .copiedFocusChanged, source: .generate, success: L("目标窗口已切换，结果已复制到剪贴板"))
            return .focusChanged
        case .unconfirmed:
            copyFallback(finalText, kind: .copiedInsertFailed, source: .generate, success: L("目标应用响应太慢，文字可能稍后出现；结果已复制到剪贴板"))
            return .insertFailed
        case .failed:
            copyFallback(finalText, kind: .copiedInsertFailed, source: .generate, success: L("插入失败，已复制到剪贴板，可手动粘贴"))
            return .insertFailed
        }
    }

    private func copyFallback(_ text: String, kind: DictationHistory.Kind, source: DictationHistory.Source, success: String) {
        let copied = textInsertionService.copyToClipboard(text: text)
        emit(.resultAvailable(text, kind, source))
        if !copied { AppLog.app.warning("复制失败，结果保留在最近结果中") }
        emit(.finished(.error(copied ? success : L("复制失败，可从最近结果找回"))))
    }

    /// 识别失败的兜底：只有**超时**才把已识别的部分复制到剪贴板；
    /// 其他失败只放进「最近结果」，不覆盖用户的剪贴板。无预览文本时两者都不发生。
    private func handleRecognitionFailure(_ message: String, partial: String, timedOut: Bool) {
        guard !partial.isEmpty else {
            emit(.finished(.error(message)))
            return
        }
        let output = OutputFormatter.formatForOutput(partial, vocabulary: vocabularyReplacer)
        if timedOut {
            copyFallback(output, kind: .partialAfterTimeout, source: .dictate, success: L("识别超时，已把识别出的部分复制到剪贴板"))
        } else {
            emit(.resultAvailable(output, .partialAfterFailure, .dictate))
            let base = message.trimmingCharacters(in: CharacterSet(charactersIn: "。.！!，, ").union(.whitespaces))
            emit(.finished(.error(LF("%@。%@", base, L("可在菜单栏「最近结果」里找回已识别的部分")))))
        }
    }

    /// 插入最终文本并发出结局，返回本次听写的度量结局。调用方（`finish(_:)`）负责在调用前完成会话拆解。
    private func handleFinalText(
        _ text: String,
        expectedFrontmostPID: pid_t?,
        traceDraft: CorrectionTraceDraft?,
        metrics: inout DictationMetrics
    ) -> DictationMetrics.Outcome {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)

        guard !trimmed.isEmpty else {
            // 识别链路跑通了但一个字都没有：必须给一个可见反馈，否则 HUD 静默消失，
            // 与"插进去了但没看见"无法区分。
            AppLog.asr.info("识别结果为空，未插入任何文本")
            emit(.finished(.empty))
            return .empty
        }

        guard isRunning else { return .discarded }

        // 上屏用的最终文本：位于识别契约之后的确定性格式化，与是否启用 LLM 无关。
        let output = OutputFormatter.formatForOutput(trimmed, vocabulary: vocabularyReplacer)
        emitTraceRecordIfEnabled(draft: traceDraft, finalText: output, metrics: metrics)

        // toggle 模式录音中途焦点可能移到了密码框：同一应用内的切换 PID 校验发现不了。
        if focusInspector.isFocusedElementSecure() {
            copyFallback(output, kind: .copiedFocusChanged, source: .dictate, success: L("目标是密码输入框，结果已复制到剪贴板"))
            return .focusChanged
        }

        emit(.phaseChanged(.inserting))
        let insertStartedAt = now()
        let insertResult = textInsertionService.insert(text: output, expectedFrontmostPID: expectedFrontmostPID)
        metrics.insertNanos = now() &- insertStartedAt
        switch insertResult {
        case .inserted(let path):
            metrics.insertPath = path
            emit(.resultAvailable(output, .inserted, .dictate))
            emit(.finished(.inserted(text: output, note: Self.insertionNote(for: metrics.timings))))
            return .inserted
        case .focusChanged:
            // 录音开始到插入之间前台应用已切换：不写入用户未预期的窗口，只复制到剪贴板。
            copyFallback(output, kind: .copiedFocusChanged, source: .dictate, success: L("目标窗口已切换，结果已复制到剪贴板"))
            return .focusChanged
        case .unconfirmed:
            // 写入请求已发出但目标应用没及时回复：文字可能稍后出现，不能再粘贴一遍。
            copyFallback(output, kind: .copiedInsertFailed, source: .dictate, success: L("目标应用响应太慢，文字可能稍后出现；结果已复制到剪贴板"))
            return .insertFailed
        case .failed:
            // 插入失败兜底：把结果写入剪贴板，避免长听写内容彻底丢失。
            copyFallback(output, kind: .copiedInsertFailed, source: .dictate, success: L("插入失败，已复制到剪贴板，可手动粘贴"))
            return .insertFailed
        }
    }

    /// 拼装并异步投递独立本机诊断记录；关闭时直接返回、零开销。
    private func emitTraceRecordIfEnabled(
        draft: CorrectionTraceDraft?,
        finalText: String,
        metrics: DictationMetrics
    ) {
        guard config.llm.traceLog, let traceLogger, let draft else { return }
        guard let llmResult = metrics.timings.llmResult, llmResult != .off else { return }

        let timings = metrics.timings
        let asrMs: Int
        if let start = timings.finalizeStartedAt, let end = timings.asrCompletedAt, end >= start {
            asrMs = Int((end - start) / 1_000_000)
        } else {
            asrMs = 0
        }
        let llmMs: Int
        if let start = timings.llmStartedAt, let end = timings.llmCompletedAt, end >= start {
            llmMs = Int((end - start) / 1_000_000)
        } else {
            llmMs = 0
        }
        let decodeMs = (Double(timings.decodeNanos) / 1_000_000.0 * 10.0).rounded() / 10.0
        let audioSec = (Double(timings.receivedSamples) / 16_000.0 * 10.0).rounded() / 10.0
        let thinkingParam: String?
        if llmResult == .skipped {
            thinkingParam = nil
        } else {
            switch draft.thinkingParameter {
            case .sent: thinkingParam = "sent"
            case .omittedByCache: thinkingParam = "omitted_by_cache"
            case .rejectedThenOmitted: thinkingParam = "rejected_then_omitted"
            case .none: thinkingParam = nil
            }
        }
        let items = draft.activeHints.map {
            CorrectionTraceRecord.HintItem(
                surface: $0.surface,
                alternatives: $0.alternatives,
                bestMargin: ($0.bestMargin * 100.0).rounded() / 100.0
            )
        }
        let record = CorrectionTraceRecord(
            ts: CorrectionTraceLogger.iso8601Timestamp(),
            sessionId: String(format: "%04x", metrics.sessionID),
            appVersion: AppConstants.version,
            audioSec: audioSec,
            asr: .init(
                languageSetting: config.asr.language.rawValue,
                decodeMode: timings.decodeMode?.rawValue ?? "greedy",
                vocabHits: timings.hotwordHits,
                asrMs: asrMs,
                decodeMs: decodeMs,
                rawText: draft.asrRawText,
                replacedText: draft.asrReplacedText
            ),
            hints: .init(
                marginThreshold: draft.marginThreshold,
                rawCount: draft.rawHintsCount,
                activeCount: draft.activeHints.count,
                droppedByVocab: draft.droppedByVocab,
                items: items
            ),
            llm: .init(
                model: config.llm.model,
                temperature: config.llm.temperature,
                glossaryCount: draft.glossaryCount,
                hintsSent: !draft.activeHints.isEmpty,
                result: llmResult.rawValue,
                fallbackReason: llmResult == .fellBack ? timings.llmFallbackReason?.rawValue : nil,
                thinkingParam: thinkingParam,
                llmMs: llmMs,
                promptTokens: draft.tokenUsage?.promptTokens,
                completionTokens: draft.tokenUsage?.completionTokens,
                cachedTokens: draft.tokenUsage?.cachedTokens,
                outputText: llmResult == .corrected ? draft.llmOutputText : nil,
                finalText: finalText
            )
        )
        Task { await traceLogger.append(record) }
    }
}
