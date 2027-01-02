import Foundation
import SwiftUI

/// 首启引导是否已完成的持久化记录。
///
/// 刻意放在 `UserDefaults` 而不是 `config.yaml`：这不是用户配置，而是应用自己的一次性
/// 状态，不该出现在配置文件里让用户去看、去改（也与「弱化手改配置文件」的取向一致）。
enum OnboardingRecord {
    private static let key = "onboarding.completedFlowVersion"
    private static let reopenKey = "onboarding.reopenAfterRelaunch"

    /// 引导流程本身的版本。将来若引导步骤发生实质性变化（新增了必须让老用户也看到的
    /// 内容），把这个数字加一即可让所有人再走一次，而不需要另造一个开关。
    static let currentFlowVersion = 1

    static func isCompleted(defaults: UserDefaults = .standard) -> Bool {
        defaults.integer(forKey: key) >= currentFlowVersion
    }

    static func markCompleted(defaults: UserDefaults = .standard) {
        defaults.set(currentFlowVersion, forKey: key)
    }

    /// 引导页内切换界面语言触发重启前写入一次性标记，确保重启后直接回到引导页。
    static func markReopenAfterRelaunch(defaults: UserDefaults = .standard) {
        defaults.set(true, forKey: reopenKey)
    }

    static func consumeReopenAfterRelaunch(defaults: UserDefaults = .standard) -> Bool {
        guard defaults.bool(forKey: reopenKey) else { return false }
        defaults.removeObject(forKey: reopenKey)
        return true
    }
}

enum OnboardingStep: Int, CaseIterable {
    case welcome
    case permissions
    case model
    case aiSetup
    case trial

    var title: String {
        switch self {
        case .welcome: return L("欢迎")
        case .permissions: return L("系统权限")
        case .model: return L("语音模型")
        case .aiSetup: return L("AI 增强")
        case .trial: return L("试一试")
        }
    }
}

/// 引导页「AI 增强」步骤提交的主服务商与功能开关草稿。
struct OnboardingAISetupDraft: Equatable {
    let baseURL: String
    let apiKey: String
    let model: String
    let enableAssist: Bool
    let enableCorrection: Bool
}

/// 「试一试」这一步的实时结果。
///
/// 这一步是整个引导的重点：三项权限授权完成 + 模型下载完成**并不等于能用**。真实链路是
/// 「热键被捕获 → 麦克风出声 → 识别出文本 → 文本插进目标应用」，其中任何一环坏掉，
/// 用户看到的现象都是同一个——"按了没反应"。这一步用一次真实听写把整条链跑通，
/// 并在失败时指出到底断在哪一环。
enum OnboardingTrialState: Equatable {
    case idle
    case recording
    case recognizing
    case succeeded(String)
    /// 链路跑通但没采到语音。与 `.failed` 分开：这不是故障，指向的是输入设备。
    case noSpeech
    case cancelled
    case failed(String)
    /// 尚未就绪就按了热键（缺权限 / 模型没好）。
    case blocked(String)
}

/// 引导窗口把听写生命周期需要的信息压缩成这几个事件，由 `AppCoordinator` 推送进来。
/// 引导层不直接持有控制器，避免出现第二条驱动听写的路径。
enum OnboardingDictationEvent {
    case recordingStarted
    case level(Float)
    case recognizing
    case inserted(String)
    case emptyResult
    case cancelled
    case failed(String)
    case blocked(String)
}

@MainActor
@Observable
final class OnboardingViewModel {
    // MARK: 流程

    var step: OnboardingStep = .welcome

    // MARK: 由协调器推送的状态

    var permissions = PermissionSnapshot(microphone: .notDetermined, accessibility: .denied, inputMonitoring: .denied)
    var asrState: ASRService.State = .unloaded
    var downloadProgress: Double?
    /// 下载进度详情。
    var downloadDetail: String?
    var modelDownloadError: String?
    var hotkeyDisplay = "Fn🌐"
    var hotkeyMode: HotkeyMode = .hold
    /// Fn 与系统「按下🌐键」行为冲突时的提示文案；无冲突为 nil。
    var fnConflictWarning: String?
    /// 其他应用开启了「安全输入」、组合键热键暂时收不到时的说明；否则为 nil。
    var secureInputWarning: String?

    // MARK: AI 增强（第 4 步）

    var aiBaseURL = ""
    var aiAPIKey = ""
    var aiModel = ""
    var aiEnableAssist = true
    var aiEnableCorrection = true
    var aiTesting = false
    var aiSaving = false
    var aiMessage = ""
    var aiMessageKind: SettingsMessageKind = .info

    // MARK: 试一试

    var trial: OnboardingTrialState = .idle
    /// 试用输入框的内容。真实听写会通过 AX / 粘贴写进这里——这正是我们要验证的能力，
    /// 所以不能用"把识别结果直接赋值给它"来伪造成功。
    var trialText = ""
    /// 「试一试」录音期间的归一化实时音量电平（0…1），用于驱动麦克风响应指示条。
    var trialCurrentLevel: Float = 0
    /// 是否经由底部的「完成」或「先跳过」显式结束引导。
    private(set) var didExplicitlyCompleteOrSkip = false
    /// 本次试用录音里出现过的最大电平。用于在识别结果为空时区分"没出声"与"识别不出"。
    private var trialPeakLevel: Float = 0

    // MARK: 注入的回调

    var onRequestPermission: ((PermissionKind) -> Void)?
    var onOpenSystemSettings: ((PermissionKind) -> Void)?
    var onOpenKeyboardSettings: (() -> Void)?
    var onOpenHotkeySettings: (() -> Void)?
    var onRefreshStatus: (() -> Void)?
    var onStartModelDownload: (() -> Void)?
    var onCancelModelDownload: (() -> Void)?
    var onSelectInterfaceLanguage: ((AppLanguage) -> Void)?
    var onRelaunchToContinueOnboarding: (() -> Void)?
    var onTestAIConnection: ((LLMConfig, String) async -> Result<LLMCorrector.TestResult, SimpleMessageError>)?
    var onSaveAISetup: ((OnboardingAISetupDraft) async throws -> Void)?
    var onSkipAISetup: (() -> Void)?
    var onFinish: (() -> Void)?

    // MARK: - 派生状态

    var grantedPermissionCount: Int {
        PermissionKind.allCases.filter { permissions.status(for: $0) == .authorized }.count
    }

    var isModelReady: Bool {
        asrState == .ready || asrState == .suspendedForIdle
    }

    /// 「试一试」是否具备执行条件。不具备时这一步只显示还缺什么，不假装可以试。
    var canRunTrial: Bool {
        permissions.allRequiredGranted && isModelReady
    }

    var trialBlockingHint: String? {
        guard !canRunTrial else { return nil }
        if !permissions.allRequiredGranted {
            return L("还有系统权限没有授予，请回到上一步完成授权。")
        }
        return L("语音模型还没准备好，请等待或回到上一步重试下载。")
    }

    var aiBaseURLAllowsEmptyKey: Bool {
        LLMEndpoint.allowsEmptyAPIKey(for: aiBaseURL)
    }

    /// 用户是否已填写可直接保存的 AI 服务商连接信息（本机回环地址允许免填 API Key）。
    var hasValidAIConfigInput: Bool {
        let trimmedURL = aiBaseURL.trimmingCharacters(in: .whitespacesAndNewlines)
        let trimmedModel = aiModel.trimmingCharacters(in: .whitespacesAndNewlines)
        let trimmedKey = aiAPIKey.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmedURL.isEmpty, !trimmedModel.isEmpty else { return false }
        guard case .success = LLMEndpoint.resolve(trimmedURL) else { return false }
        return !trimmedKey.isEmpty || LLMEndpoint.allowsEmptyAPIKey(for: trimmedURL)
    }

    /// 底部主按钮文案。
    var primaryActionTitle: String {
        switch step {
        case .welcome, .permissions, .model:
            return L("下一步")
        case .aiSetup:
            return hasValidAIConfigInput
                ? L("保存并下一步")
                : L("暂时跳过（先用本地离线听写）")
        case .trial:
            if case .succeeded = trial { return L("完成") }
            return L("先跳过")
        }
    }

    var canGoBack: Bool { step != .welcome }

    // MARK: - 流程控制

    func loadInitialAISetup(config: AppConfig, apiKey: String) {
        let trimmedURL = config.llm.baseURL.trimmingCharacters(in: .whitespacesAndNewlines)
        aiBaseURL = trimmedURL
        aiAPIKey = apiKey
        // 未配置过服务商时保持模型留空，避免默认占位值误触发「保存并下一步」状态。
        aiModel = trimmedURL.isEmpty ? "" : config.llm.model.trimmingCharacters(in: .whitespacesAndNewlines)
        aiEnableAssist = trimmedURL.isEmpty ? true : config.assist.enabled
        aiEnableCorrection = trimmedURL.isEmpty ? true : config.llm.enabled
        aiMessage = ""
        aiMessageKind = .info
    }

    func applyAIPreset(_ preset: LLMProviderPreset) {
        aiBaseURL = preset.baseURL
        aiModel = preset.recommendedModel
        aiMessage = ""
        aiMessageKind = .info
    }

    func testAIConnection() {
        let trimmedURL = aiBaseURL.trimmingCharacters(in: .whitespacesAndNewlines)
        let trimmedModel = aiModel.trimmingCharacters(in: .whitespacesAndNewlines)
        let trimmedKey = aiAPIKey.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmedURL.isEmpty else {
            aiMessage = L("请先选择预设或填写 Base URL。")
            aiMessageKind = .error
            return
        }
        if case .failure(let error) = LLMEndpoint.resolve(trimmedURL) {
            aiMessage = error.localizedDescription
            aiMessageKind = .error
            return
        }
        guard !trimmedModel.isEmpty else {
            aiMessage = L("请填写模型名称。")
            aiMessageKind = .error
            return
        }
        if trimmedKey.isEmpty, !LLMEndpoint.allowsEmptyAPIKey(for: trimmedURL) {
            aiMessage = L("请填写 API Key（本机 localhost 服务可留空）。")
            aiMessageKind = .error
            return
        }
        let llm = LLMConfig(enabled: true, baseURL: trimmedURL, model: trimmedModel)
        aiTesting = true
        aiMessage = L("正在测试连接…")
        aiMessageKind = .info
        let startedAt = Date()
        Task { [weak self] in
            guard let self else { return }
            let outcome = await self.onTestAIConnection?(llm, trimmedKey)
                ?? .failure(SimpleMessageError(message: L("内部错误：测试通道不可用")))
            let elapsed = Date().timeIntervalSince(startedAt)
            self.aiTesting = false
            switch outcome {
            case .success(let result):
                self.aiMessage = LF("连接成功（耗时 %.2f 秒）。返回结果：%@", elapsed, result.text)
                self.aiMessageKind = .success
            case .failure(let error):
                self.aiMessage = LF("连接失败：%@（耗时 %.2f 秒）。", error.message, elapsed)
                self.aiMessageKind = .error
            }
        }
    }

    func goBack() {
        guard !aiSaving else { return }
        guard let previous = OnboardingStep(rawValue: step.rawValue - 1) else { return }
        step = previous
        refreshOnStepChange()
    }

    func goForward() {
        guard !aiSaving else { return }
        if step == .aiSetup {
            submitAIStepAndAdvance()
            return
        }
        guard let next = OnboardingStep(rawValue: step.rawValue + 1) else {
            finish()
            return
        }
        step = next
        refreshOnStepChange()
    }

    func submitAIStepAndAdvance() {
        guard !aiSaving else { return }
        guard hasValidAIConfigInput else {
            aiMessage = ""
            onSkipAISetup?()
            step = .trial
            refreshOnStepChange()
            return
        }
        let draft = OnboardingAISetupDraft(
            baseURL: aiBaseURL.trimmingCharacters(in: .whitespacesAndNewlines),
            apiKey: aiAPIKey.trimmingCharacters(in: .whitespacesAndNewlines),
            model: aiModel.trimmingCharacters(in: .whitespacesAndNewlines),
            enableAssist: aiEnableAssist,
            enableCorrection: aiEnableCorrection
        )
        guard let onSaveAISetup else {
            step = .trial
            refreshOnStepChange()
            return
        }
        aiSaving = true
        aiMessage = L("正在保存 AI 配置…")
        aiMessageKind = .info
        Task { [weak self] in
            guard let self else { return }
            do {
                try await onSaveAISetup(draft)
                self.aiSaving = false
                self.aiMessage = ""
                self.step = .trial
                self.refreshOnStepChange()
            } catch {
                self.aiSaving = false
                self.aiMessage = LF("保存失败：%@", error.localizedDescription)
                self.aiMessageKind = .error
            }
        }
    }

    func finish() {
        didExplicitlyCompleteOrSkip = true
        OnboardingRecord.markCompleted()
        onFinish?()
    }

    /// 每次切换步骤都重新探测一次：用户很可能刚从系统设置切回来。
    private func refreshOnStepChange() {
        resetTrial()
        onRefreshStatus?()
    }

    func resetTrial() {
        trial = .idle
        trialPeakLevel = 0
        trialCurrentLevel = 0
    }

    // MARK: - 听写事件

    func handle(_ event: OnboardingDictationEvent) {
        // 只有停在「试一试」这一步时才把听写事件解释成试用结果；用户在别的步骤顺手按了
        // 热键（完全合法）不应该污染试用状态。
        guard step == .trial else { return }

        switch event {
        case .recordingStarted:
            trialPeakLevel = 0
            trialCurrentLevel = 0
            trial = .recording
        case .level(let level):
            guard case .recording = trial else { return }
            trialPeakLevel = max(trialPeakLevel, level)
            let normalized = Float(RollingWaveformModel.normalizeLevel(level))
            trialCurrentLevel = normalized >= trialCurrentLevel
                ? normalized
                : trialCurrentLevel * 0.72 + normalized * 0.28
        case .recognizing:
            trialCurrentLevel = 0
            trial = .recognizing
        case .inserted(let text):
            trialCurrentLevel = 0
            trial = .succeeded(text)
        case .emptyResult:
            trialCurrentLevel = 0
            trial = trialPeakLevel < AppConstants.silenceRMSThreshold ? .noSpeech : .failed(
                L("采到了声音，但没有识别出文字。请靠近麦克风、放慢一点再试一次。")
            )
        case .cancelled:
            trialCurrentLevel = 0
            trial = .cancelled
        case .failed(let message):
            trialCurrentLevel = 0
            trial = .failed(message)
        case .blocked(let reason):
            trialCurrentLevel = 0
            trial = .blocked(reason)
        }
    }

    // MARK: - 试用结果文案

    /// 试用结果的标题 / 说明 / 语义色，集中在这里，避免视图里散落 switch。
    var trialSummary: (symbol: String, tint: Color, title: String, detail: String)? {
        switch trial {
        case .idle:
            return nil
        case .recording:
            return ("mic.fill", .red, L("正在录音…"), LF("说一句话，然后%@。", hotkeyMode == .hold ? L("松开热键") : L("再按一次热键")))
        case .recognizing:
            return ("waveform", .orange, L("识别中…"), L("本地引擎正在处理这段音频。"))
        case .succeeded(let text):
            return ("checkmark.seal.fill", .green, L("全部跑通了"), LF("已插入：%@", text))
        case .noSpeech:
            return (
                "waveform.slash", .orange, L("没有采到声音"),
                L("热键与识别链路是通的，但这段录音几乎是静音。请检查麦克风是否被静音、「系统设置 → 声音 → 输入」里选中的设备是否正确，然后再试一次。")
            )
        case .cancelled:
            return ("xmark.circle.fill", .secondary, L("已取消"), L("按 Esc 可以随时取消，识别结果不会被插入。再试一次吧。"))
        case .failed(let message):
            return ("exclamationmark.triangle.fill", .red, L("没有成功"), message)
        case .blocked(let reason):
            return ("exclamationmark.triangle.fill", .orange, L("还不能开始"), reason)
        }
    }
}
