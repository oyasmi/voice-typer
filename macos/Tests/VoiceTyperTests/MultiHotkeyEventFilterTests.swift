import Carbon.HIToolbox
import CoreGraphics
import XCTest
@testable import VoiceTyper

/// 验证单 `CGEventTap` 双槽位热键协调器：
/// - 双槽互斥（`.dictation` 活跃时忽略 `.assist`，反之亦然）；
/// - 单独修饰键组合手势作废；
/// - Esc 取消统一路由与配对吞键不变量；
/// - 双合成事件魔数 `VTPA` / `VTCP` 数值稳定。
final class MultiHotkeyEventFilterTests: XCTestCase {
    private let fnPrimary = HotkeyConfig(modifiers: [], key: "fn", mode: .hold)
    private let ctrlAltSpace = HotkeyConfig(modifiers: ["ctrl", "alt"], key: "space", mode: .hold)
    private let rightOption = HotkeyConfig(modifiers: [], key: "right_option", mode: .hold)

    func testPrimaryAndSecondarySlotsTriggerIndependently() {
        var filter = MultiHotkeyEventFilter(primary: fnPrimary, secondary: ctrlAltSpace)

        // 按下 Fn -> .dictation press
        let p1 = filter.handle(.flagsChanged(keyCode: Int64(kVK_Function), flags: CGEventFlags.maskSecondaryFn.rawValue), acceptsCancelWhenInactive: false)
        XCTAssertEqual(p1.actions, [SlottedHotkeyAction(slot: .dictation, action: .press)])
        XCTAssertFalse(p1.consume)

        // 松开 Fn -> .dictation release
        let r1 = filter.handle(.flagsChanged(keyCode: Int64(kVK_Function), flags: 0), acceptsCancelWhenInactive: false)
        XCTAssertEqual(r1.actions, [SlottedHotkeyAction(slot: .dictation, action: .release)])

        // 按下 ⌃⌥Space -> .assist press & consume
        let mods = CGEventFlags([.maskControl, .maskAlternate]).rawValue
        let p2 = filter.handle(.keyDown(keyCode: Int64(kVK_Space), flags: mods, isRepeat: false), acceptsCancelWhenInactive: false)
        XCTAssertEqual(p2.actions, [SlottedHotkeyAction(slot: .assist, action: .press)])
        XCTAssertTrue(p2.consume)

        // 松开 Space -> .assist release & consume (配对吞键)
        let r2 = filter.handle(.keyUp(keyCode: Int64(kVK_Space)), acceptsCancelWhenInactive: false)
        XCTAssertEqual(r2.actions, [SlottedHotkeyAction(slot: .assist, action: .release)])
        XCTAssertTrue(r2.consume)
    }

    func testMutualExclusionIgnoresSecondaryWhilePrimaryIsActive() {
        let primaryCombo = HotkeyConfig(modifiers: ["cmd", "shift"], key: "d", mode: .hold)
        var filter = MultiHotkeyEventFilter(primary: primaryCombo, secondary: ctrlAltSpace)

        let cmdShift = CGEventFlags([.maskCommand, .maskShift]).rawValue
        let p1 = filter.handle(.keyDown(keyCode: Int64(kVK_ANSI_D), flags: cmdShift, isRepeat: false), acceptsCancelWhenInactive: false)
        XCTAssertEqual(p1.actions, [SlottedHotkeyAction(slot: .dictation, action: .press)])

        // 主槽活跃期间按下副槽 ⌃⌥Space -> 绝不触发 .assist press
        let ctrlAlt = CGEventFlags([.maskControl, .maskAlternate]).rawValue
        let p2 = filter.handle(.keyDown(keyCode: Int64(kVK_Space), flags: ctrlAlt, isRepeat: false), acceptsCancelWhenInactive: false)
        XCTAssertTrue(p2.actions.isEmpty)
        XCTAssertFalse(p2.consume)

        // 松开主键 -> 恢复空闲，随后副槽可正常触发
        _ = filter.handle(.keyUp(keyCode: Int64(kVK_ANSI_D)), acceptsCancelWhenInactive: false)
        let p3 = filter.handle(.keyDown(keyCode: Int64(kVK_Space), flags: ctrlAlt, isRepeat: false), acceptsCancelWhenInactive: false)
        XCTAssertEqual(p3.actions, [SlottedHotkeyAction(slot: .assist, action: .press)])
    }

    func testMutualExclusionIgnoresPrimaryWhileSecondaryIsActive() {
        var filter = MultiHotkeyEventFilter(primary: fnPrimary, secondary: ctrlAltSpace)

        let ctrlAlt = CGEventFlags([.maskControl, .maskAlternate]).rawValue
        let p2 = filter.handle(.keyDown(keyCode: Int64(kVK_Space), flags: ctrlAlt, isRepeat: false), acceptsCancelWhenInactive: false)
        XCTAssertEqual(p2.actions, [SlottedHotkeyAction(slot: .assist, action: .press)])

        // 副槽活跃期间按下 Fn -> 忽略 .dictation press
        let p1 = filter.handle(.flagsChanged(keyCode: Int64(kVK_Function), flags: CGEventFlags.maskSecondaryFn.rawValue), acceptsCancelWhenInactive: false)
        XCTAssertTrue(p1.actions.isEmpty)
    }

    func testEscapeCancelsActiveSecondarySlotAndInactiveWaitStateOnce() {
        var filter = MultiHotkeyEventFilter(primary: fnPrimary, secondary: ctrlAltSpace)

        let ctrlAlt = CGEventFlags([.maskControl, .maskAlternate]).rawValue
        _ = filter.handle(.keyDown(keyCode: Int64(kVK_Space), flags: ctrlAlt, isRepeat: false), acceptsCancelWhenInactive: false)

        // 副槽活跃期按 Esc -> 消费并发出单次 .cancel
        let escDown = filter.handle(.keyDown(keyCode: Int64(kVK_Escape), flags: 0, isRepeat: false), acceptsCancelWhenInactive: false)
        XCTAssertEqual(escDown.actions.count, 1)
        XCTAssertEqual(escDown.actions.first?.action, .cancel)
        XCTAssertTrue(escDown.consume)
        let escUp = filter.handle(.keyUp(keyCode: Int64(kVK_Escape)), acceptsCancelWhenInactive: false)
        XCTAssertTrue(escUp.consume)
        // 清理 Space keyUp
        let spaceUp = filter.handle(.keyUp(keyCode: Int64(kVK_Space)), acceptsCancelWhenInactive: false)
        XCTAssertTrue(spaceUp.consume)

        // 非活跃等待期（LLM 改写中）acceptsCancelWhenInactive == true 按 Esc -> 仅发一次 .cancel
        let waitEsc = filter.handle(.keyDown(keyCode: Int64(kVK_Escape), flags: 0, isRepeat: false), acceptsCancelWhenInactive: true)
        XCTAssertEqual(waitEsc.actions.count, 1)
        XCTAssertEqual(waitEsc.actions.first?.action, .cancel)
        XCTAssertTrue(waitEsc.consume)
    }

    func testSecondaryModifierOnlyGestureCancelledOnOtherKey() {
        var filter = MultiHotkeyEventFilter(primary: fnPrimary, secondary: rightOption)
        let rightOptFlags = ModifierHotkey.rightOption.genericMask | ModifierHotkey.rightOption.deviceMask

        let optDown = filter.handle(
            .flagsChanged(keyCode: ModifierHotkey.rightOption.keyCode, flags: rightOptFlags),
            acceptsCancelWhenInactive: false
        )
        XCTAssertEqual(optDown.actions, [SlottedHotkeyAction(slot: .assist, action: .press)])

        // 按住右 Option 期间敲其它键 -> 作废手势
        let cancelled = filter.handle(
            .keyDown(keyCode: Int64(kVK_ANSI_C), flags: rightOptFlags, isRepeat: false),
            acceptsCancelWhenInactive: false
        )
        XCTAssertEqual(cancelled.actions, [SlottedHotkeyAction(slot: .assist, action: .gestureCancelled)])
        XCTAssertFalse(cancelled.consume)
    }

    func testSyntheticEventMagicConstantsAreDistinctAndMatchSpec() {
        XCTAssertEqual(TextInsertionService.syntheticPasteEventUserData, 0x5654_5041)
        XCTAssertEqual(SelectionCaptureService.syntheticCopyEventUserData, 0x5654_4350)
        XCTAssertNotEqual(
            TextInsertionService.syntheticPasteEventUserData,
            SelectionCaptureService.syntheticCopyEventUserData
        )
    }

    func testResultCardKeyFilterHandlesEnterEscDisarmAndPairedKeyUp() {
        var filter = ResultCardKeyFilter()
        filter.setState(visible: true, enterArmed: true)

        // 1. 刚打开时按 Return：仅关闭卡片（不影响 30s 剪贴板暂存），配对吞掉 keyDown + keyUp
        let enterDown = filter.handle(.keyDown(keyCode: Int64(kVK_Return), flags: 0, isRepeat: false))
        XCTAssertEqual(enterDown.action, .dismiss(.enter))
        XCTAssertTrue(enterDown.consume)
        XCTAssertFalse(filter.isVisible)
        let enterUp = filter.handle(.keyUp(keyCode: Int64(kVK_Return)))
        XCTAssertNil(enterUp.action)
        XCTAssertTrue(enterUp.consume, "已吞掉的 Return keyDown 必须配对吞掉 keyUp")

        // 2. 再次打开后用户敲普通字母（外部开始打字）：自动解除 Enter 拦截并放行原键
        filter.setState(visible: true, enterArmed: true)
        let typing = filter.handle(.keyDown(keyCode: Int64(kVK_ANSI_A), flags: 0, isRepeat: false))
        XCTAssertEqual(typing.action, .enterDisarmed)
        XCTAssertFalse(typing.consume)
        XCTAssertTrue(filter.isVisible)
        XCTAssertFalse(filter.isEnterArmed)

        // 解除后按 Return：不再拦截，完整放行给外部应用
        let passthroughEnter = filter.handle(.keyDown(keyCode: Int64(kVK_Return), flags: 0, isRepeat: false))
        XCTAssertNil(passthroughEnter.action)
        XCTAssertFalse(passthroughEnter.consume)

        // 此时按 Esc 仍能关闭浮卡并配对吞掉 keyUp
        let escDown = filter.handle(.keyDown(keyCode: Int64(kVK_Escape), flags: 0, isRepeat: false))
        XCTAssertEqual(escDown.action, .dismiss(.esc))
        XCTAssertTrue(escDown.consume)
        let escUp = filter.handle(.keyUp(keyCode: Int64(kVK_Escape)))
        XCTAssertTrue(escUp.consume)

        // 卡片展示期间按纯 ⌘V 粘贴，必须放行按键（不消费）同时自动关闭结果卡片
        filter.setState(visible: true, enterArmed: true)
        let pasteDown = filter.handle(.keyDown(
            keyCode: Int64(kVK_ANSI_V),
            flags: CGEventFlags.maskCommand.rawValue,
            isRepeat: false
        ))
        XCTAssertEqual(pasteDown.action, .dismiss(.paste))
        XCTAssertFalse(pasteDown.consume)
        XCTAssertFalse(filter.isVisible)
        let pasteUp = filter.handle(.keyUp(keyCode: Int64(kVK_ANSI_V)))
        XCTAssertFalse(pasteUp.consume)
    }

    func testFailedCopyDoesNotDismissOnPaste() {
        var filter = ResultCardKeyFilter()
        filter.setState(visible: true, enterArmed: false, dismissOnPaste: false)
        let paste = filter.handle(.keyDown(
            keyCode: Int64(kVK_ANSI_V), flags: CGEventFlags.maskCommand.rawValue, isRepeat: false
        ))
        XCTAssertNil(paste.action)
        XCTAssertFalse(paste.consume)
        XCTAssertTrue(filter.isVisible)
    }

    func testResultCardKeyFilterUsesInjectedPasteKeyCodeForNonQwertyLayouts() {
        // Dvorak 布局下字符 'v' 位于物理 Period 键位
        var filter = ResultCardKeyFilter(pasteKeyCodeResolver: { Int64(kVK_ANSI_Period) })
        filter.setState(visible: true, enterArmed: false, dismissOnPaste: true)

        let qwertyV = filter.handle(.keyDown(
            keyCode: Int64(kVK_ANSI_V), flags: CGEventFlags.maskCommand.rawValue, isRepeat: false
        ))
        XCTAssertNil(qwertyV.action)
        XCTAssertTrue(filter.isVisible)

        let dvorakV = filter.handle(.keyDown(
            keyCode: Int64(kVK_ANSI_Period), flags: CGEventFlags.maskCommand.rawValue, isRepeat: false
        ))
        XCTAssertEqual(dvorakV.action, .dismiss(.paste))
        XCTAssertFalse(dvorakV.consume)
        XCTAssertFalse(filter.isVisible)
    }
}
