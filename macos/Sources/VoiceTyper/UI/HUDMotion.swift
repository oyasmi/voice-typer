import AppKit
import QuartzCore

/// 浮窗语义主题（RW-7 §9.2）：常规听写使用默认色板，选中改写 / 指令生成使用紫光色板。
enum HUDTheme: Equatable, Sendable {
    case dictation
    case rewrite
}

/// 浮窗动效的参数、语义色板与动画工厂，集中放在这里便于统一调参与测试（HUD-2 / HUD-5 / HUD-8）。
///
/// 约定：
/// - 所有缩放 / 位移都只是 presentation 层动画（`isRemovedOnCompletion = true`，不写 model 值）。
///   AppKit 管理 layer-backed 视图的几何，写 `layer.transform` 会在下一次布局时被覆盖或错位。
/// - 绝不对 `NSVisualEffectView` 做 `layer.transform`（会破坏磨砂渲染）。
/// - 「减少动态效果」开启时退化为不超过 0.15s 的淡入淡出与静态色彩过渡：不缩放、不位移、不弹簧、不流光。
///   每次开始动画前现读，能即时响应系统设置变化。
@MainActor
enum HUDMotion {
    /// 测试可替换。
    static var reduceMotionProvider: () -> Bool = { NSWorkspace.shared.accessibilityDisplayShouldReduceMotion }
    static var reduceTransparencyProvider: () -> Bool = { NSWorkspace.shared.accessibilityDisplayShouldReduceTransparency }
    static var increaseContrastProvider: () -> Bool = { NSWorkspace.shared.accessibilityDisplayShouldIncreaseContrast }

    static var reduceMotion: Bool { reduceMotionProvider() }
    static var reduceTransparency: Bool { reduceTransparencyProvider() }
    static var increaseContrast: Bool { increaseContrastProvider() }

    // MARK: - 语义色板

    /// 录音中：活力珊瑚红，一眼辨识录音态，兼顾深色磨砂下的高级感。
    static let recordingColor = NSColor(srgbRed: 1.0, green: 0.34, blue: 0.34, alpha: 1.0)
    /// 录音高峰提亮色：能量高时中心波峰微向暖白过渡，更有声学活力。
    static let recordingPeakColor = NSColor(srgbRed: 1.0, green: 0.78, blue: 0.76, alpha: 1.0)
    /// 本地识别中：柔和琥珀橙。
    static let recognizingColor = NSColor(srgbRed: 1.0, green: 0.66, blue: 0.24, alpha: 1.0)
    /// LLM 智能校对中：星云蓝紫（与文字流光形成统一的 AI 校对语义）。
    static let correctingColor = NSColor(srgbRed: 0.48, green: 0.65, blue: 1.0, alpha: 1.0)
    /// 校对中右侧渐变点缀色（柔和紫罗兰）。
    static let correctingAccentColor = NSColor(srgbRed: 0.68, green: 0.54, blue: 1.0, alpha: 1.0)
    /// 改写/生成模式紫光主色（#A855F7，RW-7 §9.2）。
    static let rewriteColor = NSColor(srgbRed: 0.659, green: 0.333, blue: 0.969, alpha: 1.0)
    /// 改写/生成模式渐变紫罗兰（#C084FC）。
    static let rewriteAccentColor = NSColor(srgbRed: 0.753, green: 0.518, blue: 0.988, alpha: 1.0)
    /// 改写/生成模式波峰提亮色（#F3E8FF）。
    static let rewritePeakColor = NSColor(srgbRed: 0.953, green: 0.910, blue: 1.0, alpha: 1.0)
    /// 成功确认：翠绿。
    static let successColor = NSColor(srgbRed: 0.24, green: 0.84, blue: 0.48, alpha: 1.0)
    /// 错误提示：警示红。
    static let errorColor = NSColor(srgbRed: 1.0, green: 0.36, blue: 0.36, alpha: 1.0)
    /// 已取消：中性灰白。
    static let canceledColor = NSColor(white: 0.72, alpha: 1.0)

    // MARK: - 时长与曲线常量

    /// 流体形变与入场使用的平滑减速曲线（类 Apple 弹簧阻尼末段，起手干脆、落点柔和）。
    static var fluidTimingFunction: CAMediaTimingFunction {
        CAMediaTimingFunction(controlPoints: 0.22, 1.0, 0.36, 1.0)
    }

    static let layoutDuration: TimeInterval = 0.20
    static let presentDuration: TimeInterval = 0.20
    static let presentOffsetY: CGFloat = 8
    static let dismissDuration: TimeInterval = 0.18
    static let dismissOffsetY: CGFloat = 4

    /// 「呼气」：录音结束进入识别时，前景内容 1 → 0.985 → 1。
    static let exhaleScale: CGFloat = 0.985
    static let exhaleDuration: CFTimeInterval = 0.24
    /// 弹簧参数：约 0.28s 稳定、轻微回弹。
    static let springDamping: CGFloat = 15
    static let springStiffness: CGFloat = 240
    static let springMass: CGFloat = 1
    static let popInStartScale: CGFloat = 0.62
    static let shimmerDuration: CFTimeInterval = 1.35
    static let textRiseDuration: CFTimeInterval = 0.18
    static let textRiseOffset: CGFloat = 2
    static let colorDuration: CFTimeInterval = 0.22
    /// 减少动态效果时所有过渡的时长上限。
    static let reducedMotionDuration: CFTimeInterval = 0.15

    /// 颜色过渡时长。
    static var colorTransitionDuration: CFTimeInterval {
        reduceMotion ? reducedMotionDuration : colorDuration
    }

    /// 布局形变时长。
    static var layoutTransitionDuration: TimeInterval {
        reduceMotion ? reducedMotionDuration : layoutDuration
    }

    // MARK: - 动画工厂

    /// 以 bounds 中心为原点的缩放。AppKit 视图的 layer anchorPoint 是左下角，
    /// 直接 scale 会向左下缩，所以要平移到中心、缩放、再平移回来。
    static func centeredScale(_ scale: CGFloat, in bounds: CGRect) -> CATransform3D {
        let center = CGPoint(x: bounds.midX, y: bounds.midY)
        var transform = CATransform3DMakeTranslation(center.x, center.y, 0)
        transform = CATransform3DScale(transform, scale, scale, 1)
        return CATransform3DTranslate(transform, -center.x, -center.y, 0)
    }

    static func exhaleAnimation(bounds: CGRect) -> CAAnimation? {
        guard !reduceMotion else { return nil }
        let animation = CAKeyframeAnimation(keyPath: "transform")
        animation.values = [
            CATransform3DIdentity,
            centeredScale(exhaleScale, in: bounds),
            CATransform3DIdentity,
        ].map { NSValue(caTransform3D: $0) }
        animation.keyTimes = [0, 0.45, 1]
        animation.timingFunctions = [
            CAMediaTimingFunction(name: .easeOut),
            CAMediaTimingFunction(name: .easeInEaseOut),
        ]
        animation.duration = exhaleDuration
        return animation
    }

    /// 结果图标弹入：缩放 0.62 → 1（弹簧）+ 透明度 0 → 1。
    static func popInAnimation(bounds: CGRect) -> CAAnimation {
        let fade = CABasicAnimation(keyPath: "opacity")
        fade.fromValue = 0
        fade.toValue = 1
        guard !reduceMotion else {
            fade.duration = reducedMotionDuration
            return fade
        }

        let spring = CASpringAnimation(keyPath: "transform")
        spring.fromValue = NSValue(caTransform3D: centeredScale(popInStartScale, in: bounds))
        spring.toValue = NSValue(caTransform3D: CATransform3DIdentity)
        spring.damping = springDamping
        spring.stiffness = springStiffness
        spring.mass = springMass
        spring.duration = spring.settlingDuration
        fade.duration = min(spring.duration, 0.18)

        let group = CAAnimationGroup()
        group.animations = [spring, fade]
        group.duration = spring.duration
        return group
    }

    /// 结果态状态文字：从下方 2pt 处上移到位 + 淡入。
    static func textRiseAnimation() -> CAAnimation {
        let fade = CABasicAnimation(keyPath: "opacity")
        fade.fromValue = 0
        fade.toValue = 1
        guard !reduceMotion else {
            fade.duration = reducedMotionDuration
            return fade
        }

        let rise = CABasicAnimation(keyPath: "transform.translation.y")
        rise.fromValue = -textRiseOffset
        rise.toValue = 0
        rise.timingFunction = fluidTimingFunction

        let group = CAAnimationGroup()
        group.animations = [rise, fade]
        group.duration = textRiseDuration
        return group
    }

    /// 「校对中…」文字上的高光流扫：设为 `layer.mask`，三段 alpha 0.50 / 1.0 / 0.50
    /// 从左扫到右并无限循环。减少动态效果时返回 nil，文字保持静态。
    static func shimmerMask(for bounds: CGRect) -> CAGradientLayer? {
        guard !reduceMotion else { return nil }
        let mask = CAGradientLayer()
        mask.frame = bounds
        mask.startPoint = CGPoint(x: 0, y: 0.5)
        mask.endPoint = CGPoint(x: 1, y: 0.5)
        mask.colors = [0.50, 1.0, 0.50].map { NSColor(white: 1, alpha: $0).cgColor }
        mask.locations = [-0.35, -0.175, 0]

        let sweep = CABasicAnimation(keyPath: "locations")
        sweep.fromValue = [-0.35, -0.175, 0]
        sweep.toValue = [1, 1.175, 1.35]
        sweep.duration = shimmerDuration
        sweep.repeatCount = .infinity
        sweep.timingFunction = CAMediaTimingFunction(name: .easeInEaseOut)
        mask.add(sweep, forKey: "shimmer")
        return mask
    }

    /// 录音中预览末尾脉冲光标的呼吸动画。减少动态效果时返回 nil。
    static func caretPulseAnimation() -> CAAnimation? {
        guard !reduceMotion else { return nil }
        let anim = CABasicAnimation(keyPath: "opacity")
        anim.fromValue = 0.88
        anim.toValue = 0.22
        anim.duration = 0.58
        anim.autoreverses = true
        anim.repeatCount = .infinity
        anim.timingFunction = CAMediaTimingFunction(name: .easeInEaseOut)
        return anim
    }
}
