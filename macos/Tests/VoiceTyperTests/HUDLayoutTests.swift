import AppKit
import XCTest
@testable import VoiceTyper

/// HUD 的排版、尺寸档位、阴影边距、光标定位与状态收束测试（HUD-1~7）。
///
/// 值得测的理由：`lastLines` 决定了长听写时用户看到的是自己**刚说完**的话还是
/// 一段话的开头；行数、宽度档位与阴影边距换算一旦失准，就会静默退化为裁字或跳动。
@MainActor
final class HUDLayoutTests: XCTestCase {
    private let font = RecordingHUDController.previewFont

    // MARK: - 预览只显示最后几行与滚动检测

    func testShortTextIsKeptWholeAndDoesNotScroll() {
        let text = "今天下午三点开会"
        let fitted = RecordingHUDController.lastLines(text, width: 540, maximumLines: 3, font: font)
        XCTAssertEqual(fitted.text, text)
        XCTAssertEqual(fitted.lineCount, 1)
        XCTAssertFalse(fitted.didScroll)
    }

    /// 核心不变量：超长文本必须保留**结尾**（最新说出的内容），显示的是原文的后缀，正好占满行数上限并标记已滚动。
    func testOverlongTextKeepsTailAsWholeLines() {
        let text = String(repeating: "语音输入测试文本", count: 60) + "最后这几个字必须留下"
        let fitted = RecordingHUDController.lastLines(text, width: 300, maximumLines: 3, font: font)

        XCTAssertTrue(fitted.text.hasSuffix("最后这几个字必须留下"), "必须保留结尾，而不是开头")
        XCTAssertTrue(text.hasSuffix(fitted.text), "显示的必须是原文的后缀——不能凭空改写内容")
        XCTAssertLessThan(fitted.text.count, text.count)
        XCTAssertEqual(fitted.lineCount, 3)
        XCTAssertTrue(fitted.didScroll, "超出三行滚动时必须标记 didScroll 以启用顶部渐隐遮罩")
        XCTAssertEqual(
            RecordingHUDController.lineStartOffsets(fitted.text, width: 300, font: font).count, 3,
            "显示的部分从某一行的行首开始，自己排版也正好三行"
        )
    }

    /// 按整行滚动：文字逐字增长时，显示窗口的起点只会跳到原先某一行的行首，不会逐字往前爬；
    /// 起点不变期间，已经显示的行一字不动。
    func testOverflowScrollsByWholeLines() {
        let source = String(repeating: "我们下周和 backend 一起 review 一下接口的设计，", count: 12)
        let width: CGFloat = 300
        var previousStart = 0
        var previousText = ""
        var scrolled = false
        for length in 1...source.count {
            let text = String(source.prefix(length))
            let fitted = RecordingHUDController.lastLines(text, width: width, maximumLines: 3, font: font)
            let start = (text as NSString).length - (fitted.text as NSString).length
            XCTAssertGreaterThanOrEqual(start, previousStart, "\(length) 字：显示窗口不能往回退")
            if start == previousStart {
                let previousStarts = RecordingHUDController.lineStartOffsets(previousText, width: width, font: font)
                if previousStarts.count > 1 {
                    let firstLine = (previousText as NSString).substring(to: previousStarts[1])
                    XCTAssertTrue(fitted.text.hasPrefix(firstLine), "\(length) 字：已显示的首行不应变化")
                }
            } else {
                scrolled = true
                XCTAssertTrue(fitted.didScroll)
                let previousLineStarts = RecordingHUDController.lineStartOffsets(
                    String(source.prefix(length - 1)), width: width, font: font
                )
                XCTAssertTrue(previousLineStarts.contains(start), "\(length) 字：新起点必须是原先某一行的行首")
            }
            previousStart = start
            previousText = fitted.text
        }
        XCTAssertTrue(scrolled, "样本应长到触发滚动")
    }

    func testDegenerateWidthDoesNotHang() {
        let fitted = RecordingHUDController.lastLines("一些文字", width: 0, maximumLines: 3, font: font)
        XCTAssertEqual(fitted.text, "一些文字", "宽度非法时原样返回，不做任何截断")
        XCTAssertFalse(fitted.didScroll)
    }

    // MARK: - 预览排版与实际绘制一致

    private func renderedHeight(_ text: String, hudWidth: CGFloat) -> CGFloat {
        let label = NSTextField(labelWithString: "")
        RecordingHUDController.configurePreviewLabel(label)
        label.maximumNumberOfLines = 0
        label.stringValue = text
        let clipWidth = hudWidth - RecordingHUDController.contentHorizontalInset * 2
        return label.cell!.cellSize(forBounds: NSRect(x: 0, y: 0, width: clipWidth, height: 10_000)).height
    }

    /// 核心不变量：算出几行，标签就画几行（覆盖短展开 380、跟随光标 420、标准最宽 540 三种档位）。
    func testFittedLineCountMatchesRenderedLines() {
        let base = "这是一段 mixed 中英文 VoiceTyper 预览，用来测量换行是否一致。Hello, world! 1234 "
        let source = String(repeating: base, count: 6)
        let lineHeight = RecordingHUDController.previewLineHeight
        let widths: [CGFloat] = [
            RecordingHUDController.expandedShortWidth,
            RecordingHUDController.nearCursorMaximumHudWidth,
            RecordingHUDController.maximumHudWidth,
        ]
        for hudWidth in widths {
            for length in stride(from: 1, through: source.count, by: 3) {
                let text = String(source.prefix(length))
                let fitted = RecordingHUDController.fitPreview(text, hudWidth: hudWidth)
                let rendered = renderedHeight(fitted.text, hudWidth: hudWidth)
                XCTAssertEqual(
                    rendered, lineHeight * CGFloat(fitted.lineCount), accuracy: 0.5,
                    "宽 \(hudWidth)、\(length) 字：算作 \(fitted.lineCount) 行，实际画了 \(rendered / lineHeight) 行"
                )
                XCTAssertLessThanOrEqual(fitted.lineCount, RecordingHUDController.previewMaximumLines)
            }
        }
    }

    /// 单行宽度必须真的容得下一行——差 4pt 行片段内边距就会折到看不见的第二行。
    func testSingleLineWidthKeepsTextOnOneLine() {
        for text in ["今天下午三点开会", "我们把这个需求排进下周的迭代里，周三之前给出设计稿 and review"] {
            let width = RecordingHUDController.singleLineHudWidth(for: text)
            XCTAssertEqual(RecordingHUDController.fitPreview(text, hudWidth: width).lineCount, 1)
            XCTAssertEqual(renderedHeight(text, hudWidth: width), RecordingHUDController.previewLineHeight, accuracy: 0.5)
        }
    }

    /// 窗口高度只比预览多出固定的上下边距：每多一行正好长一行高，预览下方的留白不足一行。
    func testExpandedHeightLeavesNoEmptyLineBelowPreview() {
        let lineHeight = RecordingHUDController.previewLineHeight
        for lines in 1...RecordingHUDController.previewMaximumLines {
            let height = RecordingHUDController.expandedHeight(lineCount: lines)
            let below = height - RecordingHUDController.previewTopOffset
                - RecordingHUDController.previewHeight(lineCount: lines)
            XCTAssertEqual(RecordingHUDController.previewHeight(lineCount: lines), lineHeight * CGFloat(lines))
            XCTAssertLessThan(below, lineHeight)
            if lines > 1 {
                XCTAssertEqual(height - RecordingHUDController.expandedHeight(lineCount: lines - 1), lineHeight)
            }
        }
    }

    // MARK: - 宽度档位、设备名策略与阴影换算（HUD-1 / HUD-3 / HUD-5 / HUD-6）

    func testWidthStepsFollowContentAndNearCursorCap() {
        let compactRange = RecordingHUDController.compactWidthRange
        let status = RecordingHUDController.recordingStatus(inputDeviceName: "MacBook Pro 麦克风", switchedByAuto: false)
        XCTAssertEqual(status, L("录音中"), "常规默认设备录音时不常驻显示设备名")

        let compact = RecordingHUDController.compactWidth(status: status)
        XCTAssertTrue(compactRange.contains(compact), "无提示起步应落在轻巧胶囊范围 196…280 内")

        let badge = HUDShortcutBadge(key: "Right ⌘", action: L("结束"))
        let compactWithBadge = RecordingHUDController.compactWidth(status: status, badge: badge)
        XCTAssertTrue(compactRange.contains(compactWithBadge))
        XCTAssertGreaterThanOrEqual(compactWithBadge, compact)

        // 空预览保持紧凑宽度；短句展到 expandedShortWidth；长句跳到上限（nearCursor 收窄至 420）。
        XCTAssertEqual(RecordingHUDController.targetWidth(status: status, preview: ""), compact)
        XCTAssertEqual(
            RecordingHUDController.targetWidth(status: status, preview: "好的，收到"),
            RecordingHUDController.expandedShortWidth
        )
        let longText = String(repeating: "一句较长的测试内容", count: 5)
        XCTAssertEqual(
            RecordingHUDController.targetWidth(status: status, preview: longText, position: .bottomCenter),
            RecordingHUDController.maximumHudWidth
        )
        XCTAssertEqual(
            RecordingHUDController.targetWidth(status: status, preview: longText, position: .nearCursor),
            RecordingHUDController.nearCursorMaximumHudWidth
        )

        // 紧凑一次性确认胶囊应明显小于展开宽。
        let successWidth = RecordingHUDController.transientCompactWidth(status: L("已输入"))
        XCTAssertTrue(RecordingHUDController.transientCompactWidthRange.contains(successWidth))
        XCTAssertLessThan(successWidth, RecordingHUDController.compactWidthRange.lowerBound)
    }

    func testDeviceNameShownOnlyOnAutoSwitchOrWarning() {
        XCTAssertEqual(
            RecordingHUDController.recordingStatus(inputDeviceName: "MacBook Pro 麦克风", switchedByAuto: false),
            L("录音中")
        )
        let autoSwitched = RecordingHUDController.recordingStatus(
            inputDeviceName: "MacBook Pro 麦克风", switchedByAuto: true
        )
        XCTAssertTrue(autoSwitched.contains("MacBook Pro"))

        let warning = RecordingHUDController.warningStatus("没有检测到声音", inputDeviceName: "USB Audio Device Pro")
        XCTAssertTrue(warning.contains("没有检测到声音"))
        XCTAssertTrue(warning.contains("USB Audio De…"), "警告中应附带截断后的当前输入设备名")
    }

    func testWindowAndCardFrameRoundTripWithShadowOutset() {
        let card = NSRect(x: 320, y: 24, width: 200, height: 40)
        let win = RecordingHUDController.windowFrame(forCardFrame: card)
        XCTAssertEqual(win.width, card.width + RecordingHUDController.shadowOutset.left + RecordingHUDController.shadowOutset.right)
        XCTAssertEqual(win.height, card.height + RecordingHUDController.shadowOutset.top + RecordingHUDController.shadowOutset.bottom)
        XCTAssertEqual(RecordingHUDController.cardFrame(forWindowFrame: win), card)
    }

    func testOpacityLayersScaleSmoothlyAcrossSliderRange() {
        let low = RecordingHUDController.opacityLayers(for: 0.4)
        let mid = RecordingHUDController.opacityLayers(for: 0.7)
        let high = RecordingHUDController.opacityLayers(for: 1.0)
        XCTAssertLessThan(low.effectAlpha, mid.effectAlpha)
        XCTAssertLessThan(mid.effectAlpha, high.effectAlpha)
        XCTAssertLessThan(low.dimOpacity, mid.dimOpacity)
        XCTAssertLessThan(mid.dimOpacity, high.dimOpacity)
        XCTAssertGreaterThanOrEqual(low.effectAlpha, 0.55, "低透明度仍保留清晰磨砂质感")
        XCTAssertEqual(high.effectAlpha, 1.0, accuracy: 1e-6)
    }

    func testPreviewCaretFramePositionsInsideClipAndHidesOnEmpty() {
        let clipHeight = RecordingHUDController.previewHeight(lineCount: 1)
        XCTAssertNil(RecordingHUDController.previewCaretFrame(for: "", hudWidth: 380, clipHeight: clipHeight))
        let caret = RecordingHUDController.previewCaretFrame(for: "你好世界", hudWidth: 380, clipHeight: clipHeight)
        XCTAssertNotNil(caret)
        if let caret {
            XCTAssertGreaterThan(caret.minX, 20)
            XCTAssertLessThan(caret.maxX, 380 - RecordingHUDController.contentHorizontalInset * 2)
            XCTAssertGreaterThanOrEqual(caret.minY, 0)
            XCTAssertLessThanOrEqual(caret.maxY, clipHeight)
        }
    }

    /// 真实浮窗：录音中宽度只增不减、行数减少延迟收矮；插入完成后优雅收敛为紧凑确认胶囊。
    func testWidthOnlyGrowsDuringDictationAndContractsOnCompactSuccess() throws {
        let hud = RecordingHUDController(config: UIConfig())
        defer { hud.hideHUD() }
        hud.showHUD(inputDeviceName: "MacBook Pro 麦克风")
        spin(0.35)
        let compactCard = hud.visibleCardFrame

        hud.showPreview(String(repeating: "我们把这个需求排进下周的迭代里，", count: 6))
        spin(0.4)
        let wideCard = hud.visibleCardFrame
        XCTAssertGreaterThan(wideCard.width, compactCard.width)
        XCTAssertGreaterThan(wideCard.height, compactCard.height)

        hud.showPreview("好的")
        spin(0.25)
        XCTAssertEqual(hud.visibleCardFrame.width, wideCard.width, accuracy: 0.5, "预览变短时宽度不回缩")
        XCTAssertEqual(hud.visibleCardFrame.height, wideCard.height, accuracy: 0.5, "行数刚减少时先不收矮")

        spin(0.75)
        XCTAssertLessThan(hud.visibleCardFrame.height, wideCard.height, "持续变少后收矮")
        XCTAssertEqual(hud.visibleCardFrame.width, wideCard.width, accuracy: 0.5)

        hud.showSuccess()
        spin(0.35)
        let successCard = hud.visibleCardFrame
        XCTAssertLessThan(successCard.width, compactCard.width, "「已输入」确认应收敛为紧凑小胶囊，不保留 540pt 展开宽度")
        XCTAssertEqual(successCard.height, RecordingHUDController.compactHeight, accuracy: 0.5)
    }

    // MARK: - 只读解读结果浮卡阅读排版（三档宽度 + 屏幕比例动态高度）

    func testReadOnlyResultCardWidthTiersAndNearCursorAllowance() {
        XCTAssertEqual(
            ReadOnlyResultCardController.preferredWidth(for: "请求触发频率限制，建议等待 30 秒重试。", position: .bottomCenter),
            ReadOnlyResultCardController.shortWidth
        )
        let medium = String(repeating: "这是一段中等长度的解读说明，", count: 6)
        XCTAssertEqual(
            ReadOnlyResultCardController.preferredWidth(for: medium, position: .bottomCenter),
            ReadOnlyResultCardController.mediumWidth
        )
        let multilineMedium = "第一行说明\n第二行说明"
        XCTAssertEqual(
            ReadOnlyResultCardController.preferredWidth(for: multilineMedium, position: .bottomCenter),
            ReadOnlyResultCardController.mediumWidth
        )
        let longText = String(repeating: "这是一段较长的结构化解读结果内容，", count: 16)
        XCTAssertEqual(
            ReadOnlyResultCardController.preferredWidth(for: longText, position: .bottomCenter),
            ReadOnlyResultCardController.maxWidth
        )
        XCTAssertEqual(
            ReadOnlyResultCardController.preferredWidth(for: longText, position: .nearCursor),
            ReadOnlyResultCardController.nearCursorMaxWidth,
            "结果浮卡在 nearCursor 下应放宽至 560pt，不被过程态 420pt 砍窄"
        )
    }

    func testReadOnlyResultCardDynamicMaxBodyHeightScalesWithScreen() {
        XCTAssertEqual(
            ReadOnlyResultCardController.maxBodyHeight(forScreenVisibleHeight: nil),
            ReadOnlyResultCardController.defaultMaxBodyHeight
        )
        // 常规 1080p 屏：约 52% 屏高扣除头尾装饰，远大于旧 228pt 上限。
        let standard1080 = ReadOnlyResultCardController.maxBodyHeight(forScreenVisibleHeight: 1032)
        XCTAssertGreaterThan(standard1080, 400)
        XCTAssertLessThanOrEqual(standard1080, ReadOnlyResultCardController.maxBodyHeightCap)

        // 超大屏（1440p / 4K 逻辑高）：封顶 560pt。
        let tallScreen = ReadOnlyResultCardController.maxBodyHeight(forScreenVisibleHeight: 1440)
        XCTAssertEqual(tallScreen, ReadOnlyResultCardController.maxBodyHeightCap)

        // 矮屏（如 768p / 高缩放）：保底 280pt 且不超过屏幕安全区。
        let compactScreen = ReadOnlyResultCardController.maxBodyHeight(forScreenVisibleHeight: 680)
        XCTAssertEqual(compactScreen, ReadOnlyResultCardController.minMaxBodyHeightCap)

        // 极端极矮窗口：不得越出屏幕上下安全边距。
        let tinyScreen = ReadOnlyResultCardController.maxBodyHeight(forScreenVisibleHeight: 300)
        XCTAssertLessThanOrEqual(
            tinyScreen + ReadOnlyResultCardController.chromeHeight,
            300 - RecordingHUDController.screenMargin * 2 + 0.5
        )
    }

    func testReadOnlyResultCardMeasuredBodyLayoutDetectsOverflowAccurately() {
        let maxBody = ReadOnlyResultCardController.maxBodyHeight(forScreenVisibleHeight: 1032)
        let shortLayout = ReadOnlyResultCardController.measuredBodyLayout(
            for: "简短解读结果。",
            scrollViewWidth: 428,
            maxBodyHeight: maxBody
        )
        XCTAssertFalse(shortLayout.didOverflow)
        XCTAssertGreaterThanOrEqual(shortLayout.height, ReadOnlyResultCardController.minBodyHeight)
        XCTAssertLessThan(shortLayout.height, 100)

        let mediumParagraphs = (1...8).map { "第 \($0) 条：这里是结构化解读内容，中英文混合展示 VoiceTyper 阅读排版。" }.joined(separator: "\n")
        let mediumLayout = ReadOnlyResultCardController.measuredBodyLayout(
            for: mediumParagraphs,
            scrollViewWidth: 608,
            maxBodyHeight: maxBody
        )
        XCTAssertFalse(mediumLayout.didOverflow, "8 条中等解读在动态高度下应一屏直出不出现滚动条")

        let veryLong = (1...45).map { "第 \($0) 条：很长的说明正文，用来触发垂直滚动条并验证高度封顶在 maxBodyHeight。" }.joined(separator: "\n")
        let longLayout = ReadOnlyResultCardController.measuredBodyLayout(
            for: veryLong,
            scrollViewWidth: 608,
            maxBodyHeight: maxBody
        )
        XCTAssertTrue(longLayout.didOverflow)
        XCTAssertEqual(longLayout.height, maxBody, accuracy: 0.5)
    }

    private func spin(_ seconds: TimeInterval) {
        RunLoop.main.run(until: Date().addingTimeInterval(seconds))
    }
}
