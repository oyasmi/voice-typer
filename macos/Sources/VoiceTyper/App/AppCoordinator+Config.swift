import AppKit
import Foundation

/// `AppCoordinator` 的配置加载、差异热更新与 Keychain API Key 同步扩展（P2-1）：
/// 将原本集中在 `AppCoordinator` 的配置落盘与重建逻辑拆离，并改为按 `ConfigChangeScope` 原地热更新，
/// 消除修改非热键设置时无谓重启 `CGEventTap` 的竞态与开销。
extension AppCoordinator {
    enum ConfigSaveError: LocalizedError {
        case dictationInProgress

        var errorDescription: String? {
            L("正在录音/识别/输入，请等待当前听写完成后再保存此项设置")
        }
    }

    /// 纯函数：从 `old` 改到 `new` 是否会触及非 UI 运行时子域（听写进行中须拒绝保存）。
    static func requiresControllerRebuild(
        from old: AppConfig,
        to new: AppConfig,
        llmAPIKeyChanged: Bool,
        rewriteAPIKeyChanged: Bool = false
    ) -> Bool {
        ConfigChangeScope.diff(
            from: old,
            to: new,
            llmAPIKeyChanged: llmAPIKeyChanged,
            rewriteAPIKeyChanged: rewriteAPIKeyChanged
        ).blocksDuringDictation
    }

    func reloadConfigurationFromDisk() throws {
        config = try configStore.loadOrCreate()
        let tracePath = config.llm.traceLogPath
        Task { await traceLogger.updatePath(tracePath) }
        // config.yaml 是界面语言的事实来源；这里顺带刷新 L10n 的 UserDefaults 镜像，
        // 让下次启动的菜单栏与主菜单（它们在配置读出来之前就构造完成）用上正确的语言。
        L10n.apply(config.ui.interfaceLanguage)
        // 热键可能刚被改成组合键，那样就不再有 Fn 冲突可言。
        refreshFnConflictWarning()
        // HUD 是长生命周期组件：配置变更就地生效，不重建（B8）。
        if let recordingHUDController {
            recordingHUDController.updateConfig(config.ui)
        } else {
            recordingHUDController = RecordingHUDController(config: config.ui)
        }
        readOnlyResultCardController?.updateConfig(config.ui)
    }

    func refreshSetupWindowEditorContent() {
        setupWindowController?.loadEditableContent(config: config)
    }

    /// 按需读取日常校对密钥槽（`.llmCorrection`）：日常校对开启，或改写复用校对服务商时都需要读取（RW-D5）。
    func loadEffectiveCorrectionAPIKey(for config: AppConfig) -> String {
        let needsCorrectionKey = config.llm.enabled
            || (config.rewrite.enabled && config.rewrite.llmSource != .custom)
        guard needsCorrectionKey else { return "" }
        switch KeychainStore.loadAPIKeyResult(slot: .llmCorrection) {
        case .success(let loaded):
            hasPresentedKeychainReadWarning = false
            return loaded
        case .failure(let error):
            AppLog.app.error("读取 Keychain 中的 LLM API Key 失败: \(String(describing: error), privacy: .public)")
            if !hasPresentedKeychainReadWarning {
                hasPresentedKeychainReadWarning = true
                DispatchQueue.main.async { [weak self] in
                    MainActor.assumeIsolated {
                        self?.recordingHUDController?.showError(
                            L("无法读取已保存的智能校对 API Key（可能因签名变化），请在设置中重新输入并保存")
                        )
                    }
                }
            }
            return ""
        }
    }

    /// 兼容既有调用方。
    func loadEffectiveLLMAPIKey(for llmConfig: LLMConfig) -> String {
        var wrapper = config
        wrapper.llm = llmConfig
        return loadEffectiveCorrectionAPIKey(for: wrapper)
    }

    /// 按需读取改写独立密钥槽（`.llmRewrite`）：仅在改写开启且选择 `custom` 独立模型时读取。
    func loadEffectiveRewriteAPIKey(for rewriteConfig: RewriteConfig) -> String {
        guard rewriteConfig.enabled, rewriteConfig.llmSource == .custom else { return "" }
        switch KeychainStore.loadAPIKeyResult(slot: .llmRewrite) {
        case .success(let loaded):
            hasPresentedRewriteKeychainReadWarning = false
            return loaded
        case .failure(let error):
            AppLog.app.error("读取 Keychain 中的改写 API Key 失败: \(String(describing: error), privacy: .public)")
            if !hasPresentedRewriteKeychainReadWarning {
                hasPresentedRewriteKeychainReadWarning = true
                DispatchQueue.main.async { [weak self] in
                    MainActor.assumeIsolated {
                        self?.recordingHUDController?.showError(
                            L("无法读取已保存的改写 API Key（可能因签名变化），请在设置中重新输入并保存")
                        )
                    }
                }
            }
            return ""
        }
    }

    func applyConfig(_ updatedConfig: AppConfig) throws {
        let validated = updatedConfig.validated()
        let needsCorrectionKey = validated.llm.enabled
            || (validated.rewrite.enabled && validated.rewrite.llmSource != .custom)
        let keyChanged = needsCorrectionKey && llmAPIKeyChangedSinceControllerBuilt()
        let rewriteKeyChanged = validated.rewrite.enabled
            && validated.rewrite.llmSource == .custom
            && rewriteAPIKeyChangedSinceControllerBuilt()
        let scope = ConfigChangeScope.diff(
            from: config,
            to: validated,
            llmAPIKeyChanged: keyChanged,
            rewriteAPIKeyChanged: rewriteKeyChanged
        )

        // 涉及听写运行时子域的变更在听写进行中拒绝保存；纯 UI（透明度/浮窗位置/语言）可随时保存。
        if scope.blocksDuringDictation, isDictating {
            throw ConfigSaveError.dictationInProgress
        }

        try configStore.save(config: validated)
        config = validated

        if scope.contains(.ui) {
            L10n.apply(config.ui.interfaceLanguage)
            recordingHUDController?.updateConfig(config.ui)
            readOnlyResultCardController?.updateConfig(config.ui)
        }
        if scope.contains(.llm) {
            let tracePath = config.llm.traceLogPath
            Task { await traceLogger.updatePath(tracePath) }
        }
        if scope.contains(.hotkey) {
            refreshFnConflictWarning()
        }
        if scope.contains(.asr) {
            asrService.updateConfig(config.asr)
        }
        if scope.contains(.vocabulary) {
            asrService.updateVocabulary(config.vocabulary)
        }

        if scope.requiresControllerHotUpdate, let controller = voiceTyperController {
            let apiKey: String?
            if scope.contains(.llm) || (scope.contains(.rewrite) && config.rewrite.llmSource != .custom) {
                let loaded = loadEffectiveCorrectionAPIKey(for: config)
                appliedLLMAPIKey = loaded
                apiKey = loaded
            } else {
                apiKey = appliedLLMAPIKey
            }
            let rewriteKey: String?
            if scope.contains(.rewrite) {
                let loaded = loadEffectiveRewriteAPIKey(for: config.rewrite)
                appliedRewriteAPIKey = loaded
                rewriteKey = loaded
            } else {
                rewriteKey = appliedRewriteAPIKey
            }
            do {
                try controller.applyConfigInPlace(
                    config,
                    llmAPIKey: apiKey,
                    rewriteAPIKey: rewriteKey,
                    scope: scope
                )
            } catch {
                // 仅当热键变更重启 tap 失败时会抛出：交由就绪重评统一落到错误态/重试路径。
                AppLog.hotkey.error("热更新热键监听失败: \(error.localizedDescription, privacy: .public)")
                reevaluateReadiness()
            }
        }

        setupWindowController?.syncAppliedConfig(config)
        updateStatusUI()
        syncAuxiliaryWindows()
        if scope.contains(.asr) || scope.contains(.hotkey) {
            reevaluateReadiness()
        }
    }

    /// API Key 存在 Keychain 里、不在配置中：只改 Key 时配置看起来没变，但控制器里的校对器还拿着旧 Key。
    private func llmAPIKeyChangedSinceControllerBuilt() -> Bool {
        guard voiceTyperController != nil, let appliedLLMAPIKey else { return false }
        return KeychainStore.loadAPIKey(slot: .llmCorrection) != appliedLLMAPIKey
    }

    private func rewriteAPIKeyChangedSinceControllerBuilt() -> Bool {
        guard voiceTyperController != nil, let appliedRewriteAPIKey else { return false }
        return KeychainStore.loadAPIKey(slot: .llmRewrite) != appliedRewriteAPIKey
    }
}
