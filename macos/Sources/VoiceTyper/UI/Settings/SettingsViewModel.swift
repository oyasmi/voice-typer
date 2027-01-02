import AppKit
import Foundation
import SwiftUI

/// 常用 OpenAI 兼容校对服务商快速预设。
enum LLMProviderPreset: String, CaseIterable, Identifiable {
    case openAI
    case deepSeek
    case dashScope
    case siliconFlow
    case ollama

    var id: String { rawValue }

    var displayName: String {
        switch self {
        case .openAI: return "OpenAI"
        case .deepSeek: return "DeepSeek"
        case .dashScope: return L("通义千问（DashScope）")
        case .siliconFlow: return L("硅基流动（SiliconFlow）")
        case .ollama: return L("Ollama（本机）")
        }
    }

    var baseURL: String {
        switch self {
        case .openAI: return "https://api.openai.com/v1"
        case .deepSeek: return "https://api.deepseek.com/v1"
        case .dashScope: return "https://dashscope.aliyuncs.com/compatible-mode/v1"
        case .siliconFlow: return "https://api.siliconflow.cn/v1"
        case .ollama: return "http://127.0.0.1:11434/v1"
        }
    }

    var recommendedModel: String {
        switch self {
        case .openAI: return "gpt-4o-mini"
        case .deepSeek: return "deepseek-chat"
        case .dashScope: return "qwen-plus"
        case .siliconFlow: return "Qwen/Qwen2.5-7B-Instruct"
        case .ollama: return "qwen2.5:7b"
        }
    }
}

/// 设置窗口内联提示的语义类别。
enum SettingsMessageKind {
    case info
    case success
    case error

    var color: Color {
        switch self {
        case .info:
            return .secondary
        case .success:
            return .green
        case .error:
            return .red
        }
    }
}

private enum SettingsValidationError: LocalizedError {
    case unsupportedHotkeyKey(String)
    case missingModifier(String)

    var errorDescription: String? {
        switch self {
        case .unsupportedHotkeyKey(let key):
            return LF("不支持的主键 %@。可用：字母 a–z、数字 0–9、space、tab、enter、F1–F12。", key)
        case .missingModifier(let key):
            return LF("%@ 必须搭配至少一个修饰键（⌘/⌃/⌥/⇧），否则会在任何应用里把这个键变成录音热键。", key)
        }
    }
}

/// 「词汇」页表格的一行草稿。`aliasesText` 是逗号分隔的「听起来像」。
struct VocabularyRow: Identifiable, Equatable {
    let id: UUID
    var term: String
    var aliasesText: String

    init(id: UUID = UUID(), term: String = "", aliasesText: String = "") {
        self.id = id
        self.term = term
        self.aliasesText = aliasesText
    }

    init(entry: VocabularyEntry) {
        self.init(term: entry.term, aliasesText: entry.aliases.joined(separator: L("，")))
    }

    /// 半角 / 全角逗号与顿号都算分隔符。
    var entry: VocabularyEntry {
        let aliases = aliasesText
            .split(whereSeparator: { ",，、".contains($0) })
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
        return VocabularyEntry(term: term, aliases: aliases)
    }
}

/// 「词汇」页状态列的显示。
enum VocabularyRowStatus: Equatable {
    /// 模型未加载、尚未编译或识别偏向已关闭。
    case unknown(String)
    case active
    case warning(String)

    static func make(for row: VocabularyRow, report: HotwordCompileReport?, bias: VocabularyBias) -> VocabularyRowStatus {
        let term = row.term.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !term.isEmpty else { return .unknown("") }
        if bias == .off {
            return .unknown(L("识别偏向已关闭，仍会做替换"))
        }
        guard let report else {
            return .unknown(L("模型加载后检查"))
        }
        // 报告只覆盖已落盘的词条：刚输入、还没提交的行查不到。
        guard let status = report.status(forTerm: term) else {
            return .unknown(L("保存后检查"))
        }
        switch status {
        case .biased: return .active
        case .tooShort: return .warning(L("只有一个字 / 一个词片，不参与识别偏向，仍会做替换"))
        case .unsupportedCharacters: return .warning(L("含无法识别的字符，不参与识别偏向，仍会做替换"))
        case .truncated: return .warning(L("词汇过多，本条未参与识别偏向，仍会做替换"))
        }
    }
}

/// 设置窗口各 SwiftUI 分页共享的可观察状态。
/// 由 `SetupWindowController` 创建并注入回调，AppKit 侧更新它、SwiftUI 侧观察它。
@MainActor
@Observable
final class SettingsViewModel {
    // MARK: 权限 / 引擎状态（由控制器推送）
    var permissions = PermissionSnapshot(microphone: .notDetermined, accessibility: .denied, inputMonitoring: .denied)
    var asrState: ASRService.State = .unloaded
    /// nil 表示当前未在下载。
    var downloadProgress: Double?
    /// 下载进度详情（已下载 / 总量 · 速度 · 剩余）；速度数据不足时只有前半段。
    var downloadDetail: String?
    /// 更新后重新授权引导横幅；无需提示为 nil。
    var reauthorizationNotice: String?
    /// 自动下载的最近一次失败。重试启动后清空。
    var modelDownloadError: String?
    var engineStatus = L("检查中")
    var hotkeyDisplay = "Fn🌐"
    /// 递增时通知 `HotkeyRecorder` 静默退出录制态（如录制中被预设按钮接管）。
    private(set) var hotkeyRecordingCancelNonce = 0

    // MARK: 语音模型（即时保存）
    var language: ASRLanguage = .auto
    var modelActionBusy = false
    var modelMessage = ""
    var modelMessageKind: SettingsMessageKind = .info

    // MARK: 智能校对（草稿，显式保存）
    var llmEnabled = false
    var llmBaseURL = ""
    var llmAPIKey = ""
    var llmModel = "gpt-4o-mini"
    var llmTemperature = 0.0
    var llmMaxTokens = LLMConfig().maxTokens
    var llmTimeout = 5.0
    var llmStream = false
    var llmTraceLog = false
    var llmTraceLogPath = ""
    var recognitionMessage = ""
    var recognitionMessageKind: SettingsMessageKind = .info
    var recognitionBusy = false

    // MARK: 改写与回复（草稿，显式保存）
    var assistEnabled = AssistConfig().enabled
    var assistTrigger: AssistTrigger = .sharedHotkey
    var assistGenerateWithoutSelection = false
    var assistMaxSelectionChars = AssistConfig.defaultMaxSelectionChars
    var assistHotkeyConfig = AssistConfig.defaultHotkey
    var assistLLMSource: AssistLLMSource = .reuseCorrection
    var assistLLMBaseURL = ""
    var assistLLMAPIKey = ""
    var assistLLMModel = ""
    var assistLLMTemperature = AssistConfig.defaultTemperature
    var assistLLMMaxTokens = AssistConfig.defaultMaxTokens
    var assistLLMTimeout = AssistConfig.defaultTimeout
    var assistLLMStream = AssistLLMConfig().stream
    var assistLLMAllowThinking = false
    var assistMessage = ""
    var assistMessageKind: SettingsMessageKind = .info
    var assistBusy = false
    private(set) var assistHotkeyRecordingCancelNonce = 0

    // MARK: 热键（捕获即保存）
    var hotkeyConfig = HotkeyConfig()
    var hotkeyMessage = ""
    var hotkeyMessageKind: SettingsMessageKind = .info
    /// Fn 与系统「按下🌐键」行为冲突时的提示文案；无冲突为 nil。
    /// 只在打开设置窗口与用户主动重新检测时刷新——`SystemKeyboardSettings` 每次查询都会
    /// 丢弃偏好缓存，不适合放在每秒会跑很多次的同步路径上。
    var fnConflictWarning: String?
    /// 其他应用开启了「安全输入」、组合键热键暂时收不到时的说明；否则为 nil。
    /// 与 `fnConflictWarning` 同时机刷新：打开设置窗口与用户点「重新检测」。
    var secureInputWarning: String?

    // MARK: 通用 / 识别引擎
    var launchAtLogin = false
    var launchAtLoginStatus: LaunchAtLogin.Status = .disabled
    var hudOpacity = 0.85
    var hudPosition: HUDPosition = .bottomCenter
    var readySound = false
    var idleUnloadMinutes = 0
    var preloadOnLaunch = true
    var interfaceLanguage: AppLanguage = .zh
    var needsRestartForLanguage = false
    var audioInputPolicy: AudioInputPolicy = .automatic
    var availableInputDevices: [AudioDeviceInfo] = []
    enum MicTestFeedback: Equatable {
        case listening
        case heardSound
        case noSoundHint
    }
    var isTestingMicrophone = false
    var microphoneTestLevel: Float = 0
    var micTestFeedback: MicTestFeedback = .listening
    var recentMetricsLines: [String] = []
    var diagnosticsMessage = ""
    var generalMessage = ""
    var generalMessageKind: SettingsMessageKind = .info

    // MARK: 词汇（编辑后即时保存）
    var vocabularyBias: VocabularyBias = .standard
    var vocabularyRows: [VocabularyRow] = []
    var vocabularySearchQuery = ""
    /// 引擎的编译报告；模型未加载过为 nil，状态列显示「—」。
    var vocabularyReport: HotwordCompileReport?
    /// 听写进行中：词汇编辑会重建控制器，`applyConfig` 会拒绝，界面直接禁用。
    var isDictating = false {
        didSet {
            if isDictating, isTestingMicrophone {
                stopMicrophoneTest()
            }
        }
    }
    var vocabularyTrialInput = ""
    var vocabularyMessage = ""
    var vocabularyMessageKind: SettingsMessageKind = .info
    /// 外部（如历史窗口「添加为词汇…」）请求自动打开加词面板并预选指定记录。
    var pendingHistoryEntryIDForVocabulary: UUID?

    // MARK: 注入的回调
    var onRequestPermission: ((PermissionKind) -> Void)?
    var onOpenSystemSettings: ((PermissionKind) -> Void)?
    var onRetryReadinessCheck: (() -> Void)?
    var onSaveConfig: ((AppConfig) async throws -> Void)?
    /// 返回值：暂停/恢复请求是否被接受。暂停请求在有进行中的听写时会被拒绝。
    var onSuspendHotkey: ((Bool) -> Bool)?
    var onPreviewHUDOpacity: ((Double) -> Void)?
    var onPreviewHUDPosition: ((HUDPosition) -> Void)?
    var onBuildDiagnostics: (() -> String)?
    var onToggleLaunchAtLogin: ((Bool) -> Void)?
    var onOpenKeyboardSettings: (() -> Void)?
    var onStartModelDownload: (() -> Void)?
    var onCancelModelDownload: (() -> Void)?
    var onReloadModel: (() -> Void)?
    var onTestLLMCorrection: ((LLMConfig, String) async -> Result<LLMCorrector.TestResult, SimpleMessageError>)?
    var onTestLLMAssist: ((ResolvedLLMConfig) async -> Result<String, SimpleMessageError>)?
    var onSelectTab: ((SetupTab) -> Void)?
    /// 在访达中显示当前解析的校对诊断日志路径。
    var onRevealTraceLog: ((String) -> Void)?
    /// 清空当前解析的校对诊断日志及备份。
    var onClearTraceLog: ((String) async -> Void)?
    /// 「从最近结果添加」读取最近的听写结果（只在内存）。
    var historyEntriesProvider: (() -> [DictationHistory.Entry])?

    /// 可注入 Keychain 读写通道，便于单测在不触碰真实系统钥匙串的情况下校验双密钥槽行为。
    var loadAPIKeySlot: (KeychainStore.SecretSlot) -> Result<String, KeychainStore.KeychainReadError> = {
        KeychainStore.loadAPIKeyResult(slot: $0)
    }
    var saveAPIKeySlot: (String, KeychainStore.SecretSlot) -> Result<Void, KeychainStore.KeychainSaveError> = {
        KeychainStore.saveAPIKeyResult($0, slot: $1)
    }

    /// 已落盘的基线配置。即时保存（热键/透明度）以它为基准，避免带上未保存的识别草稿。
    private(set) var loadedConfig = AppConfig()
    /// 上一次从 Keychain 读取或保存成功的 API Key 基线，用于判断智能校对草稿是否有未保存更改。
    private var loadedLLMAPIKey = ""
    /// 上一次从 Keychain 读取或保存成功的改写独立槽位 API Key 基线。
    private var loadedAssistAPIKey = ""
    /// 串行化异步即时保存任务，避免连点多个控件时旧快照覆写新落盘字段。
    private var lastConfigSaveTask: Task<Void, Never>?
    /// 设置页轻量麦克风电平试音实例，离开页面或关窗时立即销毁。
    private var micTestService: AudioCaptureService?
    private var micTestAutoStopWorkItem: DispatchWorkItem?
    private var micTestSilenceHintWorkItem: DispatchWorkItem?
    /// 忘关保护：避免麦克风测试长时间占用设备与系统麦标。
    private static let micTestAutoStopSeconds: TimeInterval = 20

    /// 智能校对区是否存在尚未点击「保存并应用」的修改。
    var isLLMDraftDirty: Bool {
        let draft = draftLLMConfig()
        let saved = loadedConfig.llm
        return draft.enabled != saved.enabled
            || draft.baseURL != saved.baseURL
            || draft.model != saved.model
            || abs(draft.temperature - saved.temperature) > 1e-6
            || draft.maxTokens != saved.maxTokens
            || abs(draft.timeout - saved.timeout) > 1e-6
            || draft.stream != saved.stream
            || draft.traceLog != saved.traceLog
            || draft.traceLogPath != saved.traceLogPath
            || llmAPIKey != loadedLLMAPIKey
    }

    /// 放弃智能校对区未保存草稿，回滚到已生效配置。
    func discardLLMDraft() {
        let saved = loadedConfig.llm
        llmEnabled = saved.enabled
        llmBaseURL = saved.baseURL
        llmModel = saved.model
        llmTemperature = saved.temperature
        llmMaxTokens = saved.maxTokens
        llmTimeout = saved.timeout
        llmStream = saved.stream
        llmTraceLog = saved.traceLog
        llmTraceLogPath = saved.traceLogPath
        llmAPIKey = loadedLLMAPIKey
        recognitionMessage = ""
    }

    func applyLLMPreset(_ preset: LLMProviderPreset, enableCorrection: Bool = true) {
        if enableCorrection {
            llmEnabled = true
        }
        llmBaseURL = preset.baseURL
        llmModel = preset.recommendedModel
    }

    /// 识别页中的主服务商连接三要素（Base URL / 模型 / API Key）是否存在尚未保存的修改。
    var isSharedProviderDraftDirty: Bool {
        let trimmedURL = llmBaseURL.trimmingCharacters(in: .whitespacesAndNewlines)
        let trimmedModel = llmModel.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmedURL != loadedConfig.llm.baseURL
            || trimmedModel != loadedConfig.llm.model
            || llmAPIKey != loadedLLMAPIKey
    }

    /// 「改写与回复」页是否可提交保存：含本页草稿改动，或复用主服务商时识别页的主服务商连接草稿有改动。
    var hasPendingAssistSave: Bool {
        isAssistDraftDirty || (assistLLMSource != .custom && isSharedProviderDraftDirty)
    }

    // MARK: - 改写与回复草稿与校验

    var isAssistDraftDirty: Bool {
        let draft = draftAssistConfig()
        let saved = loadedConfig.assist
        return draft.enabled != saved.enabled
            || draft.trigger != saved.trigger
            || draft.generateWithoutSelection != saved.generateWithoutSelection
            || draft.maxSelectionChars != saved.maxSelectionChars
            || draft.hotkey != saved.hotkey
            || draft.llmSource != saved.llmSource
            || draft.llm.baseURL != saved.llm.baseURL
            || draft.llm.model != saved.llm.model
            || abs(draft.llm.temperature - saved.llm.temperature) > 1e-6
            || draft.llm.maxTokens != saved.llm.maxTokens
            || abs(draft.llm.timeout - saved.llm.timeout) > 1e-6
            || draft.llm.stream != saved.llm.stream
            || draft.llm.allowThinking != saved.llm.allowThinking
            || assistLLMAPIKey != loadedAssistAPIKey
    }

    func discardAssistDraft() {
        let saved = loadedConfig.assist
        assistEnabled = saved.enabled
        assistTrigger = saved.trigger
        assistGenerateWithoutSelection = saved.generateWithoutSelection
        assistMaxSelectionChars = saved.maxSelectionChars
        assistHotkeyConfig = saved.hotkey
        assistLLMSource = saved.llmSource
        assistLLMBaseURL = saved.llm.baseURL
        assistLLMModel = saved.llm.model
        assistLLMTemperature = saved.llm.temperature
        assistLLMMaxTokens = saved.llm.maxTokens
        assistLLMTimeout = saved.llm.timeout
        assistLLMStream = saved.llm.stream
        assistLLMAllowThinking = saved.llm.allowThinking
        assistLLMAPIKey = loadedAssistAPIKey
        assistMessage = ""
    }

    func draftAssistConfig() -> AssistConfig {
        AssistConfig(
            enabled: assistEnabled,
            trigger: assistTrigger,
            generateWithoutSelection: assistGenerateWithoutSelection,
            maxSelectionChars: assistMaxSelectionChars,
            hotkey: assistHotkeyConfig,
            llmSource: assistLLMSource,
            llm: AssistLLMConfig(
                baseURL: assistLLMBaseURL.trimmingCharacters(in: .whitespacesAndNewlines),
                model: assistLLMModel.trimmingCharacters(in: .whitespacesAndNewlines),
                temperature: assistLLMTemperature,
                maxTokens: assistLLMMaxTokens,
                timeout: assistLLMTimeout,
                stream: assistLLMStream,
                allowThinking: assistLLMAllowThinking
            )
        )
    }

    /// 供「改写与回复」页复用摘要、校验与测试使用：优先读取当前窗口内的主服务商草稿状态。
    func resolveDraftAssistLLM() -> Result<ResolvedLLMConfig, AssistConfigIssue> {
        AssistLLMResolver.resolve(
            correction: draftLLMConfig(),
            correctionKey: llmAPIKey,
            assist: draftAssistConfig(),
            assistKey: assistLLMAPIKey
        )
    }

    var sharedCorrectionSummary: String {
        let url = llmBaseURL.trimmingCharacters(in: .whitespacesAndNewlines)
        let model = llmModel.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !url.isEmpty else { return L("尚未配置主 AI 服务商") }
        if assistLLMSource == .reuseCorrection {
            return model.isEmpty ? url : "\(url) · \(model)"
        }
        return url
    }

    var hasSharedCorrectionProvider: Bool {
        !llmBaseURL.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }

    func assistConfigIssueMessage(_ issue: AssistConfigIssue) -> String {
        switch issue {
        case .missingBaseURL:
            return assistLLMSource == .custom
                ? L("请填写独立服务的 Base URL。")
                : L("请先在「识别」页配置智能校对的 Base URL，或切换为「完全独立配置」。")
        case .invalidBaseURL(let error):
            return error.localizedDescription
        case .missingModel:
            return assistLLMSource == .reuseCorrection
                ? L("请先在「识别」页填写模型名称，或选择「同服务商，仅换用更强模型」。")
                : L("请填写模型名称。")
        case .missingAPIKey:
            return assistLLMSource == .custom
                ? L("请填写独立 API Key（本机 localhost 服务可留空）。")
                : L("请先在「识别」页填写智能校对 API Key，或切换为「完全独立配置」。")
        }
    }

    func applyAssistLLMPreset(_ preset: LLMProviderPreset) {
        assistLLMSource = .custom
        assistLLMBaseURL = preset.baseURL
        assistLLMModel = preset.recommendedModel
    }

    func clearAssistAPIKey() {
        assistLLMAPIKey = ""
    }

    func openRecognitionSettings() {
        onSelectTab?(.recognition)
    }

    @discardableResult
    func beginAssistHotkeyRecording() -> Bool {
        guard onSuspendHotkey?(true) == true else {
            assistMessage = L("正在听写中，请稍后再录制热键。")
            assistMessageKind = .error
            return false
        }
        assistMessage = L("正在录制独立热键：按下想要的快捷键（Esc 取消，Delete 恢复默认）。")
        assistMessageKind = .info
        return true
    }

    func cancelAssistHotkeyRecording() {
        _ = onSuspendHotkey?(false)
        assistMessage = ""
    }

    func reportAssistHotkeyValidationMessage(_ message: String) {
        assistMessage = message
        assistMessageKind = .error
    }

    func resumeHotkeyAfterRecorderAbort() {
        _ = onSuspendHotkey?(false)
    }

    func setDraftAssistRecordedHotkey(_ recorded: HotkeyConfig) {
        _ = onSuspendHotkey?(false)
        let candidate = HotkeyConfig(modifiers: recorded.modifiers, key: recorded.key, mode: assistHotkeyConfig.mode)
        if candidate.conflicts(with: loadedConfig.hotkey) {
            assistMessage = LF("独立热键不能与主听写热键（%@）冲突。", loadedConfig.hotkey.displayString)
            assistMessageKind = .error
            return
        }
        assistHotkeyConfig = candidate
        assistMessage = LF("已捕获独立热键 %@，点击「保存并应用」生效。", candidate.displayString)
        assistMessageKind = .info
    }

    func setDraftAssistHotkeyMode(_ mode: HotkeyMode) {
        guard mode != assistHotkeyConfig.mode else { return }
        assistHotkeyRecordingCancelNonce &+= 1
        assistHotkeyConfig.mode = mode
    }

    func resetAssistHotkeyToDefault() {
        assistHotkeyRecordingCancelNonce &+= 1
        var preset = AssistConfig.defaultHotkey
        preset.mode = assistHotkeyConfig.mode
        assistHotkeyConfig = preset
        assistMessage = ""
    }

    func resetAssistHotkeyToRightOption() {
        assistHotkeyRecordingCancelNonce &+= 1
        assistHotkeyConfig = HotkeyConfig(
            modifiers: [],
            key: ModifierHotkey.rightOption.rawValue,
            mode: assistHotkeyConfig.mode
        )
        assistMessage = ""
    }

    func testLLMAssist() {
        let resolved: ResolvedLLMConfig
        switch resolveDraftAssistLLM() {
        case .success(let config):
            resolved = config
        case .failure(let issue):
            assistMessage = assistConfigIssueMessage(issue)
            assistMessageKind = .error
            return
        }
        assistBusy = true
        assistMessage = L("正在测试…")
        assistMessageKind = .info
        let startedAt = Date()
        Task { [weak self] in
            guard let self else { return }
            let outcome = await self.onTestLLMAssist?(resolved)
                ?? .failure(SimpleMessageError(message: L("内部错误：测试通道不可用")))
            let elapsed = Date().timeIntervalSince(startedAt)
            self.assistBusy = false
            switch outcome {
            case .success(let output):
                self.assistMessage = LF("测试成功（耗时 %.2f 秒）。\n%@", elapsed, output)
                self.assistMessageKind = .success
            case .failure(let error):
                self.assistMessage = LF("测试失败：%@（耗时 %.2f 秒）。", error.message, elapsed)
                self.assistMessageKind = .error
            }
        }
    }

    func saveAssistSettings(onSuccess: (@MainActor () -> Void)? = nil) {
        let draft = draftAssistConfig()
        if draft.enabled && draft.trigger == .dedicatedHotkey {
            let key = draft.hotkey.key.lowercased()
            guard HotkeyService.isSupportedKey(key) else {
                assistMessage = SettingsValidationError.unsupportedHotkeyKey(draft.hotkey.key).localizedDescription
                assistMessageKind = .error
                return
            }
            guard key == "fn" || ModifierHotkey(rawValue: key) != nil || !draft.hotkey.modifiers.isEmpty else {
                assistMessage = SettingsValidationError.missingModifier(draft.hotkey.key).localizedDescription
                assistMessageKind = .error
                return
            }
            if draft.hotkey.conflicts(with: loadedConfig.hotkey) {
                assistMessage = LF("独立热键不能与主听写热键（%@）冲突，设置未保存。", loadedConfig.hotkey.displayString)
                assistMessageKind = .error
                return
            }
        }
        if draft.enabled {
            if case .failure(let issue) = resolveDraftAssistLLM() {
                assistMessage = LF("%@设置未保存。", assistConfigIssueMessage(issue))
                assistMessageKind = .error
                return
            }
        } else if draft.llmSource == .custom, !draft.llm.baseURL.isEmpty {
            if case .failure(let error) = LLMEndpoint.resolve(draft.llm.baseURL) {
                assistMessage = LF("%@设置未保存。", error.localizedDescription)
                assistMessageKind = .error
                return
            }
        }

        let shouldSyncSharedProvider = draft.llmSource != .custom && isSharedProviderDraftDirty
        let draftSharedLLM = draftLLMConfig()
        if shouldSyncSharedProvider, !draftSharedLLM.baseURL.isEmpty {
            if case .failure(let error) = LLMEndpoint.resolve(draftSharedLLM.baseURL) {
                assistMessage = LF("%@设置未保存。", error.localizedDescription)
                assistMessageKind = .error
                return
            }
        }

        assistBusy = true
        assistMessage = L("正在保存并应用改写与回复设置…")
        assistMessageKind = .info
        let assistAPIKey = assistLLMAPIKey
        let shouldTouchAssistKey = (assistAPIKey != loadedAssistAPIKey)
        let previousAssistKeyResult: Result<String, KeychainStore.KeychainReadError> = shouldTouchAssistKey
            ? loadAPIKeySlot(.llmAssist)
            : .success(loadedAssistAPIKey)
        let sharedAPIKey = llmAPIKey
        let shouldTouchSharedKey = shouldSyncSharedProvider && (sharedAPIKey != loadedLLMAPIKey)
        let previousSharedKeyResult: Result<String, KeychainStore.KeychainReadError> = shouldTouchSharedKey
            ? loadAPIKeySlot(.llmCorrection)
            : .success(loadedLLMAPIKey)
        let previousTask = lastConfigSaveTask
        let nextTask = Task { @MainActor [weak self] in
            await previousTask?.value
            guard let self else { return }
            if shouldTouchSharedKey {
                switch self.saveAPIKeySlot(sharedAPIKey, .llmCorrection) {
                case .success:
                    break
                case .failure(let error):
                    self.assistMessage = error.localizedDescription
                    self.assistMessageKind = .error
                    self.assistBusy = false
                    return
                }
            }
            if shouldTouchAssistKey {
                switch self.saveAPIKeySlot(assistAPIKey, .llmAssist) {
                case .success:
                    break
                case .failure(let error):
                    if shouldTouchSharedKey, case .success(let previousKey) = previousSharedKeyResult {
                        _ = self.saveAPIKeySlot(previousKey, .llmCorrection)
                    }
                    self.assistMessage = error.localizedDescription
                    self.assistMessageKind = .error
                    self.assistBusy = false
                    return
                }
            }
            var config = self.loadedConfig
            config.assist = draft
            if shouldSyncSharedProvider {
                config.llm.baseURL = draftSharedLLM.baseURL
                config.llm.model = draftSharedLLM.model
            }
            do {
                try await self.onSaveConfig?(config)
                let applied = config.validated()
                self.loadedConfig = applied
                self.loadedAssistAPIKey = assistAPIKey
                if shouldSyncSharedProvider {
                    self.loadedLLMAPIKey = sharedAPIKey
                    self.llmBaseURL = applied.llm.baseURL
                    self.llmModel = applied.llm.model
                }
                self.assistEnabled = applied.assist.enabled
                self.assistTrigger = applied.assist.trigger
                self.assistGenerateWithoutSelection = applied.assist.generateWithoutSelection
                self.assistMaxSelectionChars = applied.assist.maxSelectionChars
                self.assistHotkeyConfig = applied.assist.hotkey
                self.assistLLMSource = applied.assist.llmSource
                self.assistLLMBaseURL = applied.assist.llm.baseURL
                self.assistLLMModel = applied.assist.llm.model
                self.assistLLMTemperature = applied.assist.llm.temperature
                self.assistLLMMaxTokens = applied.assist.llm.maxTokens
                self.assistLLMTimeout = applied.assist.llm.timeout
                self.assistLLMStream = applied.assist.llm.stream
                self.assistLLMAllowThinking = applied.assist.llm.allowThinking
                self.assistMessage = L("改写与回复设置已保存并生效。")
                self.assistMessageKind = .success
                onSuccess?()
            } catch {
                if shouldTouchAssistKey {
                    if case .success(let previousKey) = previousAssistKeyResult {
                        _ = self.saveAPIKeySlot(previousKey, .llmAssist)
                    } else {
                        AppLog.app.error("保存改写设置失败，且无法读取保存前的改写 API Key，跳过 Keychain 回滚以避免误删")
                    }
                }
                if shouldTouchSharedKey {
                    if case .success(let previousKey) = previousSharedKeyResult {
                        _ = self.saveAPIKeySlot(previousKey, .llmCorrection)
                    } else {
                        AppLog.app.error("保存改写设置失败，且无法读取保存前的主服务商 API Key，跳过 Keychain 回滚以避免误删")
                    }
                }
                self.assistMessage = LF("保存失败：%@", error.localizedDescription)
                self.assistMessageKind = .error
            }
            self.assistBusy = false
        }
        lastConfigSaveTask = nextTask
    }

    func reportHotkeyValidationMessage(_ message: String) {
        hotkeyMessage = message
        hotkeyMessageKind = .error
    }

    func refreshLaunchAtLoginStatus() {
        let status = LaunchAtLogin.status
        launchAtLoginStatus = status
        launchAtLogin = (status == .enabled)
    }

    func refreshInputDevices(bypassCache: Bool = false) {
        availableInputDevices = AudioInputDevice.allInputDevices(bypassCache: bypassCache)
    }

    func toggleMicrophoneTest() {
        if isTestingMicrophone {
            stopMicrophoneTest()
            return
        }
        guard !isDictating else {
            generalMessage = L("正在听写中，请稍后再测试麦克风。")
            generalMessageKind = .error
            return
        }
        let service = AudioCaptureService()
        service.onLevel = { [weak self] level in
            DispatchQueue.main.async {
                guard let self, self.isTestingMicrophone else { return }
                let normalized = Float(RollingWaveformModel.normalizeLevel(level))
                // 轻量平滑：抬起快、回落慢，电平条不闪烁。
                self.microphoneTestLevel = normalized >= self.microphoneTestLevel
                    ? normalized
                    : self.microphoneTestLevel * 0.72 + normalized * 0.28
                if level >= AppConstants.silenceRMSThreshold {
                    self.micTestSilenceHintWorkItem?.cancel()
                    self.micTestSilenceHintWorkItem = nil
                    self.micTestFeedback = .heardSound
                }
            }
        }
        service.onDeviceChanged = { [weak self] in
            MainActor.assumeIsolated {
                self?.stopMicrophoneTest()
                self?.refreshInputDevices(bypassCache: true)
            }
        }
        do {
            try service.start(inputPolicy: audioInputPolicy)
            micTestService = service
            microphoneTestLevel = 0
            micTestFeedback = .listening
            isTestingMicrophone = true
            generalMessage = ""
            micTestSilenceHintWorkItem?.cancel()
            let silenceHint = DispatchWorkItem { [weak self] in
                MainActor.assumeIsolated {
                    guard let self, self.isTestingMicrophone, self.micTestFeedback == .listening else { return }
                    self.micTestFeedback = .noSoundHint
                }
            }
            micTestSilenceHintWorkItem = silenceHint
            DispatchQueue.main.asyncAfter(deadline: .now() + 3.0, execute: silenceHint)
            micTestAutoStopWorkItem?.cancel()
            let autoStop = DispatchWorkItem { [weak self] in
                MainActor.assumeIsolated {
                    guard let self, self.isTestingMicrophone else { return }
                    self.stopMicrophoneTest()
                }
            }
            micTestAutoStopWorkItem = autoStop
            DispatchQueue.main.asyncAfter(deadline: .now() + Self.micTestAutoStopSeconds, execute: autoStop)
        } catch {
            service.stop()
            generalMessage = LF("无法启动麦克风测试：%@", error.localizedDescription)
            generalMessageKind = .error
        }
    }

    func stopMicrophoneTest() {
        micTestSilenceHintWorkItem?.cancel()
        micTestSilenceHintWorkItem = nil
        micTestAutoStopWorkItem?.cancel()
        micTestAutoStopWorkItem = nil
        micTestService?.onLevel = nil
        micTestService?.onDeviceChanged = nil
        micTestService?.stop()
        micTestService = nil
        isTestingMicrophone = false
        microphoneTestLevel = 0
        micTestFeedback = .listening
    }

    func copyDiagnosticsReport() {
        guard let text = onBuildDiagnostics?() else { return }
        let pb = NSPasteboard.general
        pb.clearContents()
        pb.setString(text, forType: .string)
        diagnosticsMessage = L("已复制到剪贴板")
    }

    func relaunchApp() {
        let bundleURL = Bundle.main.bundleURL
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.createsNewApplicationInstance = true
        NSWorkspace.shared.openApplication(at: bundleURL, configuration: configuration) { _, error in
            if let error {
                AppLog.app.error("重启应用失败: \(error.localizedDescription, privacy: .public)")
                return
            }
            DispatchQueue.main.async {
                NSApp.terminate(nil)
            }
        }
    }

    private func enqueueConfigSave(
        mutate: @escaping @MainActor (inout AppConfig) -> Void,
        onSuccess: @escaping @MainActor (AppConfig) -> Void,
        onFailure: @escaping @MainActor (AppConfig, Error) -> Void
    ) {
        let previousTask = lastConfigSaveTask
        let nextTask = Task { @MainActor [weak self] in
            await previousTask?.value
            guard let self else { return }
            let baseline = self.loadedConfig
            var updated = baseline
            mutate(&updated)
            do {
                try await self.onSaveConfig?(updated)
                let applied = updated.validated()
                self.loadedConfig = applied
                onSuccess(applied)
            } catch {
                onFailure(baseline, error)
            }
        }
        lastConfigSaveTask = nextTask
    }

    // MARK: - 加载

    func load(config: AppConfig, launchAtLogin: Bool) {
        loadedConfig = config
        language = config.asr.language
        llmEnabled = config.llm.enabled
        llmBaseURL = config.llm.baseURL
        let apiKeyResult = loadAPIKeySlot(.llmCorrection)
        let assistKeyResult = loadAPIKeySlot(.llmAssist)
        llmModel = config.llm.model
        llmTemperature = config.llm.temperature
        llmMaxTokens = config.llm.maxTokens
        llmTimeout = config.llm.timeout
        llmStream = config.llm.stream
        llmTraceLog = config.llm.traceLog
        llmTraceLogPath = config.llm.traceLogPath
        assistEnabled = config.assist.enabled
        assistTrigger = config.assist.trigger
        assistGenerateWithoutSelection = config.assist.generateWithoutSelection
        assistMaxSelectionChars = config.assist.maxSelectionChars
        assistHotkeyConfig = config.assist.hotkey
        assistLLMSource = config.assist.llmSource
        assistLLMBaseURL = config.assist.llm.baseURL
        assistLLMModel = config.assist.llm.model
        assistLLMTemperature = config.assist.llm.temperature
        assistLLMMaxTokens = config.assist.llm.maxTokens
        assistLLMTimeout = config.assist.llm.timeout
        assistLLMStream = config.assist.llm.stream
        assistLLMAllowThinking = config.assist.llm.allowThinking
        hotkeyConfig = config.hotkey
        hotkeyDisplay = config.hotkey.displayString
        refreshFnConflictWarning()
        hudOpacity = config.ui.opacity
        hudPosition = config.ui.hudPosition
        readySound = config.ui.readySound
        audioInputPolicy = AudioInputPolicy(configValue: config.audio.inputDevice)
        interfaceLanguage = config.ui.interfaceLanguage
        idleUnloadMinutes = config.asr.idleUnloadMinutes
        preloadOnLaunch = config.asr.preloadOnLaunch
        self.launchAtLogin = launchAtLogin
        self.launchAtLoginStatus = LaunchAtLogin.status
        refreshInputDevices()
        syncVocabularyRows(with: config.vocabulary)

        modelMessage = ""
        recognitionMessage = ""
        assistMessage = ""
        hotkeyMessage = ""
        generalMessage = ""
        vocabularyMessage = ""

        // 读取失败（而非"从未保存过"）必须让用户看得见，否则智能校对会静默停在
        // "开着但从来没生效过"——现象只是不断 401，没有任何信号指向密钥本身。
        switch apiKeyResult {
        case .success(let key):
            llmAPIKey = key
            loadedLLMAPIKey = key
        case .failure:
            llmAPIKey = ""
            loadedLLMAPIKey = ""
            recognitionMessage = L("无法从 Keychain 读取已保存的 API Key，请重新填写并保存。")
            recognitionMessageKind = .error
        }

        switch assistKeyResult {
        case .success(let key):
            assistLLMAPIKey = key
            loadedAssistAPIKey = key
        case .failure:
            assistLLMAPIKey = ""
            loadedAssistAPIKey = ""
            if config.assist.enabled && config.assist.llmSource == .custom {
                assistMessage = L("无法从 Keychain 读取已保存的独立 API Key，请重新填写并保存。")
                assistMessageKind = .error
            }
        }
    }

    /// 已落盘配置同步回界面（供即时保存回写或菜单栏快捷切换推送使用）：
    /// 只同步已生效字段与基线 `loadedConfig`，**不**重读 Keychain、**不**清空提示文案，
    /// 也不覆盖用户在「智能校对」区尚未点击「保存并应用」的未提交草稿。
    func syncAppliedConfig(_ config: AppConfig) {
        let previous = loadedConfig
        loadedConfig = config
        language = config.asr.language
        idleUnloadMinutes = config.asr.idleUnloadMinutes
        preloadOnLaunch = config.asr.preloadOnLaunch
        hotkeyConfig = config.hotkey
        hotkeyDisplay = config.hotkey.displayString
        if previous.hotkey != config.hotkey {
            refreshFnConflictWarning()
        }
        hudOpacity = config.ui.opacity
        hudPosition = config.ui.hudPosition
        readySound = config.ui.readySound
        audioInputPolicy = AudioInputPolicy(configValue: config.audio.inputDevice)
        interfaceLanguage = config.ui.interfaceLanguage
        syncVocabularyRows(with: config.vocabulary)

        // 智能校对区为显式保存：仅当外部（如菜单栏快捷开关）确实改动了对应已落盘字段时才同步该项，
        // 避免即时保存其他设置时冲掉用户正在填写的 Base URL / API Key / 模型草稿。
        if previous.llm.enabled != config.llm.enabled {
            llmEnabled = config.llm.enabled
        }
        if previous.llm.baseURL != config.llm.baseURL {
            llmBaseURL = config.llm.baseURL
        }
        if previous.llm.model != config.llm.model {
            llmModel = config.llm.model
        }
        if previous.llm.temperature != config.llm.temperature {
            llmTemperature = config.llm.temperature
        }
        if previous.llm.maxTokens != config.llm.maxTokens {
            llmMaxTokens = config.llm.maxTokens
        }
        if previous.llm.timeout != config.llm.timeout {
            llmTimeout = config.llm.timeout
        }
        if previous.llm.stream != config.llm.stream {
            llmStream = config.llm.stream
        }
        if previous.llm.traceLog != config.llm.traceLog {
            llmTraceLog = config.llm.traceLog
        }
        if previous.llm.traceLogPath != config.llm.traceLogPath {
            llmTraceLogPath = config.llm.traceLogPath
        }

        // 改写与回复区同样为显式保存：仅当外部（如菜单栏快捷开关）确实改动已落盘字段时才同步对应字段。
        if previous.assist.enabled != config.assist.enabled {
            assistEnabled = config.assist.enabled
        }
        if previous.assist.trigger != config.assist.trigger {
            assistTrigger = config.assist.trigger
        }
        if previous.assist.generateWithoutSelection != config.assist.generateWithoutSelection {
            assistGenerateWithoutSelection = config.assist.generateWithoutSelection
        }
        if previous.assist.maxSelectionChars != config.assist.maxSelectionChars {
            assistMaxSelectionChars = config.assist.maxSelectionChars
        }
        if previous.assist.hotkey != config.assist.hotkey {
            assistHotkeyConfig = config.assist.hotkey
        }
        if previous.assist.llmSource != config.assist.llmSource {
            assistLLMSource = config.assist.llmSource
        }
        if previous.assist.llm != config.assist.llm {
            assistLLMBaseURL = config.assist.llm.baseURL
            assistLLMModel = config.assist.llm.model
            assistLLMTemperature = config.assist.llm.temperature
            assistLLMMaxTokens = config.assist.llm.maxTokens
            assistLLMTimeout = config.assist.llm.timeout
            assistLLMStream = config.assist.llm.stream
            assistLLMAllowThinking = config.assist.llm.allowThinking
        }
    }

    // MARK: - 识别 / 校对

    func testLLMCorrection() {
        let draft = draftLLMConfig()
        guard !draft.baseURL.trimmingCharacters(in: .whitespaces).isEmpty else {
            recognitionMessage = L("请先填写 Base URL。")
            recognitionMessageKind = .error
            return
        }
        if case .failure(let error) = LLMEndpoint.resolve(draft.baseURL) {
            recognitionMessage = error.localizedDescription
            recognitionMessageKind = .error
            return
        }
        guard !draft.model.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            recognitionMessage = L("请填写模型名称。")
            recognitionMessageKind = .error
            return
        }
        let trimmedKey = llmAPIKey.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmedKey.isEmpty, !LLMEndpoint.allowsEmptyAPIKey(for: draft.baseURL) {
            recognitionMessage = L("请填写 API Key（本机 localhost 服务可留空）。")
            recognitionMessageKind = .error
            return
        }
        recognitionBusy = true
        recognitionMessage = L("正在测试校对…")
        recognitionMessageKind = .info
        let apiKey = llmAPIKey
        let startedAt = Date()
        Task { [weak self] in
            guard let self else { return }
            let outcome = await self.onTestLLMCorrection?(draft, apiKey)
                ?? .failure(SimpleMessageError(message: L("内部错误：测试通道不可用")))
            let elapsed = Date().timeIntervalSince(startedAt)
            self.recognitionBusy = false
            // 成功/失败严格以是否抛出异常为准，不用"文本是否发生变化"猜测，
            // 避免把网络不通与"模型认为无需修改"混为一谈。
            switch outcome {
            case .success(let result):
                var message = LF(
                    "校对测试成功：模型正常响应（耗时 %.2f 秒）。返回结果：%@",
                    elapsed, result.text
                )
                switch result.thinkingParameter {
                case .sent:
                    message += " " + L("已关闭深度思考。")
                case .rejectedThenOmitted:
                    message += " " + L("该服务不支持关闭深度思考的参数，已自动改用普通请求。")
                case .omittedByCache:
                    break // 测试总是重新探测，不会出现
                }
                self.recognitionMessage = message
                self.recognitionMessageKind = .success
            case .failure(let error):
                self.recognitionMessage = LF(
                    "校对测试失败：%@（耗时 %.2f 秒）。",
                    error.message, elapsed
                )
                self.recognitionMessageKind = .error
            }
        }
    }

    func saveRecognitionSettings(onSuccess: (@MainActor () -> Void)? = nil) {
        let draftLLM = draftLLMConfig()
        if draftLLM.enabled || !draftLLM.baseURL.isEmpty {
            if case .failure(let error) = LLMEndpoint.resolve(draftLLM.baseURL) {
                recognitionMessage = LF("%@设置未保存。", error.localizedDescription)
                recognitionMessageKind = .error
                return
            }
        }
        let targetLanguage = language
        recognitionBusy = true
        recognitionMessage = L("正在保存并应用设置…")
        recognitionMessageKind = .info
        let apiKey = llmAPIKey
        let previousAPIKeyResult = loadAPIKeySlot(.llmCorrection)
        let previousTask = lastConfigSaveTask
        let nextTask = Task { @MainActor [weak self] in
            await previousTask?.value
            guard let self else { return }
            // 先写 Keychain、检查明确错误类型（区分签名变更 ACL 冲突与常规失败）。
            switch self.saveAPIKeySlot(apiKey, .llmCorrection) {
            case .success:
                break
            case .failure(let error):
                self.recognitionMessage = error.localizedDescription
                self.recognitionMessageKind = .error
                self.recognitionBusy = false
                return
            }
            var config = self.loadedConfig
            config.asr.language = targetLanguage
            config.llm = draftLLM
            do {
                try await self.onSaveConfig?(config)
                let applied = config.validated()
                self.loadedConfig = applied
                self.loadedLLMAPIKey = apiKey
                self.llmBaseURL = applied.llm.baseURL
                self.llmModel = applied.llm.model
                self.llmTemperature = applied.llm.temperature
                self.llmMaxTokens = applied.llm.maxTokens
                self.llmTimeout = applied.llm.timeout
                self.llmStream = applied.llm.stream
                self.llmTraceLog = applied.llm.traceLog
                self.llmTraceLogPath = applied.llm.traceLogPath
                self.recognitionMessage = L("设置已保存并生效。")
                self.recognitionMessageKind = .success
                onSuccess?()
            } catch {
                // YAML 写入失败：尽力把 Keychain 回滚到保存前的值，避免两者状态不一致——
                // 但只在保存前那次读取本身就成功时才回滚。若那次读取也失败了，"回滚"会
                // 把用户原本真实存在的 key 用一个空字符串覆盖掉，这是比"回滚失败"更糟的
                // 数据丢失，宁可跳过回滚、把新写入的 key 留在 Keychain 里。
                if case .success(let previousAPIKey) = previousAPIKeyResult {
                    _ = self.saveAPIKeySlot(previousAPIKey, .llmCorrection)
                } else {
                    AppLog.app.error("保存识别设置失败，且无法读取保存前的 API Key，跳过 Keychain 回滚以避免误删")
                }
                self.recognitionMessage = LF("保存失败：%@", error.localizedDescription)
                self.recognitionMessageKind = .error
            }
            self.recognitionBusy = false
        }
        lastConfigSaveTask = nextTask
    }

    private func draftLLMConfig() -> LLMConfig {
        LLMConfig(
            enabled: llmEnabled,
            baseURL: llmBaseURL.trimmingCharacters(in: .whitespacesAndNewlines),
            model: llmModel.trimmingCharacters(in: .whitespacesAndNewlines),
            temperature: llmTemperature,
            maxTokens: min(8192, max(64, llmMaxTokens)),
            timeout: llmTimeout,
            stream: llmStream,
            traceLog: llmTraceLog,
            traceLogPath: llmTraceLogPath.trimmingCharacters(in: .whitespacesAndNewlines)
        )
    }

    func revealTraceLog() {
        onRevealTraceLog?(llmTraceLogPath)
    }

    func clearTraceLog() {
        let path = llmTraceLogPath
        Task { [weak self] in
            guard let self else { return }
            await self.onClearTraceLog?(path)
            self.recognitionMessage = L("已清空本机校对日志。")
            self.recognitionMessageKind = .info
        }
    }

    func startModelDownload() {
        modelActionBusy = true
        onStartModelDownload?()
    }

    func cancelModelDownload() {
        onCancelModelDownload?()
    }

    func reloadModel() {
        modelActionBusy = true
        onReloadModel?()
    }

    // MARK: - 热键

    /// 重新探测系统「按下🌐键」的设置。用户很可能刚去系统设置改完切回来。
    func refreshFnConflictWarning() {
        fnConflictWarning = SystemKeyboardSettings.fnConflictWarning(for: hotkeyConfig)
        secureInputWarning = SecureInput.currentWarning(for: hotkeyConfig)
    }

    /// 录制器捕获到新热键后调用：校验、落盘、更新显示。
    /// - Parameter successMessage: 保存成功后的提示文案；nil 表示用默认的"热键已更新为…"。
    func applyHotkey(_ config: HotkeyConfig, successMessage: String? = nil) {
        let key = config.key.lowercased()
        guard HotkeyService.isSupportedKey(key) else {
            hotkeyMessage = SettingsValidationError.unsupportedHotkeyKey(config.key).localizedDescription
            hotkeyMessageKind = .error
            _ = onSuspendHotkey?(false)
            return
        }
        // 非 fn 主键必须至少带一个修饰键：录制器（HotkeyRecorderView）已经拦过一次，
        // 这里是配置落盘前的第二道防线（例如未来其他入口直接调用 applyHotkey）。
        guard key == "fn" || ModifierHotkey(rawValue: key) != nil || !config.modifiers.isEmpty else {
            hotkeyMessage = SettingsValidationError.missingModifier(config.key).localizedDescription
            hotkeyMessageKind = .error
            _ = onSuspendHotkey?(false)
            return
        }
        if loadedConfig.assist.enabled && loadedConfig.assist.trigger == .dedicatedHotkey
            && config.conflicts(with: loadedConfig.assist.hotkey) {
            hotkeyMessage = LF("主热键不能与独立热键（%@）冲突。", loadedConfig.assist.hotkey.displayString)
            hotkeyMessageKind = .error
            _ = onSuspendHotkey?(false)
            return
        }
        hotkeyConfig = config
        hotkeyDisplay = config.displayString
        refreshFnConflictWarning()
        enqueueConfigSave(
            mutate: { $0.hotkey = config },
            onSuccess: { [weak self] _ in
                guard let self else { return }
                // 若录到与当前相同的按键，applyConfig 不会重建 tap，须在此兜底恢复监听。
                _ = self.onSuspendHotkey?(false)
                let base = successMessage ?? LF("热键已更新为 %@。", config.displayString)
                if let conflict = Self.hotkeyConflictNote(for: config) {
                    self.hotkeyMessage = base + "\n" + conflict
                    self.hotkeyMessageKind = .info
                } else {
                    self.hotkeyMessage = base
                    self.hotkeyMessageKind = .success
                }
            },
            onFailure: { [weak self] baseline, error in
                guard let self else { return }
                // 保存失败（例如正在听写中）必须把界面回退到真实生效的值，否则 Picker /
                // 录制框会显示一个其实没有生效的设置。
                self.hotkeyConfig = baseline.hotkey
                self.hotkeyDisplay = baseline.hotkey.displayString
                self.refreshFnConflictWarning()
                self.hotkeyMessage = LF("保存失败：%@", error.localizedDescription)
                self.hotkeyMessageKind = .error
                _ = self.onSuspendHotkey?(false)
            }
        )
    }

    /// 按键录制器捕获到新组合后调用。
    ///
    /// 录制器只知道"按了哪个键"，它构造的 `HotkeyConfig` 里 `mode` 一定是默认值。
    /// 如果直接落盘，用户每重新录一次热键就会被悄悄拽回「按住说话」——触发方式是一项
    /// 独立的选择，不该被"换个键"这个动作连坐重置。这里显式沿用当前的 mode。
    func applyRecordedHotkey(_ recorded: HotkeyConfig) {
        applyHotkey(HotkeyConfig(modifiers: recorded.modifiers, key: recorded.key, mode: hotkeyConfig.mode))
    }

    /// 切换按住 / 按一次 的触发方式。复用 `applyHotkey` 的校验与落盘路径。
    func applyHotkeyMode(_ mode: HotkeyMode) {
        guard mode != hotkeyConfig.mode else { return }
        hotkeyRecordingCancelNonce &+= 1
        var updated = hotkeyConfig
        updated.mode = mode
        applyHotkey(updated, successMessage: LF("触发方式已改为「%@」。", mode.displayName))
    }

    func resetHotkeyToFn() {
        hotkeyRecordingCancelNonce &+= 1
        applyHotkey(HotkeyConfig(modifiers: [], key: "fn", mode: hotkeyConfig.mode))
    }

    /// 外接键盘没有 Fn 时的推荐选择：单击右 ⌘。
    func resetHotkeyToRightCommand() {
        hotkeyRecordingCancelNonce &+= 1
        applyHotkey(HotkeyConfig(modifiers: [], key: ModifierHotkey.rightCommand.rawValue, mode: hotkeyConfig.mode))
    }

    /// 录制开始：挂起全局热键监听，避免录制时按 Fn 当场触发录音。
    /// 若当前有进行中的听写，挂起请求会被拒绝——调用方需据此不要进入录制态，
    /// 否则听写内容会被静默销毁。
    /// - Returns: 是否已成功进入录制态。
    @discardableResult
    func beginHotkeyRecording() -> Bool {
        guard onSuspendHotkey?(true) == true else {
            hotkeyMessage = L("正在听写中，请稍后再录制热键。")
            hotkeyMessageKind = .error
            return false
        }
        hotkeyMessage = L("正在录制：按下想要的快捷键（Esc 取消，Delete 恢复默认）。")
        hotkeyMessageKind = .info
        return true
    }

    /// 录制取消：恢复原热键监听。
    func cancelHotkeyRecording() {
        _ = onSuspendHotkey?(false)
        hotkeyMessage = ""
    }

    // MARK: - 通用

    func hudOpacityPreview(_ value: Double) {
        hudOpacity = value
        onPreviewHUDOpacity?(value)
    }

    func commitHUDOpacity() {
        let target = hudOpacity
        enqueueConfigSave(
            mutate: { $0.ui.opacity = target },
            onSuccess: { [weak self] _ in
                self?.generalMessage = ""
            },
            onFailure: { [weak self] baseline, error in
                guard let self else { return }
                // 不静默吞掉异常（AGENTS.md）：失败回滚 UI 与 HUD 预览，避免显示未生效的值。
                self.hudOpacity = baseline.ui.opacity
                self.onPreviewHUDOpacity?(baseline.ui.opacity)
                self.generalMessage = LF("HUD 透明度保存失败：%@", error.localizedDescription)
                self.generalMessageKind = .error
            }
        )
    }

    /// 常见系统 / 通用编辑组合快捷键冲突提醒（仅提示不禁止，对齐 Windows `HotkeyRecording.ConflictNote`）。
    static func hotkeyConflictNote(for config: HotkeyConfig) -> String? {
        let mods = Set(config.modifiers.map { $0.lowercased() })
        let key = config.key.lowercased()
        let cmdConflicts: Set<String> = ["c", "v", "x", "z", "a", "s", "q", "w", "tab", "space"]
        if mods == ["cmd"], cmdConflicts.contains(key) {
            return LF("注意：%@ 是系统或通用编辑的常用快捷键，设为听写热键后它在其他应用里将被拦截。建议换一个不常用的组合。", config.displayString)
        }
        return nil
    }

    func commitReadySound() {
        let target = readySound
        enqueueConfigSave(
            mutate: { $0.ui.readySound = target },
            onSuccess: { [weak self] _ in
                self?.generalMessage = ""
            },
            onFailure: { [weak self] baseline, error in
                guard let self else { return }
                self.readySound = baseline.ui.readySound
                self.generalMessage = LF("就绪提示音保存失败：%@", error.localizedDescription)
                self.generalMessageKind = .error
            }
        )
    }

    func commitHUDPosition() {
        let target = hudPosition
        onPreviewHUDPosition?(target)
        enqueueConfigSave(
            mutate: { $0.ui.hudPosition = target },
            onSuccess: { [weak self] _ in
                self?.generalMessage = ""
            },
            onFailure: { [weak self] baseline, error in
                guard let self else { return }
                // 保存失败要把界面退回真实生效的值，并撤销浮窗位置预览。
                self.hudPosition = baseline.ui.hudPosition
                self.onPreviewHUDPosition?(baseline.ui.hudPosition)
                self.generalMessage = LF("浮窗位置保存失败：%@", error.localizedDescription)
                self.generalMessageKind = .error
            }
        )
    }

    /// 麦克风选择即时保存；保存会重建控制器，下一次录音生效。
    func commitAudioInputPolicy() {
        if isTestingMicrophone {
            stopMicrophoneTest()
        }
        let target = audioInputPolicy
        enqueueConfigSave(
            mutate: { $0.audio.inputDevice = target.configValue },
            onSuccess: { [weak self] _ in
                self?.generalMessage = ""
            },
            onFailure: { [weak self] baseline, error in
                guard let self else { return }
                self.audioInputPolicy = AudioInputPolicy(configValue: baseline.audio.inputDevice)
                self.generalMessage = LF("麦克风设置保存失败：%@", error.localizedDescription)
                self.generalMessageKind = .error
            }
        )
    }

    func commitLanguage() {
        let target = language
        guard target != loadedConfig.asr.language else { return }
        enqueueConfigSave(
            mutate: { $0.asr.language = target },
            onSuccess: { [weak self] _ in
                self?.modelMessage = ""
            },
            onFailure: { [weak self] baseline, error in
                guard let self else { return }
                self.language = baseline.asr.language
                self.modelMessage = LF("识别语言保存失败：%@", error.localizedDescription)
                self.modelMessageKind = .error
            }
        )
    }

    func commitPreloadOnLaunch() {
        let target = preloadOnLaunch
        guard target != loadedConfig.asr.preloadOnLaunch else { return }
        enqueueConfigSave(
            mutate: { $0.asr.preloadOnLaunch = target },
            onSuccess: { [weak self] _ in
                self?.modelMessage = ""
            },
            onFailure: { [weak self] baseline, error in
                guard let self else { return }
                self.preloadOnLaunch = baseline.asr.preloadOnLaunch
                self.modelMessage = LF("启动预加载设置保存失败：%@", error.localizedDescription)
                self.modelMessageKind = .error
            }
        )
    }

    func commitIdleUnloadMinutes() {
        let target = idleUnloadMinutes
        guard target != loadedConfig.asr.idleUnloadMinutes else { return }
        enqueueConfigSave(
            mutate: { $0.asr.idleUnloadMinutes = target },
            onSuccess: { [weak self] _ in
                self?.modelMessage = ""
            },
            onFailure: { [weak self] baseline, error in
                guard let self else { return }
                self.idleUnloadMinutes = baseline.asr.idleUnloadMinutes
                self.modelMessage = LF("空闲卸载时长保存失败：%@", error.localizedDescription)
                self.modelMessageKind = .error
            }
        )
    }

    /// 提交界面语言。落盘并刷新下次启动镜像，但不突变当前进程的 `L10n.current`（避免未重启前
    /// 设置窗、状态栏与重启按钮出现中英混排）；若目标语言与当前运行语言不同则展示「立即重启」入口。
    func commitInterfaceLanguage() {
        let target = interfaceLanguage
        enqueueConfigSave(
            mutate: { $0.ui.interfaceLanguage = target },
            onSuccess: { [weak self] _ in
                guard let self else { return }
                let needsRestart = target != L10n.current
                self.needsRestartForLanguage = needsRestart
                self.generalMessage = needsRestart
                    ? L("界面语言已保存。请重启 VoiceTyper 使全部界面文本生效。")
                    : L("设置已保存并生效。")
                self.generalMessageKind = .success
            },
            onFailure: { [weak self] baseline, error in
                guard let self else { return }
                self.interfaceLanguage = baseline.ui.interfaceLanguage
                self.generalMessage = LF("界面语言保存失败：%@", error.localizedDescription)
                self.generalMessageKind = .error
            }
        )
    }

    // MARK: - 词汇

    /// 配置回灌到草稿。自己刚保存的结果回灌时不重建行：保留空白新行、行身份与表格选中状态。
    func syncVocabularyRows(with vocabulary: VocabularyConfig) {
        vocabularyBias = vocabulary.bias
        if draftVocabularyConfig() != vocabulary {
            vocabularyRows = vocabulary.entries.map(VocabularyRow.init(entry:))
        }
    }

    /// 草稿 → 校验后的配置（与落盘时的规整一致，用来判断「有没有变」）。
    func draftVocabularyConfig() -> VocabularyConfig {
        VocabularyConfig(bias: vocabularyBias, entries: vocabularyRows.map(\.entry)).validated(logging: false)
    }

    /// 「试一试替换」：只演示替换层与上屏格式化，离线、即时。
    var vocabularyTrialOutput: String {
        OutputFormatter.formatForOutput(vocabularyTrialInput, vocabulary: VocabularyReplacer(draftVocabularyConfig()))
    }

    func status(for row: VocabularyRow) -> VocabularyRowStatus {
        VocabularyRowStatus.make(for: row, report: vocabularyReport, bias: loadedConfig.vocabulary.bias)
    }

    var canAddVocabularyRow: Bool { vocabularyRows.count < VocabularyConfig.maxEntries }

    @discardableResult
    func addVocabularyRow() -> UUID? {
        guard canAddVocabularyRow else {
            vocabularyMessage = LF("最多 %d 条词汇。", VocabularyConfig.maxEntries)
            vocabularyMessageKind = .error
            return nil
        }
        let row = VocabularyRow()
        vocabularyRows.append(row)
        return row.id
    }

    func removeVocabularyRows(_ ids: Set<VocabularyRow.ID>) {
        guard !ids.isEmpty else { return }
        vocabularyRows.removeAll { ids.contains($0.id) }
        commitVocabulary()
    }

    /// 「从最近结果添加」：`heard` 是用户在识别结果里选中的、被认错的片段，`term` 是正确写法。
    /// 已有同名词条时把片段并入它的 aliases（`validated()` 会合并）。
    func addVocabularyFromHistory(term: String, heard: String) {
        let term = term.trimmingCharacters(in: .whitespacesAndNewlines)
        let heard = heard.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !term.isEmpty else { return }
        let alias = heard.lowercased() == term.lowercased() ? "" : heard
        if let index = vocabularyRows.firstIndex(where: {
            $0.term.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() == term.lowercased()
        }) {
            if !alias.isEmpty {
                let existing = vocabularyRows[index].aliasesText.trimmingCharacters(in: .whitespaces)
                vocabularyRows[index].aliasesText = existing.isEmpty ? alias : existing + L("，") + alias
            }
        } else {
            guard addVocabularyRow() != nil else { return }
            vocabularyRows[vocabularyRows.count - 1] = VocabularyRow(
                id: vocabularyRows[vocabularyRows.count - 1].id, term: term, aliasesText: alias
            )
        }
        commitVocabulary()
    }

    func recentResults() -> [DictationHistory.Entry] {
        historyEntriesProvider?() ?? []
    }

    var filteredVocabularyRows: [VocabularyRow] {
        let q = vocabularySearchQuery.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !q.isEmpty else { return vocabularyRows }
        return vocabularyRows.filter { row in
            row.term.lowercased().contains(q) || row.aliasesText.lowercased().contains(q)
        }
    }

    /// 导出词汇表为纯文本（每行 `写法` 或 `写法, 听起来像1, 听起来像2`）。
    func exportVocabularyText() -> String {
        vocabularyRows
            .map(\.entry)
            .filter { !$0.term.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
            .map { entry in
                if entry.aliases.isEmpty {
                    return entry.term
                }
                return ([entry.term] + entry.aliases).joined(separator: ", ")
            }
            .joined(separator: "\n")
    }

    /// 从纯文本/CSV 导入词汇（支持逗号、全角逗号、顿号、制表符分列，忽略空行与 `#` 注释行）。
    @discardableResult
    func importVocabulary(fromText text: String) -> (added: Int, merged: Int, skipped: Int) {
        var added = 0
        var merged = 0
        var skipped = 0
        let lines = text.components(separatedBy: .newlines)
        for rawLine in lines {
            let line = rawLine.trimmingCharacters(in: .whitespacesAndNewlines)
            if line.isEmpty || line.hasPrefix("#") { continue }
            let parts = line
                .split(whereSeparator: { ",，、\t".contains($0) })
                .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
                .filter { !$0.isEmpty }
            guard let term = parts.first else { continue }
            let newAliases = Array(parts.dropFirst()).filter { $0.lowercased() != term.lowercased() }

            if let existingIndex = vocabularyRows.firstIndex(where: {
                $0.term.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() == term.lowercased()
            }) {
                if !newAliases.isEmpty {
                    let current = vocabularyRows[existingIndex].entry.aliases
                    var combined = current
                    for alias in newAliases where !combined.contains(where: { $0.lowercased() == alias.lowercased() }) {
                        combined.append(alias)
                    }
                    vocabularyRows[existingIndex].aliasesText = combined.joined(separator: L("，"))
                    merged += 1
                } else {
                    skipped += 1
                }
            } else if canAddVocabularyRow {
                vocabularyRows.append(VocabularyRow(term: term, aliasesText: newAliases.joined(separator: L("，"))))
                added += 1
            } else {
                skipped += 1
            }
        }
        let summaryMessage = (added > 0 || merged > 0)
            ? LF("已导入 %d 条新增、%d 条合并。", added, merged)
            : L("未发现可导入的新词汇。")
        let summaryKind: SettingsMessageKind = (added > 0 || merged > 0) ? .success : .info
        commitVocabulary(preserveMessage: added > 0 || merged > 0)
        vocabularyMessage = summaryMessage
        vocabularyMessageKind = summaryKind
        return (added, merged, skipped)
    }

    /// 编辑结束（回车、离开输入框、增删行、改强度）时调用：有变化才落盘。保存会重建控制器，下一次听写生效。
    func commitVocabulary(preserveMessage: Bool = false) {
        let draft = draftVocabularyConfig()
        guard draft != loadedConfig.vocabulary else { return }
        enqueueConfigSave(
            mutate: { $0.vocabulary = draft },
            onSuccess: { [weak self] _ in
                if !preserveMessage {
                    self?.vocabularyMessage = ""
                }
            },
            onFailure: { [weak self] baseline, error in
                guard let self else { return }
                // 保存失败（例如正在听写）：界面退回真实生效的值，不显示一个没生效的词汇表。
                self.vocabularyBias = baseline.vocabulary.bias
                self.vocabularyRows = baseline.vocabulary.entries.map(VocabularyRow.init(entry:))
                self.vocabularyMessage = LF("词汇保存失败：%@", error.localizedDescription)
                self.vocabularyMessageKind = .error
            }
        )
    }

    func setLaunchAtLogin(_ enabled: Bool) {
        launchAtLogin = enabled
        onToggleLaunchAtLogin?(enabled)
    }
}
