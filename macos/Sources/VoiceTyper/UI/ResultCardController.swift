import AppKit
import Foundation
import QuartzCore

/// 改写与回复结果卡片：
/// - 视觉上与低调紧凑的过程态预览胶囊解耦：采用 15pt 高对比柔白正文、1.45× 舒展行距与段距、圆角深色阅读底衬，
///   以及三档自适应宽（最高 640pt）+ 屏幕比例动态高度上限（最高 560pt），让绝大多数解读一屏完整呈现无需滚动；
/// - 沿用 `HUDPanel` + `HUDSurfaceFactory` 磨砂/液态玻璃材质与紫光氛围微光，绝不对 `NSVisualEffectView` 做 transform；
/// - 保持 `.nonactivatingPanel` 不抢前台焦点，强制原生 `.overlay` 细滚动条（外接鼠标也不退化为传统宽灰轨），
///   支持长文滚动、自由划选、随时点击「复制」重复制全文与点击「关闭」；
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
    /// 点击卡片头部「复制」按钮时调用，返回是否成功写入剪贴板。
    var onCopy: ((String) -> Bool)?
    /// 卡片因用户主动点击「复制」从未复制态转为已复制态时通知协调器更新全局热键过滤器。
    var onCopiedStateChanged: ((Bool) -> Void)?

    private(set) var currentText: String = ""
    private(set) var isCardVisible = false
    private(set) var isEnterArmed = false
    private(set) var isCopied = false
    private var activeTelemetry: ResultCardTelemetry?
    private var keycapKind: ResultCardKeycapKind = .enterOrEscClose
    private var copyFeedbackResetWorkItem: DispatchWorkItem?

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
    private let copyButton = NSButton(title: "", target: nil, action: nil)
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
        cancelCopyFeedbackReset()
        resetCopyButtonAppearance(copied: false)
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
        copyButton.toolTip = L("复制结果全文")
        copyButton.setAccessibilityLabel(L("复制"))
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
        cancelCopyFeedbackReset()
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

        copyButton.isBordered = false
        copyButton.imagePosition = .imageLeading
        copyButton.font = NSFont.systemFont(ofSize: 11.5, weight: .medium)
        copyButton.wantsLayer = true
        copyButton.layer?.cornerRadius = 6
        copyButton.layer?.cornerCurve = .continuous
        copyButton.layer?.borderWidth = 0.75
        copyButton.target = self
        copyButton.action = #selector(handleCopyClicked)
        copyButton.translatesAutoresizingMaskIntoConstraints = false
        copyButton.setContentHuggingPriority(.required, for: .horizontal)
        copyButton.setContentCompressionResistancePriority(.required, for: .horizontal)
        resetCopyButtonAppearance(copied: false)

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

        let headerRow = NSStackView(views: [glyphView, titleLabel, headerSpacer, copyButton, closeButton])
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
            copyButton.heightAnchor.constraint(equalToConstant: 22),
            copyButton.widthAnchor.constraint(greaterThanOrEqualToConstant: 56),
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

    private func resetCopyButtonAppearance(copied: Bool) {
        let iconConfig = NSImage.SymbolConfiguration(pointSize: 10.5, weight: .semibold)
        let title = copied ? L("已复制") : L("复制")
        let symbol = copied ? "checkmark" : "doc.on.doc"
        let color = copied ? HUDMotion.successColor : NSColor(white: 1.0, alpha: 0.86)
        copyButton.image = NSImage(systemSymbolName: symbol, accessibilityDescription: title)?
            .withSymbolConfiguration(iconConfig)
        copyButton.contentTintColor = color
        copyButton.attributedTitle = NSAttributedString(
            string: " \(title) ",
            attributes: [
                .font: NSFont.systemFont(ofSize: 11.5, weight: .medium),
                .foregroundColor: color,
            ]
        )
        let highContrast = HUDMotion.increaseContrast
        copyButton.layer?.backgroundColor = NSColor(white: 1.0, alpha: highContrast ? 0.16 : 0.09).cgColor
        copyButton.layer?.borderColor = NSColor(white: 1.0, alpha: highContrast ? 0.36 : 0.16).cgColor
    }

    private func cancelCopyFeedbackReset() {
        copyFeedbackResetWorkItem?.cancel()
        copyFeedbackResetWorkItem = nil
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
        copyButton.layer?.backgroundColor = NSColor(white: 1.0, alpha: highContrast ? 0.16 : 0.09).cgColor
        copyButton.layer?.borderColor = NSColor(white: 1.0, alpha: highContrast ? 0.36 : 0.16).cgColor
        if isCardVisible, !currentText.isEmpty {
            applyBodyText(currentText)
        }
    }

    @objc private func handleCopyClicked() {
        guard isCardVisible, !currentText.isEmpty else { return }
        let copied: Bool
        if let onCopy {
            copied = onCopy(currentText)
        } else {
            let pb = NSPasteboard.general
            pb.clearContents()
            copied = pb.setString(currentText, forType: .string)
        }
        guard copied else { return }
        if !isCopied {
            isCopied = true
            primaryActionBadge.setBadge(HUDShortcutBadge(key: "⌘V", action: L("粘贴")))
            footerDotLabel.isHidden = false
            charCountLabel.stringValue = LP("%d 字", count: currentText.count, currentText.count)
            onCopiedStateChanged?(true)
        }
        resetCopyButtonAppearance(copied: true)
        cancelCopyFeedbackReset()
        let item = DispatchWorkItem { [weak self] in
            MainActor.assumeIsolated {
                guard let self, self.isCardVisible else { return }
                self.resetCopyButtonAppearance(copied: false)
            }
        }
        copyFeedbackResetWorkItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5, execute: item)
    }

    @objc private func handleCloseClicked() {
        dismissCard(reason: .close)
    }
}
