import AppKit
import XCTest
@testable import VoiceTyper

/// 验证 P2-1 抽离出的 `HUDAnchorResolver` 屏幕几何与刘海安全区夹逼，以及 `HUDSurfaceHosting` 材质宿主与可缩放设置窗口。
@MainActor
final class HUDAnchorResolverTests: XCTestCase {
    private let screenVisible = NSRect(x: 0, y: 40, width: 1512, height: 942)

    func testBottomCenterAndBottomRightLayoutRespectScreenMargins() {
        let center = HUDAnchorResolver.computeLayout(
            position: .bottomCenter,
            requestedWidth: 320,
            height: 44,
            visibleFrame: screenVisible,
            topSafeAreaInset: 37,
            caretAnchor: nil,
            caretPlacement: .below,
            mouseAnchor: .zero
        )
        XCTAssertEqual(center.width, 320, accuracy: 0.5)
        XCTAssertEqual(center.origin.x, screenVisible.midX - 160, accuracy: 0.5)
        XCTAssertEqual(center.origin.y, screenVisible.minY + RecordingHUDController.screenBottomOffset, accuracy: 0.5)

        let right = HUDAnchorResolver.computeLayout(
            position: .bottomRight,
            requestedWidth: 320,
            height: 44,
            visibleFrame: screenVisible,
            topSafeAreaInset: 37,
            caretAnchor: nil,
            caretPlacement: .below,
            mouseAnchor: .zero
        )
        XCTAssertEqual(right.origin.x, screenVisible.maxX - RecordingHUDController.screenMargin - 320, accuracy: 0.5)
    }

    func testNearCursorRespectsNotchTopSafeAreaInsetAndSmallScreenWidthClamp() {
        // 光标贴近顶部刘海：即使 placement == .above，也不能侵入刘海安全区。
        let topCaret = CGRect(x: 600, y: screenVisible.maxY - 12, width: 2, height: 18)
        let clampedTop = HUDAnchorResolver.computeLayout(
            position: .nearCursor,
            requestedWidth: 300,
            height: 80,
            visibleFrame: screenVisible,
            topSafeAreaInset: 37,
            caretAnchor: topCaret,
            caretPlacement: .above,
            mouseAnchor: .zero
        )
        let expectedMaxY = screenVisible.maxY - max(RecordingHUDController.screenMargin, 37 + 8) - 80
        XCTAssertLessThanOrEqual(clampedTop.origin.y, expectedMaxY + 0.01)

        // 窄屏下卡片宽度按屏幕比例与边距夹逼，不越出屏幕。
        let narrow = NSRect(x: 0, y: 0, width: 640, height: 480)
        let narrowLayout = HUDAnchorResolver.computeLayout(
            position: .bottomCenter,
            requestedWidth: 600,
            height: 44,
            visibleFrame: narrow,
            topSafeAreaInset: 0,
            caretAnchor: nil,
            caretPlacement: .below,
            mouseAnchor: .zero
        )
        XCTAssertLessThanOrEqual(narrowLayout.width, narrow.width * RecordingHUDController.maximumScreenWidthRatio + 0.01)
    }

    func testResultCardWidthOverrideAndMouseFlipWhenCramped() {
        // 允许结果浮卡突破过程态 540pt/420pt 上限至 640pt / nearCursor 560pt。
        let wideCard = HUDAnchorResolver.computeLayout(
            position: .bottomCenter,
            requestedWidth: 640,
            height: 360,
            visibleFrame: screenVisible,
            topSafeAreaInset: 37,
            caretAnchor: nil,
            caretPlacement: .below,
            mouseAnchor: .zero,
            maxWidthOverride: ReadOnlyResultCardController.maxWidth,
            maxScreenWidthRatio: ReadOnlyResultCardController.maxScreenWidthRatio
        )
        XCTAssertEqual(wideCard.width, 640, accuracy: 0.5)

        // 鼠标在屏幕下半区、高卡片放不下光标下方时应翻转到鼠标上方，避免回顶盖住原文。
        let lowMouse = CGPoint(x: 750, y: screenVisible.minY + 120)
        let flipped = HUDAnchorResolver.computeLayout(
            position: .nearCursor,
            requestedWidth: 560,
            height: 400,
            visibleFrame: screenVisible,
            topSafeAreaInset: 37,
            caretAnchor: nil,
            caretPlacement: .below,
            mouseAnchor: lowMouse,
            maxWidthOverride: ReadOnlyResultCardController.nearCursorMaxWidth,
            maxScreenWidthRatio: ReadOnlyResultCardController.maxScreenWidthRatio,
            flipMouseWhenCramped: true
        )
        XCTAssertEqual(flipped.width, 560, accuracy: 0.5)
        XCTAssertGreaterThanOrEqual(flipped.origin.y, lowMouse.y + RecordingHUDController.cursorGap - 0.5)
    }

    func testSurfaceHostingUpdatesCornerRadiusAndAppearanceWithoutCrashing() {
        let surface = HUDSurfaceFactory.makeDefault(initialCornerRadius: 22)
        XCTAssertNotNil(surface.hostView)
        surface.cornerRadius = 18
        XCTAssertEqual(surface.cornerRadius, 18)
        surface.updateAppearance(opacity: 0.85, reduceTransparency: false, increaseContrast: false)
        surface.updateAppearance(opacity: 0.85, reduceTransparency: true, increaseContrast: true)
    }

    func testSetupWindowIsResizableWithSafeBounds() {
        let controller = SetupWindowController()
        guard let window = controller.window else {
            return XCTFail("SetupWindowController 应持有 window")
        }
        XCTAssertTrue(window.styleMask.contains(.resizable))
        XCTAssertEqual(window.contentMinSize, NSSize(width: 720, height: 520))
        XCTAssertEqual(window.contentMaxSize, NSSize(width: 960, height: 960))
    }
}
