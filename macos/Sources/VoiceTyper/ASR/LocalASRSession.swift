import Foundation

/// 纯算法自适应抗噪语音活动检测器：
/// 1. 按 50ms 子窗检测，避免句尾轻声被 200ms 整块稀释；
/// 2. 追踪稳态低幅背景底噪（空调、风扇、高增益麦克风），自动抬升门限 `max(base, noiseFloor * 2.2)`，
///    防止固定 -48 dBFS 阈值在有底噪环境中恒为 true 而架空停口补刷与句间固化；
/// 3. 通过波峰因数（`peak / rms`）过滤静默期孤立单发机械键盘敲击/点击瞬态脉冲。
///
/// 仅驱动预览调度与句间停顿固化，终稿仍由 `finalize()` 对完整音频识别。
struct AdaptiveVoiceDetector: Sendable {
    static let subwindowSamples = 800 // 50ms @ 16kHz
    static let defaultBaseThreshold: Float = AppConstants.silenceRMSThreshold
    static let maxTrackableNoiseFloor: Float = 0.025
    static let noiseMultiplier: Float = 2.2
    static let maxAdaptiveThreshold: Float = 0.045
    /// 50ms 子窗内波峰因数达到此值且孤立出现时视为机械键盘/鼠标点击瞬态冲击。
    static let impulsiveCrestFactor: Float = 6.5
    /// 连续平稳低幅子窗满 4 个（200ms）后确认环境稳态底噪，避免吸收短轻声尾字。
    static let steadyConfirmSubwindows = 4

    let baseThreshold: Float
    private(set) var noiseFloor: Float = 0
    private var lastSubwindowRMS: Float?
    private var steadyLowSubwindows = 0
    /// 跨块保留的末尾连续高波峰因数脉冲子窗计数，使跨越音频块边界的连续双子窗爆破语音不被切碎误杀。
    private var consecutiveImpulsiveSubwindows = 0

    init(baseThreshold: Float = Self.defaultBaseThreshold) {
        self.baseThreshold = baseThreshold
    }

    var effectiveThreshold: Float {
        min(Self.maxAdaptiveThreshold, max(baseThreshold, noiseFloor * Self.noiseMultiplier))
    }

    mutating func containsSpeech(_ samples: [Float]) -> Bool {
        guard !samples.isEmpty else { return false }
        let window = Self.subwindowSamples
        var offset = 0
        var detectedSpeech = false

        while offset < samples.count {
            let end = min(offset + window, samples.count)
            let count = end - offset
            var sumSquares: Float = 0
            var peak: Float = 0
            for index in offset..<end {
                let sample = samples[index]
                let absVal = abs(sample)
                if absVal > peak { peak = absVal }
                sumSquares += sample * sample
            }
            let rms = (sumSquares / Float(count)).squareRoot()
            let threshold = effectiveThreshold

            if rms >= threshold {
                let crestFactor = rms > 1e-6 ? (peak / rms) : 0
                let isImpulsive = crestFactor >= Self.impulsiveCrestFactor && count >= window / 2
                if isImpulsive {
                    consecutiveImpulsiveSubwindows += 1
                    if consecutiveImpulsiveSubwindows >= 2 {
                        detectedSpeech = true
                    }
                } else {
                    consecutiveImpulsiveSubwindows = 0
                    detectedSpeech = true
                }
            } else {
                consecutiveImpulsiveSubwindows = 0
            }

            updateNoiseFloor(rms: rms)
            offset = end
        }

        // 非脉冲语音子窗直接判定有语音；孤立单个高波峰因数瞬态脉冲（如敲一下键盘）视为噪声忽略；
        // 连续出现 ≥2 个脉冲子窗（含跨块边界连续）时保守按语音处理以防误杀极短促爆破音。
        return detectedSpeech
    }

    private mutating func updateNoiseFloor(rms: Float) {
        defer { lastSubwindowRMS = rms }
        if rms <= baseThreshold {
            steadyLowSubwindows = min(Self.steadyConfirmSubwindows, steadyLowSubwindows + 1)
            noiseFloor = noiseFloor == 0 ? rms : (noiseFloor * 0.8 + rms * 0.2)
            return
        }
        if rms < noiseFloor {
            // 环境噪声回落时快速下跟。
            noiseFloor = noiseFloor * 0.7 + rms * 0.3
            steadyLowSubwindows = min(Self.steadyConfirmSubwindows, steadyLowSubwindows + 1)
            return
        }
        guard rms <= Self.maxTrackableNoiseFloor else {
            // 明显人声幅值（> -32 dBFS）：绝不学成底噪并清零平稳计数。
            steadyLowSubwindows = 0
            return
        }
        if let prev = lastSubwindowRMS,
           abs(rms - prev) <= max(0.001, prev * 0.25) {
            steadyLowSubwindows += 1
            if steadyLowSubwindows >= Self.steadyConfirmSubwindows {
                // 持续平稳中低幅能量：确认为稳态环境底噪（空调/风扇/麦底噪），平滑抬升底板。
                noiseFloor = noiseFloor < rms * 0.5 ? (noiseFloor * 0.4 + rms * 0.6) : (noiseFloor * 0.8 + rms * 0.2)
            }
        } else {
            steadyLowSubwindows = 0
        }
    }
}

/// 跨线程读写的一次性标志：在 MainActor 上置位，asrQueue 上的推理闭包在跑之前查询。
private final class CancelFlag: @unchecked Sendable {
    private let lock = NSLock()
    private var flag = false

    var isSet: Bool {
        lock.lock(); defer { lock.unlock() }
        return flag
    }

    func set() {
        lock.lock(); flag = true; lock.unlock()
    }
}

/// 引擎还没加载完时用户正在等待的阶段，用于让浮窗说明「在等模型」。
enum EngineWaitStage: Equatable {
    /// 录音中已攒满约 1s 音频，引擎仍未就绪。
    case recording
    /// 松键后引擎仍未就绪（约 300ms 后触发）。
    case finalizing
}

/// 单次录音会话的本地识别接缝层：接收流式音频、驱动滑窗预览、录音结束后离线整段
/// 复识别、可选 LLM 校对，通过回调报告进度与结果交给 `VoiceTyperController`。
///
/// 行为：
/// - 有预览在跑就跳过（`previewInFlight`），跳过的音频在下次预览一并处理
/// - partial 只在文本变化时下发
/// - `stopPreviews()` / `isFinalizing` 后不再发起、也不再补发 partial
/// - 预览异常 → `onWarning`，会话继续
/// - 单段会话上限 → 一次性 `onWarning`，之后静默丢弃新音频
/// - finalize → 离线整段识别 → （可选）LLM 校对 → `onFinal`
@MainActor
final class LocalASRSession {
    var onPartial: ((String) -> Void)?
    /// 流式 LLM 校对期间推送的中间预览文本：仅供 HUD 实时展示进度，
    /// 不应覆盖完整 ASR 原文的兜底缓存（取消/失败找回仍保留完整原文）。
    var onCorrectionPartial: ((String) -> Void)?
    var onFinal: ((String) -> Void)?
    var onWarning: ((String) -> Void)?
    var onError: ((String) -> Void)?
    /// 达到单段录音上限时触发一次：只发 `onWarning` 无法让用户知道后续说的话已经不会被
    /// 录入（HUD 的警告闪烁只持续 1.2s，随后恢复"录音中"，用户完全无法察觉自己在对着一个
    /// 已停止收音的会话继续说话）。调用方应据此立即结束本次录音、把已录到的内容正常上屏，
    /// 而不是任由用户继续说下去、内容却被静默丢弃。
    var onSessionCapped: (() -> Void)?
    /// ASR 已出结果、开始等待 LLM 校对时触发一次。
    /// 没有这个信号时 HUD 会一直停在"识别中"，用户不知道自己在等的是本地推理还是网络。
    var onCorrectionStarted: (() -> Void)?
    /// 引擎未就绪而用户在等待时触发，每个阶段至多一次。
    var onEngineWait: ((EngineWaitStage) -> Void)?

    /// 单段录音上限（秒）：桌面听写场景 5 分钟不是合理假设，且更长的会话意味着更大的
    /// finalize 峰值内存与耗时。若要恢复到 300 秒，需先补 60/90/300 秒的峰值 RSS
    /// 与 finalize 耗时实测。浮窗的上限倒计时也读它。
    static let maxSessionSeconds = 120
    private static let maxSessionSamples = maxSessionSeconds * 16000

    /// 等引擎加载的上限：慢机或磁盘繁忙时加载可能远超 0.85s；真正失败由 `engineUnavailable`
    /// 立即发现，不必靠等满时间来判断。
    private static let engineWaitMaxAttempts = 600
    private static let engineWaitPollNanos: UInt64 = 100_000_000
    private static let engineWaitNoticeAttempt = 3
    private static let engineWaitRecordingNoticeSamples = 16_000

    private let asrQueue: DispatchQueue
    private let engineAccessor: () -> (any SenseVoiceRecognizing)?
    private let llmCorrector: LLMCorrector?
    /// 词汇替换层快照；听写进行中配置保存会被拦截，单次会话内不可变。
    private let vocabulary: VocabularyReplacer
    /// 零隐私粗粒度前台应用语境，仅在录音开始时从静态 Bundle ID 映射。
    private let scene: AppSceneCategory
    /// 是否采集本机校对效果诊断快照；默认 false，关闭时零额外内存拷贝。
    private let traceEnabled: Bool
    /// 发起云端 LLM 校对前由控制器执行的二次守卫（例如检查 toggle 中途焦点是否移至密码框），
    /// 返回 false 时直接跳过网络校对、回落本地原文，防止隐私文本外发。
    private let canRunCorrection: () -> Bool
    /// 引擎已确定不可能就绪（加载失败 / 模型缺失）。为 true 时 finalize 立即失败，不再空等。
    private let engineUnavailable: () -> Bool
    /// 单调时钟；会在 asrQueue 上被调用，必须线程安全（默认实现满足）。
    private let now: MonotonicClock

    /// 分阶段打点，会话收尾前由控制器读取并入 `DictationMetrics`。
    private(set) var timings = ASRSessionTimings()
    /// 仅在 `traceEnabled == true` 且进入校对阶段时填充的轻量诊断草稿。
    private(set) var traceDraft: CorrectionTraceDraft?
    private var hasReceivedAudio = false
    private var engineWaitStartedAt: UInt64?

    private var buffer: RecognitionBuffer?
    /// 与 `buffer` 配对的引擎引用，用于松键或取消时中止正在执行的预览推理。
    private var engine: (any SenseVoiceRecognizing)?
    /// 引擎尚未加载完成时，音频先攒在这里；引擎就绪后的第一次 sendAudio 会把它们一并灌入 buffer。
    private var pendingAudio: [Float] = []

    private var previewInFlight = false
    /// 自上一次预览**开始**以来累计的新样本数。
    private var samplesSinceLastPreviewStart = 0
    /// 预览的最早允许开始时刻 = 上次预览结束 + 上次耗时 / 2，使稳态推理占空比不超过 2/3。
    private var previewNotBefore: UInt64 = 0
    /// 连续说话期间，预览之间至少累计这么多新样本（300ms @ 16kHz；配合 200ms 采集块即 ~400ms 一刷）。
    private static let previewMinimumNewSamples = 4_800
    /// 说话暂停后累计这么多尾随静音（200ms @ 16kHz = 1 块）就触发一次停口收尾刷新，
    /// 让非流式 SenseVoice 在带尾随静音的上下文下立刻吐出句尾，避免停口不出字。
    private static let silenceFlushSamples = 3_200
    /// 连续静音达到此时长（400ms @ 16kHz = 2 块）视为句间自然停顿，零推理固化最近一次收尾预览。
    private static let pauseCommitSilenceSamples = 6_400
    /// 跳过句前或句间长段死静音时保留的声学前导静音（200ms @ 16kHz）。
    private static let leadingSilenceKeepSamples = 3_200
    /// 语音能量检测子窗（50ms @ 16kHz）：避免 200ms 整块平均把句尾轻声稀释到静音阈值以下。
    private nonisolated static let speechSubwindowSamples = AdaptiveVoiceDetector.subwindowSamples
    /// 会话级自适应抗噪语音检测器（追踪环境底噪与过滤瞬态脉冲）。
    private var voiceDetector = AdaptiveVoiceDetector()
    /// 本次会话是否已检测到过语音能量。
    private var hasReceivedSpeech = false
    /// 自上一次预览以来，是否收到过能量高于静音阈值的音频。
    ///
    /// SenseVoice 非流式，预览靠"对未固化窗口重跑"实现；停口收尾刷新完成后若继续沉默，
    /// 跳过重跑可把思考停顿期 CPU 降至零；松手后的 `finalize()` 永远对完整音频整段重跑。
    private var hasSpeechSinceLastPreview = false
    /// 最近一次收到语音后，是否还欠一次带尾随静音的停口收尾预览。
    private var needsSilenceFlush = false
    /// 跨线程只读快照：供控制器在非蓝牙输入停口松键时决定是否跳过 150ms 补录等待。
    private let skipTailLock = NSLock()
    private nonisolated(unsafe) var _canSkipReleaseTailCapture = false

    /// 当本次会话已收到过语音、当前处于已确认连续静音且无欠刷停口预览时返回 `true`，否则返回 `false`。
    nonisolated var canSkipReleaseTailCapture: Bool {
        skipTailLock.lock()
        defer { skipTailLock.unlock() }
        return _canSkipReleaseTailCapture
    }
    /// 当前连续静音段的起始样本下标（相对整段录音 0）；正在说话时为 nil。
    private var contiguousSilenceStartSample: Int? = 0
    /// 最近一次带尾随静音预览覆盖到的样本终点；静音持续满 `pauseCommitSilenceSamples` 时据此零推理固化。
    private var pendingPauseCommitSample: Int?
    /// 紧接在上一轮静音结束后、可安全跳过的死静音区间（由 `RecognitionBuffer` 在 `asrQueue` 上校验后生效）。
    private var pendingLeadingSilenceTrim: Range<Int>?
    /// 占空比冷却到期时的轻量一次性补调度任务，避免错过 200ms 采集块网格后白等一整块。
    private var previewRetryTask: Task<Void, Never>?
    private var isFinalizing = false
    /// 用户已松键（或采集已结束），不再发起新的预览：此后的预览结果反正会被丢弃，
    /// 却会占住串行的 asrQueue，让终稿排在它后面（`final_wait`）。
    private var previewsStopped = false
    /// 与 `previewsStopped` 同步置位，供已入队、尚未开跑的预览闭包短路。
    private let previewStopFlag = CancelFlag()
    private var capped = false
    private var closed = false
    /// 与 `closed` 同步置位，供 asrQueue 闭包在跑推理前短路判断：
    /// `close()` 之后已入队的闭包仍会执行，但不应再跑一遍 CTC 解码只为丢弃结果。
    /// 使用锁保护标志跨线程安全读写。
    private let cancelFlag = CancelFlag()
    private var lastPreview = ""
    private var finalizeWatchdog: Task<Void, Never>?
    /// `finalize(timeout:)` 给定的看门狗时长；真正开表在推理派发到 asrQueue 的时刻（`runFinalize`）。
    private var finalizeTimeout: TimeInterval = 0
    private var notifiedRecordingWait = false
    private var notifiedFinalizingWait = false
    private var correctionTask: Task<Void, Never>?
    private var correctionDeltaFlushTask: Task<Void, Never>?
    private var pendingCorrectionDelta: String?
    private var lastCorrectionDeltaAt: UInt64 = 0
    private static let correctionDeltaMinIntervalNanos: UInt64 = 80_000_000 // 80ms 节流
    private var correctionOriginalText = ""
    /// 正在等 LLM 校对。控制器据此决定再按热键是否跳过校对。
    private(set) var isCorrecting = false

    init(
        asrQueue: DispatchQueue,
        engineAccessor: @escaping () -> (any SenseVoiceRecognizing)?,
        llmCorrector: LLMCorrector?,
        vocabulary: VocabularyReplacer = .empty,
        scene: AppSceneCategory = .general,
        traceEnabled: Bool = false,
        canRunCorrection: @escaping () -> Bool = { true },
        engineUnavailable: @escaping () -> Bool = { false },
        now: @escaping MonotonicClock = systemMonotonicClock
    ) {
        self.asrQueue = asrQueue
        self.engineAccessor = engineAccessor
        self.llmCorrector = llmCorrector
        self.vocabulary = vocabulary
        self.scene = scene
        self.traceEnabled = traceEnabled
        self.canRunCorrection = canRunCorrection
        self.engineUnavailable = engineUnavailable
        self.now = now
    }

    func sendAudio(_ samples: [Float]) {
        guard !closed, !isFinalizing else { return }
        guard !samples.isEmpty else { return }

        ensureBufferIfPossible()
        if !hasReceivedAudio {
            hasReceivedAudio = true
            timings.coldAtStart = (buffer == nil)
        }
        guard let buffer else {
            // 引擎仍在加载：先攒着，下次 sendAudio（或 finalize）时补上。
            // pendingAudio 同样严格不超过单段上限——引擎长时间不就绪时不能无限积累；
            // 单个超大 chunk 也只追加剩余容量内的部分。
            let chunkStart = pendingAudio.count
            let (accepted, hitCap) = acceptWithinCap(samples, currentCount: chunkStart)
            if !accepted.isEmpty {
                pendingAudio.append(contentsOf: accepted)
                timings.receivedSamples += accepted.count
                // 冷启动阶段同步检测语音活动：引擎在停顿期就绪后，首轮预览与前导静音裁剪都能衔接上。
                recordVoiceActivity(in: accepted, chunkStart: chunkStart)
            }
            if hitCap {
                triggerCapOnce()
                return
            }
            if !notifiedRecordingWait, pendingAudio.count >= Self.engineWaitRecordingNoticeSamples {
                notifiedRecordingWait = true
                onEngineWait?(.recording)
            }
            return
        }

        let chunkStart = buffer.sampleCount
        let (accepted, hitCap) = acceptWithinCap(samples, currentCount: chunkStart)
        if !accepted.isEmpty {
            timings.receivedSamples += accepted.count
            samplesSinceLastPreviewStart += accepted.count
            buffer.append(accepted)
            recordVoiceActivity(in: accepted, chunkStart: chunkStart)
        }
        if hitCap {
            // 先完成尾样本追加再通知上限，且不再派发无谓的预览推理。
            triggerCapOnce()
            return
        }
        guard !accepted.isEmpty else { return }
        commitPausedPreviewIfReady(buffer: buffer)
        schedulePreview()
    }

    /// 统一的单段上限裁剪：pendingAudio 与已创建 buffer 共用。
    /// - 返回可安全追加的样本前缀及是否严格越过剩余容量，保证调用方先追加完样本再触发
    ///   `onSessionCapped`（避免同步 finalize 丢失尾样本或违反 RecognitionBuffer 契约）。
    private func acceptWithinCap(_ samples: [Float], currentCount: Int) -> (accepted: [Float], hitCap: Bool) {
        let remaining = max(0, Self.maxSessionSamples - currentCount)
        guard samples.count > remaining else { return (samples, false) }
        return (Array(samples.prefix(remaining)), true)
    }

    private func triggerCapOnce() {
        guard !capped else { return }
        capped = true
        onWarning?(LF("录音已达 %d 秒上限，自动结束本次听写", Self.maxSessionSamples / 16000))
        onSessionCapped?()
    }

    /// - Parameter timeout: 推理开始后等待识别完成的最长时间；本地无网络往返，这里纯粹是防止
    ///   推理卡死的看门狗。传 <= 0 表示不设超时。计时从推理真正派发到 asrQueue 起算，
    ///   **不含**等待引擎加载的时间（那段另有上限）。
    func finalize(timeout: TimeInterval) {
        guard !closed, !isFinalizing else { return }
        isFinalizing = true
        updateCanSkipReleaseTailCapture()
        stopPreviews()
        timings.finalizeStartedAt = now()
        finalizeWatchdog?.cancel()
        finalizeTimeout = timeout

        ensureBufferIfPossible()
        guard let buffer else {
            // 引擎仍未就绪（极短录音、模型刚好还没加载完）：等一小段时间重试，
            // 而不是立即报错——preload 已经在后台跑，多数情况下几百毫秒内就绪。
            engineWaitStartedAt = now()
            waitForEngineThenFinalize()
            return
        }

        runFinalize(on: buffer)
    }

    /// 松键（含补录开始）或采集结束时调用：不再发起新的预览，已入队但还没开跑的那次跳过，
    /// 已经在跑的预览通过 ORT `RunOptionsSetTerminate` 尽快中止以缩短 `final_wait`。
    func stopPreviews() {
        guard !previewsStopped else { return }
        previewsStopped = true
        previewStopFlag.set()
        previewRetryTask?.cancel()
        previewRetryTask = nil
        if previewInFlight {
            timings.previewAborted = true
            engine?.abort()
        }
    }

    func close() {
        guard !closed else { return }
        closed = true
        updateCanSkipReleaseTailCapture()
        cancelFlag.set()
        previewStopFlag.set()
        previewRetryTask?.cancel()
        previewRetryTask = nil
        if previewInFlight {
            timings.previewAborted = true
        }
        if previewInFlight || isFinalizing {
            engine?.abort()
        }
        finalizeWatchdog?.cancel()
        finalizeWatchdog = nil
        correctionTask?.cancel()
        correctionTask = nil
        correctionDeltaFlushTask?.cancel()
        correctionDeltaFlushTask = nil
        pendingCorrectionDelta = nil
        isCorrecting = false
        buffer = nil
        engine = nil
    }

    /// 校对中用户选择跳过：取消网络请求，立即以识别原文收尾。
    /// 返回是否真的跳过了；不在校对中（或已收尾）返回 false。
    @discardableResult
    func skipCorrection() -> Bool {
        guard isCorrecting, !closed else { return false }
        isCorrecting = false
        correctionTask?.cancel()
        correctionTask = nil
        correctionDeltaFlushTask?.cancel()
        correctionDeltaFlushTask = nil
        pendingCorrectionDelta = nil
        timings.llmCompletedAt = now()
        timings.llmResult = .skipped
        onFinal?(correctionOriginalText)
        return true
    }

    // MARK: - 私有实现

    private func ensureBufferIfPossible() {
        guard buffer == nil, let resolvedEngine = engineAccessor() else { return }
        let newBuffer = RecognitionBuffer(engine: resolvedEngine, reservedSampleCapacity: Self.maxSessionSamples)
        if !pendingAudio.isEmpty {
            samplesSinceLastPreviewStart += pendingAudio.count
            newBuffer.append(pendingAudio)
            pendingAudio.removeAll()
        }
        engine = resolvedEngine
        buffer = newBuffer
    }

    /// 无状态单块语音检测入口（使用默认基础阈值）；会话内部使用 `voiceDetector` 跨块追踪底噪。
    nonisolated static func containsSpeech(_ samples: [Float]) -> Bool {
        var detector = AdaptiveVoiceDetector()
        return detector.containsSpeech(samples)
    }

    /// 维护语音 / 静音状态转换、停口收尾需求与可跳过的前导死静音区间。
    private func recordVoiceActivity(in accepted: [Float], chunkStart: Int) {
        if voiceDetector.containsSpeech(accepted) {
            hasReceivedSpeech = true
            if let silenceStart = contiguousSilenceStartSample {
                let trimEnd = chunkStart - Self.leadingSilenceKeepSamples
                if trimEnd > silenceStart {
                    // 仅保留第一段尚未被预览消费的前导静音，绝不跨语音段向后扩张（防止冷启动/回暖时把第一句裁掉）。
                    if pendingLeadingSilenceTrim == nil {
                        pendingLeadingSilenceTrim = silenceStart..<trimEnd
                    }
                }
                contiguousSilenceStartSample = nil
            }
            hasSpeechSinceLastPreview = true
            needsSilenceFlush = true
            // 又有新说话：取消尚未确认的句间固化，避免把一句话拦腰切开。
            pendingPauseCommitSample = nil
        } else if contiguousSilenceStartSample == nil {
            contiguousSilenceStartSample = chunkStart
        }
        updateCanSkipReleaseTailCapture()
    }

    private func updateCanSkipReleaseTailCapture() {
        let canSkip: Bool
        if closed || isFinalizing || !hasReceivedSpeech || needsSilenceFlush || hasSpeechSinceLastPreview {
            canSkip = false
        } else if let silenceStart = contiguousSilenceStartSample {
            let totalSamples = buffer?.sampleCount ?? pendingAudio.count
            canSkip = (totalSamples - silenceStart) >= Self.silenceFlushSamples
        } else {
            canSkip = false
        }
        skipTailLock.lock()
        _canSkipReleaseTailCapture = canSkip
        skipTailLock.unlock()
    }

    /// 静音持续达到 `pauseCommitSilenceSamples`（400ms）后，零推理固化最近一次停口收尾预览。
    private func commitPausedPreviewIfReady(buffer: RecognitionBuffer) {
        guard !isFinalizing, !previewsStopped, !previewInFlight,
              let commitSample = pendingPauseCommitSample,
              let silenceStart = contiguousSilenceStartSample,
              buffer.sampleCount - silenceStart >= Self.pauseCommitSilenceSamples
        else { return }
        pendingPauseCommitSample = nil
        let stopFlag = previewStopFlag
        let cancelFlag = self.cancelFlag
        asrQueue.async {
            guard !stopFlag.isSet, !cancelFlag.isSet else { return }
            _ = buffer.commitCachedPreview(expectedEndSample: commitSample)
        }
    }

    private func schedulePreviewRetryIfNeeded(remainingNanos: UInt64) {
        guard previewRetryTask == nil, remainingNanos > 0 else { return }
        // 额外留 2ms 余量，避免 `Task.sleep` 与单调时钟之间的亚毫秒抖动导致醒来仍略早于 `previewNotBefore`。
        let sleepNanos = remainingNanos &+ 2_000_000
        previewRetryTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: sleepNanos)
            guard !Task.isCancelled, let self else { return }
            self.previewRetryTask = nil
            self.schedulePreview(countSilenceSkip: false, allowRetryTimer: false)
        }
    }

    private func schedulePreview(countSilenceSkip: Bool = true, allowRetryTimer: Bool = true) {
        guard !isFinalizing, !previewsStopped, !previewInFlight, let buffer else { return }

        let silenceSamples: Int
        if let silenceStart = contiguousSilenceStartSample {
            silenceSamples = max(0, buffer.sampleCount - silenceStart)
        } else {
            silenceSamples = 0
        }
        let includesTrailingSilence = silenceSamples >= Self.silenceFlushSamples
        let isSilenceFlush = needsSilenceFlush && includesTrailingSilence

        // 这一轮既没有新的语音、也不需要停口收尾刷新：跳过重跑，HUD 保持上一次的预览文本。
        guard hasSpeechSinceLastPreview || isSilenceFlush else {
            if countSilenceSkip {
                timings.previewSkipped += 1
            }
            return
        }
        // 持续说话期间至少累计 300ms 新样本才重跑；停口收尾刷新不受此限，确保嘴停立刻出齐尾字。
        if !isSilenceFlush, samplesSinceLastPreviewStart < Self.previewMinimumNewSamples {
            return
        }
        let currentTime = now()
        if currentTime < previewNotBefore {
            if allowRetryTimer {
                schedulePreviewRetryIfNeeded(remainingNanos: previewNotBefore &- currentTime)
            }
            return
        }

        previewRetryTask?.cancel()
        previewRetryTask = nil
        hasSpeechSinceLastPreview = false
        if includesTrailingSilence {
            needsSilenceFlush = false
        }
        updateCanSkipReleaseTailCapture()
        samplesSinceLastPreviewStart = 0
        previewInFlight = true
        let trimRange = pendingLeadingSilenceTrim
        pendingLeadingSilenceTrim = nil

        let clock = now
        let requestedAt = clock()
        let stopFlag = previewStopFlag
        let cancelFlag = self.cancelFlag
        let currentEngine = engine
        asrQueue.async { [weak self] in
            // 松键/取消后才轮到的预览直接放弃：previewInFlight 不必复位，此后不会再发起预览。
            if stopFlag.isSet || cancelFlag.isSet { return }
            currentEngine?.resetAbort()
            if stopFlag.isSet || cancelFlag.isSet { return }
            let startedAt = clock()
            let result = Result { try buffer.previewWithMetadata(trimSilenceRange: trimRange) }
            let elapsed = clock() &- startedAt
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.previewInFlight = false
                // 松键/取消中止的在飞预览不计入正常预览统计，避免脏数据污染 preview_avg / preview_max。
                guard !self.closed, !self.isFinalizing, !self.previewsStopped else { return }
                let deliveredAt = self.now()
                self.previewNotBefore = deliveredAt &+ elapsed / 2
                self.timings.previewRuns += 1
                self.timings.previewMaxNanos = max(self.timings.previewMaxNanos, elapsed)
                self.timings.previewDeliveredNanos &+= deliveredAt &- requestedAt
                self.timings.previewDeliveredCount += 1
                switch result {
                case .success(let outcome):
                    if includesTrailingSilence,
                       !self.hasSpeechSinceLastPreview,
                       self.contiguousSilenceStartSample != nil {
                        self.pendingPauseCommitSample = outcome.coveredSampleCount
                    }
                    if !outcome.text.isEmpty, outcome.text != self.lastPreview {
                        self.lastPreview = outcome.text
                        self.onPartial?(outcome.text)
                    }
                case .failure(let error):
                    AppLog.asr.warning("预览识别异常: \(String(describing: error), privacy: .public)")
                    self.onWarning?("\(error.localizedDescription)")
                }
                if let activeBuffer = self.buffer {
                    self.commitPausedPreviewIfReady(buffer: activeBuffer)
                }
                self.schedulePreview(countSilenceSkip: false)
            }
        }
    }

    private func waitForEngineThenFinalize(attempt: Int = 0) {
        // 引擎加载耗时约 0.85s（慢机更久）；每 100ms 探测一次，最多等 60s。加载已确定失败
        // （`engineUnavailable`）时立即报错，不再空等。
        if !closed, engineUnavailable() {
            AppLog.asr.error("识别引擎不可用，终稿立即失败")
            isFinalizing = false
            onError?(L("识别引擎尚未就绪"))
            return
        }
        guard attempt < Self.engineWaitMaxAttempts, !closed else {
            if !closed {
                isFinalizing = false
                onError?(L("识别引擎尚未就绪"))
            }
            return
        }
        if attempt >= Self.engineWaitNoticeAttempt, !notifiedFinalizingWait {
            notifiedFinalizingWait = true
            onEngineWait?(.finalizing)
        }
        Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: Self.engineWaitPollNanos)
            guard let self, !self.closed else { return }
            self.ensureBufferIfPossible()
            if let buffer = self.buffer {
                if let waitStart = self.engineWaitStartedAt {
                    self.timings.engineWaitNanos = self.now() &- waitStart
                }
                self.runFinalize(on: buffer)
            } else {
                self.waitForEngineThenFinalize(attempt: attempt + 1)
            }
        }
    }

    private func runFinalize(on buffer: RecognitionBuffer) {
        startFinalizeWatchdog()
        let clock = now
        let shouldCollectHints = (llmCorrector != nil)
        let currentEngine = engine
        timings.finalizeDispatchedAt = clock()
        asrQueue.async { [weak self] in
            guard let self, !self.cancelFlag.isSet else { return }
            // 松键时可能中止过一次在飞预览（终止标志仍置位），终稿开跑前必须清掉。
            currentEngine?.resetAbort()
            guard !self.cancelFlag.isSet else { return }
            let inferenceStartedAt = clock()
            let result = Result<RecognitionResult, Error> {
                if shouldCollectHints {
                    return try buffer.finalizeWithHints()
                }
                return RecognitionResult(text: try buffer.finalize(), hints: [])
            }
            let inferenceCompletedAt = clock()
            // 同在 asrQueue 上、紧跟终稿推理之后读取，不会被预览覆盖（预览已在松键时停止）。
            let decodeStats = buffer.lastDecodeStats
            Task { @MainActor [weak self] in
                guard let self, !self.closed else { return }
                self.timings.finalizeInferenceStartedAt = inferenceStartedAt
                self.timings.finalizeInferenceCompletedAt = inferenceCompletedAt
                self.timings.decodeMode = decodeStats.mode
                self.timings.hotwordHits = decodeStats.hotwordHits
                self.timings.decodeNanos = decodeStats.decodeNanos
                self.finalizeWatchdog?.cancel()
                self.finalizeWatchdog = nil

                switch result {
                case .success(let recognition):
                    self.timings.asrCompletedAt = self.now()
                    self.completeWithASRText(recognition.text, hints: recognition.hints)
                case .failure(let error):
                    AppLog.asr.error("离线复识别失败: \(String(describing: error), privacy: .public)")
                    self.onError?(error.localizedDescription)
                }
            }
        }
    }

    private func startFinalizeWatchdog() {
        let timeout = finalizeTimeout
        guard timeout > 0 else { return }
        finalizeWatchdog?.cancel()
        finalizeWatchdog = Task { [weak self] in
            try? await Task.sleep(nanoseconds: UInt64(timeout * 1_000_000_000))
            guard !Task.isCancelled, let self, !self.closed else { return }
            AppLog.asr.error("finalize 超时（\(timeout, privacy: .public)s）")
            self.timings.finalizeTimedOut = true
            self.onError?(L("识别超时"))
        }
    }

    /// 拿到 ASR 原文后：先做词汇替换，若启用了 LLM 校对，再把文本通过 onPartial 顶到 HUD 上
    /// （让用户立刻看到结果，校对中不会像"卡住"），再异步校对，最终以校对结果调用 onFinal。
    /// 这一步在跨进程架构下没有意义（要多一次网络往返），进程内是免费的。
    ///
    /// LLM 收到的是词汇替换后的文本：替换只修正词条写法，
    /// 不改变 few-shot 示例描述的「中英文紧挨着」形态。
    private func completeWithASRText(_ asrText: String, hints rawHints: [AcousticHint] = []) {
        let text = vocabulary.apply(asrText)
        guard let llmCorrector,
              !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              canRunCorrection() else {
            timings.llmResult = .off
            onFinal?(text)
            return
        }

        let reconciled = vocabulary.reconcileHints(rawHints, inReplacedText: text)
        let activeHints = reconciled.active
        timings.asrHintCount = activeHints.count
        if traceEnabled {
            traceDraft = CorrectionTraceDraft(
                asrRawText: asrText,
                asrReplacedText: text,
                marginThreshold: AcousticHintExtractor.Parameters.default.marginThreshold,
                rawHintsCount: rawHints.count,
                droppedByVocab: reconciled.droppedByVocab,
                activeHints: activeHints,
                glossaryCount: vocabulary.terms.count,
                llmOutputText: nil,
                tokenUsage: nil,
                thinkingParameter: nil
            )
        }

        onPartial?(text)
        onCorrectionStarted?()
        timings.llmStartedAt = now()
        correctionOriginalText = text
        lastCorrectionDeltaAt = 0
        pendingCorrectionDelta = nil
        isCorrecting = true
        let activeScene = scene
        correctionTask = Task { @MainActor [weak self] in
            guard let self, !self.closed else { return }
            let report = await llmCorrector.correctWithReport(
                text,
                glossary: self.vocabulary.terms,
                hints: activeHints,
                scene: activeScene,
                onDelta: { [weak self] partial in
                    Task { @MainActor [weak self] in
                        self?.deliverCorrectionDelta(partial)
                    }
                }
            )
            // 已被用户跳过（skipCorrection 已用原文收尾）或会话已关闭：迟到的结果一律忽略。
            guard !self.closed, self.isCorrecting else { return }
            self.isCorrecting = false
            self.correctionTask = nil
            self.correctionDeltaFlushTask?.cancel()
            self.correctionDeltaFlushTask = nil
            self.pendingCorrectionDelta = nil
            let outcome = report.outcome
            self.timings.llmCompletedAt = self.now()
            self.timings.llmRetriedWithoutThinking = (report.thinkingParameter == .rejectedThenOmitted)
            if var draft = self.traceDraft {
                draft.tokenUsage = report.tokenUsage
                draft.thinkingParameter = report.thinkingParameter
                if case .corrected(let correctedText) = outcome {
                    draft.llmOutputText = correctedText
                }
                self.traceDraft = draft
            }
            if case .fellBack = outcome {
                self.timings.llmResult = .fellBack
                // 回落原因交给控制器，在「已输入 · 未校对」里说明；
                // 不再发 onWarning——它会被紧随其后的成功提示盖掉。
                self.timings.llmFallbackReason = report.fallbackReason
            }
            if case .corrected = outcome { self.timings.llmResult = .corrected }
            self.onFinal?(outcome.text)
        }
    }

    /// 节流推送流式校对中间预览（≥ 80ms 一帧），避免高频 SSE 分片洪泛 HUD 布局重排。
    private func deliverCorrectionDelta(_ text: String) {
        guard !closed, isCorrecting else { return }
        let current = now()
        let elapsed = lastCorrectionDeltaAt == 0 ? Self.correctionDeltaMinIntervalNanos : (current &- lastCorrectionDeltaAt)
        if elapsed >= Self.correctionDeltaMinIntervalNanos {
            correctionDeltaFlushTask?.cancel()
            correctionDeltaFlushTask = nil
            pendingCorrectionDelta = nil
            lastCorrectionDeltaAt = current
            onCorrectionPartial?(text)
            return
        }
        pendingCorrectionDelta = text
        guard correctionDeltaFlushTask == nil else { return }
        let waitNanos = Self.correctionDeltaMinIntervalNanos &- elapsed
        correctionDeltaFlushTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: waitNanos)
            guard !Task.isCancelled, let self, !self.closed, self.isCorrecting else { return }
            self.correctionDeltaFlushTask = nil
            if let latest = self.pendingCorrectionDelta {
                self.pendingCorrectionDelta = nil
                self.lastCorrectionDeltaAt = self.now()
                self.onCorrectionPartial?(latest)
            }
        }
    }
}
