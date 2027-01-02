import Carbon.HIToolbox
import XCTest
@testable import VoiceTyper

/// AX 控件返回的 `CFRange` 不可信，非法值必须被识别出来而不是直接
/// 喂给 `NSString.replacingCharacters` 触发 `NSRangeException`（Swift 无法捕获，直接崩溃）。
final class TextInsertionServiceTests: XCTestCase {
    func testInsertionRangeValidation() {
        func valid(_ location: Int, _ length: Int) -> NSRange? {
            TextInsertionService.validInsertionRange(CFRange(location: location, length: length), in: 10)
        }
        XCTAssertEqual(valid(2, 3), NSRange(location: 2, length: 3))
        XCTAssertEqual(valid(10, 0), NSRange(location: 10, length: 0), "末尾的零长度范围合法")
        for (location, length) in [(kCFNotFound, 0), (-1, 2), (0, -1), (11, 0), (8, 5)] {
            XCTAssertNil(valid(location, length), "location=\(location) length=\(length) 必须被拒绝")
        }
    }

    // MARK: - AX 回读判定（按字符数）

    func testVerificationClassifiesByCharacterCountDelta() {
        // 在插入点插入 4 个字符。
        XCTAssertEqual(InsertionVerification.classify(before: 10, after: 14, expectedDelta: 4), .ok)
        // 替换 2 个字符的选区：净增 2。
        XCTAssertEqual(InsertionVerification.classify(before: 10, after: 12, expectedDelta: 2), .ok)
        // AX 报告成功但控件没接受。
        XCTAssertEqual(InsertionVerification.classify(before: 10, after: 10, expectedDelta: 4), .unchanged)
        // 变了但不是预期的量（控件改写了换行、自动补全…）。
        XCTAssertEqual(InsertionVerification.classify(before: 10, after: 20, expectedDelta: 4), .unknown)
        // 读不到字符数。
        XCTAssertEqual(InsertionVerification.classify(before: nil, after: 14, expectedDelta: 4), .unknown)
        XCTAssertEqual(InsertionVerification.classify(before: 10, after: nil, expectedDelta: 4), .unknown)
        // 等长替换选区：字符数不变也是成功。
        XCTAssertEqual(InsertionVerification.classify(before: 10, after: 10, expectedDelta: 0), .ok)
    }

    // MARK: - 网页内容区跳过 AX 直接走粘贴

    /// 网页内容区（AXWebArea 下）即使 kAXSelectedTextAttribute 报告可写，也必须跳过 AX 直接走粘贴，
    /// 避免浏览器辅助功能层返回 .success 却静默吞掉输入（insert_verify=unchanged），且应短路后续 AX 查询。
    func testWebAreaAlwaysFallsBackToPasteEvenWhenSelectedTextIsSettable() {
        var queriedSelectedText = false
        var queriedValue = false
        let fallback = TextInsertionService.shouldFallbackToPaste(
            inWebArea: { true },
            isSelectedTextSettable: {
                queriedSelectedText = true
                return true
            },
            isValueSettable: {
                queriedValue = true
                return true
            }
        )
        XCTAssertTrue(fallback)
        XCTAssertFalse(queriedSelectedText, "命中 AXWebArea 后应立即短路，不再查询选区属性")
        XCTAssertFalse(queriedValue, "命中 AXWebArea 后应立即短路，不再查询值属性")
    }

    /// 非网页控件（如浏览器地址栏、原生 App）：选区可写或值可写时仍优先走 AX，两者皆不可写才走粘贴。
    func testNonWebAreaUsesAXWhenSelectedTextOrValueIsSettable() {
        var queriedValue = false
        XCTAssertFalse(TextInsertionService.shouldFallbackToPaste(
            inWebArea: { false },
            isSelectedTextSettable: { true },
            isValueSettable: {
                queriedValue = true
                return false
            }
        ))
        XCTAssertFalse(queriedValue, "选区可写时应短路，不再查询值属性")

        XCTAssertFalse(TextInsertionService.shouldFallbackToPaste(
            inWebArea: { false },
            isSelectedTextSettable: { false },
            isValueSettable: { true }
        ))

        XCTAssertTrue(TextInsertionService.shouldFallbackToPaste(
            inWebArea: { false },
            isSelectedTextSettable: { false },
            isValueSettable: { false }
        ))
    }

    // MARK: - 连续粘贴兜底：pending 快照继承（避免覆盖用户最初的剪贴板）

    /// 临时恢复窗口内再次粘贴兜底，且剪贴板仍是上一段听写写入的临时文本、changeCount 未变：
    /// 必须继承上一次备份的「用户原始快照」，而不是把这段临时文本当成用户内容重新快照。
    func testInheritsPendingSnapshotWhenClipboardStillHoldsPreviousDictationText() {
        XCTAssertTrue(TextInsertionService.shouldInheritPendingSnapshot(
            currentChangeCount: 7,
            currentString: "上一段听写",
            pendingWrittenChangeCount: 7,
            pendingWrittenText: "上一段听写"
        ))
    }

    /// 用户在两次兜底之间复制了新内容（changeCount 变化）：不继承，重新快照当前剪贴板，
    /// 保证用户的新复制内容会被正确保留与恢复。
    func testDoesNotInheritWhenUserCopiedNewContent() {
        XCTAssertFalse(TextInsertionService.shouldInheritPendingSnapshot(
            currentChangeCount: 9,
            currentString: "用户刚复制的新内容",
            pendingWrittenChangeCount: 7,
            pendingWrittenText: "上一段听写"
        ))
    }

    /// changeCount 恰好相同但剪贴板字符串已被别处改写：同样不继承。
    func testDoesNotInheritWhenClipboardStringChangedWithoutChangeCountBump() {
        XCTAssertFalse(TextInsertionService.shouldInheritPendingSnapshot(
            currentChangeCount: 7,
            currentString: "别的内容",
            pendingWrittenChangeCount: 7,
            pendingWrittenText: "上一段听写"
        ))
    }

    // MARK: - 按键盘布局取粘贴键码

    private let qwertyV = CGKeyCode(kVK_ANSI_V)

    func testQwertyLayoutUsesANSIV() {
        let code = PasteKeyResolver.pasteKeyCode(layoutID: "com.apple.keylayout.US", layoutName: "U.S.") {
            $0 == CGKeyCode(kVK_ANSI_V) ? "v" : nil
        }
        XCTAssertEqual(code, qwertyV)
    }

    /// Dvorak 下 ANSI_V 键位产生 k，固定发它会变成 ⌘K；v 在 Period 键位上。
    func testDvorakLayoutUsesTheKeyThatProducesV() {
        let table: [CGKeyCode: String] = [
            CGKeyCode(kVK_ANSI_V): "k",
            CGKeyCode(kVK_ANSI_Period): "v",
        ]
        let code = PasteKeyResolver.pasteKeyCode(layoutID: "com.apple.keylayout.Dvorak", layoutName: "Dvorak") { table[$0] }
        XCTAssertEqual(code, CGKeyCode(kVK_ANSI_Period))
    }

    func testTranslationIsCaseInsensitive() {
        let code = PasteKeyResolver.pasteKeyCode(layoutID: nil, layoutName: nil) {
            $0 == CGKeyCode(kVK_ANSI_Period) ? "V" : nil
        }
        XCTAssertEqual(code, CGKeyCode(kVK_ANSI_Period))
    }

    /// "按住 ⌘ 时切回 QWERTY"的布局：⌘V 的键位仍是 QWERTY 的 V，不能看翻译表。
    func testQwertyCommandLayoutsAlwaysUseANSIV() {
        let table: [CGKeyCode: String] = [CGKeyCode(kVK_ANSI_Period): "v"]
        let byID = PasteKeyResolver.pasteKeyCode(
            layoutID: "com.apple.keylayout.DVORAK-QWERTYCMD", layoutName: "Dvorak - QWERTY ⌘"
        ) { table[$0] }
        XCTAssertEqual(byID, qwertyV)

        let byName = PasteKeyResolver.pasteKeyCode(layoutID: "custom.layout", layoutName: "My Layout ⌘") { table[$0] }
        XCTAssertEqual(byName, qwertyV)
    }

    func testFallsBackToANSIVWhenLayoutHasNoV() {
        let code = PasteKeyResolver.pasteKeyCode(layoutID: "com.apple.keylayout.Arabic", layoutName: "Arabic") { _ in "ب" }
        XCTAssertEqual(code, qwertyV)
    }

    /// 16MB 硬上限不允许首项豁免：单个 50MB 位图即使为首条也必须直接跳过。
    func testClipboardSnapshotBudgetEnforcesHardCapWithoutFirstItemExemption() {
        let cap = 16 * 1024 * 1024
        XCTAssertFalse(TextInsertionService.shouldAcceptSnapshotEntry(accumulatedBytes: 0, entryBytes: 50 * 1024 * 1024, maxTotalBytes: cap))
        XCTAssertTrue(TextInsertionService.shouldAcceptSnapshotEntry(accumulatedBytes: 0, entryBytes: cap, maxTotalBytes: cap))
        XCTAssertFalse(TextInsertionService.shouldAcceptSnapshotEntry(accumulatedBytes: 1024, entryBytes: cap, maxTotalBytes: cap))
        XCTAssertTrue(TextInsertionService.shouldAcceptSnapshotEntry(accumulatedBytes: 1024, entryBytes: 4096, maxTotalBytes: cap))
    }
}
