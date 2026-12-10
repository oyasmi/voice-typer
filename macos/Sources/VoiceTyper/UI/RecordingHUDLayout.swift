import AppKit
import Foundation

/// `RecordingHUDController` 的纯排版度量、宽度档位、文本分行、光标定位与状态格式化逻辑（S-6 / HUD-1~7）。
/// 与窗口状态机和动画拆分后，几何与文本计算保持无副作用纯函数，供 `HUDLayoutTests` 直接钉死。
extension RecordingHUDController {
    // MARK: - 几何与字体常量（HUD-1 / HUD-5 / HUD-6）

    /// 录音 / 识别紧凑态宽度：起步轻巧小胶囊（~196pt），带键帽提示或自动切换设备名时按实测放宽至多 280pt。
    static let compactWidthRange: ClosedRange<CGFloat> = 196...280
    /// 紧凑一次性提示（「已输入」「已取消」「背景预览」等）宽度范围，避免继承展开宽留下大片空白。
    static let transientCompactWidthRange: ClosedRange<CGFloat> = 128...340
    /// 展开态短句档位：首段短预览从紧凑胶囊平滑展开到舒适阅读宽，不一步撑到最宽。
    static let expandedShortWidth: CGFloat = 380
    /// 展开态最宽档（约 36 个汉字一行，中文舒适行长），之后按整行滚动换行。
    static let maximumHudWidth: CGFloat = 540
    /// 跟随插入点模式下的展开上限：收窄宽度减少对光标下方正文/代码的遮挡（HUD-6）。
    static let nearCursorMaximumHudWidth: CGFloat = 420
    static let maximumScreenWidthRatio: CGFloat = 0.5
    static let screenMargin: CGFloat = 16
    /// 窗口相对可见卡片的透明外扩阴影边距（HUD-5）。
    static let shadowOutset = NSEdgeInsets(top: 12, left: 20, bottom: 26, right: 20)

    /// 纵向排版：顶部内边距 + 状态行 + 状态行与预览的间距 + 预览 N 行 + 底部内边距。
    static let topInset: CGFloat = 8
    static let topRowHeight: CGFloat = 24
    static let previewTopSpacing: CGFloat = 6
    static let bottomInset: CGFloat = 12
    static let compactHeight: CGFloat = topInset + topRowHeight + topInset
    /// 紧凑态全圆角药丸（40 / 2 = 20pt）；展开态微收为 18pt 连续曲率圆角卡片。
    static let compactCornerRadius: CGFloat = 20
    static let expandedCornerRadius: CGFloat = 18

    /// 预览最多显示的行数（超过三行时按整行滚动，见 `lastLines`）。
    static let previewMaximumLines = 3
    /// 行数减少后要持续这么久才收矮：识别修正常让预览短暂少一行，立刻收矮会一跳一跳。变高则立即生效。
    static let lineShrinkDelay: TimeInterval = 0.6
    static let previewFont = NSFont.systemFont(ofSize: 14, weight: .medium)
    static let statusFont = NSFont.systemFont(ofSize: 12.5, weight: .semibold)
    static let timeFont = NSFont.monospacedDigitSystemFont(ofSize: 11.5, weight: .medium)
    /// `NSTextField` 绘制文字时左右各留 2pt 行片段内边距，实际换行宽度比标签窄 4pt。
    static let labelTextPadding: CGFloat = 4
    /// 内容区左右内缩，与 buildUI 里 topRow / previewClipView 的约束常量保持一致。
    static let contentHorizontalInset: CGFloat = 14
    /// 顶部行左侧核心指示器尺寸（录音/识别/校对用 9 柱声波 44pt；结果态用 16pt 图标）。
    static let glyphSize: CGFloat = 16
    static let waveformWidth: CGFloat = 44
    static let topRowSpacing: CGFloat = 8
    /// 计时位预留的宽度样本：录音上限 120 秒，最长显示为「2:00」。
    static let timeWidthSample = "0:00"
    /// 底部落点距屏幕可见区下沿的距离（`visibleFrame` 已扣掉 Dock，24pt 贴底不压聊天/终端输入框，HUD-6）。
    static let screenBottomOffset: CGFloat = 24
    /// 跟随光标（回退鼠标）时浮窗与鼠标之间留出的间距。
    static let cursorGap: CGFloat = 20
    /// 跟随插入点时，浮窗与插入点之间留出的间距。
    static let caretGap: CGFloat = 8
    static let leadingEllipsis = "…"
    /// 蓝牙自动切换或警告中设备名的显示上限，超出截断。
    static let inputDeviceNameLimit = 12
    /// 蓝牙自动切换设备名在录音开头展示的时长（秒），到期后回落为极简「录音中」（HUD-3）。
    static let autoSwitchDeviceHintDuration: TimeInterval = 1.8
    /// 状态行常规色（次级灰白）。flashWarning 期间临时升为警示色。
    static let statusTextColor: NSColor = NSColor(white: 1.0, alpha: 0.78)
    static let timeTextColor: NSColor = NSColor(white: 1.0, alpha: 0.54)
    static let highContrastStatusTextColor: NSColor = NSColor(white: 1.0, alpha: 0.96)
    static let highContrastTimeTextColor: NSColor = NSColor(white: 1.0, alpha: 0.80)
    /// 录音剩余不足这么多秒时，计时位置改为橙色倒计时（R8-C3）。
    static let countdownWindowSeconds = 15
    /// 预览尾部变化的平滑淡入总时长（R8-D3 / HUD-7）。
    static let previewHighlightDuration: TimeInterval = 0.26
    /// 脉冲光标尺寸（HUD-7）。
    static let previewCaretSize = CGSize(width: 2, height: 13)
    static let previewCaretLeadingGap: CGFloat = 3

    /// 预览字体的单行高度。
    static let previewLineHeight = lineHeight(of: previewFont)
    /// 预览区上沿距卡片顶边的距离。
    static let previewTopOffset: CGFloat = topInset + topRowHeight + previewTopSpacing

    /// 展开态卡片高度：预览区正好容纳 `lineCount` 行，下方只留 `bottomInset`。
    static func expandedHeight(lineCount: Int) -> CGFloat {
        previewTopOffset + previewHeight(lineCount: lineCount) + bottomInset
    }

    static func previewHeight(lineCount: Int) -> CGFloat {
        previewLineHeight * CGFloat(max(1, min(previewMaximumLines, lineCount)))
    }

    /// 按位置返回允许的最大卡片宽度（`nearCursor` 窄化避免遮挡正文，HUD-6）。
    static func maximumWidth(for position: HUDPosition) -> CGFloat {
        position == .nearCursor ? nearCursorMaximumHudWidth : maximumHudWidth
    }

    // MARK: - 窗口 / 卡片阴影边距换算（HUD-5）

    /// 可见卡片矩形 → 含透明阴影边距的实际窗口 frame。
    static func windowFrame(forCardFrame card: NSRect) -> NSRect {
        NSRect(
            x: card.minX - shadowOutset.left,
            y: card.minY - shadowOutset.bottom,
            width: card.width + shadowOutset.left + shadowOutset.right,
            height: card.height + shadowOutset.top + shadowOutset.bottom
        )
    }

    /// 实际窗口 frame → 可见卡片矩形。
    static func cardFrame(forWindowFrame window: NSRect) -> NSRect {
        NSRect(
            x: window.minX + shadowOutset.left,
            y: window.minY + shadowOutset.bottom,
            width: max(0, window.width - shadowOutset.left - shadowOutset.right),
            height: max(0, window.height - shadowOutset.top - shadowOutset.bottom)
        )
    }

    /// 不透明度滑杆（0.4…1.0）→ 磨砂层 alpha 与内部深色底膜不透明度映射（HUD-4）。
    /// 边框层位于磨砂层之外不随之变淡，保证任意滑杆位置下边缘清晰、变化明显。
    /// 同步适配「降低透明度」与「增强对比度」无障碍选项（P1-D1）。
    static func opacityLayers(
        for opacity: Double,
        reduceTransparency: Bool = false,
        increaseContrast: Bool = false
    ) -> (effectAlpha: CGFloat, dimOpacity: Float) {
        if reduceTransparency {
            return (1.0, increaseContrast ? 0.96 : 0.92)
        }
        let clamped = min(max(opacity, 0.4), 1.0)
        let t = (clamped - 0.4) / 0.6
        let effectAlpha = CGFloat(0.62 + 0.38 * t)
        // 提高低透明度下的深色底膜底线，避免浅色背景上文字对比度不足 WCAG AA（P1-C1）。
        var dimOpacity = Float(0.22 + 0.50 * t)
        if increaseContrast {
            dimOpacity = max(dimOpacity, 0.76)
        }
        return (effectAlpha, dimOpacity)
    }

    // MARK: - 预览分行、滚动检测与前缀比较

    /// 单次 TextKit 排版结果，同时返回最后 `previewMaximumLines` 行文本、行数、滚出标记与末字光标矩形，
    /// 消除 `fitPreview` + `previewCaretFrame` 的重复 TextKit 布局开销（P1-C1）。
    struct FittedPreviewLayout {
        let text: String
        let lineCount: Int
        let didScroll: Bool
        let caretFrame: CGRect?
    }

    static func fitPreviewWithCaret(_ display: String, hudWidth: CGFloat) -> FittedPreviewLayout {
        let clipWidth = max(40, hudWidth - contentHorizontalInset * 2)
        let wrapWidth = max(40, clipWidth - labelTextPadding)
        guard !display.isEmpty else {
            return FittedPreviewLayout(text: display, lineCount: 1, didScroll: false, caretFrame: nil)
        }

        let storage = NSTextStorage(string: display, attributes: [.font: previewFont])
        let container = NSTextContainer(size: CGSize(width: wrapWidth, height: .greatestFiniteMagnitude))
        container.lineFragmentPadding = 0
        let layoutManager = NSLayoutManager()
        layoutManager.addTextContainer(container)
        storage.addLayoutManager(layoutManager)

        let fullGlyphRange = layoutManager.glyphRange(for: container)
        var lineStarts: [Int] = []
        var lineTopOffsets: [CGFloat] = []
        layoutManager.enumerateLineFragments(forGlyphRange: fullGlyphRange) { rect, _, _, glyphRange, _ in
            lineStarts.append(layoutManager.characterIndexForGlyph(at: glyphRange.location))
            lineTopOffsets.append(rect.minY)
        }

        let totalLines = lineStarts.count
        let didScroll = totalLines > previewMaximumLines
        let lineCount = max(1, min(previewMaximumLines, totalLines))
        let fittedText: String
        let firstKeptLineIndex: Int
        if didScroll {
            firstKeptLineIndex = totalLines - previewMaximumLines
            fittedText = (display as NSString).substring(from: lineStarts[firstKeptLineIndex])
        } else {
            firstKeptLineIndex = 0
            fittedText = display
        }

        var caretFrame: CGRect?
        if fullGlyphRange.length > 0 {
            let lastGlyphIndex = fullGlyphRange.location + fullGlyphRange.length - 1
            var lineEffectiveRange = NSRange(location: 0, length: 0)
            let lineRect = layoutManager.lineFragmentRect(forGlyphAt: lastGlyphIndex, effectiveRange: &lineEffectiveRange)
            let lastGlyphRect = layoutManager.boundingRect(
                forGlyphRange: NSRange(location: lastGlyphIndex, length: 1),
                in: container
            )
            let x = labelTextPadding / 2 + lastGlyphRect.maxX + previewCaretLeadingGap
            if x + previewCaretSize.width <= clipWidth - 1 {
                let topOriginY = firstKeptLineIndex < lineTopOffsets.count ? lineTopOffsets[firstKeptLineIndex] : 0
                let relativeMidY = lineRect.midY - topOriginY
                let clipHeight = previewHeight(lineCount: lineCount)
                let y = clipHeight - relativeMidY - previewCaretSize.height / 2
                caretFrame = CGRect(x: x, y: y, width: previewCaretSize.width, height: previewCaretSize.height)
            }
        }

        return FittedPreviewLayout(
            text: fittedText,
            lineCount: lineCount,
            didScroll: didScroll,
            caretFrame: caretFrame
        )
    }

    /// 按卡片宽度排预览：扣掉左右内缩与标签自身的行片段内边距，得到标签真正的换行宽度。
    /// `didScroll` 表示原文超过上限行数、顶部已滚出视野（用于启用顶部渐隐遮罩，HUD-7）。
    static func fitPreview(_ display: String, hudWidth: CGFloat) -> (text: String, lineCount: Int, didScroll: Bool) {
        let wrapWidth = max(40, hudWidth - contentHorizontalInset * 2) - labelTextPadding
        return lastLines(display, width: wrapWidth, maximumLines: previewMaximumLines, font: previewFont)
    }

    /// 两段文本的公共前缀长度（按 Character 计）。
    static func commonPrefixLength(_ a: String, _ b: String) -> Int {
        var count = 0
        var left = a.makeIterator()
        var right = b.makeIterator()
        while let x = left.next(), let y = right.next(), x == y { count += 1 }
        return count
    }

    /// 把「与上一次预览分叉的位置」换算成排版后文本里的下标（R8-D3）。
    static func highlightStart(divergence: Int, displayCount: Int, fittedCount: Int) -> Int {
        let dropped = max(0, displayCount - fittedCount)
        return min(max(divergence - dropped, 0), fittedCount)
    }

    /// 把 `text` 从头按词换行排进 `width`，超过 `maximumLines` 行时只返回最后 `maximumLines` 行
    /// （原文的一个后缀，从某一行的行首开始）、实际占用的行数，以及是否发生了滚出。
    static func lastLines(
        _ text: String,
        width: CGFloat,
        maximumLines: Int,
        font: NSFont
    ) -> (text: String, lineCount: Int, didScroll: Bool) {
        guard width > 0, maximumLines >= 1, !text.isEmpty else { return (text, 1, false) }
        let lineStarts = lineStartOffsets(text, width: width, font: font)
        guard lineStarts.count > maximumLines else { return (text, max(1, lineStarts.count), false) }
        let start = lineStarts[lineStarts.count - maximumLines]
        return ((text as NSString).substring(from: start), maximumLines, true)
    }

    /// 每一行行首在 `text` 里的 UTF-16 偏移。换行规则与预览标签一致（按词换行、无行片段内边距的宽度）。
    static func lineStartOffsets(_ text: String, width: CGFloat, font: NSFont) -> [Int] {
        let storage = NSTextStorage(string: text, attributes: [.font: font])
        let container = NSTextContainer(size: CGSize(width: width, height: .greatestFiniteMagnitude))
        container.lineFragmentPadding = 0
        let layoutManager = NSLayoutManager()
        layoutManager.addTextContainer(container)
        storage.addLayoutManager(layoutManager)
        var starts: [Int] = []
        layoutManager.enumerateLineFragments(forGlyphRange: layoutManager.glyphRange(for: container)) {
            _, _, _, glyphRange, _ in
            starts.append(layoutManager.characterIndexForGlyph(at: glyphRange.location))
        }
        return starts
    }

    /// 计算录音态脉冲光标在 `previewClipView` 坐标系（非翻转，左下原点）中的 frame（HUD-7）。
    /// 不修改字符串本身，因此零影响折行；行满放不下光标时返回 nil。
    static func previewCaretFrame(
        for fittedText: String,
        hudWidth: CGFloat,
        clipHeight: CGFloat,
        font: NSFont = previewFont
    ) -> CGRect? {
        guard !fittedText.isEmpty, clipHeight > 0 else { return nil }
        let clipWidth = max(40, hudWidth - contentHorizontalInset * 2)
        let wrapWidth = max(40, clipWidth - labelTextPadding)

        let storage = NSTextStorage(string: fittedText, attributes: [.font: font])
        let container = NSTextContainer(size: CGSize(width: wrapWidth, height: .greatestFiniteMagnitude))
        container.lineFragmentPadding = 0
        let layoutManager = NSLayoutManager()
        layoutManager.addTextContainer(container)
        storage.addLayoutManager(layoutManager)

        let glyphRange = layoutManager.glyphRange(for: container)
        guard glyphRange.length > 0 else { return nil }
        let lastGlyphIndex = glyphRange.location + glyphRange.length - 1
        var lineEffectiveRange = NSRange(location: 0, length: 0)
        let lineRect = layoutManager.lineFragmentRect(forGlyphAt: lastGlyphIndex, effectiveRange: &lineEffectiveRange)
        let lastGlyphRect = layoutManager.boundingRect(
            forGlyphRange: NSRange(location: lastGlyphIndex, length: 1),
            in: container
        )

        let x = labelTextPadding / 2 + lastGlyphRect.maxX + previewCaretLeadingGap
        guard x + previewCaretSize.width <= clipWidth - 1 else { return nil }
        let topDownMidY = lineRect.midY
        let y = clipHeight - topDownMidY - previewCaretSize.height / 2
        return CGRect(x: x, y: y, width: previewCaretSize.width, height: previewCaretSize.height)
    }

    /// 单行文字的排版高度（14pt 系统字体为 17pt），与标签实际绘制的行距一致。
    static func lineHeight(of font: NSFont) -> CGFloat {
        let height = ("字" as NSString).boundingRect(
            with: CGSize(width: CGFloat.greatestFiniteMagnitude, height: .greatestFiniteMagnitude),
            options: [.usesLineFragmentOrigin, .usesFontLeading],
            attributes: [.font: font]
        ).height
        return max(ceil(height), 1)
    }

    // MARK: - 宽度档位与文案格式化（HUD-1 / HUD-3）

    /// 录音 / 识别紧凑态宽度：声波 + 状态文字 + 可选键帽徽章 + 计时，夹在 `compactWidthRange`（196…280）内。
    static func compactWidth(status: String, badge: HUDShortcutBadge? = nil) -> CGFloat {
        func labelWidth(_ text: String, _ font: NSFont) -> CGFloat {
            ceil((text as NSString).size(withAttributes: [.font: font]).width) + labelTextPadding
        }
        var content = waveformWidth + topRowSpacing + labelWidth(status, statusFont)
            + topRowSpacing + labelWidth(timeWidthSample, timeFont) + 8
        if let badge {
            content += topRowSpacing + HUDKeycapBadgeView.measuredWidth(for: badge)
        }
        let total = content + contentHorizontalInset * 2
        return min(max(total, compactWidthRange.lowerBound), compactWidthRange.upperBound)
    }

    /// 紧凑一次性提示（「已输入」「已改写」「已取消」「已复制到剪贴板」「背景预览」等）的实测小胶囊宽度。
    static func transientCompactWidth(status: String, badge: HUDShortcutBadge? = nil) -> CGFloat {
        let statusWidth = ceil((status as NSString).size(withAttributes: [.font: statusFont]).width) + labelTextPadding
        var content = glyphSize + topRowSpacing + statusWidth
        if let badge {
            content += topRowSpacing + HUDKeycapBadgeView.measuredWidth(for: badge)
        }
        let total = content + contentHorizontalInset * 2 + 4
        return min(max(total, transientCompactWidthRange.lowerBound), transientCompactWidthRange.upperBound)
    }

    /// 让 `text` 恰好排成一行所需的卡片宽度（未做上限夹逼）。
    static func singleLineHudWidth(for text: String) -> CGFloat {
        let textWidth = ceil((text as NSString).size(withAttributes: [.font: previewFont]).width)
        return textWidth + labelTextPadding + contentHorizontalInset * 2
    }

    /// 卡片目标宽度档位：
    /// - 无预览文字：用紧凑态宽度（`196…280pt`）；
    /// - 短预览（单行放得进 `expandedShortWidth`）：展到 `380pt`（避免窄胶囊里十来个字折成 3 行）；
    /// - 长预览（单行超出 `expandedShortWidth`）：一次跳到上限（常规 `540pt`，`nearCursor` `420pt`），之后换行。
    static func targetWidth(
        status: String,
        preview: String,
        badge: HUDShortcutBadge? = nil,
        position: HUDPosition = .bottomCenter
    ) -> CGFloat {
        let compact = compactWidth(status: status, badge: badge)
        let trimmed = preview.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return compact }
        let singleLine = singleLineHudWidth(for: trimmed)
        let maxW = maximumWidth(for: position)
        let shortTarget = min(max(expandedShortWidth, compact), maxW)
        return singleLine <= shortTarget ? shortTarget : maxW
    }

    /// 录音状态行文案（HUD-3）：
    /// 常规跟随默认输入时不展示设备名，保持胶囊极简；仅在蓝牙自动切换为内置麦克风时展示设备名。
    static func recordingStatus(inputDeviceName: String?, switchedByAuto: Bool = false) -> String {
        guard switchedByAuto, let shortened = shortenedDeviceName(inputDeviceName) else {
            return L("录音中")
        }
        return LF("录音中 · %@", shortened)
    }

    /// 警告闪现文案：静音探针或设备异常时附加当前实际输入设备名，方便第一时间排障（HUD-3）。
    static func warningStatus(_ message: String, inputDeviceName: String?) -> String {
        let base = message.isEmpty ? L("识别提示") : message
        guard let shortened = shortenedDeviceName(inputDeviceName),
              !base.contains(shortened) else {
            return base
        }
        return "\(base) · \(shortened)"
    }

    static func shortenedDeviceName(_ raw: String?) -> String? {
        guard let name = raw?.trimmingCharacters(in: .whitespacesAndNewlines), !name.isEmpty else {
            return nil
        }
        return name.count > inputDeviceNameLimit
            ? String(name.prefix(inputDeviceNameLimit)) + leadingEllipsis
            : name
    }

    /// 预览标签的排版配置。单独抽出来，让测试能按同一配置验证「算出的行数 = 实际绘制的行数」。
    static func configurePreviewLabel(_ label: NSTextField) {
        label.font = previewFont
        label.textColor = .labelColor
        label.alignment = .left
        label.lineBreakMode = .byWordWrapping
        label.maximumNumberOfLines = previewMaximumLines
        label.cell?.usesSingleLineMode = false
        label.cell?.wraps = true
        label.cell?.isScrollable = false
        label.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
    }

    /// 距单段录音上限还剩多少秒；剩余多于 15 秒或已到上限返回 nil（R8-C3）。
    static func countdownSeconds(
        elapsed: TimeInterval, maximumSeconds: Int = LocalASRSession.maxSessionSeconds
    ) -> Int? {
        let remaining = Int(ceil(Double(maximumSeconds) - elapsed))
        return (1...countdownWindowSeconds).contains(remaining) ? remaining : nil
    }

    static func timeString(_ elapsed: Int) -> String {
        if elapsed < 1 { return "" }
        if elapsed < 60 { return "\(elapsed)s" }
        return String(format: "%d:%02d", elapsed / 60, elapsed % 60)
    }
}
