import AppKit
import QuartzCore

// MARK: - 无约束浮窗面板（允许透明阴影边距伸入屏幕边沿，HUD-5）

/// 允许内容中的透明阴影边距贴近或略微超出 `visibleFrame`，避免 AppKit 默认的
/// `constrainFrameRect` 把紧贴屏幕底沿（24pt）的浮窗悄悄顶高。可见卡片本身仍由
/// `RecordingHUDController.layoutMetrics` 严格夹逼在 `visibleFrame` 安全边距内。
@MainActor
final class HUDPanel: NSPanel {
    override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect {
        frameRect
    }
}

// MARK: - 双层同步投影（HUD-4 / HUD-5）

/// 替代系统默认 `NSWindow.hasShadow` 的自绘双层柔和投影。
///
/// 原因：窗口宽高形变期间，系统阴影缓存无法逐帧跟随，容易产生残影与 `invalidateShadow()` 闪烁。
/// 这里在透明阴影边距内绘制近距接触影 + 远距弥散影，并用 even-odd 遮罩把卡片内部挖空，
/// 既保证变形时逐帧零残影同步，也不会在低不透明度磨砂玻璃背后透出暗斑。
@MainActor
final class HUDShadowView: NSView {
    private let ambientLayer = CALayer()
    private let contactLayer = CALayer()
    private let cutoutMask = CAShapeLayer()
    private var lastLaidOutBounds: CGRect = .zero
    private var lastLaidOutRadius: CGFloat = -1
    private var lastLaidOutInsets = NSEdgeInsets()

    var cardInsets: NSEdgeInsets = RecordingHUDController.shadowOutset {
        didSet { updateShadowGeometry() }
    }

    var cardCornerRadius: CGFloat = RecordingHUDController.compactCornerRadius {
        didSet { updateShadowGeometry() }
    }

    override init(frame: NSRect) {
        super.init(frame: frame)
        setup()
    }

    required init?(coder: NSCoder) { fatalError() }

    private func setup() {
        wantsLayer = true
        layer?.masksToBounds = false

        // 收紧弥散影半径与偏移（10pt + 5pt 偏下 = 25pt <= bottom outset 26pt，左右 20pt），
        // 避免高斯模糊边缘被透明窗口边界硬裁切（P1-C1）。
        ambientLayer.shadowColor = NSColor.black.cgColor
        ambientLayer.shadowOpacity = 0.34
        ambientLayer.shadowRadius = 10
        ambientLayer.shadowOffset = CGSize(width: 0, height: -5)

        contactLayer.shadowColor = NSColor.black.cgColor
        contactLayer.shadowOpacity = 0.24
        contactLayer.shadowRadius = 3.5
        contactLayer.shadowOffset = CGSize(width: 0, height: -1.5)

        cutoutMask.fillRule = .evenOdd

        layer?.addSublayer(ambientLayer)
        layer?.addSublayer(contactLayer)
        layer?.mask = cutoutMask
        updateShadowGeometry()
    }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    override func layout() {
        super.layout()
        updateShadowGeometry()
    }

    private func updateShadowGeometry() {
        guard bounds.width > cardInsets.left + cardInsets.right,
              bounds.height > cardInsets.top + cardInsets.bottom else { return }
        if bounds == lastLaidOutBounds,
           cardCornerRadius == lastLaidOutRadius,
           cardInsets.top == lastLaidOutInsets.top,
           cardInsets.left == lastLaidOutInsets.left,
           cardInsets.bottom == lastLaidOutInsets.bottom,
           cardInsets.right == lastLaidOutInsets.right {
            return
        }
        lastLaidOutBounds = bounds
        lastLaidOutRadius = cardCornerRadius
        lastLaidOutInsets = cardInsets

        let cardRect = CGRect(
            x: cardInsets.left,
            y: cardInsets.bottom,
            width: bounds.width - cardInsets.left - cardInsets.right,
            height: bounds.height - cardInsets.top - cardInsets.bottom
        )
        let radius = min(cardCornerRadius, min(cardRect.width, cardRect.height) / 2)
        let cardPath = CGPath(roundedRect: cardRect, cornerWidth: radius, cornerHeight: radius, transform: nil)

        // even-odd 挖空路径：外框覆盖全部阴影区，内框精确扣掉卡片本体。
        let maskPath = CGMutablePath()
        maskPath.addRect(bounds)
        maskPath.addPath(cardPath)

        CATransaction.begin()
        CATransaction.setDisableActions(true)
        ambientLayer.frame = bounds
        ambientLayer.shadowPath = cardPath
        contactLayer.frame = bounds
        contactLayer.shadowPath = cardPath
        cutoutMask.frame = bounds
        cutoutMask.path = maskPath
        CATransaction.commit()
    }
}

// MARK: - 双层 0.5pt 光学描边（HUD-4）

/// 独立于 `NSVisualEffectView` 的双层玻璃光学描边：
/// - 外圈极细暗边（`black@0.40`）：在白色网页/文档等浅色背景上轮廓依然锐利；
/// - 内圈顶部高光渐变（顶部 `white@0.28` → 底部 `white@0.06`）：模拟玻璃顶部受光厚度。
/// 作为兄弟覆盖层置于磨砂层之上，不透明度滑杆调低时描边不发虚。
@MainActor
final class HUDOpticalBorderView: NSView {
    private let outerStroke = CAShapeLayer()
    private let innerGradient = CAGradientLayer()
    private let innerMask = CAShapeLayer()
    private var lastLaidOutBounds: CGRect = .zero
    private var lastLaidOutRadius: CGFloat = -1
    private var isHighContrast = false

    var cardCornerRadius: CGFloat = RecordingHUDController.compactCornerRadius {
        didSet { updateBorderPaths() }
    }

    func setHighContrast(_ enabled: Bool) {
        guard isHighContrast != enabled else { return }
        isHighContrast = enabled
        applyStrokeStyle()
        lastLaidOutBounds = .zero
        updateBorderPaths()
    }

    override init(frame: NSRect) {
        super.init(frame: frame)
        setup()
    }

    required init?(coder: NSCoder) { fatalError() }

    private func setup() {
        wantsLayer = true
        layer?.masksToBounds = false

        outerStroke.fillColor = nil

        // AppKit 非翻转坐标系：y=1 为顶部，y=0 为底部。
        innerGradient.startPoint = CGPoint(x: 0.5, y: 1.0)
        innerGradient.endPoint = CGPoint(x: 0.5, y: 0.0)
        innerGradient.locations = [0.0, 0.45, 1.0]

        innerMask.fillColor = nil
        innerMask.strokeColor = NSColor.white.cgColor
        innerGradient.mask = innerMask

        applyStrokeStyle()
        layer?.addSublayer(outerStroke)
        layer?.addSublayer(innerGradient)
        updateBorderPaths()
    }

    private func applyStrokeStyle() {
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        if isHighContrast {
            outerStroke.strokeColor = NSColor(white: 0.0, alpha: 0.72).cgColor
            outerStroke.lineWidth = 1.25
            innerGradient.colors = [
                NSColor(white: 1.0, alpha: 0.72).cgColor,
                NSColor(white: 1.0, alpha: 0.50).cgColor,
                NSColor(white: 1.0, alpha: 0.38).cgColor,
            ]
            innerMask.lineWidth = 1.4
        } else {
            outerStroke.strokeColor = NSColor(white: 0.0, alpha: 0.42).cgColor
            outerStroke.lineWidth = 0.75
            innerGradient.colors = [
                NSColor(white: 1.0, alpha: 0.28).cgColor,
                NSColor(white: 1.0, alpha: 0.11).cgColor,
                NSColor(white: 1.0, alpha: 0.05).cgColor,
            ]
            innerMask.lineWidth = 0.85
        }
        CATransaction.commit()
    }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    override func layout() {
        super.layout()
        updateBorderPaths()
    }

    private func updateBorderPaths() {
        guard bounds.width > 4, bounds.height > 4 else { return }
        if bounds == lastLaidOutBounds, cardCornerRadius == lastLaidOutRadius {
            return
        }
        lastLaidOutBounds = bounds
        lastLaidOutRadius = cardCornerRadius
        let outerInset: CGFloat = isHighContrast ? 0.625 : 0.375
        let outerRect = bounds.insetBy(dx: outerInset, dy: outerInset)
        let outerRadius = min(max(0, cardCornerRadius - outerInset), min(outerRect.width, outerRect.height) / 2)

        let innerInset: CGFloat = isHighContrast ? 1.5 : 1.0
        let innerRect = bounds.insetBy(dx: innerInset, dy: innerInset)
        let innerRadius = min(max(0, cardCornerRadius - innerInset), min(innerRect.width, innerRect.height) / 2)

        CATransaction.begin()
        CATransaction.setDisableActions(true)
        outerStroke.frame = bounds
        outerStroke.path = CGPath(roundedRect: outerRect, cornerWidth: outerRadius, cornerHeight: outerRadius, transform: nil)
        innerGradient.frame = bounds
        innerMask.frame = bounds
        innerMask.path = CGPath(roundedRect: innerRect, cornerWidth: innerRadius, cornerHeight: innerRadius, transform: nil)
        CATransaction.commit()
    }
}

// MARK: - 左侧克制状态微光（HUD-4）

/// 位于磨砂层与前景之间的左侧径向状态柔光，提供克制的色彩情绪线索（alpha ≤ 0.15）。
@MainActor
final class HUDAmbientGlowView: NSView {
    private let glowLayer = CAGradientLayer()
    private var currentTint: NSColor = .clear

    var cardCornerRadius: CGFloat = RecordingHUDController.compactCornerRadius {
        didSet {
            CATransaction.begin()
            CATransaction.setDisableActions(true)
            layer?.cornerRadius = cardCornerRadius
            CATransaction.commit()
        }
    }

    override init(frame: NSRect) {
        super.init(frame: frame)
        setup()
    }

    required init?(coder: NSCoder) { fatalError() }

    private func setup() {
        wantsLayer = true
        layer?.masksToBounds = true
        layer?.cornerCurve = .continuous
        layer?.cornerRadius = cardCornerRadius

        glowLayer.type = .radial
        glowLayer.startPoint = CGPoint(x: 0.5, y: 0.5)
        glowLayer.endPoint = CGPoint(x: 1.0, y: 1.0)
        glowLayer.locations = [0.0, 0.55, 1.0]
        glowLayer.colors = Self.gradientColors(for: .clear)
        layer?.addSublayer(glowLayer)
        layoutGlow()
    }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    override func layout() {
        super.layout()
        layoutGlow()
    }

    private func layoutGlow() {
        // 锚在卡片左上指示区附近，展开变高时柔光保持跟在顶部状态行一侧。
        let glowWidth = min(max(bounds.width * 0.55, 130), 210)
        let glowHeight: CGFloat = 92
        let centerY = bounds.height - RecordingHUDController.topInset - RecordingHUDController.topRowHeight / 2
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        glowLayer.frame = CGRect(
            x: -glowWidth * 0.22,
            y: centerY - glowHeight / 2,
            width: glowWidth,
            height: glowHeight
        )
        CATransaction.commit()
    }

    func setTint(_ color: NSColor, animated: Bool = true) {
        currentTint = color
        let targetColors = Self.gradientColors(for: color)
        guard animated else {
            CATransaction.begin()
            CATransaction.setDisableActions(true)
            glowLayer.colors = targetColors
            CATransaction.commit()
            return
        }
        let fromColors = glowLayer.presentation()?.colors ?? glowLayer.colors
        glowLayer.colors = targetColors
        let anim = CABasicAnimation(keyPath: "colors")
        anim.fromValue = fromColors
        anim.toValue = targetColors
        anim.duration = HUDMotion.colorTransitionDuration
        anim.timingFunction = CAMediaTimingFunction(name: .easeOut)
        glowLayer.add(anim, forKey: "tintTransition")
    }

    private static func gradientColors(for color: NSColor) -> [CGColor] {
        guard color != .clear else {
            let clear = NSColor.clear.cgColor
            return [clear, clear, clear]
        }
        return [
            color.withAlphaComponent(0.16).cgColor,
            color.withAlphaComponent(0.05).cgColor,
            color.withAlphaComponent(0.0).cgColor,
        ]
    }
}

// MARK: - 极简键帽提示徽章（HUD-3）

/// 顶部行右侧的键帽操作提示，例如 `[Esc] 取消`、`[Fn🌐] 结束`、`[Fn🌐] 跳过`。
/// 用独立低饱和微键帽呈现，替代早期与状态行拼接的纯文本 `· 再按 X 结束`。
@MainActor
final class HUDKeycapBadgeView: NSView {
    static let keyFont = NSFont.systemFont(ofSize: 10.5, weight: .semibold)
    static let actionFont = NSFont.systemFont(ofSize: 11, weight: .medium)
    static let keyHorizontalPadding: CGFloat = 5
    static let keyVerticalPadding: CGFloat = 1.5
    static let keyActionSpacing: CGFloat = 4.5
    static let badgeHeight: CGFloat = 19

    private let keycapContainer = NSView()
    private let keyLabel = NSTextField(labelWithString: "")
    private let actionLabel = NSTextField(labelWithString: "")
    private let stack = NSStackView()

    private(set) var badge: HUDShortcutBadge?

    override init(frame: NSRect) {
        super.init(frame: frame)
        setup()
    }

    required init?(coder: NSCoder) { fatalError() }

    private func setup() {
        wantsLayer = true
        translatesAutoresizingMaskIntoConstraints = false

        keycapContainer.wantsLayer = true
        keycapContainer.layer?.backgroundColor = NSColor(white: 1.0, alpha: 0.09).cgColor
        keycapContainer.layer?.borderColor = NSColor(white: 1.0, alpha: 0.19).cgColor
        keycapContainer.layer?.borderWidth = 0.6
        keycapContainer.layer?.cornerRadius = 4.5
        keycapContainer.layer?.cornerCurve = .continuous
        keycapContainer.translatesAutoresizingMaskIntoConstraints = false

        keyLabel.font = Self.keyFont
        keyLabel.textColor = NSColor(white: 1.0, alpha: 0.84)
        keyLabel.lineBreakMode = .byClipping
        keyLabel.translatesAutoresizingMaskIntoConstraints = false
        keyLabel.setContentHuggingPriority(.required, for: .horizontal)
        keyLabel.setContentCompressionResistancePriority(.defaultHigh, for: .horizontal)
        keycapContainer.addSubview(keyLabel)

        actionLabel.font = Self.actionFont
        actionLabel.textColor = NSColor(white: 1.0, alpha: 0.48)
        actionLabel.lineBreakMode = .byClipping
        actionLabel.translatesAutoresizingMaskIntoConstraints = false
        actionLabel.setContentHuggingPriority(.required, for: .horizontal)
        actionLabel.setContentCompressionResistancePriority(.defaultHigh, for: .horizontal)

        stack.orientation = .horizontal
        stack.alignment = .centerY
        stack.spacing = Self.keyActionSpacing
        stack.translatesAutoresizingMaskIntoConstraints = false
        stack.addArrangedSubview(keycapContainer)
        stack.addArrangedSubview(actionLabel)
        addSubview(stack)

        NSLayoutConstraint.activate([
            keyLabel.leadingAnchor.constraint(equalTo: keycapContainer.leadingAnchor, constant: Self.keyHorizontalPadding),
            keyLabel.trailingAnchor.constraint(equalTo: keycapContainer.trailingAnchor, constant: -Self.keyHorizontalPadding),
            keyLabel.topAnchor.constraint(equalTo: keycapContainer.topAnchor, constant: Self.keyVerticalPadding),
            keyLabel.bottomAnchor.constraint(equalTo: keycapContainer.bottomAnchor, constant: -Self.keyVerticalPadding),

            stack.leadingAnchor.constraint(equalTo: leadingAnchor),
            stack.trailingAnchor.constraint(equalTo: trailingAnchor),
            stack.topAnchor.constraint(equalTo: topAnchor),
            stack.bottomAnchor.constraint(equalTo: bottomAnchor),
            heightAnchor.constraint(greaterThanOrEqualToConstant: Self.badgeHeight),
        ])

        setContentHuggingPriority(.required, for: .horizontal)
        setContentCompressionResistancePriority(.defaultHigh, for: .horizontal)
        isHidden = true
    }

    func setHighContrast(_ enabled: Bool) {
        keycapContainer.layer?.backgroundColor = NSColor(white: 1.0, alpha: enabled ? 0.22 : 0.09).cgColor
        keycapContainer.layer?.borderColor = NSColor(white: 1.0, alpha: enabled ? 0.55 : 0.19).cgColor
        keycapContainer.layer?.borderWidth = enabled ? 1.0 : 0.6
        keyLabel.textColor = NSColor(white: 1.0, alpha: enabled ? 0.98 : 0.86)
        actionLabel.textColor = NSColor(white: 1.0, alpha: enabled ? 0.82 : 0.56)
    }

    func setBadge(_ badge: HUDShortcutBadge?) {
        self.badge = badge
        guard let badge else {
            keyLabel.stringValue = ""
            actionLabel.stringValue = ""
            isHidden = true
            return
        }
        keyLabel.stringValue = badge.key
        actionLabel.stringValue = badge.action
        isHidden = false
    }

    /// 纯排版宽度测量，供 `RecordingHUDLayout.compactWidth` 精确计算紧凑胶囊宽度。
    static func measuredWidth(for badge: HUDShortcutBadge) -> CGFloat {
        let keyWidth = ceil((badge.key as NSString).size(withAttributes: [.font: keyFont]).width) + 4
        let actionWidth = ceil((badge.action as NSString).size(withAttributes: [.font: actionFont]).width) + 4
        return keyWidth + keyHorizontalPadding * 2 + keyActionSpacing + actionWidth
    }
}
