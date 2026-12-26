import AppKit
import Foundation

/// 菜单栏「快捷切换」需要的当前配置快照。
struct QuickSettingsState: Equatable {
    var language: ASRLanguage
    /// `audio.input_device` 的原始值：`auto` / `system` / 设备 UID。
    var inputDevice: String
    var llmEnabled: Bool
    /// 已填写 Base URL；没填时无法开启智能校对。
    var llmConfigured: Bool
    /// 是否正在本机记录校对诊断日志。
    var llmTraceLog: Bool = false
    /// 改写与回复总开关与配置就绪态。
    var assistEnabled: Bool = false
    var assistConfigured: Bool = false
    /// 听写进行中或存在未保存草稿：快捷开关禁用。
    var isBusy: Bool
}

@MainActor
final class StatusBarController: NSObject, NSMenuDelegate {
    var onOpenSetup: (() -> Void)?
    var onOpenOnboarding: (() -> Void)?
    var onCheckForUpdates: (() -> Void)?
    var onTogglePause: (() -> Void)?
    var onQuit: (() -> Void)?
    /// 菜单打开前取一次最近结果；每次现取，不缓存文本。
    var historyEntriesProvider: (() -> [DictationHistory.Entry])?
    var onCopyHistoryEntry: ((UUID) -> Void)?
    var onOpenHistoryWindow: (() -> Void)?
    var onClearHistory: (() -> Void)?
    /// 菜单打开时现算一次安全输入说明，不轮询。
    var secureInputWarningProvider: (() -> String?)?
    var quickSettingsProvider: (() -> QuickSettingsState)?
    var onSelectLanguage: ((ASRLanguage) -> Void)?
    var onSelectInputDevice: ((String) -> Void)?
    var onToggleLLM: (() -> Void)?
    var onToggleAssist: (() -> Void)?

    private let statusItem = NSStatusBar.system.statusItem(withLength: 24)
    private let menu = NSMenu()
    /// 状态栏图标宿主。用 NSImageView 而非 button.image，以支持 SF Symbol 动效
    /// （NSStatusBarButton 本身不支持 addSymbolEffect）。
    private let iconView = NSImageView()
    /// 菜单是否处于打开态。打开时图标需反色以在高亮背景上可读。
    private var menuIsOpen = false

    private let headerView = StatusMenuHeaderView()
    private let headerItem = NSMenuItem()
    private let copyLastMenuItem = NSMenuItem(title: L("复制上一次结果"), action: #selector(handleCopyLastResult), keyEquivalent: "")
    private let recentMenuItem = NSMenuItem(title: L("最近结果"), action: nil, keyEquivalent: "")
    private let recentSubmenu = NSMenu()
    private let pauseMenuItem = NSMenuItem(title: L("暂停听写"), action: #selector(handleTogglePause), keyEquivalent: "")
    private let languageMenuItem = NSMenuItem(title: L("识别语言"), action: nil, keyEquivalent: "")
    private let languageSubmenu = NSMenu()
    private let microphoneMenuItem = NSMenuItem(title: L("麦克风"), action: nil, keyEquivalent: "")
    private let microphoneSubmenu = NSMenu()
    private let llmMenuItem = NSMenuItem(title: L("智能校对"), action: #selector(handleToggleLLM), keyEquivalent: "")
    private let assistMenuItem = NSMenuItem(title: L("改写与回复"), action: #selector(handleToggleAssist), keyEquivalent: "")
    private let setupMenuItem = NSMenuItem(title: L("权限与设置…"), action: #selector(handleOpenSetup), keyEquivalent: ",")
    private let onboardingMenuItem = NSMenuItem(title: L("使用引导…"), action: #selector(handleOpenOnboarding), keyEquivalent: "")
    private let checkUpdatesMenuItem = NSMenuItem(title: L("检查更新…"), action: #selector(handleCheckForUpdates), keyEquivalent: "")
    private let launchAtLoginMenuItem = NSMenuItem(title: L("开机自启"), action: #selector(handleToggleLaunchAtLogin), keyEquivalent: "")
    private let aboutMenuItem = NSMenuItem(title: LF("关于 %@", AppConstants.appName), action: #selector(handleAbout), keyEquivalent: "")
    private let quitMenuItem = NSMenuItem(title: L("退出"), action: #selector(handleQuit), keyEquivalent: "q")

    /// 已应用到状态栏图标的外观。用于避免重复设置图标而打断符号动效。
    ///
    /// 比较的是"外观"而不是 `AppState`：`.downloadingModel(Double)` 带着进度做载荷，
    /// 每 200ms 就是一个"不相等"的新状态，用 AppState 全等判断会让每次进度更新都走一遍
    /// `removeAllSymbolEffects` + `addSymbolEffect`，把本该连续的脉冲动效每 200ms 打断重建一次。
    private var appliedAppearance: StatusAppearance?

    /// 无障碍选项变更观察者（RAII 析构自动反注册，兼容 Swift 6 nonisolated deinit）。
    private final class ObserverBag: @unchecked Sendable {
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
    private var a11yObserverBag: ObserverBag?
    private static let statusSymbolConfig = NSImage.SymbolConfiguration(pointSize: 14, weight: .medium)
    private struct StatusAppearance: Equatable {
        let symbolName: String
        let tint: StatusTint
        let effect: IconAnimation
    }

    private enum StatusTint {
        /// 随菜单栏深浅自适应的中性色。
        case neutral
        case attention
        case warning
        case progress
        case muted

        var color: NSColor {
            switch self {
            case .neutral: return .labelColor
            case .attention: return .systemRed
            case .warning: return .systemOrange
            case .progress: return .systemYellow
            case .muted: return .secondaryLabelColor
            }
        }
    }

    /// 刻意不叫 `SymbolEffect`：那是 Symbols 框架里协议的名字，在本类作用域内同名会让
    /// `addSymbolEffect(.pulse, …)` 这类调用的名称查找变得含糊，读代码的人也容易看错。
    private enum IconAnimation {
        case none
        case pulse
        case variableColor
    }

    override init() {
        super.init()

        // AppKit 默认 autoenablesItems = true，打开菜单时会按 target/action 自动重启用所有菜单项，
        // 覆盖掉手动设置的 isEnabled = false（例如听写中禁用暂停/切语言/切麦、空历史禁用复制）。
        [menu, recentSubmenu, languageSubmenu, microphoneSubmenu].forEach { $0.autoenablesItems = false }

        headerItem.view = headerView

        [pauseMenuItem, setupMenuItem, onboardingMenuItem, checkUpdatesMenuItem,
         launchAtLoginMenuItem, aboutMenuItem, quitMenuItem, copyLastMenuItem, llmMenuItem, assistMenuItem].forEach { $0.target = self }

        languageMenuItem.submenu = languageSubmenu
        microphoneMenuItem.submenu = microphoneSubmenu
        languageMenuItem.image = NSImage(systemSymbolName: "globe", accessibilityDescription: nil)
        microphoneMenuItem.image = NSImage(systemSymbolName: "mic", accessibilityDescription: nil)
        llmMenuItem.image = NSImage(systemSymbolName: "sparkles", accessibilityDescription: nil)
        assistMenuItem.image = NSImage(systemSymbolName: "wand.and.stars", accessibilityDescription: nil)
        launchAtLoginMenuItem.image = NSImage(systemSymbolName: "arrow.up.forward.app", accessibilityDescription: nil)

        copyLastMenuItem.image = NSImage(systemSymbolName: "doc.on.clipboard", accessibilityDescription: nil)
        recentMenuItem.image = NSImage(systemSymbolName: "clock.arrow.circlepath", accessibilityDescription: nil)
        recentMenuItem.submenu = recentSubmenu
        copyLastMenuItem.isEnabled = false
        recentMenuItem.isEnabled = false

        setupMenuItem.image = NSImage(systemSymbolName: "gearshape", accessibilityDescription: nil)
        onboardingMenuItem.image = NSImage(systemSymbolName: "hand.wave", accessibilityDescription: nil)
        checkUpdatesMenuItem.image = NSImage(systemSymbolName: "arrow.triangle.2.circlepath", accessibilityDescription: nil)
        aboutMenuItem.image = NSImage(systemSymbolName: "info.circle", accessibilityDescription: nil)
        quitMenuItem.image = NSImage(systemSymbolName: "power", accessibilityDescription: nil)
        updatePauseItemImage(isPaused: false)

        // 刻意不提供「打开配置目录」：config.yaml 是内部存储而非配置入口。所有配置项都在
        // 设置窗口里有界面，手改 YAML 只会绕过 UI 校验、还要重启才生效（见 ConfigStore）。
        menu.items = [
            headerItem,
            .separator(),
            copyLastMenuItem,
            recentMenuItem,
            .separator(),
            pauseMenuItem,
            languageMenuItem,
            microphoneMenuItem,
            llmMenuItem,
            assistMenuItem,
            launchAtLoginMenuItem,
            .separator(),
            setupMenuItem,
            onboardingMenuItem,
            .separator(),
            checkUpdatesMenuItem,
            aboutMenuItem,
            .separator(),
            quitMenuItem,
        ]

        menu.delegate = self
        statusItem.menu = menu

        if let button = statusItem.button {
            iconView.imageScaling = .scaleProportionallyDown
            iconView.translatesAutoresizingMaskIntoConstraints = false
            button.image = nil
            button.addSubview(iconView)
            NSLayoutConstraint.activate([
                iconView.centerXAnchor.constraint(equalTo: button.centerXAnchor),
                iconView.centerYAnchor.constraint(equalTo: button.centerYAnchor),
                iconView.widthAnchor.constraint(equalToConstant: 18),
                iconView.heightAnchor.constraint(equalToConstant: 18),
            ])
        }

        let initialAppearance = Self.appearance(for: .booting)
        apply(initialAppearance)
        appliedAppearance = initialAppearance

        let a11yCenter = NSWorkspace.shared.notificationCenter
        let token = a11yCenter.addObserver(
            forName: NSWorkspace.accessibilityDisplayOptionsDidChangeNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self, let current = self.appliedAppearance else { return }
                self.apply(current)
            }
        }
        a11yObserverBag = ObserverBag(center: a11yCenter, token: token)
    }

    func update(state: AppState, hotkeyDisplay: String, engineStatus: String) {
        let appearance = Self.appearance(for: state)
        if appliedAppearance != appearance {
            apply(appearance)
            appliedAppearance = appearance
        }
        // 悬停即可看到当前状态，不必先点开菜单。
        // 无障碍描述也在这里更新而不是跟着图标走：`.downloadingModel(进度)` 的描述每次都在变，
        // 若并进 StatusAppearance 会导致外观比较每次不相等而反复打断符号动效。
        let description = "\(AppConstants.appName) · \(state.menuTitle)"
        statusItem.button?.toolTip = description
        statusItem.button?.setAccessibilityLabel(description)
        headerView.update(state: state, hotkeyDisplay: hotkeyDisplay, engineStatus: engineStatus)
        updatePauseItem(for: state)
    }

    // MARK: - 状态栏图标外观

    /// 把 `AppState` 映射为状态栏图标的外观三要素。
    /// - 中性态（就绪/输入/启动）用 labelColor，随菜单栏深浅自适应。
    /// - 语义态（录音/错误/暂停等）用语义色。
    /// - 加载/下载/识别中叠加符号动效；若系统未渲染动效，仍有颜色与图标形状作为状态信号。
    private static func appearance(for state: AppState) -> StatusAppearance {
        let tint: StatusTint
        let effect: IconAnimation
        switch state {
        case .recording:
            tint = .attention
            effect = .pulse
        case .error:
            tint = .attention
            effect = .none
        case .setupRequired, .modelMissing:
            tint = .warning
            effect = .none
        case .modelLoading, .downloadingModel:
            tint = .progress
            effect = .pulse
        case .paused:
            tint = .muted
            effect = .none
        case .recognizing:
            tint = .neutral
            effect = .variableColor
        case .booting, .idle, .inserting:
            tint = .neutral
            effect = .none
        }
        return StatusAppearance(symbolName: state.statusSymbolName, tint: tint, effect: effect)
    }

    private func apply(_ appearance: StatusAppearance) {
        let image = NSImage(systemSymbolName: appearance.symbolName, accessibilityDescription: nil)?
            .withSymbolConfiguration(Self.statusSymbolConfig)
        image?.isTemplate = true
        iconView.image = image
        iconView.contentTintColor = menuIsOpen ? .selectedMenuItemTextColor : appearance.tint.color

        iconView.removeAllSymbolEffects()
        guard !HUDMotion.reduceMotion else { return }
        switch appearance.effect {
        case .pulse:
            iconView.addSymbolEffect(.pulse, options: .repeating)
        case .variableColor:
            iconView.addSymbolEffect(.variableColor.iterative, options: .repeating)
        case .none:
            break
        }
    }

    // MARK: - 暂停项

    private func updatePauseItem(for state: AppState) {
        let isPaused = state == .paused
        pauseMenuItem.title = isPaused ? L("恢复听写") : L("暂停听写")
        updatePauseItemImage(isPaused: isPaused)
        // 录音/识别/插入进行中，以及启动/待授权/模型加载阶段不允许切换。
        switch state {
        case .idle, .paused, .error:
            pauseMenuItem.isEnabled = true
        case .booting, .setupRequired, .modelMissing, .downloadingModel, .modelLoading,
             .recording, .recognizing, .inserting:
            pauseMenuItem.isEnabled = false
        }
    }

    private func updatePauseItemImage(isPaused: Bool) {
        let symbol = isPaused ? "play.circle" : "pause.circle"
        pauseMenuItem.image = NSImage(systemSymbolName: symbol, accessibilityDescription: nil)
    }

    // MARK: - 开机自启

    private func refreshLaunchAtLoginItem() {
        switch LaunchAtLogin.status {
        case .enabled:
            launchAtLoginMenuItem.title = L("开机自启")
            launchAtLoginMenuItem.state = .on
        case .requiresApproval:
            launchAtLoginMenuItem.title = L("开机自启（需系统批准）")
            launchAtLoginMenuItem.state = .mixed
        case .disabled:
            launchAtLoginMenuItem.title = L("开机自启")
            launchAtLoginMenuItem.state = .off
        }
    }

    // MARK: - NSMenuDelegate

    /// 每次打开前按内存里的最近结果重建子菜单。条目标题只放截断文本，不设 toolTip。
    func menuNeedsUpdate(_ menu: NSMenu) {
        guard menu === self.menu else { return }
        rebuildQuickSettings()
        let entries = historyEntriesProvider?() ?? []
        copyLastMenuItem.isEnabled = !entries.isEmpty
        recentMenuItem.isEnabled = !entries.isEmpty
        recentSubmenu.removeAllItems()
        guard !entries.isEmpty else { return }
        for entry in entries {
            let item = NSMenuItem(
                title: DictationHistory.menuTitle(for: entry),
                action: #selector(handleHistoryEntry(_:)),
                keyEquivalent: ""
            )
            item.target = self
            item.representedObject = entry.id
            recentSubmenu.addItem(item)
        }
        recentSubmenu.addItem(.separator())
        let openAll = NSMenuItem(title: L("查看完整历史…"), action: #selector(handleOpenHistoryWindow), keyEquivalent: "")
        openAll.target = self
        recentSubmenu.addItem(openAll)
        let clear = NSMenuItem(title: L("清空最近结果"), action: #selector(handleClearHistory), keyEquivalent: "")
        clear.target = self
        recentSubmenu.addItem(clear)
    }

    func menuWillOpen(_ menu: NSMenu) {
        headerView.setWarning(secureInputWarningProvider?())
        refreshLaunchAtLoginItem()
        menuIsOpen = true
        iconView.contentTintColor = .selectedMenuItemTextColor
    }

    func menuDidClose(_ menu: NSMenu) {
        menuIsOpen = false
        iconView.contentTintColor = (appliedAppearance?.tint ?? .neutral).color
    }

    // MARK: - Actions

    // MARK: - 快捷切换

    private func rebuildQuickSettings() {
        guard let state = quickSettingsProvider?() else { return }

        languageSubmenu.removeAllItems()
        for language in ASRLanguage.allCases {
            let item = NSMenuItem(title: language.displayName, action: #selector(handleSelectLanguage(_:)), keyEquivalent: "")
            item.target = self
            item.representedObject = language.rawValue
            item.state = language == state.language ? .on : .off
            item.isEnabled = !state.isBusy
            languageSubmenu.addItem(item)
        }

        microphoneSubmenu.removeAllItems()
        let choices: [(title: String, value: String)] = [
            (L("自动（戴蓝牙耳机时使用内置麦克风）"), "auto"),
            (L("跟随系统默认输入"), "system"),
        ]
        for choice in choices {
            let item = NSMenuItem(title: choice.title, action: #selector(handleSelectInputDevice(_:)), keyEquivalent: "")
            item.target = self
            item.representedObject = choice.value
            item.state = choice.value == state.inputDevice ? .on : .off
            item.isEnabled = !state.isBusy
            microphoneSubmenu.addItem(item)
        }
        let devices = AudioInputDevice.allInputDevices()
        if !devices.isEmpty {
            microphoneSubmenu.addItem(.separator())
            for device in devices {
                let item = NSMenuItem(title: device.name, action: #selector(handleSelectInputDevice(_:)), keyEquivalent: "")
                item.target = self
                item.representedObject = device.uid
                item.state = device.uid == state.inputDevice ? .on : .off
                item.isEnabled = !state.isBusy
                microphoneSubmenu.addItem(item)
            }
        }
        let matchedKnown = choices.contains(where: { $0.value == state.inputDevice })
            || devices.contains(where: { $0.uid == state.inputDevice })
        if !matchedKnown {
            let item = NSMenuItem(title: L("指定设备（未连接）"), action: nil, keyEquivalent: "")
            item.state = .on
            item.isEnabled = false
            microphoneSubmenu.addItem(item)
        }

        llmMenuItem.state = state.llmEnabled ? .on : .off
        if !state.llmConfigured {
            llmMenuItem.title = L("智能校对（在设置中配置）")
        } else if state.llmEnabled, state.llmTraceLog {
            llmMenuItem.title = L("智能校对（记录中）")
        } else {
            llmMenuItem.title = L("智能校对")
        }
        llmMenuItem.isEnabled = state.llmConfigured && !state.isBusy
        assistMenuItem.state = state.assistEnabled ? .on : .off
        assistMenuItem.title = state.assistConfigured
            ? L("改写与回复")
            : L("改写与回复（在设置中配置）")
        assistMenuItem.isEnabled = !state.isBusy
        languageMenuItem.isEnabled = !state.isBusy
        microphoneMenuItem.isEnabled = !state.isBusy
    }

    @objc private func handleSelectLanguage(_ sender: NSMenuItem) {
        guard let raw = sender.representedObject as? String, let language = ASRLanguage(rawValue: raw) else { return }
        onSelectLanguage?(language)
    }

    @objc private func handleSelectInputDevice(_ sender: NSMenuItem) {
        guard let value = sender.representedObject as? String else { return }
        onSelectInputDevice?(value)
    }

    @objc private func handleToggleLLM() {
        onToggleLLM?()
    }

    @objc private func handleToggleAssist() {
        onToggleAssist?()
    }

    @objc private func handleCopyLastResult() {
        guard let first = historyEntriesProvider?().first else { return }
        onCopyHistoryEntry?(first.id)
    }

    @objc private func handleHistoryEntry(_ sender: NSMenuItem) {
        guard let id = sender.representedObject as? UUID else { return }
        onCopyHistoryEntry?(id)
    }

    @objc private func handleOpenHistoryWindow() {
        onOpenHistoryWindow?()
    }

    @objc private func handleClearHistory() {
        onClearHistory?()
    }

    @objc private func handleTogglePause() {
        onTogglePause?()
    }

    @objc private func handleOpenSetup() {
        onOpenSetup?()
    }

    @objc private func handleOpenOnboarding() {
        onOpenOnboarding?()
    }

    @objc private func handleCheckForUpdates() {
        onCheckForUpdates?()
    }

    @objc private func handleToggleLaunchAtLogin() {
        if LaunchAtLogin.status == .requiresApproval {
            LaunchAtLogin.openSystemSettingsLoginItems()
            refreshLaunchAtLoginItem()
            return
        }
        do {
            try LaunchAtLogin.setEnabled(!LaunchAtLogin.isEnabled)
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
        refreshLaunchAtLoginItem()
    }

    @objc private func handleAbout() {
        NSApp.activate(ignoringOtherApps: true)

        var options: [NSApplication.AboutPanelOptionKey: Any] = [.credits: aboutCredits]
        if let applicationIcon = NSApp.applicationIconImage {
            options[.applicationIcon] = applicationIcon
        }
        NSApp.orderFrontStandardAboutPanel(options: options)
    }

    /// 标准关于面板的补充信息。应用名与版本由 Info.plist 提供，交给 AppKit 按系统样式排版。
    private var aboutCredits: NSAttributedString {
        let paragraphStyle = NSMutableParagraphStyle()
        paragraphStyle.alignment = .center
        paragraphStyle.lineSpacing = 3

        let credits = NSMutableAttributedString(
            string: L("本地优先的离线语音输入工具") + "\n",
            attributes: [
                .font: NSFont.systemFont(ofSize: NSFont.smallSystemFontSize, weight: .medium),
                .foregroundColor: NSColor.labelColor,
            ]
        )
        credits.append(NSAttributedString(
            string: L("音频仅在设备端处理") + "\n\n",
            attributes: [
                .font: NSFont.systemFont(ofSize: NSFont.smallSystemFontSize),
                .foregroundColor: NSColor.secondaryLabelColor,
            ]
        ))
        credits.append(NSAttributedString(
            string: L("GitHub 项目主页 ↗"),
            attributes: [
                .font: NSFont.systemFont(ofSize: NSFont.smallSystemFontSize),
                .foregroundColor: NSColor.linkColor,
                .link: AppConstants.repositoryURL,
            ]
        ))
        credits.addAttribute(
            .paragraphStyle,
            value: paragraphStyle,
            range: NSRange(location: 0, length: credits.length)
        )
        return credits
    }

    @objc private func handleQuit() {
        onQuit?()
    }
}

/// 独立「最近结果」全文查看窗口（内存 20 条，支持全文阅读、复制单条、全部复制与清空；对齐 Windows `RecognitionHistoryForm`）。
@MainActor
final class HistoryWindowController: NSWindowController, NSTableViewDataSource, NSTableViewDelegate {
    private let history: DictationHistory
    private let onCopy: (String) -> Void
    private var snapshot: [DictationHistory.Entry] = []

    private let tableView = NSTableView()
    private let textView = NSTextView()
    private let statusLabel = NSTextField(labelWithString: "")
    private let copySelectedButton = NSButton(title: "", target: nil, action: nil)
    private let copyAllButton = NSButton(title: "", target: nil, action: nil)
    private let clearButton = NSButton(title: "", target: nil, action: nil)

    private static let timeFormatter: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "MM-dd HH:mm:ss"
        return f
    }()

    init(history: DictationHistory, onCopy: @escaping (String) -> Void) {
        self.history = history
        self.onCopy = onCopy
        let win = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 640, height: 500),
            styleMask: [.titled, .closable, .resizable, .miniaturizable],
            backing: .buffered,
            defer: false
        )
        win.title = L("最近结果")
        win.minSize = NSSize(width: 440, height: 340)
        // 由 AppCoordinator 长期持有并在关闭后复用，避免 AppKit 默认释放导致重开崩溃。
        win.isReleasedWhenClosed = false
        win.center()
        super.init(window: win)
        buildUI(in: win)
        reloadEntries()
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }

    func present() {
        reloadEntries()
        NSApp.activate(ignoringOtherApps: true)
        showWindow(nil)
        window?.makeKeyAndOrderFront(nil)
    }

    func reloadEntries() {
        let selectedID: UUID? = (tableView.selectedRow >= 0 && tableView.selectedRow < snapshot.count)
            ? snapshot[tableView.selectedRow].id
            : nil
        snapshot = history.entries
        tableView.reloadData()
        if let selectedID, let idx = snapshot.firstIndex(where: { $0.id == selectedID }) {
            tableView.selectRowIndexes(IndexSet(integer: idx), byExtendingSelection: false)
        } else if !snapshot.isEmpty {
            tableView.selectRowIndexes(IndexSet(integer: 0), byExtendingSelection: false)
        }
        updateDetail()
    }

    private func buildUI(in win: NSWindow) {
        let root = NSView()
        win.contentView = root

        let hint = NSTextField(labelWithString: LF("最近 %d 条，新到旧排列；仅保存在内存中，退出即清除。", DictationHistory.capacity))
        hint.font = .systemFont(ofSize: 12)
        hint.textColor = .secondaryLabelColor
        hint.translatesAutoresizingMaskIntoConstraints = false

        let column = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("entry"))
        column.resizingMask = .autoresizingMask
        tableView.addTableColumn(column)
        tableView.columnAutoresizingStyle = .uniformColumnAutoresizingStyle
        tableView.sizeLastColumnToFit()
        tableView.headerView = nil
        tableView.rowHeight = 26
        tableView.usesAlternatingRowBackgroundColors = true
        tableView.dataSource = self
        tableView.delegate = self

        let listScroll = NSScrollView()
        listScroll.documentView = tableView
        listScroll.hasVerticalScroller = true
        listScroll.borderType = .bezelBorder
        listScroll.translatesAutoresizingMaskIntoConstraints = false

        textView.isEditable = false
        textView.isSelectable = true
        textView.font = .systemFont(ofSize: 13)
        textView.textContainerInset = NSSize(width: 8, height: 8)
        textView.isVerticallyResizable = true
        textView.isHorizontallyResizable = false
        textView.minSize = NSSize(width: 0, height: 0)
        textView.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: CGFloat.greatestFiniteMagnitude)
        textView.autoresizingMask = [.width]
        textView.textContainer?.widthTracksTextView = true
        textView.textContainer?.containerSize = NSSize(width: 0, height: CGFloat.greatestFiniteMagnitude)

        let detailScroll = NSScrollView()
        detailScroll.documentView = textView
        detailScroll.hasVerticalScroller = true
        detailScroll.hasHorizontalScroller = false
        detailScroll.borderType = .bezelBorder
        detailScroll.translatesAutoresizingMaskIntoConstraints = false

        copySelectedButton.title = L("复制所选条目")
        copySelectedButton.bezelStyle = .rounded
        copySelectedButton.keyEquivalent = "\r"
        copySelectedButton.target = self
        copySelectedButton.action = #selector(handleCopySelected)

        copyAllButton.title = L("全部复制（旧到新）")
        copyAllButton.bezelStyle = .rounded
        copyAllButton.target = self
        copyAllButton.action = #selector(handleCopyAll)

        clearButton.title = L("清空最近结果")
        clearButton.bezelStyle = .rounded
        clearButton.target = self
        clearButton.action = #selector(handleClear)

        statusLabel.font = .systemFont(ofSize: 12)
        statusLabel.textColor = .secondaryLabelColor
        statusLabel.translatesAutoresizingMaskIntoConstraints = false

        let buttonStack = NSStackView(views: [copySelectedButton, copyAllButton, clearButton, NSView(), statusLabel])
        buttonStack.orientation = .horizontal
        buttonStack.spacing = 8
        buttonStack.translatesAutoresizingMaskIntoConstraints = false

        root.addSubview(hint)
        root.addSubview(listScroll)
        root.addSubview(detailScroll)
        root.addSubview(buttonStack)

        NSLayoutConstraint.activate([
            hint.topAnchor.constraint(equalTo: root.topAnchor, constant: 14),
            hint.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            hint.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),

            listScroll.topAnchor.constraint(equalTo: hint.bottomAnchor, constant: 8),
            listScroll.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            listScroll.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),
            listScroll.heightAnchor.constraint(equalTo: detailScroll.heightAnchor, multiplier: 0.85),

            detailScroll.topAnchor.constraint(equalTo: listScroll.bottomAnchor, constant: 10),
            detailScroll.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            detailScroll.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),

            buttonStack.topAnchor.constraint(equalTo: detailScroll.bottomAnchor, constant: 12),
            buttonStack.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            buttonStack.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),
            buttonStack.bottomAnchor.constraint(equalTo: root.bottomAnchor, constant: -14),
        ])
    }

    func numberOfRows(in tableView: NSTableView) -> Int { snapshot.count }

    func tableView(_ tableView: NSTableView, viewFor tableColumn: NSTableColumn?, row: Int) -> NSView? {
        guard row >= 0, row < snapshot.count else { return nil }
        let entry = snapshot[row]
        let id = NSUserInterfaceItemIdentifier("HistoryCell")
        let cell = (tableView.makeView(withIdentifier: id, owner: self) as? NSTableCellView) ?? {
            let v = NSTableCellView()
            v.identifier = id
            let tf = NSTextField(labelWithString: "")
            tf.lineBreakMode = .byTruncatingTail
            tf.font = .systemFont(ofSize: 12.5)
            tf.translatesAutoresizingMaskIntoConstraints = false
            v.addSubview(tf)
            v.textField = tf
            NSLayoutConstraint.activate([
                tf.leadingAnchor.constraint(equalTo: v.leadingAnchor, constant: 6),
                tf.trailingAnchor.constraint(equalTo: v.trailingAnchor, constant: -6),
                tf.centerYAnchor.constraint(equalTo: v.centerYAnchor),
            ])
            return v
        }()
        cell.textField?.stringValue = "\(Self.timeFormatter.string(from: entry.createdAt))  \(DictationHistory.menuTitle(for: entry))"
        return cell
    }

    func tableViewSelectionDidChange(_ notification: Notification) {
        updateDetail()
    }

    private func updateDetail() {
        let row = tableView.selectedRow
        if row >= 0, row < snapshot.count {
            textView.string = snapshot[row].text
            copySelectedButton.isEnabled = true
        } else {
            textView.string = ""
            copySelectedButton.isEnabled = false
        }
        copyAllButton.isEnabled = !snapshot.isEmpty
        clearButton.isEnabled = !snapshot.isEmpty
        statusLabel.stringValue = snapshot.isEmpty ? L("暂无识别记录") : ""
    }

    @objc private func handleCopySelected() {
        let row = tableView.selectedRow
        guard row >= 0, row < snapshot.count else { return }
        onCopy(snapshot[row].text)
        statusLabel.stringValue = L("已复制")
    }

    @objc private func handleCopyAll() {
        let all = history.allText()
        guard !all.isEmpty else { return }
        onCopy(all)
        statusLabel.stringValue = L("已复制")
    }

    @objc private func handleClear() {
        history.clear()
        reloadEntries()
    }
}
