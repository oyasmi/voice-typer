import AppKit
import Foundation
import QuartzCore

@MainActor
final class RecordingHUDController: NSWindowController {
    // MARK: - UI 元素（几何见 RecordingHUDLayout.swift；波形见 HUDIndicatorViews.swift；光学玻璃与键帽见 HUDChromeViews.swift）

    private let shadowView = HUDShadowView()
    private let cardContainer = NSView()
    private let effectView = NSVisualEffectView()
    private let dimView = NSView()
    private let ambientGlowView = HUDAmbientGlowView()
    private let opticalBorderView = HUDOpticalBorderView()
    /// 前景内容裁剪层（与卡片同步圆角并开启 `masksToBounds`）：防止展开/收起过渡期间
    /// 预览文字或脉冲光标越出卡片轮廓（P0-4）。独立于 `effectView`，绝不影响磨砂渲染。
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
    /// 对 `NSVisualEffectView` 做 transform 会破坏磨砂渲染，所以绝不动它（HUD-D5）。
    private let topRow = NSStackView()

    /// HUD 当前阶段。
    private enum Phase {
        case hidden
        case recording
        case recognizing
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
    /// 蓝牙自动切换设备名 1.8s 后回落「录音中」的任务，phase 变化时作废（HUD-3）。
    private var deviceHintRestoreWorkItem: DispatchWorkItem?
    /// 预览尾字平滑淡入步进计时器与状态（HUD-7）。
    private var previewHighlightTimer: Timer?
    private var previewHighlightState: (fitted: String, prefixLength: Int, step: Int, totalSteps: Int)?
    /// 正处于「校对中」：警告闪现结束后据此恢复流光与键帽。
    private var isCorrecting = false
    private var currentShortcutBadge: HUDShortcutBadge?

    /// 浮窗落点。`.hidden` 时只保留错误类提示，见 `HUDPosition.hidden` 的说明。
    private var hudPosition: HUDPosition = .bottomCenter
    /// 本次听写（或一次性提示）期间固定的落屏、插入点、鼠标快照与展开方向（R8-E2 / R8-E3 / HUD-6 / P1-C2）。
    private var anchorScreen: NSScreen?
    private var caretAnchor: CGRect?
    private var mouseAnchor: CGPoint?
    private var caretPlacement: FocusGeometry.CaretPlacement = .below
    private var anchorsResolved = false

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

    /// 上一次送达的预览原文，用于求公共前缀（R8-D3）。
    private var previousPreviewText = ""
    /// 最近一次排版后的预览展示文本，供光标重定位与淡入收尾使用。
    private var currentFittedPreviewText = ""
    /// 本次录音实际使用的输入设备名（常规不常驻展示，仅蓝牙自动切换或警告时展示，HUD-3）。
    private var activeInputDeviceName: String?
    /// 录音期状态行的基准文案。警告闪现结束后要恢复成它。
    private var recordingStatusText = L("录音中")
    /// 识别 / 校对阶段状态行的基准文案。
    private var recognizingStatusText = L("识别中")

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
        // 使用自绘双层同步阴影（HUDShadowView）替代系统阴影，消除缩放形变时的阴影残影（HUD-4/5）。
        panel.hasShadow = false
        // 提升至 `.statusBar` 层级，避免被 Spotlight / Raycast / 输入法候选栏遮挡（P1-C2）。
        panel.level = .statusBar
        panel.backgroundColor = .clear
        panel.isMovableByWindowBackground = false
        // 保持纯展示、完全鼠标穿透（HUD-D3）。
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
    /// 错误与"没有识别到内容"不受影响——那些信息在别处拿不到，一并静音就成了静默失败（D10）。
    private var suppressesProgressHUD: Bool { hudPosition == .hidden }

    /// - Parameters:
    ///   - inputDeviceName: 本次录音实际使用的输入设备名。
    ///   - switchedByAuto: 是否由「自动」策略从蓝牙切换至内置麦克风（仅此时在开头短暂提示设备名，HUD-3）。
    ///   - hint: 顶部行右侧的键帽操作提示（R8-C4 / HUD-3）。
    func showHUD(
        inputDeviceName: String?,
        switchedByAuto: Bool = false,
        hint: HUDShortcutBadge? = nil
    ) {
        guard !suppressesProgressHUD else { return }
        ensureUIBuilt()
        cancelAllPendingPhaseTimers(includeRecordingTimer: true)
        endCorrectingShimmer()
        previousPreviewText = ""
        currentFittedPreviewText = ""
        // 新的一次听写：重新确定落在哪块屏、哪个插入点及锁定展开方向。
        refreshAnchors()

        phase = .recording
        startDate = Date()
        isExpanded = false
        previewDidScroll = false
        activeInputDeviceName = inputDeviceName

        recordingStatusText = Self.recordingStatus(inputDeviceName: inputDeviceName, switchedByAuto: switchedByAuto)
        setStatus(recordingStatusText)
        setShortcutBadge(hint)
        if switchedByAuto, Self.shortenedDeviceName(inputDeviceName) != nil {
            scheduleDeviceHintRestore()
        }

        // 新的一次听写从紧凑小胶囊宽度起步，不继承上一次的宽度。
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
        ambientGlowView.setTint(HUDMotion.recordingColor, animated: window?.isVisible == true)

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
    /// 先算目标宽度 → 排版定行数 → 单事务提交宽/高/圆角/透明度，彻底消灭双动画竞争（HUD-5）。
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
            // 无需再跑一次 TextKit 排版（P1-C1）。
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
    func setRecognizing() {
        guard !suppressesProgressHUD else { return }
        // 统一取消录音阶段遗留的收起、延迟收矮、警告恢复、设备名恢复等定时任务（P0-4），
        // 避免松键瞬间 0.6s 收起定时器在识别阶段突然把预览收空。
        cancelAllPendingPhaseTimers(includeRecordingTimer: true)
        endCorrectingShimmer()
        hidePreviewCaret()
        // 松键后录音结束，冻结计时（保留最后时长）。上限倒计时的橙色「还剩 N 秒」不应带进识别阶段。
        if let startDate {
            timeLabel.stringValue = Self.timeString(Int(Date().timeIntervalSince(startDate)))
            timeLabel.textColor = effectiveTimeTextColor
        }
        phase = .recognizing
        recognizingStatusText = L("识别中")
        setStatus(recognizingStatusText)
        setShortcutBadge(nil)
        showIndicator(.waveform)
        waveformView.startRecognizing()
        ambientGlowView.setTint(HUDMotion.recognizingColor, animated: true)

        // 录音结束的"呼气"：前景内容轻微收缩再回弹，给"收声"一个触感。
        for view in [topRow, previewClipView] {
            if let exhale = HUDMotion.exhaleAnimation(bounds: view.bounds) {
                view.layer?.add(exhale, forKey: "hudExhale")
            }
        }
    }

    /// 本地识别已出结果，正在等 LLM 校对（R6-03 / R8-C2 / HUD-2 / HUD-3）。
    func setCorrecting(hotkeyDisplay: String? = nil) {
        guard !suppressesProgressHUD else { return }
        guard phase == .recognizing else { return }
        cancelWarningRestore()
        recognizingStatusText = L("校对中…")
        setStatus(recognizingStatusText)
        let skipBadge = RecordingHint.skipCorrectionBadge(hotkeyDisplay: hotkeyDisplay)
        setShortcutBadge(skipBadge)
        widenForHeaderIfNeeded()
        // 波形、微光、文字流光统一切换至星云蓝紫语义（修复旧版蓝点配橙波的割裂感，HUD-2）。
        waveformView.startCorrecting()
        ambientGlowView.setTint(HUDMotion.correctingColor, animated: true)
        isCorrecting = true
        startShimmer()
    }

    /// 引擎还在加载而用户在等（R8-A1）：只改状态行文案，警告闪现结束后恢复为它。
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

    /// final 文本插入成功后的一次性反馈（绿色对钩），约 0.7s 后淡出。
    func showSuccess(note: VoiceTyperController.InsertionNote? = nil) {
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
            status: L("已输入"),
            message: "",
            glyph: "checkmark.circle.fill",
            color: HUDMotion.successColor,
            expanded: false,
            autoHideAfter: 0.7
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
        postVoiceOverAnnouncement("\(L("错误"))：\(resolved)")
    }

    /// 模型就绪等「用户需要知道、但不属于听写过程」的提示（R8-C5）。不受「不显示」影响。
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

    /// 焦点在密码输入框，已拒绝开始听写（R8-B2）。解释类信息，即使浮窗设为「不显示」也提示。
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

    /// 用户从「最近结果」菜单复制后的确认（R8-A2）。用户主动操作，不受「不显示」影响。
    func showCopiedToClipboard() {
        guard phase != .recording, phase != .recognizing else { return }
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

    /// 识别跑通但结果为空的一次性提示（B4）。
    func showNoSpeech() {
        let detail = L("没听到说话内容，请确认麦克风未静音、输入设备选择正确。")
        showTransient(
            status: L("没有识别到内容"),
            message: detail,
            glyph: "waveform.slash",
            color: HUDMotion.recognizingColor,
            expanded: true,
            autoHideAfter: 2.5
        )
        postVoiceOverAnnouncement("\(L("没有识别到内容"))。\(detail)")
    }

    /// "已取消"提示浮层，约 1.0s 后自动隐藏（用户按 Esc 取消录音）。
    func showCanceled() {
        guard !suppressesProgressHUD else { return }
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
    /// 录音期附加当前输入设备名线索（HUD-3），方便第一时间排查静音麦克风。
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
        case .hidden, .transient:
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

    /// 应用已保存的 UI 配置（就地生效，不重建实例，B8）。
    func updateConfig(_ config: UIConfig) {
        ensureUIBuilt()
        hudOpacity = config.opacity
        if hudPosition != config.hudPosition { anchorsResolved = false }
        hudPosition = config.hudPosition
        applyDimOpacity()
        if suppressesProgressHUD, phase == .recording || phase == .recognizing {
            hideHUD()
        }
    }

    /// 临时以给定不透明度预览 HUD 背景（设置页透明度滑杆用）。
    func previewOpacity(_ opacity: Double) {
        ensureUIBuilt()
        hudOpacity = opacity
        applyDimOpacity()

        guard !suppressesProgressHUD else { return }
        switch phase {
        case .recording, .recognizing:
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

    // MARK: - 预览顶部渐隐、尾字平滑淡入与脉冲光标（HUD-7）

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

    /// 预览与上一次公共前缀之后的部分以柔和透明度起手，在 0.26s 内平滑淡入到主色（HUD-7）。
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
        // ease-out 平滑曲线：相对 `labelColor` 的透明度比例 0.50 → 1.0，终点与 `NSColor.labelColor` 无缝衔接（P1-C1）。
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
        autoHideAfter: TimeInterval
    ) {
        ensureUIBuilt()
        cancelAllPendingPhaseTimers(includeRecordingTimer: true)
        startDate = nil
        endCorrectingShimmer()
        hidePreviewCaret()
        phase = .transient

        setStatus(status)
        setShortcutBadge(nil)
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
                Self.targetWidth(status: status, preview: message, badge: nil, position: hudPosition),
                Self.transientCompactWidth(status: status)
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
            // 紧凑确认胶囊（「已输入」「已取消」等）：不再继承 540pt 展开宽度，优雅收敛为小胶囊（HUD-1）。
            widthFloor = 0
            currentHudWidth = clampedCardWidth(for: Self.transientCompactWidth(status: status))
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

        let item = DispatchWorkItem { [weak self] in
            guard let self, self.phase == .transient else { return }
            self.hideHUD()
        }
        transientHideItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + autoHideAfter, execute: item)
    }

    // MARK: - 窗口定位、单事务布局与入场/退场动画（HUD-5 / HUD-6 / HUD-8）

    /// 浮窗出现时确定一次落屏、插入点、鼠标快照及插入点展开方向（R8-E2 / R8-E3 / HUD-6 / P1-C2）。
    private func refreshAnchors() {
        anchorScreen = nil
        caretAnchor = nil
        mouseAnchor = nil
        caretPlacement = .below
        anchorsResolved = true
        let screens = NSScreen.screens
        let frames = screens.map(\.frame)
        if hudPosition == .nearCursor {
            if let caret = FocusGeometry.caretRect(),
               let index = FocusGeometry.screenIndex(for: caret, screenFrames: frames) {
                let screen = screens[index]
                caretAnchor = caret
                anchorScreen = screen
                // 按最大三行高度一次性决定并锁定展开方向，避免长高时突然上下翻跳。
                caretPlacement = FocusGeometry.preferredCaretPlacement(
                    caret: caret,
                    reservedHeight: Self.expandedHeight(lineCount: Self.previewMaximumLines),
                    visible: screen.visibleFrame,
                    gap: Self.caretGap,
                    margin: Self.screenMargin
                )
                return
            }
            // 取不到插入点时一次性快照当前鼠标坐标，并回退聚焦窗口锁屏，避免录音途中误碰触控板导致 HUD 跳动（P1-C2）。
            let mouse = NSEvent.mouseLocation
            mouseAnchor = mouse
            if let window = FocusGeometry.focusedWindowFrame(),
               let index = FocusGeometry.screenIndex(for: window, screenFrames: frames) {
                anchorScreen = screens[index]
            } else if let screen = screens.first(where: { NSMouseInRect(mouse, $0.frame, false) }) {
                anchorScreen = screen
            }
            return
        }
        if let window = FocusGeometry.focusedWindowFrame(),
           let index = FocusGeometry.screenIndex(for: window, screenFrames: frames) {
            anchorScreen = screens[index]
        }
    }

    private func clearAnchors() {
        anchorScreen = nil
        caretAnchor = nil
        mouseAnchor = nil
        caretPlacement = .below
        anchorsResolved = false
    }

    private func targetScreen() -> NSScreen? {
        if let anchorScreen, NSScreen.screens.contains(anchorScreen) { return anchorScreen }
        let mouse = NSEvent.mouseLocation
        return NSScreen.screens.first { NSMouseInRect(mouse, $0.frame, false) }
            ?? NSScreen.main
            ?? NSScreen.screens.first
    }

    private func clampedCardWidth(for requestedWidth: CGFloat) -> CGFloat {
        let positionCap = Self.maximumWidth(for: hudPosition)
        guard let screen = targetScreen() else {
            return min(requestedWidth, positionCap)
        }
        let visible = screen.visibleFrame
        let availableWidth = max(128, visible.width - Self.screenMargin * 2)
        let maximumWidth = min(positionCap, visible.width * Self.maximumScreenWidthRatio, availableWidth)
        return min(requestedWidth, maximumWidth)
    }

    /// 计算可见卡片的最终宽度与左下角原点，确保卡片不越出可见屏幕。
    private func layoutMetrics(for requestedWidth: CGFloat, height: CGFloat) -> (origin: CGPoint, width: CGFloat) {
        let width = clampedCardWidth(for: requestedWidth)
        guard let screen = targetScreen() else {
            return (CGPoint(x: 0, y: 0), width)
        }
        let visible = screen.visibleFrame

        let desiredOrigin: CGPoint
        switch hudPosition {
        case .bottomCenter, .hidden:
            desiredOrigin = CGPoint(x: visible.midX - width / 2, y: visible.minY + Self.screenBottomOffset)
        case .bottomRight:
            desiredOrigin = CGPoint(
                x: visible.maxX - Self.screenMargin - width,
                y: visible.minY + Self.screenBottomOffset
            )
        case .nearCursor:
            if let caretAnchor {
                desiredOrigin = FocusGeometry.originNearCaret(
                    caret: caretAnchor,
                    size: CGSize(width: width, height: height),
                    placement: caretPlacement,
                    gap: Self.caretGap
                )
            } else {
                // 使用本次听写开始时快照的鼠标位置，避免录音中途误触触控板引发浮窗跳移。
                let mouse = mouseAnchor ?? NSEvent.mouseLocation
                desiredOrigin = CGPoint(x: mouse.x - width / 2, y: mouse.y - Self.cursorGap - height)
            }
        }

        let minX = visible.minX + Self.screenMargin
        let maxX = max(minX, visible.maxX - Self.screenMargin - width)
        let minY = visible.minY + Self.screenMargin
        // 尊重刘海屏顶部安全区（全屏模式下 `visibleFrame` 可能延伸至屏幕顶沿，P1-C2）。
        let topSafeInset = max(Self.screenMargin, screen.safeAreaInsets.top + 8)
        let maxY = max(minY, visible.maxY - topSafeInset - height)
        return (
            CGPoint(
                x: min(max(desiredOrigin.x, minX), maxX),
                y: min(max(desiredOrigin.y, minY), maxY)
            ),
            width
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

    /// 单事务提交卡片尺寸、位置、圆角与预览透明度（HUD-5），消除多动画竞争。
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

        // 「减少动态效果」开启时绝不对窗口 frame 做位移/缩放滑移，仅做短淡入淡出（P1-D1）。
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
        effectView.layer?.cornerRadius = radius
        foregroundClipView.layer?.cornerRadius = radius
        ambientGlowView.cardCornerRadius = radius
        opticalBorderView.cardCornerRadius = radius
        shadowView.cardCornerRadius = radius
    }

    /// 带入场动画呈现窗口（alpha 0→1 + 上移 8pt，流畅减速曲线，HUD-8）。
    private func present(height: CGFloat, cornerRadius: CGFloat) {
        guard let window else { return }
        if !anchorsResolved { refreshAnchors() }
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

    /// 统一清理阶段切换或退出时所有在飞定时器，防止旧阶段任务跨阶段触发竞态（P0-4）。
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

    // MARK: - 前导核心指示器（声波 / 结果图标二选一，HUD-2）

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

        // 磨砂玻璃主体（HUD-4）：绝不对其做 layer.transform。
        effectView.material = .hudWindow
        effectView.blendingMode = .behindWindow
        effectView.state = .active
        effectView.wantsLayer = true
        effectView.layer?.cornerRadius = currentCornerRadius
        effectView.layer?.cornerCurve = .continuous
        effectView.layer?.masksToBounds = true
        effectView.translatesAutoresizingMaskIntoConstraints = false

        dimView.wantsLayer = true
        dimView.layer?.backgroundColor = NSColor.black.cgColor
        dimView.translatesAutoresizingMaskIntoConstraints = false
        effectView.addSubview(dimView)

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

        // 顶部渐隐遮罩（非翻转坐标系：y=1 为顶部，y=0 为底部，HUD-7）。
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

        // 录音态脉冲输入光标（纯覆盖层，不改变字符串折行，HUD-7）。
        previewCaretLayer.backgroundColor = HUDMotion.recordingPeakColor.cgColor
        previewCaretLayer.cornerRadius = Self.previewCaretSize.width / 2
        previewCaretLayer.isHidden = true
        previewClipView.layer?.addSublayer(previewCaretLayer)

        contentView.addSubview(shadowView)
        contentView.addSubview(cardContainer)

        cardContainer.addSubview(effectView)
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

            effectView.leadingAnchor.constraint(equalTo: cardContainer.leadingAnchor),
            effectView.trailingAnchor.constraint(equalTo: cardContainer.trailingAnchor),
            effectView.topAnchor.constraint(equalTo: cardContainer.topAnchor),
            effectView.bottomAnchor.constraint(equalTo: cardContainer.bottomAnchor),

            dimView.leadingAnchor.constraint(equalTo: effectView.leadingAnchor),
            dimView.trailingAnchor.constraint(equalTo: effectView.trailingAnchor),
            dimView.topAnchor.constraint(equalTo: effectView.topAnchor),
            dimView.bottomAnchor.constraint(equalTo: effectView.bottomAnchor),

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
        if let anchorScreen, !NSScreen.screens.contains(anchorScreen) {
            self.anchorScreen = nil
            self.caretAnchor = nil
        }
        if window?.isVisible == true {
            commitLayout(animated: false)
        }
    }

    private func applyAccessibilityAppearance() {
        applyDimOpacity()
        let highContrast = HUDMotion.increaseContrast
        opticalBorderView.setHighContrast(highContrast)
        keycapBadgeView.setHighContrast(highContrast)
        if warningRestoreWorkItem == nil {
            statusLabel.textColor = effectiveStatusTextColor
        }
        if timeLabel.textColor != HUDMotion.recognizingColor {
            timeLabel.textColor = effectiveTimeTextColor
        }
    }

    private func applyDimOpacity() {
        let layers = Self.opacityLayers(
            for: hudOpacity,
            reduceTransparency: HUDMotion.reduceTransparency,
            increaseContrast: HUDMotion.increaseContrast
        )
        effectView.alphaValue = layers.effectAlpha
        dimView.layer?.opacity = layers.dimOpacity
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
