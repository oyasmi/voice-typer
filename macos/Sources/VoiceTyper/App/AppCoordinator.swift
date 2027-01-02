import AppKit
import Foundation

@MainActor
final class AppCoordinator {
    let configStore = ConfigStore(defaultInterfaceLanguage: L10n.current)
    private let permissionCenter = PermissionCenter()
    private let statusBarController = StatusBarController()
    let asrService = ASRService()
    /// 全应用唯一的文本插入服务。`pendingRestore`（待恢复的用户原剪贴板）住在它里面，
    /// 重建控制器时不能跟着换掉。
    let textInsertionService = TextInsertionService()
    /// 最近的听写结果，只在内存：退出即清，不落盘、不进日志。
    private let dictationHistory = DictationHistory()
    /// 独立本机校对效果诊断记录器；默认关闭，不创建文件。
    let traceLogger = CorrectionTraceLogger()

    var setupWindowController: SetupWindowController?
    private var onboardingWindowController: OnboardingWindowController?
    var recordingHUDController: RecordingHUDController?
    var resultCardController: ResultCardController?
    var voiceTyperController: VoiceTyperController?

    var config = AppConfig()
    private var permissions = PermissionSnapshot(
        microphone: .notDetermined,
        accessibility: .denied,
        inputMonitoring: .denied
    )
    /// 就绪度：权限、模型、下载、暂停决定的"现在能不能听写"。由 `computeReadiness` 推出，
    /// 少数失败（热键监听起不来、模型下载失败）直接写入，下次重评时会被重新推出。
    private var readiness: AppState = .booting
    /// 进行中的听写阶段，只由控制器事件写入；nil 表示没有进行中的听写。
    /// 与就绪度分开存放：就绪度的变化不会把它覆盖掉，反之亦然。
    private var dictationPhase: DictationPhase? {
        didSet {
            let active = isDictating
            if (oldValue != nil) != (dictationPhase != nil) {
                setupWindowController?.setDictationActive(active)
            }
        }
    }
    /// 当前听写会话是否已播放过就绪轻提示音，确保每次听写至多响一次。
    private var hasPlayedReadyCueForCurrentSession = false
    /// 刚结束的那段听写的错误说明，菜单栏短暂显示后回落。只影响显示，不影响就绪度。
    private var dictationError: String?
    /// 当前控制器里校对器所用的 API Key，用来发现"只改了 Key"的保存。
    var appliedLLMAPIKey: String?
    /// 当前控制器里改写与回复独立槽位（`.llmAssist`）所用的 API Key。
    var appliedAssistAPIKey: String?
    /// 当前活跃听写会话的意图，用于 HUD 主题与收尾文案匹配。
    private var activeDictationIntent: VoiceTyperController.SessionIntent = .dictate
    /// 用户是否已从菜单主动暂停听写。暂停时不监听热键。
    private var isPaused = false
    /// 用户是否主动打开了设置窗口。为 true 时保存设置不会自动关闭窗口。
    private var userOpenedSetup = false

    /// 运行态忙闲判断：覆盖界面听写阶段及异步选区探测期（不因探测提前点亮录音态显示）。
    var isDictating: Bool {
        dictationPhase != nil || (voiceTyperController?.hasActiveSession ?? false)
    }

    /// 菜单栏、设置窗口展示的合成状态。
    private var displayState: AppState {
        Self.displayState(readiness: readiness, phase: dictationPhase, dictationError: dictationError)
    }

    private let modelDownloadCoordinator = ModelDownloadCoordinator()
    private let recentMetricsHistory = RecentMetricsHistory()
    private var historyWindowController: HistoryWindowController?
    /// 听写流程内的一次性错误（识别失败/插入失败/焦点变化）2.5s 后从菜单栏回落，
    /// 与 HUD 的自动隐藏同步。
    private var dictationErrorRecoveryWorkItem: DispatchWorkItem?
    /// 单独修饰键热键下延迟出现的录音浮窗；离开录音阶段时取消。
    private var pendingRecordingHUDItem: DispatchWorkItem?

    /// 已经"强制弹窗"过的理由。每个理由在一次未就绪期内只抢一次焦点：
    /// 用户刚点完「取消下载」，窗口不该又抢焦点跳到最前面。恢复就绪时清空，
    /// 这样"就绪 → 又不就绪"仍然会再提醒一次。
    private var forcedPresentations: Set<ForcedPresentation> = []
    private enum ForcedPresentation: Hashable {
        case permissions
        case model
    }

    /// 上一次因"未就绪时按下热键"而把窗口摆到用户面前的时刻。用于节流：
    /// 连按热键不应该连开好几次窗口。
    private var lastBlockedAttemptPresentation: Date?
    private static let blockedAttemptPresentationInterval: TimeInterval = 5

    /// 缓存的 Fn 键冲突提示。
    ///
    /// 不在 `syncAuxiliaryWindows()` 里现算：那个函数在模型下载期间会以 5Hz 被调用，
    /// 而每次查询都要 `CFPreferencesAppSynchronize` 一次（同步 IPC）。只在真正可能变化的
    /// 时机重算：引导/设置窗口出现、用户点「重新检测」、热键配置变更。
    private var cachedFnConflictWarning: String?
    /// 缓存的安全输入说明（引导窗口用）；菜单头每次打开现算，见 `bindStatusBarActions`。
    private var cachedSecureInputWarning: String?
    /// 更新后需要重新授权的引导文案；权限补齐后清空。
    private var reauthorizationNotice: String?
    /// 系统唤醒 / 解锁尾沿防抖任务（0.35s）：避免先到的 `didWake` 吃掉真正有效的 `screenIsUnlocked`。
    private var pendingResumeReinstallWorkItem: DispatchWorkItem?
    /// 设置页热键录制器主动挂起全局热键期间的保护标志，防止锁屏解锁擅自提前恢复 tap。
    var isHotkeySuspendedByRecorder = false
    /// 唤醒发生在识别/校对进行中时延后到本段听写收尾后补装热键监听。
    private var needsHotkeyReinstallAfterDictation = false
    /// 系统睡眠/锁屏通知观察者（RAII 自动在释放时反注册，兼容 Swift 6 nonisolated deinit）。
    private final class NotificationObserverBag: @unchecked Sendable {
        private let center: NotificationCenter
        private let token: any NSObjectProtocol
        init(center: NotificationCenter, token: any NSObjectProtocol) {
            self.center = center
            self.token = token
        }
        deinit {
            center.removeObserver(token)
        }
    }
    private var systemObserverBags: [NotificationObserverBag] = []
    /// 防止用户连点「检查更新」并发弹出多个请求与模态框。
    private var isCheckingForUpdates = false
    /// 已启用智能校对但 Keychain 读取失败（常见于 ad-hoc 升级重签后 ACL 变更），提示用户重填 Key。
    var hasPresentedKeychainReadWarning = false
    /// 已启用独立改写模型但改写 Keychain 槽位读取失败时只提示一次。
    var hasPresentedAssistKeychainReadWarning = false

    func start() {
        // 必须先于任何 AX 调用：之后各处只在具体元素上设超时（见 `AXMessaging`）。
        AXMessaging.configureProcessDefault()
        bindStatusBarActions()
        bindModelDownloadCoordinator()
        asrService.onStateChange = { [weak self] _ in
            // 状态变化发生在 ASRService 自己的流程中间，同步重入会让外层拿着过期判断覆盖结果。
            self?.reevaluateReadinessSoon()
        }
        asrService.onVocabularyReport = { [weak self] report in
            self?.setupWindowController?.updateVocabularyReport(report)
        }
        dictationHistory.onChange = { [weak self] in
            self?.historyWindowController?.reloadEntries()
        }

        do {
            try reloadConfigurationFromDisk()
        } catch {
            AppLog.app.error("配置加载失败: \(error.localizedDescription, privacy: .private)")
            readiness = .error(L("配置加载失败"))
            updateStatusUI()
            return
        }

        permissions = permissionCenter.snapshot()
        if !permissions.allRequiredGranted {
            readiness = .setupRequired
        }
        evaluateReauthorization()
        observeSystemEvents()
        updateStatusUI()

        // 首次运行走完整引导（欢迎 → 权限 → 模型 → 试一试），而不是直接把设置窗口的
        // 权限页推到用户面前：三项权限全绿并不等于能用，真正决定"能不能用"的是
        // 「热键 → 麦克风 → 识别 → 插入」这条链，引导的最后一步会把它真的跑一遍。
        if !OnboardingRecord.isCompleted() || OnboardingRecord.consumeReopenAfterRelaunch() {
            presentOnboarding()
        } else if !permissions.allRequiredGranted {
            forcedPresentations.insert(.permissions)
            setupControllerIfNeeded(forceShow: true, preferredTab: .permissions)
        }

        // 权限与模型是两条互不依赖的准备线：权限没给全时模型照样在后台下载/加载，
        // 用户授权完立刻可用。
        asrService.updateConfig(config.asr)
        asrService.updateVocabulary(config.vocabulary)
        Task {
            await prepareEngineForLaunch()
            reevaluateReadiness()
        }

        if configStore.lastLoadFellBackToDefaults {
            // 放到下一轮：启动流程先走完，再用模态提示打断用户。
            DispatchQueue.main.async { [weak self] in
                MainActor.assumeIsolated { self?.presentBrokenConfigNotice() }
            }
        }
    }

    /// 配置文件读不出来、已回落默认设置时告诉用户一次：他之前的设置暂时不在了，原文件还留着。
    private func presentBrokenConfigNotice() {
        presentAlert(
            title: L("配置文件无法读取"),
            message: LF(
                "已暂时使用默认设置。原配置文件已另存为 %@，在设置里保存一次后会写入新的配置。",
                ConfigStore.brokenBackupFileName
            ),
            openURL: nil
        )
    }

    // MARK: - 更新后重新授权

    private func evaluateReauthorization() {
        let defaults = UserDefaults.standard
        let lastVersion = defaults.string(forKey: ReauthorizationNotice.lastVersionKey)
        let wereAllGranted = defaults.bool(forKey: ReauthorizationNotice.wereAllGrantedKey)
        if ReauthorizationNotice.shouldShow(
            lastVersion: lastVersion,
            currentVersion: AppConstants.version,
            wereAllGranted: wereAllGranted,
            nowAllGranted: permissions.allRequiredGranted,
            mayLosePermissionsOnUpdate: CodeSigningInfo.mayLosePermissionsOnUpdate
        ) {
            reauthorizationNotice = ReauthorizationNotice.bannerText(version: AppConstants.version)
            // 已经提示过：下一次版本更新前不再重复，权限补齐后会重新置位。
            defaults.set(false, forKey: ReauthorizationNotice.wereAllGrantedKey)
        }
        defaults.set(AppConstants.version, forKey: ReauthorizationNotice.lastVersionKey)
        if permissions.allRequiredGranted {
            defaults.set(true, forKey: ReauthorizationNotice.wereAllGrantedKey)
        }
    }

    private func noteCurrentPermissionsForReauthorization() {
        guard permissions.allRequiredGranted else { return }
        reauthorizationNotice = nil
        let defaults = UserDefaults.standard
        if !defaults.bool(forKey: ReauthorizationNotice.wereAllGrantedKey) {
            defaults.set(true, forKey: ReauthorizationNotice.wereAllGrantedKey)
        }
    }

    // MARK: - 锁屏 / 睡眠 / 切换用户

    /// 应用退出前即时恢复尚未到点的剪贴板备份，避免 1 秒恢复窗口内退出丢失用户原剪贴板。
    func handleWillTerminate() {
        textInsertionService.flushPendingRestoreImmediately()
    }

    private func observeSystemEvents() {
        let workspace = NSWorkspace.shared.notificationCenter
        for name in [NSWorkspace.willSleepNotification, NSWorkspace.sessionDidResignActiveNotification] {
            let token = workspace.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated { self?.systemWillInterrupt() }
            }
            systemObserverBags.append(NotificationObserverBag(center: workspace, token: token))
        }
        for name in [NSWorkspace.didWakeNotification, NSWorkspace.sessionDidBecomeActiveNotification] {
            let token = workspace.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated { self?.systemDidResume() }
            }
            systemObserverBags.append(NotificationObserverBag(center: workspace, token: token))
        }
        let distributed = DistributedNotificationCenter.default()
        let lockToken = distributed.addObserver(forName: Notification.Name("com.apple.screenIsLocked"), object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.systemWillInterrupt() }
        }
        systemObserverBags.append(NotificationObserverBag(center: distributed, token: lockToken))
        let unlockToken = distributed.addObserver(forName: Notification.Name("com.apple.screenIsUnlocked"), object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.systemDidResume() }
        }
        systemObserverBags.append(NotificationObserverBag(center: distributed, token: unlockToken))
    }

    /// 录音阶段静默丢弃（没有人在听，也不弹「已取消」）；同步停止设置页麦克风测试（不触发窗口创建）；
    /// 补录期立即停麦并保留已完成音频；识别阶段不动。
    private func systemWillInterrupt() {
        pendingResumeReinstallWorkItem?.cancel()
        pendingResumeReinstallWorkItem = nil
        needsHotkeyReinstallAfterDictation = false
        setupWindowController?.stopMicrophoneTestIfRunning()
        voiceTyperController?.interruptRecording()
    }

    /// 睡眠唤醒 / 解锁后事件 tap 可能已失效：采用 0.35s 尾沿防抖（确保晚到的 `screenIsUnlocked` 覆盖早到的 `didWake`），
    /// 避开热键录制挂起期，若恰逢识别/校对中则推迟到收尾后补装。
    private func systemDidResume() {
        pendingResumeReinstallWorkItem?.cancel()
        let item = DispatchWorkItem { [weak self] in
            MainActor.assumeIsolated { self?.performHotkeyReinstallAfterResume() }
        }
        pendingResumeReinstallWorkItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.35, execute: item)
    }

    private func performHotkeyReinstallAfterResume() {
        pendingResumeReinstallWorkItem = nil
        guard !isPaused, !isHotkeySuspendedByRecorder,
              let controller = voiceTyperController, controller.isStarted else { return }
        if isDictating {
            needsHotkeyReinstallAfterDictation = true
            return
        }
        needsHotkeyReinstallAfterDictation = false
        controller.suspendHotkeyListening()
        do {
            try controller.resumeHotkeyListening()
            syncResultCardKeyState()
            AppLog.hotkey.info("系统唤醒 / 解锁，已重新安装热键监听")
        } catch {
            AppLog.hotkey.error("系统唤醒后重新安装热键监听失败，交由就绪重评重试: \(error.localizedDescription, privacy: .public)")
            reevaluateReadiness()
        }
    }

    /// 热键监听重启或控制器重建后，重新把当前结果卡片的可见态同步回全局按键过滤器。
    func syncResultCardKeyState() {
        guard let controller = voiceTyperController else { return }
        if let card = resultCardController, card.isCardVisible {
            controller.setResultCardKeyState(visible: true, enterArmed: card.isEnterArmed, dismissOnPaste: card.isCopied)
        } else {
            controller.setResultCardKeyState(visible: false, enterArmed: false, dismissOnPaste: false)
        }
    }

    // MARK: - 菜单栏快捷切换

    private var quickSettingsState: QuickSettingsState {
        QuickSettingsState(
            language: config.asr.language,
            inputDevice: config.audio.inputDevice,
            llmEnabled: config.llm.enabled,
            llmConfigured: isLLMConfiguredForQuickToggle(),
            llmTraceLog: config.llm.traceLog,
            assistEnabled: config.assist.enabled,
            assistConfigured: isAssistConfiguredForQuickToggle(),
            isBusy: isDictating || (setupWindowController?.hasUnsavedDraft == true)
        )
    }

    private func isAssistConfiguredForQuickToggle() -> Bool {
        // 直接读取 KeychainStore（带进程内只读缓存），避免关闭改写后 applied*APIKey 置空串导致 ?? 回落失效。
        let correctionKey = KeychainStore.loadAPIKey(slot: .llmCorrection)
        let assistKey = KeychainStore.loadAPIKey(slot: .llmAssist)
        if case .success = AssistLLMResolver.resolve(
            correction: config.llm,
            correctionKey: correctionKey,
            assist: config.assist,
            assistKey: assistKey
        ) {
            return true
        }
        return false
    }

    /// 与设置页同一事务（`applyConfig`）：保存、按需重建控制器、重新评估就绪。
    private func applyQuickSetting(_ mutate: (inout AppConfig) -> Void) {
        var updated = config
        mutate(&updated)
        do {
            try applyConfig(updated)
        } catch {
            AppLog.app.error("菜单栏快捷切换保存失败: \(error.localizedDescription, privacy: .public)")
            recordingHUDController?.showError(error.localizedDescription)
        }
    }

    func openSetupWindow() {
        userOpenedSetup = true
        setupControllerIfNeeded(forceShow: true, preferredTab: nil)
    }

    private func presentHistoryWindow() {
        if historyWindowController == nil {
            historyWindowController = HistoryWindowController(
                history: dictationHistory,
                onCopy: { [weak self] text in
                    _ = self?.textInsertionService.copyToClipboard(text: text)
                },
                onAddVocabulary: { [weak self] entry in
                    guard let self else { return }
                    self.userOpenedSetup = true
                    self.setupControllerIfNeeded(forceShow: false, preferredTab: .vocabulary)
                    self.setupWindowController?.openAddVocabularyFromHistory(entryID: entry.id)
                }
            )
        }
        historyWindowController?.present()
    }

    private func buildDiagnosticsReport() -> String {
        DiagnosticsReport.build(
            appVersion: AppConstants.version,
            osVersion: ProcessInfo.processInfo.operatingSystemVersionString,
            hotkeyDisplay: config.hotkey.displayString,
            hotkeyMode: config.hotkey.mode,
            engineStatus: engineStatusText(),
            language: config.asr.language,
            llmEnabled: config.llm.enabled,
            assistEnabled: config.assist.enabled,
            recentLines: recentMetricsHistory.lines
        )
    }

    /// 启动 / 尚未加载时如何准备引擎：尊重「启动时预加载模型」这项设置。
    ///
    /// 开启时（默认）直接加载；关闭时只确认模型文件在不在，不把 ~510MB 的引擎拉进内存——
    /// 首次按热键才加载，且加载与录音并行（`ASRService.makeSession`）。
    private func prepareEngineForLaunch() async {
        if config.asr.preloadOnLaunch {
            await asrService.preload()
        } else {
            await asrService.prepareWithoutLoading()
        }
    }

    /// 用户点应用图标（Dock / Launchpad / 访达）时的落点：引导没走完就继续引导，
    /// 否则打开设置窗口。
    func handleReopen() {
        if !OnboardingRecord.isCompleted() {
            presentOnboarding()
        } else if isOnboardingVisible {
            onboardingWindowController?.presentWindow()
        } else {
            openSetupWindow()
        }
    }

    private func bindStatusBarActions() {
        statusBarController.onOpenSetup = { [weak self] in
            self?.openSetupWindow()
        }
        statusBarController.onTogglePause = { [weak self] in
            self?.togglePause()
        }
        statusBarController.onOpenOnboarding = { [weak self] in
            self?.presentOnboarding()
        }
        statusBarController.onCheckForUpdates = { [weak self] in
            self?.checkForUpdates()
        }
        statusBarController.onQuit = {
            NSApp.terminate(nil)
        }
        statusBarController.historyEntriesProvider = { [weak self] in
            self?.dictationHistory.entries ?? []
        }
        statusBarController.onCopyHistoryEntry = { [weak self] id in
            self?.copyHistoryEntry(id)
        }
        statusBarController.onOpenHistoryWindow = { [weak self] in
            self?.presentHistoryWindow()
        }
        statusBarController.onClearHistory = { [weak self] in
            self?.dictationHistory.clear()
        }
        statusBarController.quickSettingsProvider = { [weak self] in
            self?.quickSettingsState ?? QuickSettingsState(
                language: .auto, inputDevice: "auto", llmEnabled: false, llmConfigured: false, isBusy: true
            )
        }
        statusBarController.onSelectLanguage = { [weak self] language in
            self?.applyQuickSetting { $0.asr.language = language }
        }
        statusBarController.onSelectInputDevice = { [weak self] value in
            self?.applyQuickSetting { $0.audio.inputDevice = value }
        }
        statusBarController.onToggleLLM = { [weak self] in
            guard let self else { return }
            if !self.config.llm.enabled, !self.isLLMConfiguredForQuickToggle() {
                self.userOpenedSetup = true
                self.setupControllerIfNeeded(forceShow: true, preferredTab: .recognition)
                return
            }
            self.applyQuickSetting { $0.llm.enabled.toggle() }
        }
        statusBarController.onToggleAssist = { [weak self] in
            guard let self else { return }
            if !self.config.assist.enabled, !self.isAssistConfiguredForQuickToggle() {
                self.userOpenedSetup = true
                self.setupControllerIfNeeded(forceShow: true, preferredTab: .assist)
                return
            }
            self.applyQuickSetting { $0.assist.enabled.toggle() }
        }
        statusBarController.secureInputWarningProvider = { [weak self] in
            guard let self else { return nil }
            return SecureInput.currentWarning(for: self.config.hotkey)
        }
    }

    private func isLLMConfiguredForQuickToggle() -> Bool {
        let baseURL = config.llm.baseURL.trimmingCharacters(in: .whitespacesAndNewlines)
        let model = config.llm.model.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !baseURL.isEmpty, !model.isEmpty else { return false }
        let key = KeychainStore.loadAPIKey(slot: .llmCorrection).trimmingCharacters(in: .whitespacesAndNewlines)
        return !key.isEmpty || LLMEndpoint.allowsEmptyAPIKey(for: baseURL)
    }

    /// 菜单点击「最近结果」条目：写入普通纯文本，并根据系统返回值提示结果。
    private func copyHistoryEntry(_ id: UUID) {
        guard !isDictating else {
            recordingHUDController?.showError(L("请等待当前听写完成后再复制"))
            return
        }
        guard let entry = dictationHistory.entries.first(where: { $0.id == id }) else { return }
        if textInsertionService.copyToClipboard(text: entry.text) {
            recordingHUDController?.showCopiedToClipboard()
        } else {
            recordingHUDController?.showError(L("复制失败，请重试"))
        }
    }

    private func setupControllerIfNeeded(forceShow: Bool = false, preferredTab: SetupTab? = nil) {
        if setupWindowController == nil {
            let controller = SetupWindowController()
            controller.onRequestPermission = { [weak self] kind in
                Task {
                    guard let self else { return }
                    _ = await self.permissionCenter.request(kind)
                    self.permissions = self.permissionCenter.snapshot()
                    self.reevaluateReadiness()
                }
            }
            controller.onOpenSystemSettings = { [weak self] kind in
                self?.permissionCenter.openSystemSettings(for: kind)
            }
            controller.onRetryReadinessCheck = { [weak self] in
                self?.refreshPermissionsWithoutStealingFocus()
            }
            controller.onSaveConfig = { [weak self] updatedConfig in
                guard let self else { return }
                try self.applyConfig(updatedConfig)
            }
            controller.onSuspendHotkey = { [weak self] suspend -> Bool in
                guard let self else { return false }
                if suspend {
                    // 录制热键期间停掉全局监听，避免按 Fn 当场触发录音——但绝不能销毁
                    // 一段正在进行的听写：那样会在用户毫无察觉的情况下丢内容。
                    guard !self.isDictating else { return false }
                    self.isHotkeySuspendedByRecorder = true
                    self.voiceTyperController?.suspendHotkeyListening()
                    return true
                } else {
                    self.isHotkeySuspendedByRecorder = false
                    do {
                        try self.voiceTyperController?.resumeHotkeyListening()
                    } catch {
                        // 恢复失败：控制器已把自己复位成未运行，reevaluateReadiness() 会
                        // 通过 activateReadyState() 的 start() 重试路径重新拉起，仍失败则落
                        // 到 .error 让用户看到，而不是"显示就绪但热键已死"。
                        AppLog.hotkey.error("恢复热键监听失败，交由就绪重评重试: \(error.localizedDescription, privacy: .public)")
                    }
                    self.reevaluateReadinessSoon()
                    return true
                }
            }
            controller.onPreviewHUDOpacity = { [weak self] opacity in
                self?.recordingHUDController?.previewOpacity(opacity)
            }
            controller.onPreviewHUDPosition = { [weak self] position in
                guard let self, !self.isDictating else { return }
                self.recordingHUDController?.previewPosition(position)
            }
            controller.onBuildDiagnostics = { [weak self] in
                self?.buildDiagnosticsReport() ?? ""
            }
            controller.onOpenKeyboardSettings = {
                NSWorkspace.shared.open(SystemSettingsURL.keyboard)
            }
            controller.onClose = { [weak self] in
                self?.userOpenedSetup = false
            }
            controller.onStartModelDownload = { [weak self] in
                self?.startModelDownload()
            }
            controller.onCancelModelDownload = { [weak self] in
                self?.cancelModelDownload()
            }
            controller.onReloadModel = { [weak self] in
                guard let self, !self.isDictating else { return }
                Task { await self.asrService.reload() }
            }
            controller.onTestLLMCorrection = { [weak self] llmConfig, apiKey in
                await self?.testLLMCorrection(llmConfig: llmConfig, apiKey: apiKey) ?? .failure(SimpleMessageError(message: L("应用未就绪")))
            }
            controller.onTestLLMAssist = { [weak self] resolvedConfig in
                await self?.testLLMAssist(resolvedConfig: resolvedConfig) ?? .failure(SimpleMessageError(message: L("应用未就绪")))
            }
            controller.onRevealTraceLog = { [weak self] draftPath in
                self?.revealTraceLog(configuredPath: draftPath)
            }
            controller.onClearTraceLog = { [weak self] draftPath in
                await self?.clearTraceLog(configuredPath: draftPath)
            }
            controller.historyEntriesProvider = { [weak self] in
                self?.dictationHistory.entries ?? []
            }
            controller.loadWindow()
            setupWindowController = controller
            controller.updateVocabularyReport(asrService.vocabularyReport)
            controller.updateRecentMetricsLines(recentMetricsHistory.lines)
            controller.setDictationActive(isDictating)
            refreshSetupWindowEditorContent()
        }

        guard let setupWindowController else { return }

        syncAuxiliaryWindows()

        // 引导窗口在前时绝不抢焦点：两个窗口互相往前抢会让用户什么都点不了。
        guard onboardingWindowController?.window?.isVisible != true else { return }

        // 是否抢焦点**只**由 forceShow 决定：顺手同步一下窗口内容的调用不能把窗口抢到最前。
        guard forceShow else { return }

        if let preferredTab {
            setupWindowController.selectTab(preferredTab)
        }
        NSApp.activate(ignoringOtherApps: true)
        setupWindowController.presentWindow()
    }

    // MARK: - 首启引导

    func presentOnboarding() {
        if onboardingWindowController == nil {
            let controller = OnboardingWindowController()
            controller.onRequestPermission = { [weak self] kind in
                Task {
                    guard let self else { return }
                    _ = await self.permissionCenter.request(kind)
                    self.permissions = self.permissionCenter.snapshot()
                    self.reevaluateReadiness()
                }
            }
            controller.onOpenSystemSettings = { [weak self] kind in
                self?.permissionCenter.openSystemSettings(for: kind)
            }
            controller.onOpenKeyboardSettings = {
                NSWorkspace.shared.open(SystemSettingsURL.keyboard)
            }
            controller.onOpenHotkeySettings = { [weak self] in
                guard let self else { return }
                self.userOpenedSetup = true
                self.setupControllerIfNeeded(forceShow: true, preferredTab: .general)
            }
            controller.onRefreshStatus = { [weak self] in
                self?.refreshPermissionsWithoutStealingFocus()
            }
            controller.onStartModelDownload = { [weak self] in
                self?.startModelDownload()
            }
            controller.onCancelModelDownload = { [weak self] in
                self?.cancelModelDownload()
            }
            controller.onSelectInterfaceLanguage = { [weak self] language in
                self?.switchInterfaceLanguageFromOnboarding(language)
            }
            controller.onRelaunchToContinueOnboarding = { [weak self] in
                self?.relaunchToContinueOnboarding()
            }
            controller.onTestAIConnection = { [weak self] llmConfig, apiKey in
                await self?.testLLMCorrection(llmConfig: llmConfig, apiKey: apiKey)
                    ?? .failure(SimpleMessageError(message: L("应用未就绪")))
            }
            controller.onSaveAISetup = { [weak self] draft in
                guard let self else { return }
                try self.saveAISetupFromOnboarding(draft)
            }
            controller.onSkipAISetup = { [weak self] in
                self?.skipAISetupFromOnboarding()
            }
            controller.onClose = { [weak self] in
                // 引导结束后可能仍有未完成的准备工作，这时才轮到设置窗口出场；等窗口关完再重评。
                self?.reevaluateReadinessSoon()
            }
            onboardingWindowController = controller
        }
        // 引导要盖住设置窗口，避免两个窗口同时对着用户。
        setupWindowController?.window?.orderOut(nil)
        if !isOnboardingVisible {
            onboardingWindowController?.loadAISetup(
                config: config,
                apiKey: KeychainStore.loadAPIKey(slot: .llmCorrection)
            )
        }
        refreshFnConflictWarning()
        syncAuxiliaryWindows()
        onboardingWindowController?.presentWindow()
    }

    private func relaunchToContinueOnboarding() {
        OnboardingRecord.markReopenAfterRelaunch()
        let bundleURL = Bundle.main.bundleURL
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.createsNewApplicationInstance = true
        NSWorkspace.shared.openApplication(at: bundleURL, configuration: configuration) { _, error in
            if let error {
                AppLog.app.error("引导页重启继续授权失败: \(error.localizedDescription, privacy: .public)")
                return
            }
            DispatchQueue.main.async {
                NSApp.terminate(nil)
            }
        }
    }

    private func saveAISetupFromOnboarding(_ draft: OnboardingAISetupDraft) throws {
        let previousKeyResult = KeychainStore.loadAPIKeyResult(slot: .llmCorrection)
        switch KeychainStore.saveAPIKeyResult(draft.apiKey, slot: .llmCorrection) {
        case .success:
            break
        case .failure(let error):
            throw error
        }
        var updated = config
        updated.llm.baseURL = draft.baseURL
        updated.llm.model = draft.model
        updated.llm.enabled = draft.enableCorrection
        updated.assist.enabled = draft.enableAssist
        updated.assist.llmSource = .reuseCorrection
        do {
            try applyConfig(updated)
        } catch {
            if case .success(let previousKey) = previousKeyResult {
                _ = KeychainStore.saveAPIKeyResult(previousKey, slot: .llmCorrection)
            }
            throw error
        }
    }

    private func skipAISetupFromOnboarding() {
        // 仅在尚未配置主服务商时显式对齐离线听写状态（llm.enabled = false、assist.enabled = true），
        // 避免老用户重新打开引导点击跳过时误关已配置好的日常校对。
        guard config.llm.baseURL.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        guard config.llm.enabled || !config.assist.enabled else { return }
        var updated = config
        updated.llm.enabled = false
        updated.assist.enabled = true
        do {
            try applyConfig(updated)
        } catch {
            AppLog.app.warning("引导页跳过 AI 配置写盘失败: \(error.localizedDescription, privacy: .public)")
        }
    }

    private func switchInterfaceLanguageFromOnboarding(_ language: AppLanguage) {
        guard language != L10n.current else { return }
        var updated = config
        updated.ui.interfaceLanguage = language
        do {
            try applyConfig(updated)
        } catch {
            AppLog.app.error("引导页切换界面语言保存失败: \(error.localizedDescription, privacy: .public)")
            return
        }
        OnboardingRecord.markReopenAfterRelaunch()
        let bundleURL = Bundle.main.bundleURL
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.createsNewApplicationInstance = true
        NSWorkspace.shared.openApplication(at: bundleURL, configuration: configuration) { _, error in
            if let error {
                AppLog.app.error("引导页切换语言重启失败: \(error.localizedDescription, privacy: .public)")
                return
            }
            DispatchQueue.main.async {
                NSApp.terminate(nil)
            }
        }
    }

    private var isOnboardingVisible: Bool {
        onboardingWindowController?.window?.isVisible == true
    }

    /// 把一次听写生命周期事件转给引导窗口的「试一试」步骤。窗口不可见时直接丢弃，
    /// 不做任何多余工作（电平事件每秒几十次）。
    private func forwardToOnboarding(_ event: OnboardingDictationEvent) {
        guard isOnboardingVisible else { return }
        onboardingWindowController?.handleDictationEvent(event)
    }

    private func hideSetupWindowIfVisible() {
        guard !userOpenedSetup else { return }
        setupWindowController?.window?.orderOut(nil)
    }

    private func togglePause() {
        if isPaused {
            isPaused = false
            reevaluateReadiness()
        } else {
            isPaused = true
            // 菜单在听写进行中禁用了「暂停」，这里的 stop() 不会丢掉正在说的内容。
            interruptActiveDictation()
            voiceTyperController?.stop()
            readiness = .paused
            recordingHUDController?.hideHUD()
            updateStatusUI()
        }
    }

    private var isModelReady: Bool {
        asrService.state == .ready || asrService.state == .suspendedForIdle
    }

    /// 纯函数：只依据已知信息推出就绪度，不产生任何副作用。
    /// 优先级：暂停 > 权限缺失 > 下载中 > 模型状态。不涉及进行中的听写——那是另一个维度（`DictationPhase`）。
    static func computeReadiness(
        permissions: PermissionSnapshot,
        isPaused: Bool,
        isDownloadingModel: Bool,
        downloadProgress: Double,
        asrState: ASRService.State
    ) -> AppState {
        if isPaused { return .paused }
        guard permissions.allRequiredGranted else { return .setupRequired }
        if isDownloadingModel { return .downloadingModel(downloadProgress) }

        switch asrState {
        case .unloaded, .loading:
            return .modelLoading
        case .modelMissing:
            return .modelMissing
        case .failed(let message):
            return .error(LF("模型加载失败: %@", message))
        case .ready, .suspendedForIdle:
            // 空闲卸载后的状态保持"就绪"：热键监听继续运行，真正的重新加载
            // 由 makeSession() 在下次按热键时按需触发，不在这里主动 preload。
            return .idle
        }
    }

    /// 纯函数：就绪度变成 `readiness` 时，进行中的听写是否必须拆掉。
    ///
    /// 只有一种未就绪可以与听写共存：空闲卸载后首次按热键，`makeSession()` 一边加载模型一边录音，
    /// `LocalASRSession` 会在引擎就绪后回灌已录的音频（`.loading`）。其余情形（权限被撤销、模型被
    /// 重新加载或移除、加载失败、暂停）都必须正常拆掉，否则会留下一段永远收不了尾的会话。
    static func shouldInterruptDictation(readiness: AppState, asrState: ASRService.State) -> Bool {
        switch readiness {
        case .idle:
            return false
        case .modelLoading:
            return asrState != .loading
        default:
            return true
        }
    }

    /// 纯函数：菜单栏显示的状态。进行中的听写优先；刚结束那段的错误只在就绪时显示。
    static func displayState(readiness: AppState, phase: DictationPhase?, dictationError: String?) -> AppState {
        if let phase { return phase.appState }
        if let dictationError, readiness == .idle { return .error(dictationError) }
        return readiness
    }

    /// 权限页轮询、以及页面上的「重新检测」按钮共用的入口：只重新探测权限状态、刷新界面
    /// 上的勾选显示，不触发 `reevaluateReadiness()` 里"权限未齐全就 `NSApp.activate` + 置顶
    /// 设置窗口"的副作用——用在每 2 秒一次的后台轮询上，用户正在系统设置里勾选权限时，
    /// 本窗口会每 2 秒抢一次焦点。
    ///
    /// 只有权限已经**全部**授权时才转交给完整的 `reevaluateReadiness()`：那种情况下它会
    /// 正常收起设置窗、把控制器切到就绪态，是用户期望看到的收尾，不属于"抢焦点"。
    private func refreshPermissionsWithoutStealingFocus() {
        permissions = permissionCenter.snapshot()
        // 用户很可能刚从系统设置切回来，「按下🌐键」也可能是刚改的。
        refreshFnConflictWarning()
        syncAuxiliaryWindows()
        if permissions.allRequiredGranted {
            reevaluateReadiness()
        }
    }

    /// 重新评估权限与模型就绪状态，并驱动控制器与窗口。
    ///
    /// - 权限缺失：必须用户介入，强制弹出设置窗口（权限页）。
    /// - 模型缺失：不等待权限，每次应用启动自动尝试下载一次。
    /// - 权限齐全但模型加载中/失败：进入对应状态。
    /// - 权限齐全且模型就绪：启动热键监听并进入 `.idle`。
    func reevaluateReadiness() {
        // 模型准备与 TCC 授权完全独立。首次定位到模型缺失后立即下载，
        // 用户只需处理必须亲自确认的系统权限；用户暂停听写也不阻断后台准备。
        modelDownloadCoordinator.startAutomaticIfNeeded(for: asrService.state)

        permissions = permissionCenter.snapshot()
        noteCurrentPermissionsForReauthorization()

        readiness = Self.computeReadiness(
            permissions: permissions,
            isPaused: isPaused,
            isDownloadingModel: modelDownloadCoordinator.isDownloading,
            downloadProgress: modelDownloadCoordinator.progress,
            asrState: asrService.state
        )

        if isDictating {
            guard Self.shouldInterruptDictation(readiness: readiness, asrState: asrService.state) else {
                // 加载与录音并行：控制器维持现状（不挂门禁，否则松键会被当成"未就绪时按键"），只刷新界面。
                syncAuxiliaryWindows()
                updateStatusUI()
                return
            }
            interruptActiveDictation()
        }

        switch readiness {
        case .setupRequired:
            recordingHUDController?.hideHUD()
            // 只要输入监控权限具备就继续监听热键：按下时明确告知还缺什么，
            // 而不是让用户对着一个毫无反应的热键猜。
            gateHotkeyListening(reason: missingPermissionsReason())
            presentBlockingGuidance(.permissions, preferredTab: .permissions)
        case .modelMissing:
            recordingHUDController?.hideHUD()
            gateHotkeyListening(reason: L("语音模型还没准备好，无法开始听写。"))
            presentBlockingGuidance(.model, preferredTab: .recognition)
        case .downloadingModel(let progress):
            gateHotkeyListening(reason: LF("语音模型正在下载（%d%%），完成后即可开始听写。", Int(progress * 100)))
        case .modelLoading:
            gateHotkeyListening(reason: L("识别引擎正在加载，请稍候再试。"))
            if asrService.state == .unloaded {
                Task { await prepareEngineForLaunch() }
            }
        case .idle:
            activateReadyState()
        case .error(let message):
            recordingHUDController?.hideHUD()
            gateHotkeyListening(reason: message)
        case .paused, .booting, .recording, .recognizing, .inserting:
            break
        }

        showModelReadyNoticeIfNeeded()
        syncAuxiliaryWindows()
        updateStatusUI()
    }

    /// 投递到主线程下一轮再重评：调用方正处在别的对象的流程中间（窗口关闭、引擎状态变化）时用它。
    func reevaluateReadinessSoon() {
        DispatchQueue.main.async { [weak self] in
            MainActor.assumeIsolated { self?.reevaluateReadiness() }
        }
    }

    /// 一段进行中的听写被"未就绪"覆盖（运行中权限被撤销、模型被重新加载…）：正常拆掉它。
    /// `stop()` 收尾不发事件，听写阶段与浮窗由这里复位。
    private func interruptActiveDictation() {
        guard isDictating else { return }
        AppLog.app.warning("就绪状态变化，进行中的听写已中止")
        voiceTyperController?.stop()
        dictationPhase = nil
        activeDictationIntent = .dictate
        pendingRecordingHUDItem?.cancel()
        pendingRecordingHUDItem = nil
        recordingHUDController?.hideHUD()
    }

    /// 下载完成且模型加载就绪后，引导和设置窗口都不可见、权限已齐全时，浮窗告诉用户可以用了。
    /// 权限未齐不提示——引导 / 设置窗口会接手。
    private func showModelReadyNoticeIfNeeded() {
        guard modelDownloadCoordinator.pendingReadyNotice,
              isModelReady,
              !modelDownloadCoordinator.isDownloading,
              readiness == .idle,
              !isDictating
        else { return }
        if isOnboardingVisible || setupWindowController?.window?.isVisible == true { return }
        modelDownloadCoordinator.consumePendingReadyNotice()
        let display = config.hotkey.displayString
        let text = config.hotkey.mode == .toggle
            ? LF("语音模型已就绪 · 按一下 %@ 开始说话", display)
            : LF("语音模型已就绪 · 按住 %@ 说话", display)
        recordingHUDController?.showNotice(text)
    }

    /// 未就绪的原因文案：具体说出缺哪几项，而不是笼统的"权限不足"。
    private func missingPermissionsReason() -> String {
        let missing = PermissionKind.allCases
            .filter { permissions.status(for: $0) != .authorized }
            .map(\.title)
        guard !missing.isEmpty else { return L("还有准备工作没有完成。") }
        if missing.count == 1 {
            return LF("还缺「%@」权限，暂时无法听写。", missing[0])
        }
        return LF("还缺以下权限，暂时无法听写：%@", missing.joined(separator: L("、")))
    }

    /// 门禁态：热键照常监听，但按下时只给提示、不开始录音。
    ///
    /// 输入监控权限本身缺失时 tap 建不起来，此时退回到"停掉控制器"——那种情况下
    /// 按热键本来就不可能被我们收到，没有可提示的机会。
    private func gateHotkeyListening(reason: String) {
        guard permissions.inputMonitoring == .authorized else {
            voiceTyperController?.stop()
            return
        }
        ensureController()
        guard let controller = voiceTyperController else { return }
        controller.blockedReason = reason
        guard !controller.isStarted else { return }
        do {
            try controller.start()
        } catch {
            // 门禁态下热键起不来不算故障：用户本来就还没走完准备流程。记日志即可，
            // 不要用一个红色错误态盖住"还缺什么"这条真正有用的信息。
            AppLog.hotkey.warning("门禁态热键监听启动失败: \(error.localizedDescription, privacy: .public)")
        }
    }

    /// 强制把引导/设置窗口摆到用户面前，但同一个理由在一次未就绪期内只做一次。
    private func presentBlockingGuidance(_ reason: ForcedPresentation, preferredTab: SetupTab) {
        guard !isOnboardingVisible else { return }
        guard !forcedPresentations.contains(reason) else {
            // 已经提醒过：只确保窗口对象存在并同步内容，不再抢焦点。
            setupControllerIfNeeded()
            return
        }
        forcedPresentations.insert(reason)
        setupControllerIfNeeded(forceShow: true, preferredTab: preferredTab)
    }

    private func activateReadyState() {
        ensureController()
        // 就绪：解除门禁，并允许"下次再不就绪时"重新提醒一次。
        voiceTyperController?.blockedReason = nil
        forcedPresentations.removeAll()
        if let controller = voiceTyperController {
            let needsUpgradeToActiveTap = controller.isStarted
                && !isDictating
                && !isHotkeySuspendedByRecorder
                && AXIsProcessTrusted()
                && !controller.isUsingActiveTap
            if needsUpgradeToActiveTap {
                // 权限从「仅输入监控」补齐到「辅助功能」后，必须重建 tap 才能由 `.listenOnly` 升级为 `.defaultTap`。
                controller.suspendHotkeyListening()
                do {
                    try controller.resumeHotkeyListening()
                    AppLog.hotkey.info("辅助功能已授权，热键监听已升级为主动拦截模式")
                } catch {
                    readiness = .error(LF("热键监听失败: %@", error.localizedDescription))
                    AppLog.hotkey.error("升级主动热键监听失败: \(error.localizedDescription, privacy: .public)")
                    recordingHUDController?.hideHUD()
                    return
                }
            } else if !controller.isStarted {
                do {
                    try controller.start()
                } catch {
                    readiness = .error(LF("热键监听失败: %@", error.localizedDescription))
                    AppLog.hotkey.error("热键监听启动失败: \(error.localizedDescription, privacy: .public)")
                    recordingHUDController?.hideHUD()
                    return
                }
            }
        }
        hideSetupWindowIfVisible()
    }

    private func ensureController() {
        guard voiceTyperController == nil else { return }
        let apiKey = loadEffectiveCorrectionAPIKey(for: config)
        let assistKey = loadEffectiveAssistAPIKey(for: config.assist)
        appliedLLMAPIKey = apiKey
        appliedAssistAPIKey = assistKey
        voiceTyperController = makeController(llmAPIKey: apiKey, assistAPIKey: assistKey)
        voiceTyperController?.onEvent = { [weak self] event in
            self?.handleControllerEvent(event)
        }
        voiceTyperController?.onWillStartAudioCapture = { [weak self] in
            self?.setupWindowController?.stopMicrophoneTestIfRunning()
        }
        voiceTyperController?.onSessionActivityChanged = { [weak self] _ in
            guard let self else { return }
            let busy = self.isDictating
            self.setupWindowController?.setDictationActive(busy)
            if !busy, self.needsHotkeyReinstallAfterDictation {
                self.performHotkeyReinstallAfterResume()
            }
        }
        voiceTyperController?.onResultCardDismissRequested = { [weak self] reason in
            self?.resultCardController?.dismissCard(reason: reason)
        }
        voiceTyperController?.onResultCardEnterDisarmed = { [weak self] in
            self?.resultCardController?.setEnterArmed(false)
        }
    }

    private func ensureResultCard() -> ResultCardController {
        if let existing = resultCardController {
            return existing
        }
        let card = ResultCardController(config: config.ui)
        card.onDismiss = { [weak self] _ in
            self?.voiceTyperController?.notifyResultCardDismissed()
        }
        card.onCopy = { [weak self] text in
            self?.textInsertionService.copyToClipboard(text: text) ?? false
        }
        card.onCopiedStateChanged = { [weak self] copied in
            guard let self, let card = self.resultCardController, card.isCardVisible else { return }
            self.voiceTyperController?.setResultCardKeyState(
                visible: true,
                enterArmed: card.isEnterArmed,
                dismissOnPaste: copied
            )
        }
        resultCardController = card
        return card
    }

    private func dismissResultCardIfVisible(reason: ResultCardDismissReason = .superseded) {
        let wasVisible = resultCardController?.isCardVisible == true
        resultCardController?.dismissCard(reason: reason, notifyDismiss: false)
        if wasVisible {
            voiceTyperController?.notifyResultCardDismissed()
        } else {
            voiceTyperController?.setResultCardKeyState(visible: false, enterArmed: false)
        }
    }

    /// 总是注入同一个文本插入服务；单独成函数以便测试断言。
    func makeController(llmAPIKey: String? = nil, assistAPIKey: String? = nil) -> VoiceTyperController {
        VoiceTyperController(
            config: config,
            asrService: asrService,
            textInsertionService: textInsertionService,
            llmAPIKey: llmAPIKey,
            assistAPIKey: assistAPIKey,
            traceLogger: traceLogger,
            captureWatchdogs: .production
        )
    }

    private func revealTraceLog(configuredPath: String) {
        Task { @MainActor [weak self] in
            guard let self else { return }
            guard let targetURL = await self.traceLogger.prepareParentDirectoryForReveal(configuredPath: configuredPath) else {
                self.recordingHUDController?.showError(L("校对日志目录安全校验失败，无法打开"))
                return
            }
            if FileManager.default.fileExists(atPath: targetURL.path) {
                NSWorkspace.shared.activateFileViewerSelecting([targetURL])
            } else {
                NSWorkspace.shared.open(targetURL.deletingLastPathComponent())
            }
        }
    }

    private func clearTraceLog(configuredPath: String) async {
        // 无副作用清空目标路径，不改动 `traceLogger` 当前活跃写入路径，彻底消除 actor 重入竞态。
        await traceLogger.clear(configuredPath: configuredPath)
    }

    // MARK: - 模型下载（委托给 ModelDownloadCoordinator）

    private func bindModelDownloadCoordinator() {
        modelDownloadCoordinator.isModelStillMissing = { [weak self] in
            self?.asrService.state == .modelMissing
        }
        modelDownloadCoordinator.onProgressChanged = { [weak self] progress in
            guard let self else { return }
            if !self.isPaused, self.permissions.allRequiredGranted {
                self.readiness = .downloadingModel(progress)
            }
            self.updateStatusUI()
            self.syncAuxiliaryWindows()
        }
        modelDownloadCoordinator.onSucceeded = { [weak self] in
            guard let self else { return }
            await self.prepareEngineForLaunch()
            self.reevaluateReadiness()
        }
        modelDownloadCoordinator.onCancelled = { [weak self] in
            // 用户主动取消：回到 .modelMissing 原地重试，而不是显示为红色失败态。
            self?.reevaluateReadiness()
        }
        modelDownloadCoordinator.onFailed = { [weak self] reason, retriesExhausted in
            guard let self else { return }
            if retriesExhausted, !self.isOnboardingVisible, self.setupWindowController?.window?.isVisible != true {
                // 自动重试用尽：窗口都不可见时，浮窗提示一次并指向设置（不受「不显示」影响）。
                self.recordingHUDController?.showError(L("语音模型下载失败，请到「设置 → 识别」查看并重试"))
            }
            let errorReason = LF("模型下载失败: %@", reason)
            if !self.isPaused {
                self.readiness = self.permissions.allRequiredGranted
                    ? .error(errorReason)
                    : .setupRequired
            }
            if self.permissions.allRequiredGranted {
                self.gateHotkeyListening(reason: errorReason)
                // 走统一的 presentBlockingGuidance 去重，避免自动退避重试期间反复抢焦点。
                self.presentBlockingGuidance(.model, preferredTab: .recognition)
            }
            self.updateStatusUI()
            self.syncAuxiliaryWindows()
        }
    }

    private func startModelDownload() {
        modelDownloadCoordinator.start()
    }

    private func cancelModelDownload() {
        modelDownloadCoordinator.cancel()
    }

    /// 返回 `.success` 时携带模型的真实校对结果，`.failure` 时携带真实错误描述
    /// （401 / 超时 / 网络不通…），而不是把"网络不通"与"模型认为无需修改"混为一谈。
    private func testLLMCorrection(llmConfig: LLMConfig, apiKey: String) async -> Result<LLMCorrector.TestResult, SimpleMessageError> {
        guard let chatURL = LLMEndpoint.chatCompletionsURL(from: llmConfig.baseURL) else {
            return .failure(SimpleMessageError(message: L("Base URL 无法解析为合法请求地址")))
        }
        let corrector = LLMCorrector(config: LLMCorrector.Config(
            chatCompletionsURL: chatURL,
            apiKey: apiKey,
            model: llmConfig.model,
            temperature: llmConfig.temperature,
            maxTokens: llmConfig.maxTokens,
            timeout: llmConfig.timeout,
            stream: llmConfig.stream
        ))
        let sample = L("呃，这个功能和并之后应该可以用了吧")
        do {
            return .success(try await corrector.test(sample))
        } catch {
            return .failure(SimpleMessageError(message: error.localizedDescription))
        }
    }

    /// 设置页「测试」沙盒：并行发 1 条改写样例 + 1 条回复样例，不接触真实前台选区。
    private func testLLMAssist(resolvedConfig: ResolvedLLMConfig) async -> Result<String, SimpleMessageError> {
        let assistant = LLMAssistant(config: resolvedConfig)
        let rewriteSelected = L("不好意思，这个需求因为接口联调卡住了，估计得推迟两天才能上线。")
        let rewriteInstruction = L("翻译成自然地道的英文")
        let replySelected = L("周五下午三点你有空一起过一下上线清单吗？")
        let replyInstruction = L("帮我回一下，周五下午没空，改周四上午可以")
        do {
            async let rewriteCall = assistant.testAssist(selectedText: rewriteSelected, instruction: rewriteInstruction)
            async let replyCall = assistant.testAssist(selectedText: replySelected, instruction: replyInstruction)
            let (rewriteRes, replyRes) = try await (rewriteCall, replyCall)

            func modeLabel(_ mode: AssistMode?) -> String {
                switch mode {
                case .rewrite: return L("改写")
                case .reply: return L("回复")
                case nil: return L("未标注")
                }
            }

            var message = LF(
                "改写样例（模式：%@）：%@\n回复样例（模式：%@）：%@",
                modeLabel(rewriteRes.mode),
                rewriteRes.text,
                modeLabel(replyRes.mode),
                replyRes.text
            )
            if rewriteRes.mode == nil || replyRes.mode == nil {
                message += "\n" + L("该模型未标注处理模式。未标注的结果会显示在卡片中，原文保持不变。")
            }
            return .success(message)
        } catch {
            return .failure(SimpleMessageError(message: error.localizedDescription))
        }
    }

    // MARK: - 检查更新

    /// 只在用户主动点菜单时跑一次，不做后台自动检查（见 `UpdateChecker` 的注释）。
    private func checkForUpdates() {
        guard !isCheckingForUpdates else { return }
        isCheckingForUpdates = true
        Task { [weak self] in
            guard let self else { return }
            defer { self.isCheckingForUpdates = false }
            do {
                let outcome = try await UpdateChecker.checkForUpdate()
                self.presentUpdateOutcome(outcome)
            } catch {
                AppLog.app.warning("检查更新失败: \(error.localizedDescription, privacy: .public)")
                self.presentAlert(
                    title: L("无法检查更新"),
                    message: LF("%@\n可以稍后重试，或直接到 GitHub 发布页查看。", error.localizedDescription),
                    openURL: AppConstants.repositoryURL.appendingPathComponent("releases")
                )
            }
        }
    }

    private func presentUpdateOutcome(_ outcome: UpdateChecker.Outcome) {
        switch outcome {
        case .upToDate(let current):
            presentAlert(title: L("已是最新版本"), message: LF("当前版本 %@。", current), openURL: nil)
        case .updateAvailable(let release):
            presentAlert(
                title: L("有新版本可用"),
                message: LF("最新版本 %@，当前版本 %@。", release.version, AppConstants.version),
                openURL: release.pageURL,
                openButtonTitle: L("打开发布页")
            )
        case .indeterminate(let pageURL):
            presentAlert(
                title: L("无法比较版本号"),
                message: L("已获取到最新的发布信息，但无法解析版本号。请自行到发布页确认。"),
                openURL: pageURL,
                openButtonTitle: L("打开发布页")
            )
        }
    }

    private func presentAlert(title: String, message: String, openURL: URL?, openButtonTitle: String = L("打开")) {
        // `.accessory` 应用不会自动到前台，不激活的话弹窗可能出现在其他窗口后面。
        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = message
        alert.alertStyle = .informational
        if openURL != nil {
            alert.addButton(withTitle: openButtonTitle)
            alert.addButton(withTitle: L("好"))
        } else {
            alert.addButton(withTitle: L("好"))
        }
        let response = alert.runModal()
        if let openURL, response == .alertFirstButtonReturn {
            NSWorkspace.shared.open(openURL)
        }
    }

    // MARK: - 听写事件

    /// 单独修饰键（右 ⌘ 等）作为组合快捷键使用时也会短暂进入录音，浮窗若立即出现会闪烁，
    /// 因此延迟 150ms 再显示；录音本身不延迟，不影响开头的字。其他热键立即显示。
    private func showRecordingHUD() {
        let device = voiceTyperController?.recordingInputDevice
        let deviceName = voiceTyperController?.recordingInputDeviceName
        let switchedByAuto = device?.switchedByAuto ?? false
        let intent = activeDictationIntent
        let activeHotkey = voiceTyperController?.activeHotkeyConfig ?? config.hotkey
        let theme: HUDTheme = intent.usesAssistant ? .assist : .dictation
        let customStatus: String?
        switch intent {
        case .dictate:
            customStatus = voiceTyperController?.activeSelectionUnavailable == true
                ? L("录音中 · 未确认选区，按听写处理") : nil
        case .selection(let ctx):
            if ctx.editability == .uncertain {
                customStatus = LP("录音中 · 已选 %d 字 · 保留原文", count: ctx.charCount, ctx.charCount)
                break
            }
            let summary: String
            if let snippet = SelectionContext.hudSnippet(for: ctx.text) {
                summary = ctx.isReadOnly
                    ? LP("已选 %d 字 · 只读 ·「%@」", count: ctx.charCount, ctx.charCount, snippet)
                    : LP("已选 %d 字 ·「%@」", count: ctx.charCount, ctx.charCount, snippet)
            } else {
                summary = ctx.isReadOnly
                    ? LP("已选 %d 字 · 只读", count: ctx.charCount, ctx.charCount)
                    : LP("已选 %d 字", count: ctx.charCount, ctx.charCount)
            }
            customStatus = LF("录音中 · %@", summary)
        case .generate:
            customStatus = L("生成")
        }
        let delay = voiceTyperController?.remainingModifierHUDDelay ?? 0
        guard activeHotkey.isModifierOnly, delay > 0 else {
            recordingHUDController?.showHUD(
                inputDeviceName: deviceName,
                switchedByAuto: switchedByAuto,
                hint: nextRecordingHint(for: activeHotkey),
                theme: theme,
                customStatus: customStatus
            )
            return
        }
        let item = DispatchWorkItem { [weak self] in
            guard let self, self.dictationPhase == .recording else { return }
            self.pendingRecordingHUDItem = nil
            self.recordingHUDController?.showHUD(
                inputDeviceName: deviceName,
                switchedByAuto: switchedByAuto,
                hint: self.nextRecordingHint(for: activeHotkey),
                theme: theme,
                customStatus: customStatus
            )
        }
        pendingRecordingHUDItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: item)
    }

    /// 录音状态行右侧的键帽操作提示：toggle 模式每次提示 `[X] 结束`；hold 模式只在前 5 次
    /// 提示 `[Esc] 取消`，计数存 `UserDefaults`。浮窗设为「不显示」时不计数。
    private func nextRecordingHint(for hotkey: HotkeyConfig) -> HUDShortcutBadge? {
        let defaults = UserDefaults.standard
        let shown = defaults.integer(forKey: RecordingHint.escShownCountDefaultsKey)
        guard let badge = RecordingHint.badge(
            mode: hotkey.mode, hotkeyDisplay: hotkey.displayString, escShownCount: shown
        ) else { return nil }
        if hotkey.mode == .hold, config.ui.hudPosition != .hidden {
            defaults.set(shown + 1, forKey: RecordingHint.escShownCountDefaultsKey)
        }
        return badge
    }

    private func handleControllerEvent(_ event: VoiceTyperController.Event) {
        switch event {
        case .phaseChanged(let phase):
            dictationPhase = phase
            pendingRecordingHUDItem?.cancel()
            pendingRecordingHUDItem = nil
            switch phase {
            case .recording:
                hasPlayedReadyCueForCurrentSession = false
                dismissResultCardIfVisible()
                activeDictationIntent = voiceTyperController?.activeSessionIntent ?? .dictate
                clearDictationError()
                showRecordingHUD()
                forwardToOnboarding(.recordingStarted)
            case .recognizing:
                let status = activeDictationIntent.usesAssistant ? L("识别指令中") : nil
                recordingHUDController?.setRecognizing(customStatus: status)
                forwardToOnboarding(.recognizing)
            case .inserting:
                break
            }
            updateStatusUI()
        case .preview(let text):
            recordingHUDController?.showPreview(text)
        case .warning(let message):
            recordingHUDController?.flashWarning(message)
        case .audioLevel(let level):
            if !hasPlayedReadyCueForCurrentSession, pendingRecordingHUDItem == nil {
                hasPlayedReadyCueForCurrentSession = true
                if config.ui.readySound {
                    ReadyCuePlayer.play()
                }
            }
            recordingHUDController?.updateLevel(level)
            forwardToOnboarding(.level(level))
        case .correctionStarted:
            // 菜单栏保持「识别中」：细分到底在等本地推理还是网络是 HUD 的职责。
            recordingHUDController?.setCorrecting(hotkeyDisplay: config.hotkey.displayString)
        case .selectionWaiting(let visible):
            recordingHUDController?.setSelectionWaiting(visible)
        case .assistStarted(let mode):
            recordingHUDController?.setAssisting(mode: mode)
        case .assistModeResolved(let mode):
            if case .selection(let ctx) = activeDictationIntent {
                recordingHUDController?.updateAssistMode(mode, preservesOriginal: ctx.editability != .editable)
            }
        case .assistRejected(_, let detail):
            dismissResultCardIfVisible()
            recordingHUDController?.showAssistRejection(detail)
        case .engineWait(let stage):
            recordingHUDController?.setEngineWait(stage)
        case .blocked(let reason):
            handleBlockedHotkeyAttempt(reason: reason)
        case .secureFieldRefused:
            recordingHUDController?.showSecureFieldRefusal()
            forwardToOnboarding(.blocked(L("当前是密码输入框，VoiceTyper 不会在这里听写")))
        case .resultAvailable(let text, let kind, let source):
            dictationHistory.record(text, kind: kind, source: source)
        case .finished(let completion):
            handleDictationFinished(completion)
        case .metrics(let metrics):
            // 摘要只含数字与枚举（DictationMetrics 禁止承载用户文本），因此可以安全地标 .public，
            // 否则 `log show` 里会显示成 <private>，失去排障价值。
            AppLog.metrics.notice("\(metrics.summaryLine(), privacy: .public)")
            recentMetricsHistory.record(metrics)
            if setupWindowController?.window?.isVisible == true {
                setupWindowController?.updateRecentMetricsLines(recentMetricsHistory.lines)
            }
        case .hotkeyTapInvalidated:
            permissions = permissionCenter.snapshot()
            voiceTyperController?.stop()
            reevaluateReadiness()
        }
    }

    private func handleDictationFinished(_ completion: VoiceTyperController.Completion) {
        let finishedIntent = activeDictationIntent
        activeDictationIntent = .dictate
        dictationPhase = nil
        pendingRecordingHUDItem?.cancel()
        pendingRecordingHUDItem = nil
        switch completion {
        case .inserted(let text, let note):
            clearDictationError()
            AppLog.app.info("识别完成 chars=\(text.count, privacy: .public)")
            switch finishedIntent {
            case .dictate:
                recordingHUDController?.showSuccess(note: note)
            case .selection:
                recordingHUDController?.showSuccess(
                    note: note,
                    customStatus: L("已改写"),
                    theme: .assist,
                    shortcutBadge: HUDShortcutBadge(key: "⌘Z", action: L("撤销"))
                )
            case .generate:
                recordingHUDController?.showSuccess(note: note, customStatus: L("已生成"), theme: .assist)
            }
            forwardToOnboarding(.inserted(text))
        case .resultCard(let presentation):
            clearDictationError()
            AppLog.app.info("结果卡片展示完成 chars=\(presentation.text.count, privacy: .public) mode=\(presentation.telemetry.modeTag.rawValue, privacy: .public) conf=\(presentation.telemetry.confidence.rawValue, privacy: .public)")
            recordingHUDController?.hideHUD()
            let card = ensureResultCard()
            card.updateConfig(config.ui)
            card.show(presentation: presentation)
            voiceTyperController?.setResultCardKeyState(visible: true, enterArmed: presentation.enterArmed, dismissOnPaste: presentation.copied)
        case .empty:
            // 识别跑通但一个字都没有：给一个明确的、指向输入设备的提示。
            clearDictationError()
            recordingHUDController?.showNoSpeech()
            forwardToOnboarding(.emptyResult)
        case .cancelled:
            clearDictationError()
            recordingHUDController?.showCanceled()
            forwardToOnboarding(.cancelled)
        case .silent:
            clearDictationError()
            recordingHUDController?.hideHUD()
        case .error(let message):
            dictationError = message
            recordingHUDController?.showError(message)
            forwardToOnboarding(.failed(message))
            scheduleDictationErrorRecovery()
        }
        updateStatusUI()
        if needsHotkeyReinstallAfterDictation {
            performHotkeyReinstallAfterResume()
        }
    }

    /// 未就绪时按下热键。给两层反馈：HUD 立刻说明原因（用户的视线就在屏幕上），
    /// 并把对应窗口摆到面前——但做节流，连按热键不该连开好几次窗口。
    private func handleBlockedHotkeyAttempt(reason: String) {
        forwardToOnboarding(.blocked(reason))
        recordingHUDController?.showError(reason)

        guard !isOnboardingVisible else { return }
        let now = Date()
        if let last = lastBlockedAttemptPresentation,
           now.timeIntervalSince(last) < Self.blockedAttemptPresentationInterval {
            return
        }
        lastBlockedAttemptPresentation = now
        let tab: SetupTab = permissions.allRequiredGranted ? .recognition : .permissions
        setupControllerIfNeeded(forceShow: true, preferredTab: tab)
    }

    /// 与 `RecordingHUDController.showError` 的自动隐藏时长（2.5s）保持一致，让菜单栏
    /// 状态与 HUD 同步回落。只回落听写错误本身，不碰就绪度。
    private func scheduleDictationErrorRecovery() {
        dictationErrorRecoveryWorkItem?.cancel()
        let item = DispatchWorkItem { [weak self] in
            guard let self, self.dictationError != nil else { return }
            self.dictationError = nil
            self.updateStatusUI()
        }
        dictationErrorRecoveryWorkItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + 2.5, execute: item)
    }

    private func clearDictationError() {
        dictationErrorRecoveryWorkItem?.cancel()
        dictationErrorRecoveryWorkItem = nil
        dictationError = nil
    }

    func updateStatusUI() {
        statusBarController.update(
            state: displayState,
            hotkeyDisplay: config.hotkey.displayString,
            engineStatus: engineStatusText()
        )
    }

    func syncAuxiliaryWindows() {
        let progress = modelDownloadCoordinator.isDownloading ? modelDownloadCoordinator.progress : nil
        let detail = modelDownloadCoordinator.detailText
        let downloadError = modelDownloadCoordinator.errorMessage
        setupWindowController?.updateStatus(
            permissions: permissions,
            asrState: asrService.state,
            downloadProgress: progress,
            downloadDetail: detail,
            modelDownloadError: downloadError,
            hotkeyDisplay: config.hotkey.displayString,
            engineStatus: engineStatusText(),
            reauthorizationNotice: reauthorizationNotice
        )
        onboardingWindowController?.updateStatus(
            permissions: permissions,
            asrState: asrService.state,
            downloadProgress: progress,
            downloadDetail: detail,
            modelDownloadError: downloadError,
            hotkey: config.hotkey,
            fnConflictWarning: cachedFnConflictWarning,
            secureInputWarning: cachedSecureInputWarning
        )
    }

    func refreshFnConflictWarning() {
        cachedFnConflictWarning = SystemKeyboardSettings.fnConflictWarning(for: config.hotkey)
        cachedSecureInputWarning = SecureInput.currentWarning(for: config.hotkey)
    }

    /// 菜单栏下拉里那行副标题。
    ///
    /// 必须自己感知下载进度：下载期间 `asrService.state` 仍是 `.modelMissing`，
    /// 而权限没给全时就绪度又是 `.setupRequired`——两者叠加，首次安装的用户在最想知道
    /// "它在下载吗、还要多久"的时刻，菜单里会完全看不到下载进度。
    private func engineStatusText() -> String {
        if modelDownloadCoordinator.isDownloading {
            return modelDownloadCoordinator.detailText
                ?? LF("模型下载中 %d%%", Int(modelDownloadCoordinator.progress * 100))
        }
        if let modelDownloadError = modelDownloadCoordinator.errorMessage {
            return LF("模型下载失败：%@", modelDownloadError)
        }
        switch asrService.state {
        case .ready:
            return L("引擎已就绪")
        case .suspendedForIdle:
            // 空闲卸载后与"启动时未预加载"共用这个状态，文案要对两者都成立。
            return L("引擎按需加载，下次录音自动就绪")
        case .loading:
            return L("模型加载中…")
        case .modelMissing:
            return L("需要下载语音模型")
        case .unloaded:
            return L("引擎未加载")
        case .failed(let message):
            return LF("模型加载失败: %@", message)
        }
    }
}
