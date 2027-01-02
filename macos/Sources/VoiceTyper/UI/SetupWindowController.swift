import AppKit
import Foundation
import SwiftUI

enum SetupTab: Int, CaseIterable {
    case permissions
    case recognition
    /// 改写与回复，排在「识别」之后。
    case assist
    /// 自定义词汇，排在「改写与回复」之后。
    case vocabulary
    case general

    var title: String {
        switch self {
        case .permissions: return L("权限")
        case .recognition: return L("识别")
        case .assist: return L("改写与回复")
        case .vocabulary: return L("词汇")
        case .general: return L("通用")
        }
    }

    var symbol: String {
        switch self {
        case .permissions: return "checkmark.shield"
        case .recognition: return "waveform"
        case .assist: return "wand.and.stars"
        case .vocabulary: return "character.book.closed"
        case .general: return "gearshape"
        }
    }
}

@MainActor
final class SetupWindowController: NSWindowController, NSWindowDelegate {
    var onRequestPermission: ((PermissionKind) -> Void)?
    var onOpenSystemSettings: ((PermissionKind) -> Void)?
    var onRetryReadinessCheck: (() -> Void)?
    var onSaveConfig: ((AppConfig) async throws -> Void)?
    /// 热键录制期间挂起 / 恢复全局热键监听。返回值：请求是否被接受。
    var onSuspendHotkey: ((Bool) -> Bool)?
    /// 实时预览 HUD 背景不透明度。
    var onPreviewHUDOpacity: ((Double) -> Void)?
    /// 切换浮窗位置时弹出一次示例预览。
    var onPreviewHUDPosition: ((HUDPosition) -> Void)?
    /// 生成脱敏诊断信息文本。
    var onBuildDiagnostics: (() -> String)?
    /// 打开「系统设置 → 键盘」，引导用户解决 Fn 与系统行为的冲突。
    var onOpenKeyboardSettings: (() -> Void)?
    /// 窗口关闭时通知（用于复位"用户主动打开"标记）。
    var onClose: (() -> Void)?
    var onStartModelDownload: (() -> Void)?
    var onCancelModelDownload: (() -> Void)?
    var onReloadModel: (() -> Void)?
    var onTestLLMCorrection: ((LLMConfig, String) async -> Result<LLMCorrector.TestResult, SimpleMessageError>)?
    var onTestLLMAssist: ((ResolvedLLMConfig) async -> Result<String, SimpleMessageError>)?
    var onRevealTraceLog: ((String) -> Void)?
    var onClearTraceLog: ((String) async -> Void)?
    /// 「词汇」页的「从最近结果添加」读取最近结果。
    var historyEntriesProvider: (() -> [DictationHistory.Entry])?

    private let viewModel = SettingsViewModel()
    private let tabController = NSTabViewController()
    private var hasBuiltUI = false
    private var preferredOrigin: NSPoint?
    /// 权限页在"未授权"时的 2s 轮询：用户去系统设置勾选后切回本窗口可自动探测 TCC 变化并更新状态。
    /// TCC 查询是本地 IPC，轮询成本可忽略；一旦权限齐全或窗口不可见就停表，不会无限期空转。
    private var permissionPollTimer: Timer?

    private static let contentWidth: CGFloat = 720
    /// 以展开智能校对后的“识别”页为准，完整容纳最长页面且不留下过多空白。
    private static let contentHeight: CGFloat = 580
    private static let minimumContentSize = NSSize(width: 720, height: 520)
    private static let maximumContentSize = NSSize(width: 960, height: 960)
    /// 内容左右边距。grouped Form 在 NSHostingController 中自动边距会塌陷为 0、且会忽略
    /// SwiftUI 层的 padding，故在 AppKit 层给 hosting 视图加物理内缩，确保内容不贴边。
    private static let contentHInset: CGFloat = 20

    convenience init() {
        let window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: Self.contentWidth, height: Self.contentHeight),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        self.init(window: window)
        window.title = LF("%@ 设置", AppConstants.appName)
        window.contentMinSize = Self.minimumContentSize
        window.contentMaxSize = Self.maximumContentSize
        window.isReleasedWhenClosed = false
        window.delegate = self
        ensureUIBuilt()
    }

    // MARK: - 对外接口（保持 AppCoordinator 调用不变）

    func loadEditableContent(config: AppConfig) {
        ensureUIBuilt()
        viewModel.load(config: config, launchAtLogin: LaunchAtLogin.isEnabled)
    }

    /// 配置保存或菜单栏快捷切换后回灌已生效值，保留未提交草稿且不重读 Keychain。
    func syncAppliedConfig(_ config: AppConfig) {
        ensureUIBuilt()
        viewModel.syncAppliedConfig(config)
    }

    /// 设置页是否存在尚未点击「保存并应用」的校对或改写草稿（用于菜单栏快捷切换保护）。
    var hasUnsavedDraft: Bool {
        hasBuiltUI && (viewModel.isLLMDraftDirty || viewModel.isAssistDraftDirty)
    }

    /// 停止设置页麦克风测试而不触发窗口或视图创建（用于系统锁屏/睡眠及正式开麦前）。
    func stopMicrophoneTestIfRunning() {
        guard hasBuiltUI, viewModel.isTestingMicrophone else { return }
        viewModel.stopMicrophoneTest()
    }

    func updateStatus(
        permissions: PermissionSnapshot,
        asrState: ASRService.State,
        downloadProgress: Double?,
        downloadDetail: String?,
        modelDownloadError: String?,
        hotkeyDisplay: String,
        engineStatus: String,
        reauthorizationNotice: String?
    ) {
        ensureUIBuilt()
        viewModel.permissions = permissions
        viewModel.asrState = asrState
        viewModel.downloadProgress = downloadProgress
        viewModel.downloadDetail = downloadDetail
        viewModel.reauthorizationNotice = reauthorizationNotice
        viewModel.modelDownloadError = modelDownloadError
        viewModel.hotkeyDisplay = hotkeyDisplay
        viewModel.engineStatus = engineStatus
        // 只要不在下载中，busy 状态就必须完全由当前 asrState 决定；
        // 不能被 asrState == .modelMissing 卡住导致下载失败/取消后按钮永久 disabled。
        if downloadProgress == nil {
            viewModel.modelActionBusy = (asrState == .loading)
        }

        if permissions.allRequiredGranted {
            stopPermissionPoll()
        } else if window?.isVisible == true {
            startPermissionPollIfNeeded()
        }
    }

    /// 词汇编译报告（设置页状态列）；引擎从未加载过为 nil。
    func updateVocabularyReport(_ report: HotwordCompileReport?) {
        ensureUIBuilt()
        viewModel.vocabularyReport = report
    }

    /// 刷新设置页「诊断与最近耗时」列表（不含用户文本）。
    func updateRecentMetricsLines(_ lines: [String]) {
        guard hasBuiltUI else { return }
        viewModel.recentMetricsLines = lines
    }

    /// 听写进行中禁用词汇编辑：编辑会重建控制器，`applyConfig` 会拒绝。
    func setDictationActive(_ active: Bool) {
        ensureUIBuilt()
        viewModel.isDictating = active
    }

    func selectTab(_ tab: SetupTab) {
        ensureUIBuilt()
        tabController.selectedTabViewItemIndex = tab.rawValue
    }

    /// 切换至「词汇」页并打开「从最近结果添加」面板预选指定条目。
    func openAddVocabularyFromHistory(entryID: UUID) {
        ensureUIBuilt()
        viewModel.pendingHistoryEntryIDForVocabulary = entryID
        selectTab(.vocabulary)
        NSApp.activate(ignoringOtherApps: true)
        presentWindow()
    }

    override func showWindow(_ sender: Any?) {
        presentWindow()
    }

    func presentWindow() {
        ensureUIBuilt()
        guard let window else { return }
        if let preferredOrigin {
            let candidateFrame = NSRect(origin: preferredOrigin, size: window.frame.size)
            if NSScreen.screens.contains(where: { $0.visibleFrame.intersects(candidateFrame) }) {
                window.setFrameOrigin(preferredOrigin)
            } else {
                window.center()
            }
        } else {
            window.center()
        }
        window.makeKeyAndOrderFront(nil)
        window.orderFrontRegardless()

        // 同步菜单栏可能改动过的「开机自启」与麦克风列表，并重新探测系统「按下🌐键」设置。
        viewModel.refreshLaunchAtLoginStatus()
        viewModel.refreshInputDevices(bypassCache: true)
        viewModel.refreshFnConflictWarning()

        if !viewModel.permissions.allRequiredGranted {
            startPermissionPollIfNeeded()
        }
    }

    func windowDidMove(_ notification: Notification) {
        preferredOrigin = window?.frame.origin
    }

    func windowShouldClose(_ sender: NSWindow) -> Bool {
        let llmDirty = viewModel.isLLMDraftDirty
        let assistDirty = viewModel.isAssistDraftDirty
        guard llmDirty || assistDirty else { return true }
        let alert = NSAlert()
        if llmDirty && assistDirty {
            alert.messageText = L("智能校对与改写与回复有未保存的更改")
        } else if assistDirty {
            alert.messageText = L("改写与回复有未保存的更改")
        } else {
            alert.messageText = L("智能校对有未保存的更改")
        }
        alert.informativeText = L("关闭窗口前是否保存当前修改？选择「不保存」将放弃尚未应用的更改。")
        alert.alertStyle = .warning
        alert.addButton(withTitle: L("保存并关闭"))
        alert.addButton(withTitle: L("不保存"))
        alert.addButton(withTitle: L("取消"))
        switch alert.runModal() {
        case .alertFirstButtonReturn:
            if llmDirty && assistDirty {
                viewModel.saveRecognitionSettings { [weak self] in
                    self?.viewModel.saveAssistSettings { [weak self] in
                        self?.window?.close()
                    }
                }
            } else if assistDirty {
                viewModel.saveAssistSettings { [weak self] in
                    self?.window?.close()
                }
            } else {
                viewModel.saveRecognitionSettings { [weak self] in
                    self?.window?.close()
                }
            }
            return false
        case .alertSecondButtonReturn:
            if llmDirty { viewModel.discardLLMDraft() }
            if assistDirty { viewModel.discardAssistDraft() }
            return true
        default:
            return false
        }
    }

    func windowWillClose(_ notification: Notification) {
        stopPermissionPoll()
        viewModel.stopMicrophoneTest()
        // 「词汇」页在离开输入框时才提交；关窗时输入框可能还有焦点，补一次（没有变化时是空操作）。
        viewModel.commitVocabulary()
        onClose?()
    }

    // MARK: - 权限轮询

    private func startPermissionPollIfNeeded() {
        guard permissionPollTimer == nil else { return }
        let timer = Timer.scheduledTimer(withTimeInterval: 2.0, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self else { return }
                // 窗口通过 orderOut 隐藏时不会触发 windowWillClose，检测到不可见后自动停表。
                guard self.window?.isVisible == true else {
                    self.stopPermissionPoll()
                    return
                }
                self.onRetryReadinessCheck?()
            }
        }
        timer.tolerance = 0.5
        permissionPollTimer = timer
    }

    private func stopPermissionPoll() {
        permissionPollTimer?.invalidate()
        permissionPollTimer = nil
    }

    // MARK: - 构建

    private func ensureUIBuilt() {
        guard !hasBuiltUI else { return }
        hasBuiltUI = true
        wireViewModelCallbacks()
        buildTabs()
        window?.contentViewController = tabController
        window?.setContentSize(NSSize(width: Self.contentWidth, height: Self.contentHeight))
    }

    private func wireViewModelCallbacks() {
        viewModel.onRequestPermission = { [weak self] kind in self?.onRequestPermission?(kind) }
        viewModel.onOpenSystemSettings = { [weak self] kind in self?.onOpenSystemSettings?(kind) }
        viewModel.onRetryReadinessCheck = { [weak self] in self?.onRetryReadinessCheck?() }
        viewModel.onSaveConfig = { [weak self] config in
            try await self?.onSaveConfig?(config)
        }
        viewModel.onSuspendHotkey = { [weak self] suspend in self?.onSuspendHotkey?(suspend) ?? false }
        viewModel.onPreviewHUDOpacity = { [weak self] opacity in self?.onPreviewHUDOpacity?(opacity) }
        viewModel.onPreviewHUDPosition = { [weak self] pos in self?.onPreviewHUDPosition?(pos) }
        viewModel.onBuildDiagnostics = { [weak self] in self?.onBuildDiagnostics?() ?? "" }
        viewModel.onOpenKeyboardSettings = { [weak self] in self?.onOpenKeyboardSettings?() }
        viewModel.onStartModelDownload = { [weak self] in self?.onStartModelDownload?() }
        viewModel.onCancelModelDownload = { [weak self] in self?.onCancelModelDownload?() }
        viewModel.onReloadModel = { [weak self] in self?.onReloadModel?() }
        viewModel.historyEntriesProvider = { [weak self] in self?.historyEntriesProvider?() ?? [] }
        viewModel.onTestLLMCorrection = { [weak self] llmConfig, apiKey in
            await self?.onTestLLMCorrection?(llmConfig, apiKey) ?? .failure(SimpleMessageError(message: L("内部错误：测试通道不可用")))
        }
        viewModel.onTestLLMAssist = { [weak self] resolved in
            await self?.onTestLLMAssist?(resolved) ?? .failure(SimpleMessageError(message: L("内部错误：测试通道不可用")))
        }
        viewModel.onSelectTab = { [weak self] tab in
            self?.selectTab(tab)
        }
        viewModel.onRevealTraceLog = { [weak self] path in self?.onRevealTraceLog?(path) }
        viewModel.onClearTraceLog = { [weak self] path in await self?.onClearTraceLog?(path) }
        viewModel.onToggleLaunchAtLogin = { [weak viewModel] enabled in
            do {
                try LaunchAtLogin.setEnabled(enabled)
                if LaunchAtLogin.status == .requiresApproval {
                    let alert = NSAlert()
                    alert.messageText = L("需要在系统设置中允许开机自启")
                    alert.informativeText = L("系统要求你手动批准 VoiceTyper 的登录项权限，点击下方按钮即可直达设置页。")
                    alert.alertStyle = .informational
                    alert.addButton(withTitle: L("打开登录项设置"))
                    alert.addButton(withTitle: L("稍后"))
                    if alert.runModal() == .alertFirstButtonReturn {
                        LaunchAtLogin.openSystemSettingsLoginItems()
                    }
                }
            } catch {
                AppLog.app.error("切换开机自启失败: \(error.localizedDescription, privacy: .public)")
                let alert = NSAlert()
                alert.messageText = L("无法更改开机自启设置")
                alert.informativeText = error.localizedDescription
                alert.alertStyle = .warning
                alert.runModal()
            }
            viewModel?.refreshLaunchAtLoginStatus()
        }
    }

    private func buildTabs() {
        tabController.tabStyle = .toolbar
        for tab in SetupTab.allCases {
            tabController.addTabViewItem(makeTabItem(tab))
        }
    }

    private func makeTabItem(_ tab: SetupTab) -> NSTabViewItem {
        let hosting = NSHostingController(rootView: page(for: tab))

        let container = NSViewController()
        let rootView = NSView(frame: NSRect(x: 0, y: 0, width: Self.contentWidth, height: Self.contentHeight))
        rootView.autoresizingMask = [.width, .height]
        container.view = rootView
        // 不固定 `container.preferredContentSize`，防止用户手动拉大「词汇」等页面后切页被 AppKit 自动弹回初始尺寸。
        container.addChild(hosting)
        hosting.view.translatesAutoresizingMaskIntoConstraints = false
        container.view.addSubview(hosting.view)
        NSLayoutConstraint.activate([
            hosting.view.leadingAnchor.constraint(equalTo: container.view.leadingAnchor, constant: Self.contentHInset),
            hosting.view.trailingAnchor.constraint(equalTo: container.view.trailingAnchor, constant: -Self.contentHInset),
            hosting.view.topAnchor.constraint(equalTo: container.view.topAnchor),
            hosting.view.bottomAnchor.constraint(equalTo: container.view.bottomAnchor),
        ])

        let item = NSTabViewItem(viewController: container)
        item.label = tab.title
        item.image = NSImage(systemSymbolName: tab.symbol, accessibilityDescription: tab.title)
        return item
    }

    private func page(for tab: SetupTab) -> AnyView {
        let sized: (any View) -> AnyView = { view in
            AnyView(AnyView(view).frame(maxWidth: .infinity, maxHeight: .infinity))
        }
        switch tab {
        case .permissions:
            return sized(PermissionsSettingsView(vm: viewModel))
        case .recognition:
            return sized(RecognitionSettingsView(vm: viewModel))
        case .assist:
            return sized(AssistSettingsView(vm: viewModel))
        case .vocabulary:
            return sized(VocabularySettingsView(vm: viewModel))
        case .general:
            return sized(GeneralSettingsView(vm: viewModel))
        }
    }
}
