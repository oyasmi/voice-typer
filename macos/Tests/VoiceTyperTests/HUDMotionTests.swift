import AppKit
import QuartzCore
import XCTest
@testable import VoiceTyper

@MainActor
final class HUDMotionTests: XCTestCase {
    private var originalProvider: (() -> Bool)?

    override func setUp() async throws {
        originalProvider = HUDMotion.reduceMotionProvider
    }

    override func tearDown() async throws {
        if let originalProvider { HUDMotion.reduceMotionProvider = originalProvider }
    }

    func testCenteredScaleKeepsCenterFixedAndPullsCornersInward() {
        let bounds = CGRect(x: 0, y: 0, width: 100, height: 40)
        let transform = CATransform3DGetAffineTransform(HUDMotion.centeredScale(0.5, in: bounds))

        let center = CGPoint(x: 50, y: 20).applying(transform)
        XCTAssertEqual(center.x, 50, accuracy: 1e-9)
        XCTAssertEqual(center.y, 20, accuracy: 1e-9)

        let corner = CGPoint(x: 0, y: 0).applying(transform)
        XCTAssertEqual(corner.x, 25, accuracy: 1e-9)
        XCTAssertEqual(corner.y, 10, accuracy: 1e-9)
    }

    func testReduceMotionDisablesScaleSpringShimmerAndCaretPulse() {
        HUDMotion.reduceMotionProvider = { true }
        let bounds = CGRect(x: 0, y: 0, width: 100, height: 20)

        XCTAssertNil(HUDMotion.exhaleAnimation(bounds: bounds))
        XCTAssertNil(HUDMotion.shimmerMask(for: bounds))
        XCTAssertNil(HUDMotion.caretPulseAnimation())

        let popIn = HUDMotion.popInAnimation(bounds: bounds)
        let fade = popIn as? CABasicAnimation
        XCTAssertEqual(fade?.keyPath, "opacity", "减少动态效果时只允许透明度过渡")
        XCTAssertLessThanOrEqual(popIn.duration, HUDMotion.reducedMotionDuration)

        let rise = HUDMotion.textRiseAnimation()
        XCTAssertEqual((rise as? CABasicAnimation)?.keyPath, "opacity")
    }

    // MARK: - 9 柱中心对称滚动波浪（HUD-2）

    func testRollingWaveformPropagatesSymmetricallyFromCenterOutward() {
        var model = RollingWaveformModel()
        model.reset(to: .listening, now: 1.0)
        model.ingestLevel(0.25)

        // 第一拍：能量进入中心槽 ringLevels[0]
        let t1 = 1.0 + RollingWaveformModel.rippleStepInterval
        let h1 = model.step(dt: 1.0 / 60.0, now: t1, reduceMotion: false)
        XCTAssertEqual(h1.count, 9)
        XCTAssertGreaterThan(model.ringLevels[0], 0.5)
        XCTAssertEqual(model.ringLevels[1], 0, accuracy: 1e-6)
        // 左右对称性
        for offset in 1...4 {
            XCTAssertEqual(h1[4 - offset], h1[4 + offset], accuracy: 1e-6)
        }

        // 第二拍（无新语音）：峰值向外传到 ringLevels[1]
        let t2 = t1 + RollingWaveformModel.rippleStepInterval
        let h2 = model.step(dt: 1.0 / 60.0, now: t2, reduceMotion: false)
        XCTAssertGreaterThan(model.ringLevels[1], 0.5)
        for offset in 1...4 {
            XCTAssertEqual(h2[4 - offset], h2[4 + offset], accuracy: 1e-6)
        }
    }

    func testRecognizingAndCorrectingWavesHaveVisibleDynamicRange() {
        for mode in [RollingWaveformModel.Mode.recognizing, .correcting] {
            var model = RollingWaveformModel()
            model.reset(to: mode, now: 0)
            var minObserved = CGFloat.greatestFiniteMagnitude
            var maxObserved: CGFloat = 0
            // 跑 1.2 秒的 60fps 帧循环，验证波浪起伏清晰可辨（修复旧版 1.2~3pt 几乎静止的缺陷）。
            for frame in 1...72 {
                let heights = model.step(dt: 1.0 / 60.0, now: Double(frame) / 60.0, reduceMotion: false)
                for h in heights {
                    XCTAssertGreaterThanOrEqual(h, RollingWaveformModel.minBarHeight - 0.01)
                    XCTAssertLessThanOrEqual(h, RollingWaveformModel.maxBarHeight + 0.01)
                    minObserved = min(minObserved, h)
                    maxObserved = max(maxObserved, h)
                }
            }
            XCTAssertGreaterThanOrEqual(
                maxObserved - minObserved, 6.0,
                "\(mode) 态波浪振幅应清晰可见（至少 6pt）"
            )
        }
    }

    func testWaveformViewRespectsReduceMotionAndStopsTimerWhenStopped() {
        HUDMotion.reduceMotionProvider = { true }
        let view = WaveformView(frame: NSRect(x: 0, y: 0, width: 44, height: 22))
        view.startListening()
        XCTAssertFalse(view.isAnimatingFrames, "减少动态效果下不启动 60fps 定时器")

        HUDMotion.reduceMotionProvider = { false }
        view.startListening()
        XCTAssertTrue(view.isAnimatingFrames)
        view.startRecognizing()
        XCTAssertEqual(view.currentMode, .recognizing)
        XCTAssertTrue(view.isAnimatingFrames)
        view.startCorrecting()
        XCTAssertEqual(view.currentMode, .correcting)
        XCTAssertTrue(view.isAnimatingFrames)
        view.stop()
        XCTAssertFalse(view.isAnimatingFrames, "停止后必须立刻回收 60fps 定时器")
    }

    func testRewriteThemeUsesVioletPaletteAndRespectsReduceMotion() {
        XCTAssertNotEqual(HUDMotion.recordingColor, HUDMotion.rewriteColor)
        XCTAssertNotEqual(HUDMotion.recordingPeakColor, HUDMotion.rewritePeakColor)
        XCTAssertNotEqual(HUDMotion.correctingColor, HUDMotion.rewriteColor)

        HUDMotion.reduceMotionProvider = { true }
        let view = WaveformView(frame: NSRect(x: 0, y: 0, width: 44, height: 22))
        view.theme = .rewrite
        view.startListening()
        XCTAssertEqual(view.theme, .rewrite)
        XCTAssertFalse(view.isAnimatingFrames, "紫光主题在减少动态效果下同样不启动 60fps 定时器")
        view.stop()
    }
}
