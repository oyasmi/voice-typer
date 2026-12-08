import AppKit
import Foundation

/// HUD 卡片底面材质宿主抽象（P2-1）：
/// - macOS 14–15：`VibrantGlassHUDSurface`（`NSVisualEffectView(.hudWindow)` + 调暗遮罩层）；
/// - macOS 26+（Xcode 26 / Swift 6.2+ 编译）：`LiquidGlassHUDSurface`（原生 `NSGlassEffectView`），
///   并同样响应「降低透明度」与「增强对比度」系统无障碍偏好。
///
/// 不变量：严禁对 `hostView` 施加 `layer.transform`，避免破坏系统玻璃/磨砂背板渲染。
@MainActor
protocol HUDSurfaceHosting: AnyObject {
    var hostView: NSView { get }
    var cornerRadius: CGFloat { get set }
    func updateAppearance(opacity: Double, reduceTransparency: Bool, increaseContrast: Bool)
}

/// macOS 14–15 经典深色磨砂玻璃底面（兼容全部 Apple Silicon 目标系统）。
@MainActor
final class VibrantGlassHUDSurface: HUDSurfaceHosting {
    private let effectView = NSVisualEffectView()
    private let dimView = NSView()

    var hostView: NSView { effectView }

    var cornerRadius: CGFloat {
        didSet {
            effectView.layer?.cornerRadius = cornerRadius
        }
    }

    init(initialCornerRadius: CGFloat) {
        self.cornerRadius = initialCornerRadius

        effectView.material = .hudWindow
        effectView.blendingMode = .behindWindow
        effectView.state = .active
        effectView.wantsLayer = true
        effectView.layer?.cornerRadius = initialCornerRadius
        effectView.layer?.cornerCurve = .continuous
        effectView.layer?.masksToBounds = true
        effectView.translatesAutoresizingMaskIntoConstraints = false

        dimView.wantsLayer = true
        dimView.layer?.backgroundColor = NSColor.black.cgColor
        dimView.translatesAutoresizingMaskIntoConstraints = false
        effectView.addSubview(dimView)

        NSLayoutConstraint.activate([
            dimView.leadingAnchor.constraint(equalTo: effectView.leadingAnchor),
            dimView.trailingAnchor.constraint(equalTo: effectView.trailingAnchor),
            dimView.topAnchor.constraint(equalTo: effectView.topAnchor),
            dimView.bottomAnchor.constraint(equalTo: effectView.bottomAnchor),
        ])
    }

    func updateAppearance(opacity: Double, reduceTransparency: Bool, increaseContrast: Bool) {
        let layers = RecordingHUDController.opacityLayers(
            for: opacity,
            reduceTransparency: reduceTransparency,
            increaseContrast: increaseContrast
        )
        effectView.alphaValue = layers.effectAlpha
        dimView.layer?.opacity = layers.dimOpacity
    }
}

#if compiler(>=6.2)
/// macOS 26 Tahoe 原生 Liquid Glass 材质底面（使用 `NSGlassEffectView`）。
/// 按官方契约将调暗底板放入 `contentView`（而非任意 subview），并在「降低透明度」开启时
/// 切换为高对比不透明深色底板确保文字清晰可读。
@available(macOS 26.0, *)
@MainActor
final class LiquidGlassHUDSurface: HUDSurfaceHosting {
    private let glassView = NSGlassEffectView()
    private let dimContentView = NSView()

    var hostView: NSView { glassView }

    var cornerRadius: CGFloat {
        didSet {
            glassView.cornerRadius = cornerRadius
            dimContentView.layer?.cornerRadius = cornerRadius
        }
    }

    init(initialCornerRadius: CGFloat) {
        self.cornerRadius = initialCornerRadius

        glassView.style = .regular
        glassView.cornerRadius = initialCornerRadius
        glassView.translatesAutoresizingMaskIntoConstraints = false

        dimContentView.wantsLayer = true
        dimContentView.layer?.backgroundColor = NSColor.black.cgColor
        dimContentView.layer?.cornerCurve = .continuous
        dimContentView.layer?.cornerRadius = initialCornerRadius
        dimContentView.layer?.masksToBounds = true
        glassView.contentView = dimContentView
    }

    func updateAppearance(opacity: Double, reduceTransparency: Bool, increaseContrast: Bool) {
        let layers = RecordingHUDController.opacityLayers(
            for: opacity,
            reduceTransparency: reduceTransparency,
            increaseContrast: increaseContrast
        )
        glassView.alphaValue = layers.effectAlpha
        dimContentView.layer?.opacity = layers.dimOpacity
        glassView.tintColor = reduceTransparency
            ? NSColor(calibratedWhite: 0.08, alpha: 0.96)
            : NSColor(calibratedWhite: 0.06, alpha: CGFloat(layers.dimOpacity) * 0.45)
    }
}
#endif

@MainActor
enum HUDSurfaceFactory {
    static func makeDefault(initialCornerRadius: CGFloat) -> any HUDSurfaceHosting {
        #if compiler(>=6.2)
        if #available(macOS 26.0, *) {
            return LiquidGlassHUDSurface(initialCornerRadius: initialCornerRadius)
        }
        #endif
        return VibrantGlassHUDSurface(initialCornerRadius: initialCornerRadius)
    }
}
