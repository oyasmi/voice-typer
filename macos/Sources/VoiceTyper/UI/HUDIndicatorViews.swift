import AppKit
import QuartzCore

// MARK: - 9 柱中心对称滚动波浪纯算法模型（HUD-2，可脱离 UI 单测）

/// 9 柱中心对称滚动波浪的无副作用状态模型（方案 B）。
///
/// 录音时维护 5 槽历史能量环（对应距中心距离 `d = 0…4`），按固定步进节拍将最新音量
/// 从中心柱向两侧推进，配合对称衰减包络与 60fps 阻尼平滑，产生柔和流畅的涟漪韵律；
/// 识别与校对阶段以明确可辨的相移正弦波浪（4.5–13.5pt）替代原先 1.2–3pt 几乎静止的脉动。
struct RollingWaveformModel {
    enum Mode: Equatable {
        case idle
        case listening
        case recognizing
        case correcting
    }

    static let barCount = 9
    static let centerIndex = 4
    static let ringSlots = 5 // d = 0, 1, 2, 3, 4
    static let minBarHeight: CGFloat = 3.0
    static let maxBarHeight: CGFloat = 18.0
    /// 距离中心 d = 0…4 的对称高度包络。
    static let symmetricEnvelope: [CGFloat] = [1.0, 0.86, 0.68, 0.48, 0.30]
    /// 减少动态效果时的静态对称弧线高度。
    static let reducedMotionHeights: [CGFloat] = [4.0, 6.0, 8.5, 11.0, 13.0, 11.0, 8.5, 6.0, 4.0]
    /// 能量环向外推进一格的节拍（秒）：每 ~55ms 推出一圈涟漪，~220ms 传至最外侧。
    static let rippleStepInterval: CFTimeInterval = 0.055
    /// 60fps 基准阻尼系数（快攻慢放），在 `step` 中按实际 `dt` 换算为帧率无关平滑系数（兼容 60/120Hz）。
    static let attackSmoothing: CGFloat = 0.42
    static let releaseSmoothing: CGFloat = 0.22

    private(set) var mode: Mode = .idle
    /// 历史能量环：`ringLevels[0]` 为最新中心能量，`ringLevels[4]` 为最外侧。
    private(set) var ringLevels: [CGFloat] = Array(repeating: 0, count: ringSlots)
    /// 当前帧平滑后的 9 根柱高。
    private(set) var displayedHeights: [CGFloat] = Array(repeating: minBarHeight, count: barCount)
    /// 当前步进窗口内累积的峰值归一化能量（防止两拍之间的短促音节被漏采样）。
    private var pendingPeak: CGFloat = 0
    /// 轻量自适应环境底噪基线（仅抑制持续平稳底噪，不影响单帧突发人声）。
    private var ambientNoiseFloor: Float = 0
    private var ambientSamples: Int = 0
    private var lastRippleTime: CFTimeInterval = 0
    private var phaseTime: CFTimeInterval = 0

    /// 把线性 RMS 电平映射为人声友好的归一化值（0…1）。
    static func normalizeLevel(_ level: Float) -> CGFloat {
        let db = 20.0 * log10(max(Double(level), 1e-7))
        let linear = min(max((db + 48.0) / 38.0, 0.0), 1.0)
        // 轻微幂曲线：轻声说话有清晰响应，大声说话不过早饱和顶死。
        return CGFloat(pow(linear, 0.85))
    }

    mutating func reset(to newMode: Mode, now: CFTimeInterval = 0) {
        mode = newMode
        pendingPeak = 0
        ambientNoiseFloor = 0
        ambientSamples = 0
        lastRippleTime = now
        if newMode == .listening || newMode == .idle {
            ringLevels = Array(repeating: 0, count: Self.ringSlots)
        }
        if newMode == .idle {
            displayedHeights = Array(repeating: Self.minBarHeight, count: Self.barCount)
        }
    }

    /// 录入一帧线性 RMS 电平（录音态有效）。
    mutating func ingestLevel(_ level: Float) {
        guard mode == .listening else { return }
        let clamped = max(level, 0)
        // 仅在持续收到平稳低电平环境底噪（<= 0.025）时缓慢跟踪并扣减底噪，避免嘈杂房间里波形常年半高晃动。
        var effectiveLevel = clamped
        if clamped <= 0.025 {
            ambientSamples += 1
            if ambientSamples == 1 {
                ambientNoiseFloor = clamped
            } else {
                ambientNoiseFloor = ambientNoiseFloor * 0.90 + clamped * 0.10
            }
            if ambientSamples >= 4 {
                effectiveLevel = max(0, clamped - ambientNoiseFloor * 0.85)
            }
        } else if ambientSamples >= 4 {
            effectiveLevel = max(0, clamped - ambientNoiseFloor * 0.50)
        }
        let normalized = Self.normalizeLevel(effectiveLevel)
        pendingPeak = max(pendingPeak, normalized)
    }

    /// 推进一帧动画（典型 dt = 1/60s），返回更新后的 9 根柱高。
    @discardableResult
    mutating func step(dt: CFTimeInterval, now: CFTimeInterval, reduceMotion: Bool) -> [CGFloat] {
        let clampedDT = min(max(dt, 0), 0.05)
        phaseTime += clampedDT

        if reduceMotion {
            displayedHeights = mode == .idle
                ? Array(repeating: Self.minBarHeight, count: Self.barCount)
                : Self.reducedMotionHeights
            return displayedHeights
        }

        let targets: [CGFloat]
        switch mode {
        case .idle:
            targets = Array(repeating: Self.minBarHeight, count: Self.barCount)

        case .listening:
            if lastRippleTime == 0 { lastRippleTime = now }
            if now - lastRippleTime >= Self.rippleStepInterval - 1e-6 {
                lastRippleTime = now
                // 从中心向外推出一圈涟漪。
                for slot in stride(from: Self.ringSlots - 1, through: 1, by: -1) {
                    ringLevels[slot] = ringLevels[slot - 1]
                }
                // 与上一帧做极轻微融合，避免硬脉冲折角。
                ringLevels[0] = max(pendingPeak, ringLevels[1] * 0.25)
                pendingPeak = 0
            }
            targets = (0..<Self.barCount).map { index in
                let distance = abs(index - Self.centerIndex)
                let energy = ringLevels[distance] * Self.symmetricEnvelope[distance]
                // 静音待机时的极轻对称呼吸基线（约 3.2–4.2pt），传递“正在聆听”的生命感。
                let breath = 0.5 + 0.5 * sin(phaseTime * 2.8 - Double(distance) * 0.45)
                let baseline = Self.minBarHeight + CGFloat(breath) * (1.1 - CGFloat(distance) * 0.14)
                let height = baseline + (Self.maxBarHeight - baseline) * energy
                return min(max(height, Self.minBarHeight), Self.maxBarHeight)
            }

        case .recognizing:
            // 本地识别：清晰的琥珀色左→右流动波浪（4.5pt ~ 13.5pt），肉眼明确可辨处理中。
            targets = (0..<Self.barCount).map { index in
                let distance = abs(index - Self.centerIndex)
                let envelope = 1.0 - CGFloat(distance) * 0.10
                let wave = 0.5 + 0.5 * sin(phaseTime * 5.6 - Double(index) * 0.62)
                let height = 4.2 + CGFloat(wave) * 9.3 * envelope
                return min(max(height, Self.minBarHeight), Self.maxBarHeight)
            }

        case .correcting:
            // LLM 校对：更舒缓优雅的蓝紫相移波浪（4.4pt ~ 13.0pt），与文字流光节奏协调。
            targets = (0..<Self.barCount).map { index in
                let distance = abs(index - Self.centerIndex)
                let envelope = 1.0 - CGFloat(distance) * 0.09
                let wave = 0.5 + 0.5 * sin(phaseTime * 4.2 - Double(index) * 0.70)
                let height = 4.2 + CGFloat(wave) * 8.8 * envelope
                return min(max(height, Self.minBarHeight), Self.maxBarHeight)
            }
        }

        // 帧率无关指数平滑：dt = 1/60s 时与基准系数完全等价，120Hz ProMotion 下阻尼速度一致不加速。
        let frameScale = clampedDT > 0 ? CGFloat(clampedDT * 60.0) : 1.0
        let attackAlpha = 1.0 - pow(1.0 - Self.attackSmoothing, frameScale)
        let releaseAlpha = 1.0 - pow(1.0 - Self.releaseSmoothing, frameScale)

        for index in 0..<Self.barCount {
            let current = displayedHeights[index]
            let target = targets[index]
            let alpha = target >= current ? attackAlpha : releaseAlpha
            displayedHeights[index] = current + (target - current) * alpha
        }
        return displayedHeights
    }
}

// MARK: - 9 柱中心对称滚动声波视图（HUD-2）

/// 合并原「呼吸红点 + 5 条声波」后的单一核心声学状态指示器。
/// 录音（珊瑚红滚动涟漪）→ 识别（琥珀流波）→ 校对（蓝紫流波）无缝过渡。
@MainActor
final class WaveformView: NSView {
    private let bars: [CALayer] = (0..<RollingWaveformModel.barCount).map { _ in CALayer() }
    private let barWidth: CGFloat = 2.5
    private let barSpacing: CGFloat = 2.5
    private var model = RollingWaveformModel()
    /// 使用 macOS 14 原生 `NSView.displayLink` 与屏幕 VSync 同步（支持 ProMotion 60–120Hz）。
    private var displayLink: CADisplayLink?
    private var lastFrameTime: CFTimeInterval = 0

    /// 预解析 sRGB 分量，消除 60–120fps 热循环内 `NSColor.blended` 的高频堆分配。
    private struct RGB {
        let r: CGFloat
        let g: CGFloat
        let b: CGFloat
        init(_ color: NSColor) {
            let c = color.usingColorSpace(.sRGB) ?? color
            r = c.redComponent
            g = c.greenComponent
            b = c.blueComponent
        }
        func blended(fraction: CGFloat, to other: RGB, alpha: CGFloat) -> CGColor {
            let t = min(max(fraction, 0), 1)
            return CGColor(
                srgbRed: r + (other.r - r) * t,
                green: g + (other.g - g) * t,
                blue: b + (other.b - b) * t,
                alpha: alpha
            )
        }
        func cgColor(alpha: CGFloat) -> CGColor {
            CGColor(srgbRed: r, green: g, blue: b, alpha: alpha)
        }
    }

    private static let recordingRGB = RGB(HUDMotion.recordingColor)
    private static let recordingPeakRGB = RGB(HUDMotion.recordingPeakColor)
    private static let recognizingRGB = RGB(HUDMotion.recognizingColor)
    private static let correctingRGB = RGB(HUDMotion.correctingColor)
    private static let correctingAccentRGB = RGB(HUDMotion.correctingAccentColor)
    private static let rewriteRGB = RGB(HUDMotion.rewriteColor)
    private static let rewriteAccentRGB = RGB(HUDMotion.rewriteAccentColor)
    private static let rewritePeakRGB = RGB(HUDMotion.rewritePeakColor)

    /// 当前色板主题（`.dictation` 默认，`.rewrite` 紫光主题，RW-7 §9.2）。
    var theme: HUDTheme = .dictation

    override init(frame: NSRect) {
        super.init(frame: frame)
        setup()
    }

    required init?(coder: NSCoder) { fatalError() }

    override var intrinsicContentSize: NSSize { NSSize(width: 44, height: 22) }

    /// 供单元测试与调试读取当前模式。
    var currentMode: RollingWaveformModel.Mode { model.mode }

    /// 供单元测试验证减动画或停止后帧驱动已回收。
    var isAnimatingFrames: Bool { displayLink != nil }

    override func layout() {
        super.layout()
        applyBarGeometry(model.displayedHeights, updateListeningColors: false)
    }

    private func setup() {
        wantsLayer = true
        bars.forEach { bar in
            bar.cornerRadius = barWidth / 2
            bar.cornerCurve = .continuous
            bar.backgroundColor = HUDMotion.recordingColor.cgColor
            layer?.addSublayer(bar)
        }
        applyBarGeometry(model.displayedHeights, updateListeningColors: false)
    }

    // MARK: - 状态入口

    /// 进入录音态（珊瑚红中心对称滚动波浪）。
    func startListening() {
        let now = CACurrentMediaTime()
        model.reset(to: .listening, now: now)
        applyModeColors(.listening, animated: false)
        if HUDMotion.reduceMotion {
            stopFrameTimer()
            model.step(dt: 0, now: now, reduceMotion: true)
            applyBarGeometry(model.displayedHeights, updateListeningColors: false)
        } else {
            applyBarGeometry(model.displayedHeights, updateListeningColors: false)
            startFrameTimer()
        }
    }

    /// 输入线性 RMS 电平，推进录音波形。
    func updateLevel(_ level: Float) {
        guard model.mode == .listening else { return }
        model.ingestLevel(level)
    }

    /// 进入本地识别态（平滑过渡为琥珀橙流动波浪）。
    func startRecognizing() {
        let now = CACurrentMediaTime()
        model.reset(to: .recognizing, now: now)
        applyModeColors(.recognizing, animated: true)
        if HUDMotion.reduceMotion {
            stopFrameTimer()
            model.step(dt: 0, now: now, reduceMotion: true)
            applyBarGeometry(model.displayedHeights, updateListeningColors: false)
        } else {
            startFrameTimer()
        }
    }

    /// 进入 LLM 智能校对态（平滑过渡为星云蓝紫流动波浪，与流光文字统一语义）。
    func startCorrecting() {
        let now = CACurrentMediaTime()
        model.reset(to: .correcting, now: now)
        applyModeColors(.correcting, animated: true)
        if HUDMotion.reduceMotion {
            stopFrameTimer()
            model.step(dt: 0, now: now, reduceMotion: true)
            applyBarGeometry(model.displayedHeights, updateListeningColors: false)
        } else {
            startFrameTimer()
        }
    }

    /// 隐藏或切入一次性图标态时调用，彻底停止 VSync 帧循环保证后台零消耗。
    func stop() {
        stopFrameTimer()
        model.reset(to: .idle, now: CACurrentMediaTime())
        applyBarGeometry(model.displayedHeights, updateListeningColors: false)
    }

    // MARK: - VSync 帧循环与渲染

    private func startFrameTimer() {
        guard displayLink == nil else { return }
        lastFrameTime = CACurrentMediaTime()
        let link = self.displayLink(target: self, selector: #selector(handleDisplayLink(_:)))
        link.preferredFrameRateRange = CAFrameRateRange(minimum: 30, maximum: 120, preferred: 60)
        link.add(to: .main, forMode: .common)
        displayLink = link
    }

    private func stopFrameTimer() {
        displayLink?.invalidate()
        displayLink = nil
    }

    @objc private func handleDisplayLink(_ sender: CADisplayLink) {
        stepFrame(timestamp: sender.timestamp)
    }

    private func stepFrame(timestamp: CFTimeInterval? = nil) {
        let now = timestamp ?? CACurrentMediaTime()
        let dt = lastFrameTime > 0 ? max(0, now - lastFrameTime) : (1.0 / 60.0)
        lastFrameTime = now

        if HUDMotion.reduceMotion {
            stopFrameTimer()
            model.step(dt: 0, now: now, reduceMotion: true)
            applyBarGeometry(model.displayedHeights, updateListeningColors: false)
            return
        }

        let heights = model.step(dt: dt, now: now, reduceMotion: false)
        // 合并高度与录音态能量着色的 CATransaction 为单次提交，减少合成器事务开销。
        applyBarGeometry(heights, updateListeningColors: model.mode == .listening)
    }

    private func applyBarGeometry(_ heights: [CGFloat], updateListeningColors: Bool) {
        let count = bars.count
        let totalWidth = CGFloat(count) * barWidth + CGFloat(count - 1) * barSpacing
        let startX = (bounds.width - totalWidth) / 2
        let midY = bounds.height / 2
        let span = max(RollingWaveformModel.maxBarHeight - RollingWaveformModel.minBarHeight, 1)

        CATransaction.begin()
        CATransaction.setDisableActions(true)
        for index in 0..<count {
            let height = heights[index]
            let x = startX + CGFloat(index) * (barWidth + barSpacing)
            bars[index].frame = CGRect(x: x, y: midY - height / 2, width: barWidth, height: height)
            if updateListeningColors {
                let ratio = min(max((height - RollingWaveformModel.minBarHeight) / span, 0), 1)
                bars[index].backgroundColor = barCGColor(for: .listening, index: index, energyRatio: ratio)
            }
        }
        CATransaction.commit()
    }

    private func applyModeColors(_ mode: RollingWaveformModel.Mode, animated: Bool) {
        let colors: [CGColor] = (0..<bars.count).map { index in
            barCGColor(for: mode, index: index, energyRatio: 0)
        }
        if !animated {
            CATransaction.begin()
            CATransaction.setDisableActions(true)
            for (index, bar) in bars.enumerated() {
                bar.removeAnimation(forKey: "colorTransition")
                bar.backgroundColor = colors[index]
            }
            CATransaction.commit()
            return
        }
        let duration = HUDMotion.colorTransitionDuration
        for (index, bar) in bars.enumerated() {
            let from = bar.presentation()?.backgroundColor ?? bar.backgroundColor
            bar.backgroundColor = colors[index]
            let anim = CABasicAnimation(keyPath: "backgroundColor")
            anim.fromValue = from
            anim.toValue = colors[index]
            anim.duration = duration
            anim.timingFunction = CAMediaTimingFunction(name: .easeOut)
            bar.add(anim, forKey: "colorTransition")
        }
    }

    private func barCGColor(for mode: RollingWaveformModel.Mode, index: Int, energyRatio: CGFloat) -> CGColor {
        let distance = CGFloat(abs(index - RollingWaveformModel.centerIndex))
        let edgeAlpha = max(0.70, 1.0 - distance * 0.065)
        if theme == .rewrite {
            switch mode {
            case .idle, .listening:
                let mix = min(max(energyRatio * 0.60, 0), 0.60)
                return Self.rewriteRGB.blended(fraction: mix, to: Self.rewritePeakRGB, alpha: edgeAlpha)
            case .recognizing:
                return Self.rewriteAccentRGB.cgColor(alpha: edgeAlpha)
            case .correcting:
                let progress = CGFloat(index) / CGFloat(max(bars.count - 1, 1))
                return Self.rewriteRGB.blended(
                    fraction: progress * 0.85,
                    to: Self.rewriteAccentRGB,
                    alpha: max(0.76, edgeAlpha)
                )
            }
        }
        switch mode {
        case .idle, .listening:
            // 能量越高，中心波峰越向暖白提亮，呈现柔和光泽感。
            let mix = min(max(energyRatio * 0.55, 0), 0.55)
            return Self.recordingRGB.blended(fraction: mix, to: Self.recordingPeakRGB, alpha: edgeAlpha)
        case .recognizing:
            return Self.recognizingRGB.cgColor(alpha: edgeAlpha)
        case .correcting:
            let progress = CGFloat(index) / CGFloat(max(bars.count - 1, 1))
            return Self.correctingRGB.blended(
                fraction: progress * 0.85,
                to: Self.correctingAccentRGB,
                alpha: max(0.76, edgeAlpha)
            )
        }
    }
}
