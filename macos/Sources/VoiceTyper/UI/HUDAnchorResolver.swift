import AppKit
import Foundation

/// 负责 HUD 落屏选择、插入点 / 鼠标锚点快照与安全区夹逼计算：
/// 将屏幕几何与状态解耦出 `RecordingHUDController`，并把核心坐标计算收拢为可脱离 `NSScreen` 独立测试的纯函数。
@MainActor
final class HUDAnchorResolver {
    private(set) var anchorScreen: NSScreen?
    private(set) var caretAnchor: CGRect?
    private(set) var mouseAnchor: CGPoint?
    private(set) var caretPlacement: FocusGeometry.CaretPlacement = .below
    private(set) var isResolved = false

    /// 浮窗出现时确定一次落屏、插入点、鼠标快照及插入点展开方向。
    func refresh(for position: HUDPosition) {
        anchorScreen = nil
        caretAnchor = nil
        mouseAnchor = nil
        caretPlacement = .below
        isResolved = true

        let screens = NSScreen.screens
        let frames = screens.map(\.frame)
        if position == .nearCursor {
            if let caret = FocusGeometry.caretRect(),
               let index = FocusGeometry.screenIndex(for: caret, screenFrames: frames) {
                let screen = screens[index]
                caretAnchor = caret
                anchorScreen = screen
                // 按最大三行高度一次性决定并锁定展开方向，避免长高时突然上下翻跳。
                caretPlacement = FocusGeometry.preferredCaretPlacement(
                    caret: caret,
                    reservedHeight: RecordingHUDController.expandedHeight(lineCount: RecordingHUDController.previewMaximumLines),
                    visible: screen.visibleFrame,
                    gap: RecordingHUDController.caretGap,
                    margin: RecordingHUDController.screenMargin
                )
                return
            }
            // 取不到插入点时优先锁定前台焦点窗口所在屏幕；仅当鼠标也在同一屏幕内时才跟随鼠标，
            // 避免多显示器下鼠标停在非焦点副屏导致浮窗跨屏漂移。
            let mouse = NSEvent.mouseLocation
            let focusedFrame = FocusGeometry.focusedWindowFrame()
            let fallback = Self.resolveNearCursorFallback(
                mouse: mouse,
                focusedWindowFrame: focusedFrame,
                screenFrames: frames
            )
            mouseAnchor = fallback.mouseAnchor
            if let index = fallback.screenIndex {
                anchorScreen = screens[index]
            }
            return
        }
        if let window = FocusGeometry.focusedWindowFrame(),
           let index = FocusGeometry.screenIndex(for: window, screenFrames: frames) {
            anchorScreen = screens[index]
        }
    }

    func clear() {
        anchorScreen = nil
        caretAnchor = nil
        mouseAnchor = nil
        caretPlacement = .below
        isResolved = false
    }

    /// 仅标记锚点失效（例如用户切了浮窗位置偏好）。
    func markUnresolved() {
        isResolved = false
    }

    /// 显示器拓扑变化时剔除已拔出的旧屏幕引用，避免浮窗落在失效坐标。
    func invalidateIfScreenDisconnected() {
        if let anchorScreen, !NSScreen.screens.contains(anchorScreen) {
            self.anchorScreen = nil
            self.caretAnchor = nil
        }
    }

    func targetScreen() -> NSScreen? {
        if let anchorScreen, NSScreen.screens.contains(anchorScreen) { return anchorScreen }
        let mouse = NSEvent.mouseLocation
        return NSScreen.screens.first { NSMouseInRect(mouse, $0.frame, false) }
            ?? NSScreen.main
            ?? NSScreen.screens.first
    }

    /// 按指定卡片高度重新判定插入点展开方向（供高度大于三行预览的结果浮卡避免越界压住原文）。
    func updateCaretPlacement(forCardHeight cardHeight: CGFloat) {
        guard let caret = caretAnchor, let screen = targetScreen() else { return }
        caretPlacement = FocusGeometry.preferredCaretPlacement(
            caret: caret,
            reservedHeight: cardHeight,
            visible: screen.visibleFrame,
            gap: RecordingHUDController.caretGap,
            margin: RecordingHUDController.screenMargin
        )
    }

    func clampedCardWidth(
        for requestedWidth: CGFloat,
        position: HUDPosition,
        maxWidthOverride: CGFloat? = nil,
        maxScreenWidthRatio: CGFloat = RecordingHUDController.maximumScreenWidthRatio
    ) -> CGFloat {
        let screenVisibleWidth = targetScreen()?.visibleFrame.width
        return Self.clampedCardWidth(
            requestedWidth: requestedWidth,
            position: position,
            visibleWidth: screenVisibleWidth,
            maxWidthOverride: maxWidthOverride,
            maxScreenWidthRatio: maxScreenWidthRatio
        )
    }

    func layoutMetrics(
        for requestedWidth: CGFloat,
        height: CGFloat,
        position: HUDPosition,
        maxWidthOverride: CGFloat? = nil,
        maxScreenWidthRatio: CGFloat = RecordingHUDController.maximumScreenWidthRatio,
        flipMouseWhenCramped: Bool = false
    ) -> (origin: CGPoint, width: CGFloat) {
        guard let screen = targetScreen() else {
            return (
                CGPoint(x: 0, y: 0),
                clampedCardWidth(
                    for: requestedWidth,
                    position: position,
                    maxWidthOverride: maxWidthOverride,
                    maxScreenWidthRatio: maxScreenWidthRatio
                )
            )
        }
        return Self.computeLayout(
            position: position,
            requestedWidth: requestedWidth,
            height: height,
            visibleFrame: screen.visibleFrame,
            topSafeAreaInset: screen.safeAreaInsets.top,
            caretAnchor: caretAnchor,
            caretPlacement: caretPlacement,
            mouseAnchor: isResolved ? mouseAnchor : NSEvent.mouseLocation,
            maxWidthOverride: maxWidthOverride,
            maxScreenWidthRatio: maxScreenWidthRatio,
            flipMouseWhenCramped: flipMouseWhenCramped
        )
    }

    // MARK: - 纯几何计算（可脱离 NSScreen 独立测试）

    /// 多屏 `nearCursor` 回退定位纯函数：
    /// 存在前台焦点窗口时先锁定其所在屏幕；仅当鼠标也在该屏幕内时才采纳鼠标锚点，
    /// 否则清空 `mouseAnchor` 回退焦点屏底部居中，防止跨屏漂移。
    static func resolveNearCursorFallback(
        mouse: CGPoint,
        focusedWindowFrame: CGRect?,
        screenFrames: [CGRect]
    ) -> (screenIndex: Int?, mouseAnchor: CGPoint?) {
        if let focusedWindowFrame,
           let focusedIndex = FocusGeometry.screenIndex(for: focusedWindowFrame, screenFrames: screenFrames) {
            if screenFrames[focusedIndex].contains(mouse) {
                return (focusedIndex, mouse)
            }
            return (focusedIndex, nil)
        }
        if let mouseIndex = screenFrames.firstIndex(where: { $0.contains(mouse) }) {
            return (mouseIndex, mouse)
        }
        return (nil, mouse)
    }

    static func clampedCardWidth(
        requestedWidth: CGFloat,
        position: HUDPosition,
        visibleWidth: CGFloat?,
        maxWidthOverride: CGFloat? = nil,
        maxScreenWidthRatio: CGFloat = RecordingHUDController.maximumScreenWidthRatio
    ) -> CGFloat {
        let positionCap = maxWidthOverride ?? RecordingHUDController.maximumWidth(for: position)
        guard let visibleWidth else {
            return min(requestedWidth, positionCap)
        }
        let availableWidth = max(128, visibleWidth - RecordingHUDController.screenMargin * 2)
        let maximumWidth = min(
            positionCap,
            visibleWidth * maxScreenWidthRatio,
            availableWidth
        )
        return min(requestedWidth, maximumWidth)
    }

    static func computeLayout(
        position: HUDPosition,
        requestedWidth: CGFloat,
        height: CGFloat,
        visibleFrame visible: NSRect,
        topSafeAreaInset: CGFloat,
        caretAnchor: CGRect?,
        caretPlacement: FocusGeometry.CaretPlacement,
        mouseAnchor: CGPoint?,
        maxWidthOverride: CGFloat? = nil,
        maxScreenWidthRatio: CGFloat = RecordingHUDController.maximumScreenWidthRatio,
        flipMouseWhenCramped: Bool = false
    ) -> (origin: CGPoint, width: CGFloat) {
        let width = clampedCardWidth(
            requestedWidth: requestedWidth,
            position: position,
            visibleWidth: visible.width,
            maxWidthOverride: maxWidthOverride,
            maxScreenWidthRatio: maxScreenWidthRatio
        )

        let topSafeInset = max(RecordingHUDController.screenMargin, topSafeAreaInset + 8)
        let desiredOrigin: CGPoint
        switch position {
        case .bottomCenter, .hidden:
            desiredOrigin = CGPoint(
                x: visible.midX - width / 2,
                y: visible.minY + RecordingHUDController.screenBottomOffset
            )
        case .bottomRight:
            desiredOrigin = CGPoint(
                x: visible.maxX - RecordingHUDController.screenMargin - width,
                y: visible.minY + RecordingHUDController.screenBottomOffset
            )
        case .nearCursor:
            if let caretAnchor {
                desiredOrigin = FocusGeometry.originNearCaret(
                    caret: caretAnchor,
                    size: CGSize(width: width, height: height),
                    placement: caretPlacement,
                    gap: RecordingHUDController.caretGap
                )
            } else if let mouseAnchor {
                if flipMouseWhenCramped {
                    let minY = visible.minY + RecordingHUDController.screenMargin
                    let maxTopY = visible.maxY - topSafeInset
                    let belowOriginY = mouseAnchor.y - RecordingHUDController.cursorGap - height
                    let roomBelow = (mouseAnchor.y - RecordingHUDController.cursorGap) - minY
                    let roomAbove = maxTopY - (mouseAnchor.y + RecordingHUDController.cursorGap)
                    let placeAbove = belowOriginY < minY && roomAbove > roomBelow
                    desiredOrigin = CGPoint(
                        x: mouseAnchor.x - width / 2,
                        y: placeAbove ? (mouseAnchor.y + RecordingHUDController.cursorGap) : belowOriginY
                    )
                } else {
                    desiredOrigin = CGPoint(
                        x: mouseAnchor.x - width / 2,
                        y: mouseAnchor.y - RecordingHUDController.cursorGap - height
                    )
                }
            } else {
                // 鼠标停在非焦点副屏时清空了 mouseAnchor，回退到焦点屏底部居中。
                desiredOrigin = CGPoint(
                    x: visible.midX - width / 2,
                    y: visible.minY + RecordingHUDController.screenBottomOffset
                )
            }
        }

        let minX = visible.minX + RecordingHUDController.screenMargin
        let maxX = max(minX, visible.maxX - RecordingHUDController.screenMargin - width)
        let minY = visible.minY + RecordingHUDController.screenMargin
        // 尊重刘海屏顶部安全区（全屏模式下 `visibleFrame` 可能延伸至屏幕顶沿）。
        let maxY = max(minY, visible.maxY - topSafeInset - height)
        return (
            CGPoint(
                x: min(max(desiredOrigin.x, minX), maxX),
                y: min(max(desiredOrigin.y, minY), maxY)
            ),
            width
        )
    }
}
