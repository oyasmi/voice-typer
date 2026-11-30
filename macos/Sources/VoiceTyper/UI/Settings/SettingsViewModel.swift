import Foundation
import SwiftUI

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

/// 「词汇」页表格的一行草稿（VOC-9）。`aliasesText` 是逗号分隔的「听起来像」。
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

/// 「词汇」页状态列的显示（VOC-9）。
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
    /// 下载进度详情（已下载 / 总量 · 速度 · 剩余，R8-C5）；速度数据不足时只有前半段。
    var downloadDetail: String?
    /// 更新后重新授权引导横幅（R8-H1）；无需提示为 nil。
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
    var llmTimeout = 5.0
    var llmTraceLog = false
    var llmTraceLogPath = ""
    var recognitionMessage = ""
    var recognitionMessageKind: SettingsMessageKind = .info
    var recognitionBusy = false

    // MARK: 热键（捕获即保存）
    var hotkeyConfig = HotkeyConfig()
    var hotkeyMessage = ""
    var hotkeyMessageKind: SettingsMessageKind = .info
    /// Fn 与系统「按下🌐键」行为冲突时的提示文案；无冲突为 nil。
    /// 只在打开设置窗口与用户主动重新检测时刷新——`SystemKeyboardSettings` 每次查询都会
    /// 丢弃偏好缓存，不适合放在每秒会跑很多次的同步路径上。
    var fnConflictWarning: String?
    /// 其他应用开启了「安全输入」、组合键热键暂时收不到时的说明（R8-B2）；否则为 nil。
    /// 与 `fnConflictWarning` 同时机刷新：打开设置窗口与用户点「重新检测」。
    var secureInputWarning: String?

    // MARK: 通用 / 识别引擎
    var launchAtLogin = false
    var hudOpacity = 0.85
    var hudPosition: HUDPosition = .bottomCenter
    var idleUnloadMinutes = 0
    var preloadOnLaunch = true
    var interfaceLanguage: AppLanguage = .zh
    var audioInputPolicy: AudioInputPolicy = .automatic
    var generalMessage = ""
    var generalMessageKind: SettingsMessageKind = .info

    // MARK: 词汇（编辑后即时保存，VOC-9）
    var vocabularyBias: VocabularyBias = .standard
    var vocabularyRows: [VocabularyRow] = []
    /// 引擎的编译报告；模型未加载过为 nil，状态列显示「—」。
    var vocabularyReport: HotwordCompileReport?
    /// 听写进行中：词汇编辑会重建控制器，`applyConfig` 会拒绝，界面直接禁用。
    var isDictating = false
    var vocabularyTrialInput = ""
    var vocabularyMessage = ""
    var vocabularyMessageKind: SettingsMessageKind = .info

    // MARK: 注入的回调
    var onRequestPermission: ((PermissionKind) -> Void)?
    var onOpenSystemSettings: ((PermissionKind) -> Void)?
    var onRetryReadinessCheck: (() -> Void)?
    var onSaveConfig: ((AppConfig) async throws -> Void)?
    /// 返回值：暂停/恢复请求是否被接受。暂停请求在有进行中的听写时会被拒绝（R2-04）。
    var onSuspendHotkey: ((Bool) -> Bool)?
    var onPreviewHUDOpacity: ((Double) -> Void)?
    var onToggleLaunchAtLogin: ((Bool) -> Void)?
    var onOpenKeyboardSettings: (() -> Void)?
    var onStartModelDownload: (() -> Void)?
    var onCancelModelDownload: (() -> Void)?
    var onReloadModel: (() -> Void)?
    var onTestLLMCorrection: ((LLMConfig, String) async -> Result<LLMCorrector.TestResult, SimpleMessageError>)?
    /// 在访达中显示当前解析的校对诊断日志路径（TRACE-1）。
    var onRevealTraceLog: ((String) -> Void)?
    /// 清空当前解析的校对诊断日志及备份（TRACE-1）。
    var onClearTraceLog: ((String) async -> Void)?
    /// 「从最近结果添加」读取最近的听写结果（只在内存，R8-A2）。
    var historyEntriesProvider: (() -> [DictationHistory.Entry])?

    /// 已落盘的基线配置。即时保存（热键/透明度）以它为基准，避免带上未保存的识别草稿。
    private(set) var loadedConfig = AppConfig()

    // MARK: - 加载

    func load(config: AppConfig, launchAtLogin: Bool) {
        loadedConfig = config
        language = config.asr.language
        llmEnabled = config.llm.enabled
        llmBaseURL = config.llm.baseURL
        let apiKeyResult = KeychainStore.loadLLMAPIKeyResult()
        llmModel = config.llm.model
        llmTemperature = config.llm.temperature
        llmTimeout = config.llm.timeout
        llmTraceLog = config.llm.traceLog
        llmTraceLogPath = config.llm.traceLogPath
        hotkeyConfig = config.hotkey
        hotkeyDisplay = config.hotkey.displayString
        refreshFnConflictWarning()
        hudOpacity = config.ui.opacity
        hudPosition = config.ui.hudPosition
        audioInputPolicy = AudioInputPolicy(configValue: config.audio.inputDevice)
        interfaceLanguage = config.ui.interfaceLanguage
        idleUnloadMinutes = config.asr.idleUnloadMinutes
        preloadOnLaunch = config.asr.preloadOnLaunch
        self.launchAtLogin = launchAtLogin
        syncVocabularyRows(with: config.vocabulary)

        modelMessage = ""
        recognitionMessage = ""
        hotkeyMessage = ""
        generalMessage = ""
        vocabularyMessage = ""

        // 读取失败（而非"从未保存过"）必须让用户看得见，否则智能校对会静默停在
        // "开着但从来没生效过"——现象只是不断 401，没有任何信号指向密钥本身（R4-06）。
        switch apiKeyResult {
        case .success(let key):
            llmAPIKey = key
        case .failure:
            llmAPIKey = ""
            recognitionMessage = L("无法从 Keychain 读取已保存的 API Key，请重新填写并保存。")
            recognitionMessageKind = .error
        }
    }

    /// 已落盘配置同步回界面（供即时保存回写或菜单栏快捷切换推送使用，S-4）：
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
        if previous.llm.timeout != config.llm.timeout {
            llmTimeout = config.llm.timeout
        }
        if previous.llm.traceLog != config.llm.traceLog {
            llmTraceLog = config.llm.traceLog
        }
        if previous.llm.traceLogPath != config.llm.traceLogPath {
            llmTraceLogPath = config.llm.traceLogPath
        }
    }

    // MARK: - 识别 / 校对

    func testLLMCorrection() {
        let draft = draftLLMConfig()
        guard draft.enabled, !draft.baseURL.trimmingCharacters(in: .whitespaces).isEmpty else {
            recognitionMessage = L("请先启用智能校对并填写 Base URL。")
            recognitionMessageKind = .error
            return
        }
        if case .failure(let error) = LLMEndpoint.resolve(draft.baseURL) {
            recognitionMessage = error.localizedDescription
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
            // 成功/失败严格以是否抛出异常为准，不再用"文本是否发生变化"猜测——网络不通
            // 与"模型认为无需修改"此前会被误判成同一个结果，用户拿不到真实原因（R3-13）。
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

    func saveRecognitionSettings() {
        let draftLLM = draftLLMConfig()
        if draftLLM.enabled, case .failure(let error) = LLMEndpoint.resolve(draftLLM.baseURL) {
            recognitionMessage = LF("%@设置未保存。", error.localizedDescription)
            recognitionMessageKind = .error
            return
        }
        var config = loadedConfig
        config.asr.language = language
        config.llm = draftLLM
        recognitionBusy = true
        recognitionMessage = L("正在保存并应用设置…")
        recognitionMessageKind = .info
        let apiKey = llmAPIKey
        let previousAPIKeyResult = KeychainStore.loadLLMAPIKeyResult()
        Task { [weak self] in
            guard let self else { return }
            // 先写 Keychain、检查返回值（原先被丢弃）：写失败必须中止，
            // 否则界面显示"已保存"而校对永远 401（F-13）。
            guard KeychainStore.saveLLMAPIKey(apiKey) else {
                self.recognitionMessage = L("API Key 写入 Keychain 失败，设置未保存。")
                self.recognitionMessageKind = .error
                self.recognitionBusy = false
                return
            }
            do {
                try await self.onSaveConfig?(config)
                let applied = config.validated()
                self.loadedConfig = applied
                self.llmTemperature = applied.llm.temperature
                self.llmTimeout = applied.llm.timeout
                self.llmTraceLog = applied.llm.traceLog
                self.llmTraceLogPath = applied.llm.traceLogPath
                self.recognitionMessage = L("设置已保存并生效。")
                self.recognitionMessageKind = .success
            } catch {
                // YAML 写入失败：尽力把 Keychain 回滚到保存前的值，避免两者状态不一致——
                // 但只在保存前那次读取本身就成功时才回滚。若那次读取也失败了，"回滚"会
                // 把用户原本真实存在的 key 用一个空字符串覆盖掉，这是比"回滚失败"更糟的
                // 数据丢失，宁可跳过回滚、把新写入的 key 留在 Keychain 里（R4-06）。
                if case .success(let previousAPIKey) = previousAPIKeyResult {
                    _ = KeychainStore.saveLLMAPIKey(previousAPIKey)
                } else {
                    AppLog.app.error("保存识别设置失败，且无法读取保存前的 API Key，跳过 Keychain 回滚以避免误删")
                }
                self.recognitionMessage = LF("保存失败：%@", error.localizedDescription)
                self.recognitionMessageKind = .error
            }
            self.recognitionBusy = false
        }
    }

    private func draftLLMConfig() -> LLMConfig {
        LLMConfig(
            enabled: llmEnabled,
            baseURL: llmBaseURL.trimmingCharacters(in: .whitespacesAndNewlines),
            model: llmModel.trimmingCharacters(in: .whitespacesAndNewlines),
            temperature: llmTemperature,
            maxTokens: loadedConfig.llm.maxTokens,
            timeout: llmTimeout,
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
            return
        }
        // 非 fn 主键必须至少带一个修饰键：录制器（HotkeyRecorderView）已经拦过一次，
        // 这里是配置落盘前的第二道防线（例如未来其他入口直接调用 applyHotkey）（R3-05）。
        guard key == "fn" || ModifierHotkey(rawValue: key) != nil || !config.modifiers.isEmpty else {
            hotkeyMessage = SettingsValidationError.missingModifier(config.key).localizedDescription
            hotkeyMessageKind = .error
            return
        }
        let previousConfig = hotkeyConfig
        hotkeyConfig = config
        hotkeyDisplay = config.displayString
        refreshFnConflictWarning()
        var updated = loadedConfig
        updated.hotkey = config
        Task { [weak self] in
            guard let self else { return }
            do {
                // 保存会重建并重启控制器（即从录制态恢复热键监听）。
                try await self.onSaveConfig?(updated)
                self.loadedConfig = updated
                self.hotkeyMessage = successMessage ?? LF("热键已更新为 %@。", config.displayString)
                self.hotkeyMessageKind = .success
            } catch {
                // 保存失败（例如正在听写中）必须把界面回退到真实生效的值，否则 Picker /
                // 录制框会显示一个其实没有生效的设置。
                self.hotkeyConfig = previousConfig
                self.hotkeyDisplay = previousConfig.displayString
                self.refreshFnConflictWarning()
                self.hotkeyMessage = LF("保存失败：%@", error.localizedDescription)
                self.hotkeyMessageKind = .error
                _ = self.onSuspendHotkey?(false)
            }
        }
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
    /// 否则听写内容会被静默销毁（R2-04）。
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
        var updated = loadedConfig
        let previous = loadedConfig.ui.opacity
        updated.ui.opacity = hudOpacity
        Task { [weak self] in
            guard let self else { return }
            do {
                try await self.onSaveConfig?(updated)
                self.loadedConfig = updated.validated()
                self.generalMessage = ""
            } catch {
                // 不静默吞掉异常（AGENTS.md）：失败回滚 UI 与 HUD 预览，避免显示未生效的值。
                self.hudOpacity = previous
                self.onPreviewHUDOpacity?(previous)
                self.generalMessage = LF("HUD 透明度保存失败：%@", error.localizedDescription)
                self.generalMessageKind = .error
            }
        }
    }

    func commitHUDPosition() {
        var updated = loadedConfig
        updated.ui.hudPosition = hudPosition
        let previous = loadedConfig.ui.hudPosition
        Task { [weak self] in
            guard let self else { return }
            do {
                try await self.onSaveConfig?(updated)
                self.loadedConfig = updated
                self.generalMessage = ""
            } catch {
                // 保存失败要把界面退回真实生效的值，否则 Picker 会显示一个没生效的设置。
                self.hudPosition = previous
                self.generalMessage = LF("浮窗位置保存失败：%@", error.localizedDescription)
                self.generalMessageKind = .error
            }
        }
    }

    /// 麦克风选择即时保存；保存会重建控制器，下一次录音生效。
    func commitAudioInputPolicy() {
        var updated = loadedConfig
        updated.audio.inputDevice = audioInputPolicy.configValue
        let previous = AudioInputPolicy(configValue: loadedConfig.audio.inputDevice)
        Task { [weak self] in
            guard let self else { return }
            do {
                try await self.onSaveConfig?(updated)
                self.loadedConfig = updated
                self.generalMessage = ""
            } catch {
                self.audioInputPolicy = previous
                self.generalMessage = LF("麦克风设置保存失败：%@", error.localizedDescription)
                self.generalMessageKind = .error
            }
        }
    }

    func commitLanguage() {
        guard language != loadedConfig.asr.language else { return }
        var updated = loadedConfig
        updated.asr.language = language
        let previous = loadedConfig.asr.language
        Task { [weak self] in
            guard let self else { return }
            do {
                try await self.onSaveConfig?(updated)
                self.loadedConfig = updated
                self.modelMessage = ""
            } catch {
                self.language = previous
                self.modelMessage = LF("识别语言保存失败：%@", error.localizedDescription)
                self.modelMessageKind = .error
            }
        }
    }

    func commitPreloadOnLaunch() {
        guard preloadOnLaunch != loadedConfig.asr.preloadOnLaunch else { return }
        var updated = loadedConfig
        updated.asr.preloadOnLaunch = preloadOnLaunch
        let previous = loadedConfig.asr.preloadOnLaunch
        Task { [weak self] in
            guard let self else { return }
            do {
                try await self.onSaveConfig?(updated)
                self.loadedConfig = updated
                self.modelMessage = ""
            } catch {
                self.preloadOnLaunch = previous
                self.modelMessage = LF("启动预加载设置保存失败：%@", error.localizedDescription)
                self.modelMessageKind = .error
            }
        }
    }

    func commitIdleUnloadMinutes() {
        guard idleUnloadMinutes != loadedConfig.asr.idleUnloadMinutes else { return }
        var updated = loadedConfig
        updated.asr.idleUnloadMinutes = idleUnloadMinutes
        let previous = loadedConfig.asr.idleUnloadMinutes
        Task { [weak self] in
            guard let self else { return }
            do {
                try await self.onSaveConfig?(updated)
                self.loadedConfig = updated
                self.modelMessage = ""
            } catch {
                self.idleUnloadMinutes = previous
                self.modelMessage = LF("空闲卸载时长保存失败：%@", error.localizedDescription)
                self.modelMessageKind = .error
            }
        }
    }

    /// 提交界面语言。落盘成功后同步 `L10n`（新构造的界面立即用新语言），
    /// 但已经建好的菜单栏与窗口要重启才会改写，所以这里明确给出重启提示。
    func commitInterfaceLanguage() {
        var updated = loadedConfig
        updated.ui.interfaceLanguage = interfaceLanguage
        let previous = loadedConfig.ui.interfaceLanguage
        Task { [weak self] in
            guard let self else { return }
            do {
                try await self.onSaveConfig?(updated)
                self.loadedConfig = updated
                L10n.apply(self.interfaceLanguage)
                self.generalMessage = L("界面语言已保存。请重启 VoiceTyper 使全部界面文本生效。")
                self.generalMessageKind = .success
            } catch {
                self.interfaceLanguage = previous
                self.generalMessage = LF("界面语言保存失败：%@", error.localizedDescription)
                self.generalMessageKind = .error
            }
        }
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

    /// 编辑结束（回车、离开输入框、增删行、改强度）时调用：有变化才落盘。保存会重建控制器，下一次听写生效。
    func commitVocabulary() {
        let draft = draftVocabularyConfig()
        guard draft != loadedConfig.vocabulary else { return }
        var updated = loadedConfig
        updated.vocabulary = draft
        let previous = loadedConfig.vocabulary
        Task { [weak self] in
            guard let self else { return }
            do {
                try await self.onSaveConfig?(updated)
                self.loadedConfig = updated
                self.vocabularyMessage = ""
            } catch {
                // 保存失败（例如正在听写）：界面退回真实生效的值，不显示一个没生效的词汇表。
                self.vocabularyBias = previous.bias
                self.vocabularyRows = previous.entries.map(VocabularyRow.init(entry:))
                self.vocabularyMessage = LF("词汇保存失败：%@", error.localizedDescription)
                self.vocabularyMessageKind = .error
            }
        }
    }

    func setLaunchAtLogin(_ enabled: Bool) {
        launchAtLogin = enabled
        onToggleLaunchAtLogin?(enabled)
    }
}
