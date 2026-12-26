import Foundation

/// 空闲卸载的计时器抽象，供测试注入可控实现，避免依赖真实 wall-clock 等待。
protocol IdleUnloadScheduling: AnyObject {
    /// 安排一次性回调；再次调用会取消前一次尚未触发的安排。
    func schedule(afterSeconds interval: TimeInterval, _ handler: @escaping @Sendable () -> Void)
    func cancel()
}

final class TimerIdleUnloadScheduler: IdleUnloadScheduling {
    private var timer: Timer?

    func schedule(afterSeconds interval: TimeInterval, _ handler: @escaping @Sendable () -> Void) {
        cancel()
        timer = Timer.scheduledTimer(withTimeInterval: interval, repeats: false) { _ in handler() }
    }

    func cancel() {
        timer?.invalidate()
        timer = nil
    }
}

/// 识别引擎的生命周期门面：定位模型 → 后台加载 → 提供录音会话 → 空闲卸载。
/// 所有耗时操作（模型加载、推理）都在 `asrQueue`（串行）上执行，与服务端
/// "单 worker executor" 的约束一致——ONNX session 与 fbank 前端都有可变状态，
/// 必须串行访问。
@MainActor
final class ASRService {
    enum State: Equatable {
        case unloaded
        case loading
        case ready
        /// 空闲超时后的有意卸载：与 `.unloaded`（尚未加载/加载失败前）区分，
        /// 避免状态变化被无条件转发时又反向触发自动预加载。
        /// 语义上仍视为"就绪"——热键监听正常，下次 `makeSession()` 时按需加载。
        case suspendedForIdle
        /// 本机既无内置也无侧载模型副本，需要首启下载引导。
        case modelMissing
        case failed(String)
    }

    private(set) var state: State = .unloaded {
        didSet { onStateChange?(state) }
    }
    var onStateChange: ((State) -> Void)?

    private let asrQueue = DispatchQueue(label: "com.voicetyper.app.asr", qos: .userInitiated)
    /// 引擎引用本身的读写由 `engineLock` 保护，供 `LocalASRSession` 从 MainActor 直接调用
    /// `currentEngine()` 跨线程安全读取，写入则发生在 `asrQueue`。`nonisolated(unsafe)`
    /// 用于退出 actor 隔离检查，实际同步由 `currentEngine()`/`setEngine()` 中的锁保证；
    /// 引擎推理仍只在 `asrQueue` 上串行执行。
    private let engineLock = NSLock()
    private nonisolated(unsafe) var _engine: (any SenseVoiceRecognizing)?
    /// 当前活跃的听写会话计数：
    /// 由 `makeSession()` / `sessionEnded()` 成对维护，防止按需 `load()` 完成或
    /// `updateConfig()` 在录音进行中重新挂起空闲卸载计时器。
    private nonisolated(unsafe) var _activeSessionCount = 0
    private nonisolated(unsafe) var _isWarmingUp = false
    /// 活跃听写期间持有的低延迟活动声明：防止 `LSUIElement` 后台常驻进程在电池模式下被系统调度到 E-core 降频。
    private var activeDictationActivity: NSObjectProtocol?

    private var config = ASRConfig()
    private var vocabulary = VocabularyConfig()
    /// 只接受最新一次编译的报告：两次编辑的报告可能交错回到主线程。
    private var vocabularyGeneration = 0
    /// 最近一次词汇编译报告；引擎还没加载过时为 nil（设置页状态列显示「—」）。
    private(set) var vocabularyReport: HotwordCompileReport? {
        didSet { onVocabularyReport?(vocabularyReport) }
    }
    var onVocabularyReport: ((HotwordCompileReport?) -> Void)?
    private let idleScheduler: IdleUnloadScheduling
    private var loadGeneration = 0
    /// `preload()`/`reload()` 的互斥标志：两者都可能各自触发 `load()`，若不guard，
    /// `unloadNow` 把 state 置 `.unloaded` 触发的 `onStateChange` 会被 `AppCoordinator`
    /// 无差别转发进 `reevaluateReadiness()`，其 `.unloaded` 分支又发起一次独立的
    /// `preload()`——两次 `load()` 会各自构建一份 ~500MB 的 ORT session，在谁都还没被
    /// `setEngine()` 替换掉之前短暂同时存活，峰值内存可翻倍。
    private var isLoadInFlight = false
    /// 加载进行中又收到一次加载请求（例如 reload 时 preload 恰好也被触发）：
    /// 不重入执行，只记一次"完成后再跑一遍"，确保最新配置最终生效，而不是静默丢弃。
    private var reloadRequestedWhileLoading = false

    private let modelLocate: (String) -> ModelBundle?
    private let engineFactory: @Sendable (ModelBundle, ASRLanguage, Int) throws -> any SenseVoiceRecognizing

    /// - Parameters:
    ///   - idleScheduler: 仅供测试注入可控实现，默认使用真实 Timer。
    ///   - modelLocate: 仅供测试注入假模型定位，默认 `ModelLocator.locate`。
    ///   - engineFactory: 仅供测试注入假引擎（无需真实 ONNX 模型），默认构造 `SenseVoiceEngine`。
    init(
        idleScheduler: IdleUnloadScheduling = TimerIdleUnloadScheduler(),
        modelLocate: @escaping (String) -> ModelBundle? = { ModelLocator.locate(explicitDir: $0) },
        engineFactory: @escaping @Sendable (ModelBundle, ASRLanguage, Int) throws -> any SenseVoiceRecognizing =
            { try SenseVoiceEngine(bundle: $0, language: $1, threads: $2) }
    ) {
        self.idleScheduler = idleScheduler
        self.modelLocate = modelLocate
        self.engineFactory = engineFactory
    }

    /// 配置变化时调用：语言变化直接热更新引擎；模型目录/线程数变化触发重新加载。
    func updateConfig(_ newConfig: ASRConfig) {
        let languageChanged = config.language != newConfig.language
        let reloadNeeded = config.modelDir != newConfig.modelDir || config.threads != newConfig.threads
        config = newConfig

        if languageChanged {
            asrQueue.async { [weak self] in
                self?.currentEngine()?.setLanguage(newConfig.language)
            }
        }
        if reloadNeeded {
            Task { [weak self] in
                guard let self else { return }
                // 加载进行中、引擎已在内存里或默认开启启动预加载时均走 reload，避免在飞加载吞掉新配置。
                if !self.isLoadInFlight, self.currentEngine() == nil, !self.config.preloadOnLaunch {
                    await self.prepareWithoutLoading()
                } else {
                    await self.reload()
                }
            }
        } else {
            scheduleIdleUnloadIfNeeded()
        }
    }

    /// 词汇表变化时调用：与语言一样热更新到已加载的引擎，不重新加载模型。
    /// 引擎未加载时只记下，`load()` 完成时补一次。编译在 asrQueue 上执行，报告回到主线程。
    func updateVocabulary(_ newVocabulary: VocabularyConfig) {
        guard newVocabulary != vocabulary else { return }
        vocabulary = newVocabulary
        vocabularyGeneration += 1
        let generation = vocabularyGeneration
        asrQueue.async { [weak self] in
            guard let self, let engine = self.currentEngine() else { return }
            let report = engine.setVocabulary(newVocabulary)
            Task { @MainActor [weak self] in
                guard let self, generation == self.vocabularyGeneration else { return }
                self.vocabularyReport = report
            }
        }
    }

    /// 只确认模型文件在不在，**不**构建 ORT session。
    ///
    /// 用于「启动时不预加载」（`ASRConfig.preloadOnLaunch == false`）：文件就绪时
    /// 进入 `.suspendedForIdle`——这个状态的语义本来就是"就绪，但引擎不在内存里，
    /// 下次 `makeSession()` 时按需加载"，正好是我们想要的启动态：热键监听照常工作、
    /// 菜单栏显示就绪，却不为一次可能根本不会发生的听写常驻 510MB。
    func prepareWithoutLoading() async {
        guard !isLoadInFlight else { return }
        // 引擎已经在内存里就别往回降级。
        guard currentEngine() == nil else { return }
        let target: State = modelLocate(config.modelDir) == nil ? .modelMissing : .suspendedForIdle
        if state != target {
            state = target
        }
    }

    func preload() async {
        // 已有加载在飞时不设置 reloadRequestedWhileLoading，避免紧接触发无意义的二次重载。
        guard !isLoadInFlight, state != .loading, state != .ready else { return }
        await requestLoad(unloadFirst: false)
    }

    func reload() async {
        await requestLoad(unloadFirst: true)
    }

    /// `preload()`/`reload()` 的统一入口：若已有加载在跑，只记一个"完成后再跑一次"的
    /// 标记，绝不发起第二次 `load()`。
    private func requestLoad(unloadFirst: Bool) async {
        guard !isLoadInFlight else {
            reloadRequestedWhileLoading = true
            return
        }
        isLoadInFlight = true
        if unloadFirst {
            await unloadNow(dueToIdle: false)
        }
        await load()
        isLoadInFlight = false

        if reloadRequestedWhileLoading {
            reloadRequestedWhileLoading = false
            // 合并的请求按"重新加载"处理：确保加载期间发生的最新配置变化最终会生效，
            // 而不是被静默吞掉。
            await requestLoad(unloadFirst: true)
        }
    }

    /// 引擎当前实例。可从任意线程调用（`LocalASRSession` 会在 MainActor 上直接读取，
    /// 而写入发生在 asrQueue）——引用本身由 `engineLock` 保护，可安全跨线程访问。
    nonisolated func currentEngine() -> (any SenseVoiceRecognizing)? {
        engineLock.lock()
        defer { engineLock.unlock() }
        return _engine
    }

    /// 写入引擎引用；只应在 asrQueue 上调用，与推理串行化的约定保持一致。
    /// - Returns: 写入前是否已有旧引擎实例。
    @discardableResult
    private nonisolated func setEngine(_ newEngine: (any SenseVoiceRecognizing)?) -> Bool {
        engineLock.lock()
        defer { engineLock.unlock() }
        let hadPrevious = _engine != nil
        _engine = newEngine
        return hadPrevious
    }

    private nonisolated func hasActiveSessions() -> Bool {
        engineLock.lock()
        defer { engineLock.unlock() }
        return _activeSessionCount > 0
    }

    private nonisolated func setWarmingUp(_ warming: Bool) {
        engineLock.lock()
        _isWarmingUp = warming
        engineLock.unlock()
    }

    private func abortWarmupIfRunning() {
        engineLock.lock()
        let engineToAbort = _isWarmingUp ? _engine : nil
        engineLock.unlock()
        engineToAbort?.abort()
    }

    private func incrementActiveSessions() -> Int {
        engineLock.lock()
        _activeSessionCount += 1
        let count = _activeSessionCount
        engineLock.unlock()
        return count
    }

    private func decrementActiveSessions() -> Int {
        engineLock.lock()
        _activeSessionCount = max(0, _activeSessionCount - 1)
        let count = _activeSessionCount
        engineLock.unlock()
        return count
    }

    private func load() async {
        loadGeneration += 1
        let generation = loadGeneration

        guard let bundle = modelLocate(config.modelDir) else {
            state = .modelMissing
            return
        }
        state = .loading

        let language = config.language
        let threads = config.threads
        let engineFactory = engineFactory

        let result: Result<any SenseVoiceRecognizing, Error> = await withCheckedContinuation { continuation in
            asrQueue.async {
                do {
                    let built = try engineFactory(bundle, language, threads)
                    continuation.resume(returning: .success(built))
                } catch {
                    continuation.resume(returning: .failure(error))
                }
            }
        }

        guard generation == loadGeneration else { return } // 期间又发起了一次 reload，丢弃过期结果

        switch result {
        case .success(let built):
            // load() 开始时用来构造 built 的 language 快照可能已经过期：`updateConfig` 在
            // 加载期间收到的语言变化会走 `asrQueue.async { currentEngine()?.setLanguage(...) }`，
            // 这次入队与下面这次 `setEngine(built)` 的相对顺序不保证——若前者先执行，
            // 它当时要么作用在旧引擎、要么作用在 nil 上，随后被这里的 setEngine 覆盖掉，
            // 语言设置静默丢失，要等下一次 reload 才会生效。用装载完成这一刻的
            // 最新 config.language 重放一次，保证无论期间发生过什么，最终生效的语言
            // 一定是最新配置。
            let latestLanguage = config.language
            // 词汇同理：加载期间的 `updateVocabulary` 可能作用在 nil 引擎上，这里用最新值重放一次。
            let latestVocabulary = vocabulary
            let vocabularyGeneration = vocabularyGeneration
            // 等待引擎引用写入与语言/热词配置在 asrQueue 上落定后再宣布 `.ready`（对齐 Windows AsrService）：
            // 保证调用方观察到 `state == .ready`（或 `preload()` 返回）时 `currentEngine()` 一定非 nil。
            let report: HotwordCompileReport? = await withCheckedContinuation { continuation in
                asrQueue.async { [weak self] in
                    self?.setEngine(built)
                    built.setLanguage(latestLanguage)
                    let compiled = built.setVocabulary(latestVocabulary)
                    continuation.resume(returning: compiled)
                }
            }
            if vocabularyGeneration == self.vocabularyGeneration {
                self.vocabularyReport = report
            }
            state = .ready
            scheduleIdleUnloadIfNeeded()
            // 模型首次加载完后在空闲 asrQueue 上用 0.5s 静音轻量预热 ORT 算子与内存分配器，
            // 消除首次听写时的惰性初始化毛刺；若此时已有活跃会话则直接跳过。
            if built is SenseVoiceEngine, !hasActiveSessions() {
                asrQueue.async { [weak self] in
                    guard let self, !self.hasActiveSessions(),
                          let engine = self.currentEngine() as? SenseVoiceEngine else { return }
                    self.setWarmingUp(true)
                    defer { self.setWarmingUp(false) }
                    engine.resetAbort()
                    _ = try? engine.recognize([Float](repeating: 0, count: 8000))
                }
            }
        case .failure(let error):
            AppLog.asr.error("模型加载失败: \(String(describing: error), privacy: .public)")
            state = .failed(error.localizedDescription)
        }
    }

    /// - Parameter dueToIdle: true 表示由空闲计时器触发的有意卸载，卸载完成后
    ///   进入 `.suspendedForIdle` 而非 `.unloaded`，避免被无差别转发的状态变化
    ///   误判为"尚未加载"从而立即触发自动预加载。`reload()` 内部调用时传 false。
    private func unloadNow(dueToIdle: Bool) async {
        idleScheduler.cancel()
        if dueToIdle && (hasActiveSessions() || isLoadInFlight) {
            return
        }
        let capturedGeneration = loadGeneration
        // hop 到 asrQueue 只是为了让"卸载"与"推理"在时序上不交叉；引擎引用本身
        // 已经用 engineLock 保护，跨线程读写是安全的。
        // 空闲卸载在真正置空引擎前再核对一次活跃会话租约，防止主线程刚检查完、
        // asrQueue 尚未执行这段窗口内恰好开始了新会话。
        let outcome: (hadEngine: Bool, abortedBySession: Bool) = await withCheckedContinuation { continuation in
            asrQueue.async { [weak self] in
                guard let self else {
                    continuation.resume(returning: (false, false))
                    return
                }
                if dueToIdle && self.hasActiveSessions() {
                    continuation.resume(returning: (false, true))
                    return
                }
                continuation.resume(returning: (self.setEngine(nil), false))
            }
        }
        if outcome.abortedBySession {
            return
        }
        // 等待期间若有新的加载开始或完成，放弃修改状态，避免把刚加载的新引擎误标为 .suspendedForIdle。
        if dueToIdle && (capturedGeneration != loadGeneration || isLoadInFlight) {
            return
        }
        guard outcome.hadEngine else { return }
        if state == .ready {
            state = dueToIdle ? .suspendedForIdle : .unloaded
        }
        // 极端窗口兜底：asrQueue 置空 _engine 后、回到 MainActor 更新 state 前，若恰好有新会话
        // 调了 makeSession()（当时看到 state == .ready 未触发 preload），在此补发按需加载。
        if dueToIdle && hasActiveSessions() {
            Task { await preload() }
        }
    }

    private func scheduleIdleUnloadIfNeeded() {
        idleScheduler.cancel()
        guard config.idleUnloadMinutes > 0, !hasActiveSessions(), state == .ready else { return }
        let interval = TimeInterval(config.idleUnloadMinutes * 60)
        idleScheduler.schedule(afterSeconds: interval) { [weak self] in
            Task { @MainActor in await self?.unloadNow(dueToIdle: true) }
        }
    }

    /// 创建一次录音会话。若引擎当前未加载（首次使用、或刚从空闲卸载中恢复），
    /// 会异步触发重新加载并与录音并行——用户通常正在说第一句话，
    /// 加载耗时（约 0.85s）对感知延迟几乎不可见。
    func makeSession(
        llmCorrector: LLMCorrector?,
        vocabulary: VocabularyReplacer = .empty,
        scene: AppSceneCategory = .general,
        traceEnabled: Bool = false,
        canRunCorrection: @escaping () -> Bool = { true },
        now: @escaping MonotonicClock = systemMonotonicClock
    ) -> LocalASRSession {
        if incrementActiveSessions() == 1, activeDictationActivity == nil {
            activeDictationActivity = ProcessInfo.processInfo.beginActivity(
                options: [.userInitiated, .latencyCritical],
                reason: "VoiceTyper active dictation"
            )
        }
        abortWarmupIfRunning()
        idleScheduler.cancel() // 录音期间持有活跃会话租约，结束后由 sessionEnded() 重新安排空闲卸载
        if state != .ready && state != .loading {
            Task { await preload() }
        }
        return LocalASRSession(
            asrQueue: asrQueue,
            engineAccessor: { [weak self] in self?.currentEngine() },
            llmCorrector: llmCorrector,
            vocabulary: vocabulary,
            scene: scene,
            traceEnabled: traceEnabled,
            canRunCorrection: canRunCorrection,
            engineUnavailable: { [weak self] in
                // 加载失败或模型缺失时引擎不可能自己变好，终稿不必空等。
                switch self?.state {
                case .failed, .modelMissing: return true
                default: return false
                }
            },
            now: now
        )
    }

    /// 录音会话结束后由调用方（VoiceTyperController）调用，释放会话租约并重新安排空闲卸载计时。
    func sessionEnded() {
        if decrementActiveSessions() == 0, let activity = activeDictationActivity {
            ProcessInfo.processInfo.endActivity(activity)
            activeDictationActivity = nil
        }
        scheduleIdleUnloadIfNeeded()
    }
}
