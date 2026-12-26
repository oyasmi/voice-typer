import AppKit
import Foundation
import QuartzCore

@MainActor
final class RecordingHUDController: NSWindowController {
    // MARK: - UI 元素（几何见 RecordingHUDLayout.swift；波形见 HUDIndicatorViews.swift；光学玻璃与键帽见 HUDChromeViews.swift）

    private let shadowView = HUDShadowView()
    private let cardContainer = NSView()
    /// 底面玻璃材质宿主（macOS 14–15 为 `VibrantGlassHUDSurface`，macOS 26+ 为 `LiquidGlassHUDSurface`）。
    private let surface: any HUDSurfaceHosting = HUDSurfaceFactory.makeDefault(
        initialCornerRadius: RecordingHUDController.compactCornerRadius
    )
    private let ambientGlowView = HUDAmbientGlowView()
    private let opticalBorderView = HUDOpticalBorderView()
    /// 前景内容裁剪层（与卡片同步圆角并开启 `masksToBounds`）：防止展开/收起过渡期间
    /// 预览文字或脉冲光标越出卡片轮廓。独立于材质底面，绝不影响磨砂/玻璃渲染。
    private let foregroundClipView = NSView()

    private let waveformView = WaveformView()
    private let glyphView = NSImageView()
    private let statusLabel = NSTextField(labelWithString: L("录音中"))
    private let keycapBadgeView = HUDKeycapBadgeView()
    private let timeLabel = NSTextField(labelWithString: "")
    private let previewLabel = NSTextField(labelWithString: "")
    private let previewClipView = NSView()
    private let previewCaretLayer = CALayer()
    private let previewFadeMask = CAGradientLayer()

    /// 只对前景（topRow / previewClipView）做「呼气」缩放；磨砂层是它们的兄弟视图，
    /// 对 `NSVisualEffectView` 做 transform 会破坏磨砂渲染，所以绝不动它。
    private let topRow = NSStackView()

    /// HUD 当前阶段。
    private enum Phase {
        case hidden
        case recording
        case recognizing
        case readingSelection
        case transient  // 成功 / 错误 / 已取消等一次性提示
    }

    private var timer: Timer?
    private var startDate: Date?
    private var phase: Phase = .hidden
    private var hasBuiltUI = false
    private var hudOpacity: Double = 0.85

    /// 展开态（显示 preview 行）与否。
    private var isExpanded = false
    /// 展开态当前应有的卡片高度（随预览行数变化）。
    private var currentExpandedHeight: CGFloat {
        Self.expandedHeight(lineCount: previewLineCount)
    }

    /// 当前卡片宽度。录音/识别期间随预览内容按档位只增不减；紧凑结果态收束为小确认胶囊。
    private var currentHudWidth: CGFloat = RecordingHUDController.compactWidthRange.lowerBound
    /// 本次听写期间已经到过的宽度：录音/识别中只增不减，隐藏、开始新听写或收束紧凑确认态时归零。
    private var widthFloor: CGFloat = 0
    private var currentCornerRadius: CGFloat = RecordingHUDController.compactCornerRadius
    /// 当前可见卡片左下角锚点。
    private var anchorOrigin: CGPoint = .zero

    /// 预览当前占几行（1…`previewMaximumLines`），决定卡片高度与预览区高度。
    private var previewLineCount = 1
    private var previewDidScroll = false
    private var previewHeightConstraint: NSLayoutConstraint?
    /// 行数减少后的延迟收矮（见 `lineShrinkDelay`）。
    private var lineShrinkWorkItem: DispatchWorkItem?
    private var pendingShrinkLineCount = 1
    /// 收起防抖：preview 短暂清空时延迟收起，避免抖动。
    private var collapseWorkItem: DispatchWorkItem?
    /// 一次性提示的自动隐藏任务，phase 变化时作废。
    private var transientHideItem: DispatchWorkItem?
    /// `flashWarning` 的 statusLabel 恢复任务，phase 变化时作废。
    private var warningRestoreWorkItem: DispatchWorkItem?
    /// 蓝牙自动切换设备名 1.8s 后回落「录音中」的任务，phase 变化时作废。
    private var deviceHintRestoreWorkItem: DispatchWorkItem?
    /// 预览尾字平滑淡入步进计时器与状态。
    private var previewHighlightTimer: Timer?
    private var previewHighlightState: (fitted: String, prefixLength: Int, step: Int, totalSteps: Int)?
    /// 正处于「校对中」：警告闪现结束后据此恢复流光与键帽。
    private var isCorrecting = false
    private var currentShortcutBadge: HUDShortcutBadge?

    /// 浮窗落点。`.hidden` 时只保留错误类提示，见 `HUDPosition.hidden` 的说明。
    private var hudPosition: HUDPosition = .bottomCenter
    /// 本次听写（或一次性提示）期间的屏幕、插入点与安全区定位器。
    private let anchorResolver = HUDAnchorResolver()

    /// 屏幕参数与无障碍显示选项观察者（RAII 析构自动反注册，兼容 Swift 6 nonisolated deinit）。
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
    private var observerBags: [ObserverBag] = []

    /// 上一次送达的预览原文，用于求公共前缀。
    private var previousPreviewText = ""
    /// 最近一次排版后的预览展示文本，供光标重定位与淡入收尾使用。
    private var currentFittedPreviewText = ""
    /// 本次录音实际使用的输入设备名（常规不常驻展示，仅蓝牙自动切换或警告时展示）。
    private var activeInputDeviceName: String?
    /// 录音期状态行的基准文案。警告闪现结束后要恢复成它。
    private var recordingStatusText = L("录音中")
    /// 识别 / 校对阶段状态行的基准文案。
    private var recognizingStatusText = L("识别中")
    /// 当前会话的 HUD 色板主题（常规听写 vs 紫光改写与回复）。
    private(set) var currentTheme: HUDTheme = .dictation

    // MARK: - 初始化

    convenience init(config: UIConfig) {
        let initialCard = NSRect(
            x: 0, y: 0,
            width: RecordingHUDController.compactWidthRange.lowerBound,
            height: RecordingHUDController.compactHeight
        )
        let panel = HUDPanel(
            contentRect: RecordingHUDController.windowFrame(forCardFrame: initialCard),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        self.init(window: panel)
        self.hudOpacity = config.opacity
        self.hudPosition = config.hudPosition

        panel.isFloatingPanel = true
        panel.becomesKeyOnlyIfNeeded = true
        panel.hidesOnDeactivate = false
        panel.isOpaque = false
        // 使用自绘双层同步阴影（HUDShadowView）替代系统阴影，消除缩放形变时的阴影残影。
        panel.hasShadow = false
        // 提升至 `.statusBar` 层级，避免被 Spotlight / Raycast / 输入法候选栏遮挡。
        panel.level = .statusBar
        panel.backgroundColor = .clear
        panel.isMovableByWindowBackground = false
        // 保持纯展示、完全鼠标穿透。
        panel.ignoresMouseEvents = true
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        panel.appearance = NSAppearance(named: .vibrantDark)
        ensureUIBuilt()
        observeSystemNotifications()
    }

    // MARK: - 公共接口

    /// 当前可见卡片（不含外围透明阴影边距）的屏幕矩形，便于测试与几何验证。
    var visibleCardFrame: NSRect {
        guard let window else { return .zero }
        return Self.cardFrame(forWindowFrame: window.frame)
    }

    /// `.hidden` 下要跳过的"过程类"展示（录音、预览、识别、成功、取消）。
    /// 错误与"没有识别到内容"不受影响——那些信息在别处拿不到，一并静音就成了静默失败。
    private var suppressesProgressHUD: Bool { hudPosition == .hidden }

    /// - Parameters:
    ///   - inputDeviceName: 本次录音实际使用的输入设备名。
    ///   - switchedByAuto: 是否由「自动」策略从蓝牙切换至内置麦克风（仅此时在开头短暂提示设备名）。
    ///   - hint: 顶部行右侧的键帽操作提示。
    func showHUD(
        inputDeviceName: String?,
        switchedByAuto: Bool = false,
        hint: HUDShortcutBadge? = nil,
        theme: HUDTheme = .dictation,
        customStatus: String? = nil
    ) {
        guard !suppressesProgressHUD else { return }
        ensureUIBuilt()
        cancelAllPendingPhaseTimers(includeRecordingTimer: true)
        endCorrectingShimmer()
        previousPreviewText = ""
        currentFittedPreviewText = ""
        refreshAnchors()

        phase = .recording
        currentTheme = theme
        waveformView.theme = theme
        previewCaretLayer.backgroundColor = (theme == .assist ? HUDMotion.assistPeakColor : HUDMotion.recordingPeakColor).cgColor
        startDate = Date()
        isExpanded = false
        previewDidScroll = false
        activeInputDeviceName = inputDeviceName

        if let customStatus, !customStatus.isEmpty {
            recordingStatusText = customStatus
        } else {
            recordingStatusText = Self.recordingStatus(inputDeviceName: inputDeviceName, switchedByAuto: switchedByAuto)
            if switchedByAuto, Self.shortenedDeviceName(inputDeviceName) != nil {
                scheduleDeviceHintRestore()
            }
        }
        setStatus(recordingStatusText)
        setShortcutBadge(hint)

        widthFloor = 0
        currentHudWidth = Self.compactWidth(status: recordingStatusText, badge: hint)
        resetTimeLabel()
        applyPreviewLineCount(1, shouldCommitLayout: false)
        previewLabel.stringValue = displayText(for: "")
        previewLabel.alphaValue = 0
        updatePreviewFadeMask(scrolled: false)
        hidePreviewCaret()

        showIndicator(.waveform)
        waveformView.startListening()
        let tint = theme == .assist ? HUDMotion.assistColor : HUDMotion.recordingColor
        ambientGlowView.setTint(tint, animated: window?.isVisible == true)

        present(height: Self.compactHeight, cornerRadius: Self.compactCornerRadius)
        startTimer()
    }

    func hideHUD() {
        cancelAllPendingPhaseTimers(includeRecordingTimer: true)
        previousPreviewText = ""
        currentFittedPreviewText = ""
        activeInputDeviceName = nil
        clearAnchors()
        endCorrectingShimmer()
        hidePreviewCaret()
        phase = .hidden
        widthFloor = 0
        waveformView.stop()
        dismiss()
    }

    /// 显示流式 partial 文本。本地识别引擎给出的是**全量**预览，整体替换而非追加。
    /// 先算目标宽度 → 排版定行数 → 单事务提交宽/高/圆角/透明度，彻底消灭双动画竞争。
    func showPreview(_ text: String) {
        guard !suppressesProgressHUD, phase == .recording || phase == .recognizing else { return }
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        if !trimmed.isEmpty {
            cancelCollapse()
            let display = displayText(for: text)
            let desiredWidth = max(
                Self.targetWidth(
                    status: statusLabel.stringValue,
                    preview: display,
                    badge: currentShortcutBadge,
                    position: hudPosition
                ),
                widthFloor
            )
            let finalWidth = clampedCardWidth(for: desiredWidth)
            currentHudWidth = finalWidth
            widthFloor = max(widthFloor, finalWidth)

            let fitted = Self.fitPreviewWithCaret(display, hudWidth: finalWidth)
            currentFittedPreviewText = fitted.text
            previewLabel.stringValue = fitted.text
            previewDidScroll = fitted.didScroll
            updatePreviewFadeMask(scrolled: fitted.didScroll)

            let wasExpanded = isExpanded
            isExpanded = true
            setPreviewLineCount(fitted.lineCount, allowsDeferredShrink: wasExpanded)
            applyPreviewHighlight(fitted: fitted.text, display: display, text: text)
            previousPreviewText = text

            commitLayout(animated: true)
            // 若因延迟收矮当前 `previewLineCount` 大于 `fitted.lineCount`，在非翻转坐标系中按高度差平移光标 y，
            // 无需再跑一次 TextKit 排版。
            let adjustedCaret: CGRect? = fitted.caretFrame.map { frame in
                let deltaY = Self.previewHeight(lineCount: previewLineCount) - Self.previewHeight(lineCount: fitted.lineCount)
                return deltaY == 0 ? frame : frame.offsetBy(dx: 0, dy: deltaY)
            }
            applyPreviewCaretFrame(adjustedCaret)
        } else {
            // 宽高都不动，只等防抖收起：短暂清空后很快又有字时，浮窗不必先缩一下再长回来。
            cancelPreviewHighlight()
            previousPreviewText = ""
            currentFittedPreviewText = ""
            previewDidScroll = false
            updatePreviewFadeMask(scrolled: false)
            hidePreviewCaret()
            previewLabel.stringValue = displayText(for: "")
            scheduleCollapse()
        }
    }

    /// 切换到"识别中"状态（松键后等待 final）。
    func setRecognizing(customStatus: String? = nil) {
        guard !suppressesProgressHUD else { return }
        cancelAllPendingPhaseTimers(includeRecordingTimer: true)
        endCorrectingShimmer()
        hidePreviewCaret()
        if let startDate {
            timeLabel.stringValue = Self.timeString(Int(Date().timeIntervalSince(startDate)))
            timeLabel.textColor = effectiveTimeTextColor
        }
        phase = .recognizing
        recognizingStatusText = customStatus ?? L("识别中")
        setStatus(recognizingStatusText)
        setShortcutBadge(nil)
        widenForHeaderIfNeeded()
        showIndicator(.waveform)
        waveformView.startRecognizing()
        let tint = currentTheme == .assist ? HUDMotion.assistAccentColor : HUDMotion.recognizingColor
        ambientGlowView.setTint(tint, animated: true)

        for view in [topRow, previewClipView] {
            if let exhale = HUDMotion.exhaleAnimation(bounds: view.bounds) {
                view.layer?.add(exhale, forKey: "hudExhale")
            }
        }
    }

    /// 本地识别指令已出结果，正在等 `LLMAssistant` 处理或生成。
    /// 键帽严格仅显示 `[Esc] 取消`，绝不显示「跳过」。
    func setAssisting(mode: AssistTask) {
        guard !suppressesProgressHUD else { return }
        guard phase == .recognizing else { return }
        cancelWarningRestore()
        currentTheme = .assist
        waveformView.theme = .assist
        previewCaretLayer.backgroundColor = HUDMotion.assistPeakColor.cgColor
        recognizingStatusText = mode == .generate ? L("生成中…") : L("处理中…")
        setStatus(recognizingStatusText)
        setShortcutBadge(HUDShortcutBadge(key: "Esc", action: L("取消")))
        widenForHeaderIfNeeded()
        waveformView.startCorrecting()
        ambientGlowView.setTint(HUDMotion.assistColor, animated: true)
        isCorrecting = true
        startShimmer()
    }

    /// 流式解析到首行 `<mode>` 标签后，将等待文案从「处理中…」实时更新为「改写中…」/「回复中…」。
    func updateAssistMode(_ mode: AssistMode, preservesOriginal: Bool) {
        guard !suppressesProgressHUD else { return }
        guard phase == .recognizing, currentTheme == .assist else { return }
        recognizingStatusText = mode == .reply ? L("回复中…")
            : (preservesOriginal ? L("改写中 · 保留原文") : L("改写中…"))
        if warningRestoreWorkItem == nil {
            setStatus(recognizingStatusText)
            widenForHeaderIfNeeded()
        }
    }

    func setSelectionWaiting(_ visible: Bool) {
        if visible {
            guard !suppressesProgressHUD else { return }
            showTransient(status: L("正在读取选区…"), message: "", glyph: "text.cursor",
                          color: HUDMotion.assistColor, expanded: false, autoHideAfter: nil,
                          shortcutBadge: HUDShortcutBadge(key: "Esc", action: L("取消")))
        } else if phase == .readingSelection {
            hideHUD()
        }
    }

    /// 改写与回复前置拒止（无选区 / 超限 / 未配置 / 敏感剪贴板）的短时浮窗提示（1.8s，不受「不显示」隐藏）。
    func showAssistRejection(_ message: String) {
        showTransient(
            status: L("已跳过"),
            message: message,
            glyph: "wand.and.stars",
            color: HUDMotion.assistAccentColor,
            expanded: true,
            autoHideAfter: 1.8
        )
        postVoiceOverAnnouncement(message)
    }

    /// 本地识别已出结果，正在等 LLM 校对。
    func setCorrecting(hotkeyDisplay: String? = nil) {
        guard !suppressesProgressHUD else { return }
        guard phase == .recognizing else { return }
        cancelWarningRestore()
        recognizingStatusText = L("校对中…")
        setStatus(recognizingStatusText)
        let skipBadge = RecordingHint.skipCorrectionBadge(hotkeyDisplay: hotkeyDisplay)
        setShortcutBadge(skipBadge)
        widenForHeaderIfNeeded()
        // 波形、微光、文字流光统一切换至星云蓝紫语义，保持校对阶段视觉一致。
        waveformView.startCorrecting()
        ambientGlowView.setTint(HUDMotion.correctingColor, animated: true)
        isCorrecting = true
        startShimmer()
    }

    /// 引擎还在加载而用户在等：只改状态行文案，警告闪现结束后恢复为它。
    func setEngineWait(_ stage: EngineWaitStage) {
        guard !suppressesProgressHUD else { return }
        switch stage {
        case .recording:
            guard phase == .recording else { return }
            cancelDeviceHintRestore()
            recordingStatusText = L("录音中 · 模型加载中…")
            if warningRestoreWorkItem == nil {
                setStatus(recordingStatusText)
                widenForHeaderIfNeeded()
            }
        case .finalizing:
            guard phase == .recognizing, !isCorrecting else { return }
            recognizingStatusText = L("识别中 · 正在加载模型…")
            if warningRestoreWorkItem == nil {
                setStatus(recognizingStatusText)
                widenForHeaderIfNeeded()
            }
        }
    }

    /// 实时音量电平（0…1 量级），驱动 9 柱中心对称滚动声波。
    func updateLevel(_ level: Float) {
        guard phase == .recording else { return }
        waveformView.updateLevel(level)
    }

    /// final 文本插入成功后的一次性反馈（绿色对钩或紫光改写确认），约 0.7s（带撤销键帽时 1.2s）后淡出。
    func showSuccess(
        note: VoiceTyperController.InsertionNote? = nil,
        customStatus: String? = nil,
        theme: HUDTheme = .dictation,
        shortcutBadge: HUDShortcutBadge? = nil
    ) {
        if let note {
            guard !suppressesProgressHUD || note.showsWhenHUDHidden else { return }
            showTransient(
                status: L("已输入 · 未校对"),
                message: note.message,
                glyph: "checkmark.circle.fill",
                color: HUDMotion.recognizingColor,
                expanded: true,
                autoHideAfter: 2.5
            )
            return
        }
        guard !suppressesProgressHUD else { return }
        showTransient(
            status: customStatus ?? L("已输入"),
            message: "",
            glyph: theme == .assist ? "wand.and.stars" : "checkmark.circle.fill",
            color: theme == .assist ? HUDMotion.assistAccentColor : HUDMotion.successColor,
            expanded: false,
            autoHideAfter: shortcutBadge != nil ? 1.2 : 0.7,
            shortcutBadge: shortcutBadge
        )
    }

    /// 一次性错误浮层，约 2.5s 后自动隐藏。
    func showError(_ message: String) {
        let resolved = message.isEmpty ? L("服务异常") : message
        showTransient(
            status: L("错误"),
            message: resolved,
            glyph: "exclamationmark.circle.fill",
            color: HUDMotion.errorColor,
            expanded: true,
            autoHideAfter: 2.5
        )
        postVoiceOverAnnouncement(LF("%@：%@", L("错误"), resolved))
    }

    /// 模型就绪等「用户需要知道、但不属于听写过程」的提示。不受「不显示」影响。
    func showNotice(_ status: String, autoHideAfter: TimeInterval = 3.0) {
        guard phase != .recording, phase != .recognizing else { return }
        showTransient(
            status: status,
            message: "",
            glyph: "checkmark.circle.fill",
            color: HUDMotion.successColor,
            expanded: false,
            autoHideAfter: autoHideAfter
        )
    }

    /// 焦点在密码输入框，已拒绝开始听写。解释类信息，即使浮窗设为「不显示」也提示。
    func showSecureFieldRefusal() {
        let detail = L("当前是密码输入框，VoiceTyper 不会在这里听写")
        showTransient(
            status: L("无法听写"),
            message: detail,
            glyph: "lock.fill",
            color: HUDMotion.recognizingColor,
            expanded: true,
            autoHideAfter: 2.0
        )
        postVoiceOverAnnouncement(detail)
    }

    /// 用户从「最近结果」菜单复制后的确认。用户主动操作，不受「不显示」影响。
    func showCopiedToClipboard() {
        guard phase != .recording, phase != .recognizing, phase != .readingSelection else { return }
        showTransient(
            status: L("已复制到剪贴板"),
            message: "",
            glyph: "doc.on.clipboard.fill",
            color: HUDMotion.successColor,
            expanded: false,
            autoHideAfter: 0.9
        )
        postVoiceOverAnnouncement(L("已复制到剪贴板"))
    }

    /// 识别跑通但结果为空的一次性提示。
    func showNoSpeech() {
        guard phase != .readingSelection else { return }
        let detail = L("没听到说话内容，请确认麦克风未静音、输入设备选择正确。")
        showTransient(
            status: L("没有识别到内容"),
            message: detail,
            glyph: "waveform.slash",
            color: HUDMotion.recognizingColor,
            expanded: true,
            autoHideAfter: 2.5
        )
        postVoiceOverAnnouncement(LF("%@。%@", L("没有识别到内容"), detail))
    }

    /// "已取消"提示浮层，约 1.0s 后自动隐藏（用户按 Esc 取消录音）。
    func showCanceled() {
        guard !suppressesProgressHUD, phase != .readingSelection else { return }
        showTransient(
            status: L("已取消"),
            message: "",
            glyph: "xmark.circle.fill",
            color: HUDMotion.canceledColor,
            expanded: false,
            autoHideAfter: 1.0
        )
    }

    /// 录音中或识别中的非致命提示（如静音探针、设备变化、上一段尚未完成）。
    /// 录音期附加当前输入设备名线索，方便第一时间排查静音麦克风。
    func flashWarning(_ message: String) {
        guard phase == .recording || phase == .recognizing else { return }
        cancelWarningRestore()
        stopShimmer()
        let displayMessage = phase == .recording
            ? Self.warningStatus(message, inputDeviceName: activeInputDeviceName)
            : (message.isEmpty ? L("识别提示") : message)
        statusLabel.stringValue = displayMessage
        statusLabel.textColor = HUDMotion.recognizingColor
        // 警告闪现期间临时隐藏键帽腾出空间，但不清除 currentShortcutBadge，恢复时一并还原。
        keycapBadgeView.isHidden = true
        widenForWarning(displayMessage)

        let item = DispatchWorkItem { [weak self] in
            guard let self else { return }
            self.restoreStatusLabel()
        }
        warningRestoreWorkItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.4, execute: item)
    }

    private var effectiveStatusTextColor: NSColor {
        HUDMotion.increaseContrast ? Self.highContrastStatusTextColor : Self.statusTextColor
    }

    private var effectiveTimeTextColor: NSColor {
        HUDMotion.increaseContrast ? Self.highContrastTimeTextColor : Self.timeTextColor
    }

    private func setStatus(_ text: String) {
        statusLabel.stringValue = text
        statusLabel.textColor = effectiveStatusTextColor
    }

    private func setShortcutBadge(_ badge: HUDShortcutBadge?) {
        currentShortcutBadge = badge
        keycapBadgeView.setBadge(badge)
    }

    private func restoreStatusLabel() {
        warningRestoreWorkItem = nil
        switch phase {
        case .recording:
            setStatus(recordingStatusText)
            keycapBadgeView.setBadge(currentShortcutBadge)
        case .recognizing:
            setStatus(recognizingStatusText)
            keycapBadgeView.setBadge(currentShortcutBadge)
            if isCorrecting { startShimmer() }
        case .hidden, .transient, .readingSelection:
            statusLabel.textColor = effectiveStatusTextColor
        }
    }

    // MARK: - 「校对中」流光

    private func startShimmer() {
        stopShimmer()
        guard let mask = HUDMotion.shimmerMask(for: statusLabel.bounds) else { return }
        statusLabel.layer?.mask = mask
    }

    private func stopShimmer() {
        statusLabel.layer?.mask = nil
    }

    private func endCorrectingShimmer() {
        isCorrecting = false
        stopShimmer()
    }

    private func syncShimmerFrame() {
        guard let mask = statusLabel.layer?.mask else { return }
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        mask.frame = statusLabel.bounds
        CATransaction.commit()
    }

    private func updatePosition(_ position: HUDPosition) {
        if hudPosition != position { anchorResolver.markUnresolved() }
        hudPosition = position
    }

    /// 应用已保存的 UI 配置（就地生效，不重建实例）。
    func updateConfig(_ config: UIConfig) {
        ensureUIBuilt()
        hudOpacity = config.opacity
        updatePosition(config.hudPosition)
        applyDimOpacity()
        if suppressesProgressHUD, phase == .recording || phase == .recognizing || phase == .readingSelection {
            hideHUD()
        }
    }

    /// 临时以给定位置预览浮窗（设置页切换浮窗位置时立即展示示例）。
    func previewPosition(_ position: HUDPosition) {
        updatePosition(position)
        guard position != .hidden else {
            if phase == .transient { hideHUD() }
            return
        }
        clearAnchors()
        previewOpacity(hudOpacity)
    }

    /// 临时以给定不透明度预览 HUD 背景（设置页透明度滑杆用）。
    func previewOpacity(_ opacity: Double) {
        ensureUIBuilt()
        hudOpacity = opacity
        applyDimOpacity()

        guard !suppressesProgressHUD else { return }
        switch phase {
        case .recording, .recognizing, .readingSelection:
            return
        case .hidden, .transient:
            break
        }

        cancelAllPendingPhaseTimers(includeRecordingTimer: true)
        endCorrectingShimmer()
        phase = .transient
        setStatus(L("背景预览"))
        setShortcutBadge(nil)
        resetTimeLabel()
        previewLabel.alphaValue = 0
        previewDidScroll = false
        updatePreviewFadeMask(scrolled: false)
        hidePreviewCaret()
        showIndicator(.glyph)
        setGlyph(symbol: "sparkles", color: HUDMotion.successColor)
        ambientGlowView.setTint(HUDMotion.successColor, animated: false)
        waveformView.stop()

        isExpanded = false
        widthFloor = 0
        applyPreviewLineCount(1, shouldCommitLayout: false)
        currentHudWidth = clampedCardWidth(for: Self.transientCompactWidth(status: statusLabel.stringValue))

        if window?.isVisible != true {
            present(height: Self.compactHeight, cornerRadius: Self.compactCornerRadius)
        } else {
            commitLayout(animated: true)
        }

        cancelTransientHide()
        let item = DispatchWorkItem { [weak self] in
            guard let self, self.phase == .transient else { return }
            self.hideHUD()
        }
        transientHideItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.0, execute: item)
    }

    // MARK: - 预览行数管理

    /// 更新预览区行数：变高或从紧凑态展开时立即生效；已展开且录音/识别中行数减少则延迟 `lineShrinkDelay`。
    private func setPreviewLineCount(_ lines: Int, allowsDeferredShrink: Bool) {
        let clamped = max(1, min(Self.previewMaximumLines, lines))
        let defersShrink = allowsDeferredShrink
            && clamped < previewLineCount
            && (phase == .recording || phase == .recognizing)
        guard defersShrink else {
            cancelLineShrink()
            applyPreviewLineCount(clamped, shouldCommitLayout: false)
            return
        }
        pendingShrinkLineCount = clamped
        guard lineShrinkWorkItem == nil else { return }
        let item = DispatchWorkItem { [weak self] in
            guard let self else { return }
            self.lineShrinkWorkItem = nil
            self.applyPreviewLineCount(self.pendingShrinkLineCount, shouldCommitLayout: true)
        }
        lineShrinkWorkItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.lineShrinkDelay, execute: item)
    }

    private func applyPreviewLineCount(_ lines: Int, shouldCommitLayout: Bool) {
        guard lines != previewLineCount else { return }
        previewLineCount = lines
        previewHeightConstraint?.constant = Self.previewHeight(lineCount: lines)
        if shouldCommitLayout, isExpanded, window?.isVisible == true {
            commitLayout(animated: true)
            if !currentFittedPreviewText.isEmpty {
                updatePreviewCaret(for: currentFittedPreviewText, hudWidth: currentHudWidth)
            }
        }
    }

    private func cancelLineShrink() {
        lineShrinkWorkItem?.cancel()
        lineShrinkWorkItem = nil
    }

    // MARK: - 预览顶部渐隐、尾字平滑淡入与脉冲光标

    private func updatePreviewFadeMask(scrolled: Bool) {
        guard scrolled else {
            previewClipView.layer?.mask = nil
            return
        }
        if previewClipView.layer?.mask !== previewFadeMask {
            previewClipView.layer?.mask = previewFadeMask
        }
        syncPreviewFadeMaskFrame()
    }

    private func syncPreviewFadeMaskFrame() {
        guard previewClipView.layer?.mask === previewFadeMask else { return }
        let bounds = previewClipView.bounds
        let fadeHeight: CGFloat = 10
        let ratio = min(0.24, fadeHeight / max(bounds.height, 1))
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        previewFadeMask.frame = bounds
        previewFadeMask.locations = [0.0, NSNumber(value: ratio), 1.0]
        CATransaction.commit()
    }

    /// 预览与上一次公共前缀之后的部分以柔和透明度起手，在 0.26s 内平滑淡入到主色。
    private func applyPreviewHighlight(fitted: String, display: String, text: String) {
        cancelPreviewHighlight()
        guard !HUDMotion.reduceMotion, !previousPreviewText.isEmpty, text != previousPreviewText else { return }
        let divergence = Self.commonPrefixLength(previousPreviewText, text)
        let start = Self.highlightStart(divergence: divergence, displayCount: display.count, fittedCount: fitted.count)
        guard start < fitted.count else { return }

        let characters = Array(fitted)
        let prefixLength = String(characters.prefix(start)).utf16.count
        let totalSteps = 8
        let stepInterval = Self.previewHighlightDuration / Double(totalSteps)

        previewHighlightState = (fitted: fitted, prefixLength: prefixLength, step: 0, totalSteps: totalSteps)
        renderPreviewHighlight(fitted: fitted, prefixLength: prefixLength, tailAlpha: 0.50)

        let timer = Timer(timeInterval: stepInterval, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated {
                self?.stepPreviewHighlight()
            }
        }
        RunLoop.main.add(timer, forMode: .common)
        previewHighlightTimer = timer
    }

    private func stepPreviewHighlight() {
        guard var state = previewHighlightState else {
            cancelPreviewHighlight()
            return
        }
        state.step += 1
        if state.step >= state.totalSteps {
            let fitted = state.fitted
            cancelPreviewHighlight()
            previewLabel.stringValue = fitted
            return
        }
        previewHighlightState = state
        // ease-out 平滑曲线：相对 `labelColor` 的透明度比例 0.50 → 1.0，终点与 `NSColor.labelColor` 无缝衔接。
        let progress = CGFloat(state.step) / CGFloat(state.totalSteps)
        let eased = 1.0 - pow(1.0 - progress, 2)
        renderPreviewHighlight(
            fitted: state.fitted,
            prefixLength: state.prefixLength,
            tailAlpha: 0.50 + 0.50 * eased
        )
    }

    private func renderPreviewHighlight(fitted: String, prefixLength: Int, tailAlpha: CGFloat) {
        let paragraph = NSMutableParagraphStyle()
        paragraph.alignment = previewLabel.alignment
        paragraph.lineBreakMode = .byWordWrapping
        let font = previewLabel.font ?? Self.previewFont
        let baseColor = NSColor.labelColor
        let baseRGB = baseColor.usingColorSpace(.sRGB) ?? NSColor(white: 1.0, alpha: 0.88)
        let tailColor = NSColor(
            srgbRed: baseRGB.redComponent,
            green: baseRGB.greenComponent,
            blue: baseRGB.blueComponent,
            alpha: baseRGB.alphaComponent * tailAlpha
        )
        let attributed = NSMutableAttributedString(string: fitted, attributes: [
            .font: font,
            .foregroundColor: baseColor,
            .paragraphStyle: paragraph,
        ])
        let tailRange = NSRange(location: prefixLength, length: attributed.length - prefixLength)
        attributed.addAttribute(
            .foregroundColor,
            value: tailColor,
            range: tailRange
        )
        previewLabel.attributedStringValue = attributed
    }

    private func cancelPreviewHighlight() {
        previewHighlightTimer?.invalidate()
        previewHighlightTimer = nil
        previewHighlightState = nil
    }

    private func updatePreviewCaret(for fittedText: String, hudWidth: CGFloat) {
        guard phase == .recording,
              !HUDMotion.reduceMotion,
              !fittedText.isEmpty,
              let caretFrame = Self.previewCaretFrame(
                  for: fittedText,
                  hudWidth: hudWidth,
                  clipHeight: Self.previewHeight(lineCount: previewLineCount)
              )
        else {
            hidePreviewCaret()
            return
        }
        applyPreviewCaretFrame(caretFrame)
    }

    private func applyPreviewCaretFrame(_ caretFrame: CGRect?) {
        guard phase == .recording,
              !HUDMotion.reduceMotion,
              let caretFrame else {
            hidePreviewCaret()
            return
        }

        CATransaction.begin()
        CATransaction.setDisableActions(true)
        previewCaretLayer.frame = caretFrame
        previewCaretLayer.isHidden = false
        CATransaction.commit()

        if previewCaretLayer.animation(forKey: "caretPulse") == nil,
           let pulse = HUDMotion.caretPulseAnimation() {
            previewCaretLayer.add(pulse, forKey: "caretPulse")
        }
    }

    private func hidePreviewCaret() {
        previewCaretLayer.removeAnimation(forKey: "caretPulse")
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        previewCaretLayer.isHidden = true
        CATransaction.commit()
    }

    // MARK: - 一次性提示

    private func showTransient(
        status: String,
        message: String,
        glyph: String,
        color: NSColor,
        expanded: Bool,
        autoHideAfter: TimeInterval?,
        shortcutBadge: HUDShortcutBadge? = nil
    ) {
        ensureUIBuilt()
        cancelAllPendingPhaseTimers(includeRecordingTimer: true)
        startDate = nil
        endCorrectingShimmer()
        hidePreviewCaret()
        phase = autoHideAfter == nil ? .readingSelection : .transient

        setStatus(status)
        setShortcutBadge(shortcutBadge)
        resetTimeLabel()
        showIndicator(.glyph)
        waveformView.stop()
        setGlyph(symbol: glyph, color: color)
        ambientGlowView.setTint(color, animated: window?.isVisible == true)

        glyphView.layer?.add(
            HUDMotion.popInAnimation(bounds: CGRect(x: 0, y: 0, width: Self.glyphSize, height: Self.glyphSize)),
            forKey: "hudPopIn"
        )
        statusLabel.layer?.add(HUDMotion.textRiseAnimation(), forKey: "hudTextRise")

        if window?.isVisible != true {
            refreshAnchors()
        }

        if expanded {
            let desiredWidth = max(
                Self.targetWidth(status: status, preview: message, badge: shortcutBadge, position: hudPosition),
                Self.transientCompactWidth(status: status, badge: shortcutBadge)
            )
            let finalWidth = clampedCardWidth(for: desiredWidth)
            currentHudWidth = finalWidth
            widthFloor = finalWidth
            let fitted = Self.fitPreview(message, hudWidth: finalWidth)
            currentFittedPreviewText = fitted.text
            previewLabel.stringValue = fitted.text
            previewDidScroll = fitted.didScroll
            updatePreviewFadeMask(scrolled: fitted.didScroll)
            applyPreviewLineCount(fitted.lineCount, shouldCommitLayout: false)
            isExpanded = true
        } else {
            // 紧凑确认胶囊（「已输入」「已改写」「已取消」等）：优雅收敛为小胶囊。
            widthFloor = 0
            currentHudWidth = clampedCardWidth(for: Self.transientCompactWidth(status: status, badge: shortcutBadge))
            currentFittedPreviewText = ""
            previewLabel.stringValue = message
            previewDidScroll = false
            updatePreviewFadeMask(scrolled: false)
            applyPreviewLineCount(1, shouldCommitLayout: false)
            isExpanded = false
        }

        let targetHeight = isExpanded ? currentExpandedHeight : Self.compactHeight
        let targetRadius = isExpanded ? Self.expandedCornerRadius : Self.compactCornerRadius
        if window?.isVisible == true {
            commitLayout(animated: true)
        } else {
            previewLabel.alphaValue = isExpanded ? 1 : 0
            present(height: targetHeight, cornerRadius: targetRadius)
        }

        guard let autoHideAfter else { return }
        let item = DispatchWorkItem { [weak self] in
            guard let self, self.phase == .transient else { return }
            self.hideHUD()
        }
        transientHideItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + autoHideAfter, execute: item)
    }

    // MARK: - 窗口定位、单事务布局与入场/退场动画

    /// 浮窗出现时确定一次落屏、插入点、鼠标快照及插入点展开方向（委托给 `HUDAnchorResolver`）。
    private func refreshAnchors() {
        anchorResolver.refresh(for: hudPosition)
    }

    private func clearAnchors() {
        anchorResolver.clear()
    }

    private func clampedCardWidth(for requestedWidth: CGFloat) -> CGFloat {
        anchorResolver.clampedCardWidth(for: requestedWidth, position: hudPosition)
    }

    /// 计算可见卡片的最终宽度与左下角原点，确保卡片不越出可见屏幕。
    private func layoutMetrics(for requestedWidth: CGFloat, height: CGFloat) -> (origin: CGPoint, width: CGFloat) {
        anchorResolver.layoutMetrics(
            for: requestedWidth,
            height: height,
            position: hudPosition,
            flipMouseWhenCramped: true
        )
    }

    /// 头部状态文案或键帽变长时按需加宽（只增不减）。
    private func widenForHeaderIfNeeded() {
        guard window?.isVisible == true else { return }
        let desired = max(
            Self.targetWidth(
                status: statusLabel.stringValue,
                preview: previousPreviewText,
                badge: currentShortcutBadge,
                position: hudPosition
            ),
            widthFloor
        )
        let finalWidth = clampedCardWidth(for: desired)
        guard finalWidth > currentHudWidth else { return }
        currentHudWidth = finalWidth
        widthFloor = max(widthFloor, finalWidth)
        commitLayout(animated: true)
    }

    /// 警告闪现文字较长时放宽至单行可读（封顶当前位置最大宽度）。
    private func widenForWarning(_ warning: String) {
        guard window?.isVisible == true else { return }
        let needed = Self.compactWidth(status: warning, badge: nil)
        let expandedNeed = ceil((warning as NSString).size(withAttributes: [.font: Self.statusFont]).width)
            + Self.waveformWidth + Self.topRowSpacing * 3 + 56 + Self.contentHorizontalInset * 2
        let desired = max(max(needed, expandedNeed), widthFloor)
        let finalWidth = clampedCardWidth(for: desired)
        guard finalWidth > currentHudWidth else { return }
        currentHudWidth = finalWidth
        widthFloor = max(widthFloor, finalWidth)
        commitLayout(animated: true)
    }

    /// 单事务提交卡片尺寸、位置、圆角与预览透明度，消除多动画竞争。
    private func commitLayout(animated: Bool) {
        guard let window, window.isVisible else {
            previewLabel.alphaValue = isExpanded ? 1 : 0
            return
        }
        let targetHeight = isExpanded ? currentExpandedHeight : Self.compactHeight
        let targetRadius = isExpanded ? Self.expandedCornerRadius : Self.compactCornerRadius
        let metrics = layoutMetrics(for: currentHudWidth, height: targetHeight)
        anchorOrigin = metrics.origin
        currentHudWidth = metrics.width

        let cardRect = NSRect(origin: anchorOrigin, size: NSSize(width: currentHudWidth, height: targetHeight))
        let targetWindowFrame = Self.windowFrame(forCardFrame: cardRect)
        let targetPreviewAlpha: CGFloat = isExpanded ? 1 : 0

        applyCornerRadius(targetRadius)

        guard window.frame != targetWindowFrame || abs(previewLabel.alphaValue - targetPreviewAlpha) > 0.001 else {
            return
        }

        guard animated else {
            window.setFrame(targetWindowFrame, display: true)
            previewLabel.alphaValue = targetPreviewAlpha
            return
        }

        // 「减少动态效果」开启时绝不对窗口 frame 做位移/缩放滑移，仅做短淡入淡出。
        if HUDMotion.reduceMotion {
            window.setFrame(targetWindowFrame, display: true)
            NSAnimationContext.runAnimationGroup { ctx in
                ctx.duration = HUDMotion.reducedMotionDuration
                ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
                previewLabel.animator().alphaValue = targetPreviewAlpha
            }
            return
        }

        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = HUDMotion.layoutTransitionDuration
            ctx.timingFunction = HUDMotion.fluidTimingFunction
            window.animator().setFrame(targetWindowFrame, display: true)
            previewLabel.animator().alphaValue = targetPreviewAlpha
        }
    }

    private func applyCornerRadius(_ radius: CGFloat) {
        guard currentCornerRadius != radius else { return }
        currentCornerRadius = radius
        surface.cornerRadius = radius
        foregroundClipView.layer?.cornerRadius = radius
        ambientGlowView.cardCornerRadius = radius
        opticalBorderView.cardCornerRadius = radius
        shadowView.cardCornerRadius = radius
    }

    /// 带入场动画呈现窗口（alpha 0→1 + 上移 8pt，流畅减速曲线）。
    private func present(height: CGFloat, cornerRadius: CGFloat) {
        guard let window else { return }
        if !anchorResolver.isResolved { refreshAnchors() }
        let metrics = layoutMetrics(for: currentHudWidth, height: height)
        anchorOrigin = metrics.origin
        currentHudWidth = metrics.width
        if phase == .recording || phase == .recognizing {
            widthFloor = max(widthFloor, currentHudWidth)
        }
        applyCornerRadius(cornerRadius)

        let endCardFrame = NSRect(origin: anchorOrigin, size: NSSize(width: currentHudWidth, height: height))
        let endWindowFrame = Self.windowFrame(forCardFrame: endCardFrame)

        // 已可见（连读：上一次成功/错误提示或其淡出动画还没结束）时平滑过渡就位，不重放入场跳动。
        if window.isVisible {
            if HUDMotion.reduceMotion {
                window.setFrame(endWindowFrame, display: true)
                NSAnimationContext.runAnimationGroup { ctx in
                    ctx.duration = HUDMotion.reducedMotionDuration
                    ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
                    window.animator().alphaValue = 1
                    previewLabel.animator().alphaValue = isExpanded ? 1 : 0
                }
            } else {
                NSAnimationContext.runAnimationGroup { ctx in
                    ctx.duration = 0.16
                    ctx.timingFunction = HUDMotion.fluidTimingFunction
                    window.animator().setFrame(endWindowFrame, display: true)
                    window.animator().alphaValue = 1
                    previewLabel.animator().alphaValue = isExpanded ? 1 : 0
                }
            }
            return
        }

        let reduceMotion = HUDMotion.reduceMotion
        let startWindowFrame = reduceMotion
            ? endWindowFrame
            : NSRect(
                x: endWindowFrame.minX,
                y: endWindowFrame.minY - HUDMotion.presentOffsetY,
                width: endWindowFrame.width,
                height: endWindowFrame.height
            )

        window.setFrame(startWindowFrame, display: false)
        window.alphaValue = 0
        window.orderFrontRegardless()

        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = reduceMotion ? HUDMotion.reducedMotionDuration : HUDMotion.presentDuration
            ctx.timingFunction = reduceMotion
                ? CAMediaTimingFunction(name: .easeOut)
                : HUDMotion.fluidTimingFunction
            if !reduceMotion {
                window.animator().setFrame(endWindowFrame, display: true)
            }
            window.animator().alphaValue = 1
        }
    }

    private func dismiss() {
        guard let window, window.isVisible else {
            window?.orderOut(nil)
            return
        }
        let reduceMotion = HUDMotion.reduceMotion
        let currentFrame = window.frame
        let endFrame = reduceMotion
            ? currentFrame
            : NSRect(
                x: currentFrame.minX,
                y: currentFrame.minY - HUDMotion.dismissOffsetY,
                width: currentFrame.width,
                height: currentFrame.height
            )

        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = reduceMotion ? HUDMotion.reducedMotionDuration : HUDMotion.dismissDuration
            ctx.timingFunction = CAMediaTimingFunction(name: .easeIn)
            window.animator().alphaValue = 0
            if !reduceMotion {
                window.animator().setFrame(endFrame, display: true)
            }
        } completionHandler: { [weak self] in
            MainActor.assumeIsolated {
                guard let self, let window = self.window else { return }
                // 淡出期间若重新显示（phase 非 hidden）则不真正下线。
                if self.phase == .hidden {
                    window.orderOut(nil)
                    window.alphaValue = 1
                }
            }
        }
    }

    private func scheduleCollapse() {
        cancelCollapse()
        let item = DispatchWorkItem { [weak self] in
            guard let self, self.isExpanded else { return }
            self.isExpanded = false
            self.applyPreviewLineCount(1, shouldCommitLayout: false)
            self.commitLayout(animated: true)
        }
        collapseWorkItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.6, execute: item)
    }

    private func cancelCollapse() {
        collapseWorkItem?.cancel()
        collapseWorkItem = nil
    }

    private func cancelTransientHide() {
        transientHideItem?.cancel()
        transientHideItem = nil
    }

    private func cancelWarningRestore() {
        warningRestoreWorkItem?.cancel()
        warningRestoreWorkItem = nil
    }

    private func scheduleDeviceHintRestore() {
        cancelDeviceHintRestore()
        let item = DispatchWorkItem { [weak self] in
            guard let self, self.phase == .recording else { return }
            self.deviceHintRestoreWorkItem = nil
            self.recordingStatusText = L("录音中")
            if self.warningRestoreWorkItem == nil {
                self.setStatus(self.recordingStatusText)
            }
        }
        deviceHintRestoreWorkItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.autoSwitchDeviceHintDuration, execute: item)
    }

    /// 统一清理阶段切换或退出时所有在飞定时器，防止旧阶段任务跨阶段触发竞态。
    private func cancelAllPendingPhaseTimers(includeRecordingTimer: Bool) {
        if includeRecordingTimer {
            timer?.invalidate()
            timer = nil
        }
        cancelCollapse()
        cancelTransientHide()
        cancelWarningRestore()
        cancelDeviceHintRestore()
        cancelLineShrink()
        cancelPreviewHighlight()
    }

    private func cancelDeviceHintRestore() {
        deviceHintRestoreWorkItem?.cancel()
        deviceHintRestoreWorkItem = nil
    }

    // MARK: - 前导核心指示器（声波 / 结果图标二选一）

    private enum IndicatorKind {
        case waveform
        case glyph
    }

    private func showIndicator(_ kind: IndicatorKind) {
        switch kind {
        case .waveform:
            waveformView.isHidden = false
            glyphView.isHidden = true
        case .glyph:
            waveformView.isHidden = true
            glyphView.isHidden = false
        }
    }

    private func setGlyph(symbol: String, color: NSColor) {
        let config = NSImage.SymbolConfiguration(pointSize: 13.5, weight: .semibold)
        let image = NSImage(systemSymbolName: symbol, accessibilityDescription: nil)?
            .withSymbolConfiguration(config)
        glyphView.image = image
        glyphView.contentTintColor = color
    }

    // MARK: - UI 构建

    private func ensureUIBuilt() {
        guard !hasBuiltUI else { return }
        buildUI()
        hasBuiltUI = true
    }

    private func buildUI() {
        guard let contentView = window?.contentView else { return }
        contentView.wantsLayer = true
        contentView.layer?.backgroundColor = NSColor.clear.cgColor

        shadowView.translatesAutoresizingMaskIntoConstraints = false
        shadowView.cardInsets = Self.shadowOutset
        shadowView.cardCornerRadius = currentCornerRadius

        cardContainer.wantsLayer = true
        cardContainer.layer?.backgroundColor = NSColor.clear.cgColor
        cardContainer.translatesAutoresizingMaskIntoConstraints = false

        // 玻璃材质主体：绝不对其做 layer.transform。
        let surfaceView = surface.hostView
        surface.cornerRadius = currentCornerRadius

        ambientGlowView.translatesAutoresizingMaskIntoConstraints = false
        ambientGlowView.cardCornerRadius = currentCornerRadius

        opticalBorderView.translatesAutoresizingMaskIntoConstraints = false
        opticalBorderView.cardCornerRadius = currentCornerRadius

        foregroundClipView.wantsLayer = true
        foregroundClipView.layer?.backgroundColor = NSColor.clear.cgColor
        foregroundClipView.layer?.masksToBounds = true
        foregroundClipView.layer?.cornerCurve = .continuous
        foregroundClipView.layer?.cornerRadius = currentCornerRadius
        foregroundClipView.translatesAutoresizingMaskIntoConstraints = false

        glyphView.translatesAutoresizingMaskIntoConstraints = false
        glyphView.imageScaling = .scaleProportionallyDown
        glyphView.wantsLayer = true
        glyphView.isHidden = true

        waveformView.translatesAutoresizingMaskIntoConstraints = false

        statusLabel.font = Self.statusFont
        statusLabel.textColor = Self.statusTextColor
        statusLabel.alignment = .left
        statusLabel.wantsLayer = true
        statusLabel.postsFrameChangedNotifications = true
        NotificationCenter.default.addObserver(
            self,
            selector: #selector(handleStatusLabelFrameDidChange(_:)),
            name: NSView.frameDidChangeNotification,
            object: statusLabel
        )
        statusLabel.lineBreakMode = .byTruncatingTail
        statusLabel.cell?.usesSingleLineMode = true
        statusLabel.cell?.wraps = false
        statusLabel.setContentHuggingPriority(.defaultLow, for: .horizontal)
        statusLabel.setContentCompressionResistancePriority(.defaultHigh, for: .horizontal)

        timeLabel.font = Self.timeFont
        timeLabel.textColor = Self.timeTextColor
        timeLabel.alignment = .right
        timeLabel.setContentCompressionResistancePriority(.required, for: .horizontal)
        timeLabel.setContentHuggingPriority(.required, for: .horizontal)

        let spacer = NSView()
        spacer.translatesAutoresizingMaskIntoConstraints = false
        spacer.setContentHuggingPriority(.defaultLow, for: .horizontal)
        spacer.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)

        // 顶部行：单一核心指示器（声波或图标） + 状态标签 + 弹性空白 + 可选键帽徽章 + 计时。
        [waveformView, glyphView, statusLabel, spacer, keycapBadgeView, timeLabel].forEach {
            topRow.addArrangedSubview($0)
        }
        topRow.wantsLayer = true
        topRow.orientation = .horizontal
        topRow.alignment = .centerY
        topRow.distribution = .fill
        topRow.spacing = Self.topRowSpacing
        topRow.detachesHiddenViews = true
        topRow.translatesAutoresizingMaskIntoConstraints = false

        previewClipView.wantsLayer = true
        previewClipView.layer?.masksToBounds = true
        previewClipView.postsBoundsChangedNotifications = true
        previewClipView.postsFrameChangedNotifications = true
        NotificationCenter.default.addObserver(
            self,
            selector: #selector(handlePreviewClipFrameDidChange(_:)),
            name: NSView.frameDidChangeNotification,
            object: previewClipView
        )
        previewClipView.translatesAutoresizingMaskIntoConstraints = false

        // 顶部渐隐遮罩（非翻转坐标系：y=1 为顶部，y=0 为底部）。
        previewFadeMask.startPoint = CGPoint(x: 0.5, y: 1.0)
        previewFadeMask.endPoint = CGPoint(x: 0.5, y: 0.0)
        previewFadeMask.colors = [
            NSColor(white: 1.0, alpha: 0.26).cgColor,
            NSColor.white.cgColor,
            NSColor.white.cgColor,
        ]
        previewFadeMask.locations = [0.0, 0.2, 1.0]

        Self.configurePreviewLabel(previewLabel)
        previewLabel.alphaValue = 0
        previewLabel.translatesAutoresizingMaskIntoConstraints = false
        previewClipView.addSubview(previewLabel)

        // 录音态脉冲输入光标（纯覆盖层，不改变字符串折行）。
        previewCaretLayer.backgroundColor = HUDMotion.recordingPeakColor.cgColor
        previewCaretLayer.cornerRadius = Self.previewCaretSize.width / 2
        previewCaretLayer.isHidden = true
        previewClipView.layer?.addSublayer(previewCaretLayer)

        contentView.addSubview(shadowView)
        contentView.addSubview(cardContainer)

        cardContainer.addSubview(surfaceView)
        cardContainer.addSubview(ambientGlowView)
        cardContainer.addSubview(foregroundClipView)
        cardContainer.addSubview(opticalBorderView)
        foregroundClipView.addSubview(topRow)
        foregroundClipView.addSubview(previewClipView)

        NSLayoutConstraint.activate([
            shadowView.leadingAnchor.constraint(equalTo: contentView.leadingAnchor),
            shadowView.trailingAnchor.constraint(equalTo: contentView.trailingAnchor),
            shadowView.topAnchor.constraint(equalTo: contentView.topAnchor),
            shadowView.bottomAnchor.constraint(equalTo: contentView.bottomAnchor),

            cardContainer.leadingAnchor.constraint(equalTo: contentView.leadingAnchor, constant: Self.shadowOutset.left),
            cardContainer.trailingAnchor.constraint(equalTo: contentView.trailingAnchor, constant: -Self.shadowOutset.right),
            cardContainer.topAnchor.constraint(equalTo: contentView.topAnchor, constant: Self.shadowOutset.top),
            cardContainer.bottomAnchor.constraint(equalTo: contentView.bottomAnchor, constant: -Self.shadowOutset.bottom),

            surfaceView.leadingAnchor.constraint(equalTo: cardContainer.leadingAnchor),
            surfaceView.trailingAnchor.constraint(equalTo: cardContainer.trailingAnchor),
            surfaceView.topAnchor.constraint(equalTo: cardContainer.topAnchor),
            surfaceView.bottomAnchor.constraint(equalTo: cardContainer.bottomAnchor),

            ambientGlowView.leadingAnchor.constraint(equalTo: cardContainer.leadingAnchor),
            ambientGlowView.trailingAnchor.constraint(equalTo: cardContainer.trailingAnchor),
            ambientGlowView.topAnchor.constraint(equalTo: cardContainer.topAnchor),
            ambientGlowView.bottomAnchor.constraint(equalTo: cardContainer.bottomAnchor),

            foregroundClipView.leadingAnchor.constraint(equalTo: cardContainer.leadingAnchor),
            foregroundClipView.trailingAnchor.constraint(equalTo: cardContainer.trailingAnchor),
            foregroundClipView.topAnchor.constraint(equalTo: cardContainer.topAnchor),
            foregroundClipView.bottomAnchor.constraint(equalTo: cardContainer.bottomAnchor),

            opticalBorderView.leadingAnchor.constraint(equalTo: cardContainer.leadingAnchor),
            opticalBorderView.trailingAnchor.constraint(equalTo: cardContainer.trailingAnchor),
            opticalBorderView.topAnchor.constraint(equalTo: cardContainer.topAnchor),
            opticalBorderView.bottomAnchor.constraint(equalTo: cardContainer.bottomAnchor),

            glyphView.widthAnchor.constraint(equalToConstant: Self.glyphSize),
            glyphView.heightAnchor.constraint(equalToConstant: Self.glyphSize),

            waveformView.widthAnchor.constraint(equalToConstant: Self.waveformWidth),
            waveformView.heightAnchor.constraint(equalToConstant: 22),

            topRow.leadingAnchor.constraint(equalTo: foregroundClipView.leadingAnchor, constant: Self.contentHorizontalInset),
            topRow.trailingAnchor.constraint(equalTo: foregroundClipView.trailingAnchor, constant: -Self.contentHorizontalInset),
            topRow.topAnchor.constraint(equalTo: foregroundClipView.topAnchor, constant: Self.topInset),
            topRow.heightAnchor.constraint(equalToConstant: Self.topRowHeight),

            previewClipView.leadingAnchor.constraint(equalTo: foregroundClipView.leadingAnchor, constant: Self.contentHorizontalInset),
            previewClipView.trailingAnchor.constraint(equalTo: foregroundClipView.trailingAnchor, constant: -Self.contentHorizontalInset),
            previewClipView.topAnchor.constraint(equalTo: topRow.bottomAnchor, constant: Self.previewTopSpacing),

            previewLabel.leadingAnchor.constraint(equalTo: previewClipView.leadingAnchor),
            previewLabel.trailingAnchor.constraint(equalTo: previewClipView.trailingAnchor),
            previewLabel.topAnchor.constraint(equalTo: previewClipView.topAnchor),
            previewLabel.heightAnchor.constraint(equalTo: previewClipView.heightAnchor),
        ])

        let previewHeight = previewClipView.heightAnchor.constraint(equalToConstant: Self.previewHeight(lineCount: 1))
        previewHeight.isActive = true
        previewHeightConstraint = previewHeight

        applyAccessibilityAppearance()
        previewLabel.stringValue = displayText(for: "")
    }

    private func observeSystemNotifications() {
        let screenToken = NotificationCenter.default.addObserver(
            forName: NSApplication.didChangeScreenParametersNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated {
                self?.handleScreenParametersDidChange()
            }
        }
        observerBags.append(ObserverBag(center: .default, token: screenToken))

        let a11yCenter = NSWorkspace.shared.notificationCenter
        let a11yToken = a11yCenter.addObserver(
            forName: NSWorkspace.accessibilityDisplayOptionsDidChangeNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated {
                self?.applyAccessibilityAppearance()
            }
        }
        observerBags.append(ObserverBag(center: a11yCenter, token: a11yToken))
    }

    private func handleScreenParametersDidChange() {
        anchorResolver.invalidateIfScreenDisconnected()
        if window?.isVisible == true {
            commitLayout(animated: false)
        }
    }

    private func applyAccessibilityAppearance() {
        applyDimOpacity()
        let highContrast = HUDMotion.increaseContrast
        opticalBorderView.setHighContrast(highContrast)
        keycapBadgeView.setHighContrast(highContrast)
        if HUDMotion.reduceMotion {
            stopShimmer()
        } else if isCorrecting, phase == .recognizing, warningRestoreWorkItem == nil {
            startShimmer()
        }
        if warningRestoreWorkItem == nil {
            statusLabel.textColor = effectiveStatusTextColor
        }
        if timeLabel.textColor != HUDMotion.recognizingColor {
            timeLabel.textColor = effectiveTimeTextColor
        }
    }

    private func applyDimOpacity() {
        surface.updateAppearance(
            opacity: hudOpacity,
            reduceTransparency: HUDMotion.reduceTransparency,
            increaseContrast: HUDMotion.increaseContrast
        )
    }

    private func postVoiceOverAnnouncement(_ message: String) {
        guard !message.isEmpty, let app = NSApp else { return }
        NSAccessibility.post(
            element: app,
            notification: .announcementRequested,
            userInfo: [
                .announcement: message,
                .priority: NSAccessibilityPriorityLevel.high.rawValue,
            ]
        )
    }

    private func displayText(for text: String) -> String {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.isEmpty ? L("正在聆听…") : trimmed
    }

    @objc private func handleStatusLabelFrameDidChange(_ notification: Notification) {
        syncShimmerFrame()
    }

    @objc private func handlePreviewClipFrameDidChange(_ notification: Notification) {
        syncPreviewFadeMaskFrame()
    }

    // MARK: - 计时器

    private func resetTimeLabel() {
        timeLabel.stringValue = ""
        timeLabel.textColor = effectiveTimeTextColor
    }

    private func startTimer() {
        timer?.invalidate()
        let newTimer = Timer(timeInterval: 0.5, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self, let startDate = self.startDate else { return }
                let elapsed = Date().timeIntervalSince(startDate)
                if let remaining = Self.countdownSeconds(elapsed: elapsed) {
                    self.timeLabel.stringValue = LF("还剩 %d 秒", remaining)
                    self.timeLabel.textColor = HUDMotion.recognizingColor
                } else {
                    self.timeLabel.stringValue = Self.timeString(Int(elapsed))
                    self.timeLabel.textColor = self.effectiveTimeTextColor
                }
            }
        }
        newTimer.tolerance = 0.1
        RunLoop.main.add(newTimer, forMode: .common)
        timer = newTimer
        newTimer.fire()
    }
}

// MARK: - 结果卡片（阅读排版展示）

/// 改写与回复结果卡片：
/// - 视觉上与低调紧凑的过程态预览胶囊解耦：采用 15pt 高对比柔白正文、1.45× 舒展行距与段距、圆角深色阅读底衬，
///   以及三档自适应宽（最高 640pt）+ 屏幕比例动态高度上限（最高 560pt），让绝大多数解读一屏完整呈现无需滚动；
/// - 沿用 `HUDPanel` + `HUDSurfaceFactory` 磨砂/液态玻璃材质与紫光氛围微光，绝不对 `NSVisualEffectView` 做 transform；
/// - 保持 `.nonactivatingPanel` 不抢前台焦点，强制原生 `.overlay` 细滚动条（外接鼠标也不退化为传统宽灰轨），
///   支持长文滚动、自由划选与点击「关闭」；
/// - 出卡前结果已由控制器自动暂存剪贴板 30 秒，按 `Enter`、`Esc` 或点击 `×` 均只关闭卡片且不影响剪贴板暂存；
/// - 配合 `ResultCardKeyFilter` 在外部开始打字时自动解除 `Enter` 拦截，绝不劫持外部回车。
@MainActor
final class ResultCardController: NSWindowController {
    static let minWidth: CGFloat = 440
    static let shortWidth: CGFloat = 460
    static let mediumWidth: CGFloat = 560
    static let maxWidth: CGFloat = 640
    static let nearCursorMaxWidth: CGFloat = 560
    static let maxScreenWidthRatio: CGFloat = 0.56

    static let minBodyHeight: CGFloat = 52
    static let defaultMaxBodyHeight: CGFloat = 440
    static let minMaxBodyHeightCap: CGFloat = 280
    static let maxBodyHeightCap: CGFloat = 560
    static let maxScreenHeightRatio: CGFloat = 0.52

    static let headerHeight: CGFloat = 28
    static let footerHeight: CGFloat = 22
    static let verticalInset: CGFloat = 14
    static let horizontalInset: CGFloat = 16
    static let sectionSpacing: CGFloat = 10
    static let chromeHeight: CGFloat = verticalInset * 2 + headerHeight + sectionSpacing * 2 + footerHeight
    static let cornerRadius: CGFloat = RecordingHUDController.expandedCornerRadius
    static let bodyContainerCornerRadius: CGFloat = 10
    static let bodyTextInset = NSSize(width: 12, height: 10)
    static let bodyLineFragmentPadding: CGFloat = 2

    static let bodyFont = NSFont.systemFont(ofSize: 15, weight: .regular)
    static let bodyLineSpacing: CGFloat = 6
    static let bodyParagraphSpacing: CGFloat = 8
    static let bodyTextColor = NSColor(white: 0.96, alpha: 1.0)
    static let highContrastBodyTextColor = NSColor.white
    static let minCardOpacity: Double = 0.94

    var onDismiss: ((ResultCardDismissReason) -> Void)?

    private(set) var currentText: String = ""
    private(set) var isCardVisible = false
    private(set) var isEnterArmed = false
    private(set) var isCopied = false
    private var activeTelemetry: ResultCardTelemetry?
    private var keycapKind: ResultCardKeycapKind = .enterOrEscClose

    private let shadowView = HUDShadowView()
    private let cardContainer = NSView()
    private let surface: any HUDSurfaceHosting = HUDSurfaceFactory.makeDefault(
        initialCornerRadius: ResultCardController.cornerRadius
    )
    private let ambientGlowView = HUDAmbientGlowView()
    private let opticalBorderView = HUDOpticalBorderView()
    private let foregroundClipView = NSView()

    private let glyphView = NSImageView()
    private let titleLabel = NSTextField(labelWithString: L("回复 · 已复制"))
    private let closeButton = NSButton(title: "", target: nil, action: nil)

    private let bodyContainer = NSView()
    private let scrollView = NSScrollView()
    private let textView = NSTextView()
    private var bodyHeightConstraint: NSLayoutConstraint?

    private let primaryActionBadge = HUDKeycapBadgeView()
    private let footerDotLabel = NSTextField(labelWithString: "·")
    private let dismissHintBadge = HUDKeycapBadgeView()
    private let charCountLabel = NSTextField(labelWithString: "")

    private let anchorResolver = HUDAnchorResolver()
    private var hudOpacity: Double = 0.85
    private var hudPosition: HUDPosition = .bottomCenter
    private var hasBuiltUI = false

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
    private var observerBags: [ObserverBag] = []

    convenience init(config: UIConfig) {
        let initialCard = NSRect(x: 0, y: 0, width: Self.shortWidth, height: 160)
        let panel = HUDPanel(
            contentRect: RecordingHUDController.windowFrame(forCardFrame: initialCard),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        self.init(window: panel)
        self.hudOpacity = config.opacity
        self.hudPosition = config.hudPosition

        panel.isFloatingPanel = true
        panel.becomesKeyOnlyIfNeeded = true
        panel.hidesOnDeactivate = false
        panel.isOpaque = false
        panel.hasShadow = false
        panel.level = .statusBar
        panel.backgroundColor = .clear
        panel.isMovableByWindowBackground = true
        panel.ignoresMouseEvents = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        panel.appearance = NSAppearance(named: .vibrantDark)
        ensureUIBuilt()
        observeSystemNotifications()
    }

    private func observeSystemNotifications() {
        let screenToken = NotificationCenter.default.addObserver(
            forName: NSApplication.didChangeScreenParametersNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self, self.isCardVisible else { return }
                let effectivePosition: HUDPosition = self.hudPosition == .hidden ? .bottomCenter : self.hudPosition
                self.anchorResolver.refresh(for: effectivePosition)
                if let window = self.window {
                    let cardSize = RecordingHUDController.cardFrame(forWindowFrame: window.frame).size
                    if effectivePosition == .nearCursor {
                        self.anchorResolver.updateCaretPlacement(forCardHeight: cardSize.height)
                    }
                    let metrics = self.anchorResolver.layoutMetrics(
                        for: cardSize.width,
                        height: cardSize.height,
                        position: effectivePosition,
                        maxWidthOverride: Self.maxWidth(for: effectivePosition),
                        maxScreenWidthRatio: Self.maxScreenWidthRatio,
                        flipMouseWhenCramped: true
                    )
                    let cardFrame = NSRect(origin: metrics.origin, size: NSSize(width: metrics.width, height: cardSize.height))
                    window.setFrame(RecordingHUDController.windowFrame(forCardFrame: cardFrame), display: true)
                }
                self.applyAppearance()
            }
        }
        observerBags.append(ObserverBag(center: .default, token: screenToken))

        let a11yCenter = NSWorkspace.shared.notificationCenter
        let a11yToken = a11yCenter.addObserver(
            forName: NSWorkspace.accessibilityDisplayOptionsDidChangeNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated {
                self?.applyAppearance()
            }
        }
        observerBags.append(ObserverBag(center: a11yCenter, token: a11yToken))
    }

    func updateConfig(_ config: UIConfig) {
        hudOpacity = config.opacity
        hudPosition = config.hudPosition
        applyAppearance()
    }

    func show(presentation: ResultCardPresentation) {
        ensureUIBuilt()
        let text = presentation.text
        currentText = text
        isCardVisible = true
        isEnterArmed = presentation.enterArmed
        isCopied = presentation.copied
        activeTelemetry = presentation.telemetry
        keycapKind = presentation.keycap

        switch presentation.plan.cardTitle {
        case .resultCopied:
            titleLabel.stringValue = L("处理结果 · 已复制")
        case .resultIncomplete:
            titleLabel.stringValue = L("处理结果 · 内容不完整")
        case .rewriteCopied:
            titleLabel.stringValue = L("改写 · 已复制")
        case .rewriteIncomplete:
            titleLabel.stringValue = L("改写 · 内容不完整")
        case .replyIncomplete:
            titleLabel.stringValue = L("回复 · 内容不完整")
        case .replyCopied, .none:
            titleLabel.stringValue = L("回复 · 已复制")
        }
        closeButton.toolTip = L("关闭")
        closeButton.setAccessibilityLabel(L("关闭"))
        if !presentation.copied {
            titleLabel.stringValue = presentation.telemetry.isTruncated ? L("内容不完整 · 未复制") : L("未复制")
        }
        charCountLabel.stringValue = presentation.copied ? LP("%d 字", count: text.count, text.count) : L("可从最近结果复制")

        primaryActionBadge.setBadge(presentation.copied ? HUDShortcutBadge(key: "⌘V", action: L("粘贴")) : nil)
        footerDotLabel.isHidden = !presentation.copied
        dismissHintBadge.setBadge(HUDShortcutBadge(
            key: presentation.enterArmed ? "Enter / Esc" : "Esc", action: L("关闭")
        ))

        let effectivePosition: HUDPosition = hudPosition == .hidden ? .bottomCenter : hudPosition
        anchorResolver.refresh(for: effectivePosition)

        let screenVisibleHeight = anchorResolver.targetScreen()?.visibleFrame.height
        let widthCap = Self.maxWidth(for: effectivePosition)
        let cardWidth = anchorResolver.clampedCardWidth(
            for: Self.preferredWidth(for: text, position: effectivePosition),
            position: effectivePosition,
            maxWidthOverride: widthCap,
            maxScreenWidthRatio: Self.maxScreenWidthRatio
        )
        let scrollViewWidth = max(160, cardWidth - Self.horizontalInset * 2)
        let dynamicMaxBodyHeight = Self.maxBodyHeight(forScreenVisibleHeight: screenVisibleHeight)
        let bodyLayout = Self.measuredBodyLayout(
            for: text,
            scrollViewWidth: scrollViewWidth,
            maxBodyHeight: dynamicMaxBodyHeight
        )
        bodyHeightConstraint?.constant = bodyLayout.height

        let containerWidth = max(120, scrollViewWidth - Self.bodyTextInset.width * 2)
        textView.frame = NSRect(x: 0, y: 0, width: scrollViewWidth, height: bodyLayout.height)
        textView.textContainer?.containerSize = NSSize(width: containerWidth, height: CGFloat.greatestFiniteMagnitude)
        applyBodyText(text)
        textView.scrollToBeginningOfDocument(nil)

        let cardHeight = Self.chromeHeight + bodyLayout.height
        if effectivePosition == .nearCursor {
            anchorResolver.updateCaretPlacement(forCardHeight: cardHeight)
        }
        let metrics = anchorResolver.layoutMetrics(
            for: cardWidth,
            height: cardHeight,
            position: effectivePosition,
            maxWidthOverride: widthCap,
            maxScreenWidthRatio: Self.maxScreenWidthRatio,
            flipMouseWhenCramped: true
        )
        let cardFrame = NSRect(origin: metrics.origin, size: NSSize(width: metrics.width, height: cardHeight))
        let endWindowFrame = RecordingHUDController.windowFrame(forCardFrame: cardFrame)

        applyAppearance()
        ambientGlowView.setTint(HUDMotion.assistColor, animated: false)

        guard let window else { return }
        let reduceMotion = HUDMotion.reduceMotion
        let startWindowFrame = reduceMotion
            ? endWindowFrame
            : NSRect(
                x: endWindowFrame.minX,
                y: endWindowFrame.minY - HUDMotion.presentOffsetY,
                width: endWindowFrame.width,
                height: endWindowFrame.height
            )

        window.setFrame(startWindowFrame, display: false)
        window.alphaValue = 0
        window.orderFrontRegardless()

        let shouldFlashScrollers = bodyLayout.didOverflow
        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = reduceMotion ? HUDMotion.reducedMotionDuration : HUDMotion.presentDuration
            ctx.timingFunction = reduceMotion
                ? CAMediaTimingFunction(name: .easeOut)
                : HUDMotion.fluidTimingFunction
            if !reduceMotion {
                window.animator().setFrame(endWindowFrame, display: true)
            }
            window.animator().alphaValue = 1
        } completionHandler: { [weak self] in
            MainActor.assumeIsolated {
                guard let self, self.isCardVisible, shouldFlashScrollers else { return }
                self.scrollView.flashScrollers()
            }
        }

        if let app = NSApp {
            NSAccessibility.post(
                element: app,
                notification: .announcementRequested,
                userInfo: [
                    .announcement: titleLabel.stringValue + " " + (presentation.copied
                        ? L("按 ⌘V 粘贴，按 Esc 关闭") : L("可从最近结果复制")),
                    .priority: NSAccessibilityPriorityLevel.high.rawValue,
                ]
            )
        }
    }

    func setEnterArmed(_ armed: Bool) {
        // 仅 enterOrEscClose 变体受外部打字降级，绝不覆写 pasteAndEscClose / replaceAndEscClose。
        guard isCardVisible, keycapKind == .enterOrEscClose else { return }
        isEnterArmed = armed
        dismissHintBadge.setBadge(HUDShortcutBadge(
            key: armed ? "Enter / Esc" : "Esc",
            action: L("关闭")
        ))
    }

    func setTelemetry(_ telemetry: ResultCardTelemetry) {
        activeTelemetry = telemetry
    }

    func dismissCard(reason: ResultCardDismissReason = .close, notifyDismiss: Bool = true) {
        guard isCardVisible else {
            window?.orderOut(nil)
            return
        }
        isCardVisible = false
        isEnterArmed = false
        isCopied = false
        currentText = ""
        anchorResolver.clear()
        if let telemetry = activeTelemetry {
            activeTelemetry = nil
            let line = telemetry.formatDismissedLine(
                reason: reason,
                dismissedAtNanos: DispatchTime.now().uptimeNanoseconds
            )
            AppLog.metrics.notice("\(line, privacy: .public)")
        }
        if notifyDismiss {
            onDismiss?(reason)
        }

        guard let window, window.isVisible else {
            window?.orderOut(nil)
            return
        }
        let reduceMotion = HUDMotion.reduceMotion
        let currentFrame = window.frame
        let endFrame = reduceMotion
            ? currentFrame
            : NSRect(
                x: currentFrame.minX,
                y: currentFrame.minY - HUDMotion.dismissOffsetY,
                width: currentFrame.width,
                height: currentFrame.height
            )

        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = reduceMotion ? HUDMotion.reducedMotionDuration : HUDMotion.dismissDuration
            ctx.timingFunction = CAMediaTimingFunction(name: .easeIn)
            window.animator().alphaValue = 0
            if !reduceMotion {
                window.animator().setFrame(endFrame, display: true)
            }
        } completionHandler: { [weak self] in
            MainActor.assumeIsolated {
                guard let self, let window = self.window else { return }
                if !self.isCardVisible {
                    window.orderOut(nil)
                    window.alphaValue = 1
                }
            }
        }
    }

    // MARK: - 阅读排版纯函数（与 Windows ResultCardLayout 对齐）

    static func maxWidth(for position: HUDPosition) -> CGFloat {
        position == .nearCursor ? nearCursorMaxWidth : maxWidth
    }

    static func preferredWidth(for text: String, position: HUDPosition) -> CGFloat {
        let cap = maxWidth(for: position)
        let newlineCount = text.reduce(0) { $0 + ($1 == "\n" ? 1 : 0) }
        if text.count > 180 || newlineCount >= 4 {
            return cap
        }
        if text.count > 50 || newlineCount >= 1 {
            return min(mediumWidth, cap)
        }
        return min(max(minWidth, shortWidth), cap)
    }

    static func maxBodyHeight(forScreenVisibleHeight screenVisibleHeight: CGFloat?) -> CGFloat {
        guard let screenVisibleHeight, screenVisibleHeight > 0 else {
            return defaultMaxBodyHeight
        }
        let ratioBudget = floor(screenVisibleHeight * maxScreenHeightRatio) - chromeHeight
        let preferredCap = min(max(ratioBudget, minMaxBodyHeightCap), maxBodyHeightCap)
        let screenSafetyCap = max(
            minBodyHeight,
            floor(screenVisibleHeight - RecordingHUDController.screenMargin * 2 - chromeHeight)
        )
        return min(preferredCap, screenSafetyCap)
    }

    static func makeBodyParagraphStyle() -> NSParagraphStyle {
        let paragraph = NSMutableParagraphStyle()
        paragraph.lineSpacing = bodyLineSpacing
        paragraph.paragraphSpacing = bodyParagraphSpacing
        paragraph.lineBreakMode = .byWordWrapping
        return paragraph
    }

    static func measuredBodyLayout(
        for text: String,
        scrollViewWidth: CGFloat,
        maxBodyHeight: CGFloat
    ) -> (height: CGFloat, didOverflow: Bool) {
        let containerWidth = max(120, scrollViewWidth - bodyTextInset.width * 2)
        let storage = NSTextStorage(
            string: text,
            attributes: [
                .font: bodyFont,
                .paragraphStyle: makeBodyParagraphStyle(),
            ]
        )
        let container = NSTextContainer(size: NSSize(width: containerWidth, height: CGFloat.greatestFiniteMagnitude))
        container.lineFragmentPadding = bodyLineFragmentPadding
        let layoutManager = NSLayoutManager()
        layoutManager.addTextContainer(container)
        storage.addLayoutManager(layoutManager)
        layoutManager.ensureLayout(for: container)

        let usedHeight = ceil(layoutManager.usedRect(for: container).height)
        let needed = usedHeight + bodyTextInset.height * 2 + 4
        let clampedMax = max(minBodyHeight, maxBodyHeight)
        let didOverflow = needed > clampedMax
        let height = min(max(needed, minBodyHeight), clampedMax)
        return (height, didOverflow)
    }

    static func measuredBodyHeight(for text: String, width: CGFloat, maxBodyHeight: CGFloat = defaultMaxBodyHeight) -> CGFloat {
        measuredBodyLayout(for: text, scrollViewWidth: width, maxBodyHeight: maxBodyHeight).height
    }

    // MARK: - UI 构建与按钮回调

    private func applyBodyText(_ text: String) {
        let textColor = HUDMotion.increaseContrast ? Self.highContrastBodyTextColor : Self.bodyTextColor
        let attributed = NSAttributedString(
            string: text,
            attributes: [
                .font: Self.bodyFont,
                .foregroundColor: textColor,
                .paragraphStyle: Self.makeBodyParagraphStyle(),
            ]
        )
        textView.textStorage?.setAttributedString(attributed)
    }

    private func ensureUIBuilt() {
        guard !hasBuiltUI else { return }
        buildUI()
        hasBuiltUI = true
    }

    private func buildUI() {
        guard let contentView = window?.contentView else { return }
        contentView.wantsLayer = true
        contentView.layer?.backgroundColor = NSColor.clear.cgColor

        shadowView.translatesAutoresizingMaskIntoConstraints = false
        shadowView.cardInsets = RecordingHUDController.shadowOutset
        shadowView.cardCornerRadius = Self.cornerRadius

        cardContainer.wantsLayer = true
        cardContainer.layer?.backgroundColor = NSColor.clear.cgColor
        cardContainer.translatesAutoresizingMaskIntoConstraints = false

        let surfaceView = surface.hostView
        surface.cornerRadius = Self.cornerRadius

        ambientGlowView.translatesAutoresizingMaskIntoConstraints = false
        ambientGlowView.cardCornerRadius = Self.cornerRadius

        opticalBorderView.translatesAutoresizingMaskIntoConstraints = false
        opticalBorderView.cardCornerRadius = Self.cornerRadius

        foregroundClipView.wantsLayer = true
        foregroundClipView.layer?.backgroundColor = NSColor.clear.cgColor
        foregroundClipView.layer?.masksToBounds = true
        foregroundClipView.layer?.cornerCurve = .continuous
        foregroundClipView.layer?.cornerRadius = Self.cornerRadius
        foregroundClipView.translatesAutoresizingMaskIntoConstraints = false

        let symbolConfig = NSImage.SymbolConfiguration(pointSize: 13.5, weight: .semibold)
        glyphView.image = NSImage(systemSymbolName: "wand.and.stars", accessibilityDescription: nil)?
            .withSymbolConfiguration(symbolConfig)
        glyphView.contentTintColor = HUDMotion.assistAccentColor
        glyphView.translatesAutoresizingMaskIntoConstraints = false

        titleLabel.font = RecordingHUDController.statusFont
        titleLabel.textColor = RecordingHUDController.statusTextColor
        titleLabel.lineBreakMode = .byTruncatingTail
        titleLabel.translatesAutoresizingMaskIntoConstraints = false

        let closeConfig = NSImage.SymbolConfiguration(pointSize: 11, weight: .semibold)
        closeButton.image = NSImage(systemSymbolName: "xmark", accessibilityDescription: L("关闭"))?
            .withSymbolConfiguration(closeConfig)
        closeButton.isBordered = false
        closeButton.contentTintColor = NSColor(white: 1.0, alpha: 0.65)
        closeButton.target = self
        closeButton.action = #selector(handleCloseClicked)
        closeButton.translatesAutoresizingMaskIntoConstraints = false

        let headerSpacer = NSView()
        headerSpacer.translatesAutoresizingMaskIntoConstraints = false
        headerSpacer.setContentHuggingPriority(.defaultLow, for: .horizontal)

        let headerRow = NSStackView(views: [glyphView, titleLabel, headerSpacer, closeButton])
        headerRow.orientation = .horizontal
        headerRow.alignment = .centerY
        headerRow.spacing = 8
        headerRow.translatesAutoresizingMaskIntoConstraints = false

        // 圆角深色阅读底衬：无论背后是纯白网页还是深色 IDE，均保证稳定清晰的阅读对比度。
        bodyContainer.wantsLayer = true
        bodyContainer.layer?.cornerRadius = Self.bodyContainerCornerRadius
        bodyContainer.layer?.cornerCurve = .continuous
        bodyContainer.layer?.masksToBounds = true
        bodyContainer.layer?.borderWidth = 0.75
        bodyContainer.translatesAutoresizingMaskIntoConstraints = false

        scrollView.drawsBackground = false
        scrollView.borderType = .noBorder
        scrollView.hasVerticalScroller = true
        scrollView.hasHorizontalScroller = false
        scrollView.autohidesScrollers = true
        // 锁定原生覆盖式深色细滚动条，外接鼠标或系统设为「始终显示滚动条」时也不退化成宽灰传统轨。
        scrollView.scrollerStyle = .overlay
        scrollView.scrollerKnobStyle = .light
        scrollView.translatesAutoresizingMaskIntoConstraints = false

        textView.isEditable = false
        textView.isSelectable = true
        textView.drawsBackground = false
        textView.textContainerInset = Self.bodyTextInset
        textView.minSize = NSSize(width: 0, height: 0)
        textView.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: CGFloat.greatestFiniteMagnitude)
        textView.isVerticallyResizable = true
        textView.isHorizontallyResizable = false
        textView.autoresizingMask = [.width]
        textView.textContainer?.widthTracksTextView = true
        textView.textContainer?.lineFragmentPadding = Self.bodyLineFragmentPadding
        scrollView.documentView = textView
        bodyContainer.addSubview(scrollView)

        footerDotLabel.font = NSFont.systemFont(ofSize: 11, weight: .medium)
        footerDotLabel.textColor = RecordingHUDController.timeTextColor
        footerDotLabel.isHidden = true
        footerDotLabel.translatesAutoresizingMaskIntoConstraints = false

        charCountLabel.font = RecordingHUDController.timeFont
        charCountLabel.textColor = RecordingHUDController.timeTextColor
        charCountLabel.translatesAutoresizingMaskIntoConstraints = false

        let footerSpacer = NSView()
        footerSpacer.translatesAutoresizingMaskIntoConstraints = false
        footerSpacer.setContentHuggingPriority(.defaultLow, for: .horizontal)

        let footerRow = NSStackView(views: [primaryActionBadge, footerDotLabel, dismissHintBadge, footerSpacer, charCountLabel])
        footerRow.orientation = .horizontal
        footerRow.alignment = .centerY
        footerRow.spacing = 6
        footerRow.detachesHiddenViews = true
        footerRow.translatesAutoresizingMaskIntoConstraints = false

        contentView.addSubview(shadowView)
        contentView.addSubview(cardContainer)
        cardContainer.addSubview(surfaceView)
        cardContainer.addSubview(ambientGlowView)
        cardContainer.addSubview(foregroundClipView)
        cardContainer.addSubview(opticalBorderView)

        foregroundClipView.addSubview(headerRow)
        foregroundClipView.addSubview(bodyContainer)
        foregroundClipView.addSubview(footerRow)

        let bodyHeight = bodyContainer.heightAnchor.constraint(equalToConstant: Self.minBodyHeight)
        bodyHeightConstraint = bodyHeight

        NSLayoutConstraint.activate([
            shadowView.leadingAnchor.constraint(equalTo: contentView.leadingAnchor),
            shadowView.trailingAnchor.constraint(equalTo: contentView.trailingAnchor),
            shadowView.topAnchor.constraint(equalTo: contentView.topAnchor),
            shadowView.bottomAnchor.constraint(equalTo: contentView.bottomAnchor),

            cardContainer.leadingAnchor.constraint(equalTo: contentView.leadingAnchor, constant: RecordingHUDController.shadowOutset.left),
            cardContainer.trailingAnchor.constraint(equalTo: contentView.trailingAnchor, constant: -RecordingHUDController.shadowOutset.right),
            cardContainer.topAnchor.constraint(equalTo: contentView.topAnchor, constant: RecordingHUDController.shadowOutset.top),
            cardContainer.bottomAnchor.constraint(equalTo: contentView.bottomAnchor, constant: -RecordingHUDController.shadowOutset.bottom),

            surfaceView.leadingAnchor.constraint(equalTo: cardContainer.leadingAnchor),
            surfaceView.trailingAnchor.constraint(equalTo: cardContainer.trailingAnchor),
            surfaceView.topAnchor.constraint(equalTo: cardContainer.topAnchor),
            surfaceView.bottomAnchor.constraint(equalTo: cardContainer.bottomAnchor),

            ambientGlowView.leadingAnchor.constraint(equalTo: cardContainer.leadingAnchor),
            ambientGlowView.trailingAnchor.constraint(equalTo: cardContainer.trailingAnchor),
            ambientGlowView.topAnchor.constraint(equalTo: cardContainer.topAnchor),
            ambientGlowView.bottomAnchor.constraint(equalTo: cardContainer.bottomAnchor),

            foregroundClipView.leadingAnchor.constraint(equalTo: cardContainer.leadingAnchor),
            foregroundClipView.trailingAnchor.constraint(equalTo: cardContainer.trailingAnchor),
            foregroundClipView.topAnchor.constraint(equalTo: cardContainer.topAnchor),
            foregroundClipView.bottomAnchor.constraint(equalTo: cardContainer.bottomAnchor),

            opticalBorderView.leadingAnchor.constraint(equalTo: cardContainer.leadingAnchor),
            opticalBorderView.trailingAnchor.constraint(equalTo: cardContainer.trailingAnchor),
            opticalBorderView.topAnchor.constraint(equalTo: cardContainer.topAnchor),
            opticalBorderView.bottomAnchor.constraint(equalTo: cardContainer.bottomAnchor),

            glyphView.widthAnchor.constraint(equalToConstant: 16),
            glyphView.heightAnchor.constraint(equalToConstant: 16),
            closeButton.widthAnchor.constraint(equalToConstant: 20),
            closeButton.heightAnchor.constraint(equalToConstant: 20),

            headerRow.leadingAnchor.constraint(equalTo: foregroundClipView.leadingAnchor, constant: Self.horizontalInset),
            headerRow.trailingAnchor.constraint(equalTo: foregroundClipView.trailingAnchor, constant: -Self.horizontalInset),
            headerRow.topAnchor.constraint(equalTo: foregroundClipView.topAnchor, constant: Self.verticalInset),
            headerRow.heightAnchor.constraint(equalToConstant: Self.headerHeight),

            bodyContainer.leadingAnchor.constraint(equalTo: foregroundClipView.leadingAnchor, constant: Self.horizontalInset),
            bodyContainer.trailingAnchor.constraint(equalTo: foregroundClipView.trailingAnchor, constant: -Self.horizontalInset),
            bodyContainer.topAnchor.constraint(equalTo: headerRow.bottomAnchor, constant: Self.sectionSpacing),
            bodyHeight,

            scrollView.leadingAnchor.constraint(equalTo: bodyContainer.leadingAnchor),
            scrollView.trailingAnchor.constraint(equalTo: bodyContainer.trailingAnchor),
            scrollView.topAnchor.constraint(equalTo: bodyContainer.topAnchor),
            scrollView.bottomAnchor.constraint(equalTo: bodyContainer.bottomAnchor),

            footerRow.leadingAnchor.constraint(equalTo: foregroundClipView.leadingAnchor, constant: Self.horizontalInset),
            footerRow.trailingAnchor.constraint(equalTo: foregroundClipView.trailingAnchor, constant: -Self.horizontalInset),
            footerRow.topAnchor.constraint(equalTo: bodyContainer.bottomAnchor, constant: Self.sectionSpacing),
            footerRow.heightAnchor.constraint(equalToConstant: Self.footerHeight),
        ])

        applyAppearance()
    }

    private func applyAppearance() {
        let highContrast = HUDMotion.increaseContrast
        surface.updateAppearance(
            opacity: max(hudOpacity, Self.minCardOpacity),
            reduceTransparency: HUDMotion.reduceTransparency,
            increaseContrast: highContrast
        )
        opticalBorderView.setHighContrast(highContrast)
        primaryActionBadge.setHighContrast(highContrast)
        dismissHintBadge.setHighContrast(highContrast)
        footerDotLabel.textColor = highContrast
            ? RecordingHUDController.highContrastTimeTextColor
            : RecordingHUDController.timeTextColor
        bodyContainer.layer?.backgroundColor = NSColor(
            white: 0.0,
            alpha: highContrast ? 0.45 : 0.24
        ).cgColor
        bodyContainer.layer?.borderColor = NSColor(
            white: 1.0,
            alpha: highContrast ? 0.36 : 0.08
        ).cgColor
        titleLabel.textColor = highContrast
            ? RecordingHUDController.highContrastStatusTextColor
            : RecordingHUDController.statusTextColor
        charCountLabel.textColor = highContrast
            ? RecordingHUDController.highContrastTimeTextColor
            : RecordingHUDController.timeTextColor
        if isCardVisible, !currentText.isEmpty {
            applyBodyText(currentText)
        }
    }

    @objc private func handleCloseClicked() {
        dismissCard(reason: .close)
    }
}
