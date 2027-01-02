import XCTest
@testable import VoiceTyper

/// 辅助纯逻辑测试：下载进度详情、录音提示、重新授权引导、卡键物理状态、AX 回读判定。
final class SecondBatchSupportTests: XCTestCase {
    // MARK: - DownloadStats 下载进度详情

    func testSpeedIsNilWithoutOneSecondOfDataOrProgress() {
        var stats = DownloadStats(totalBytes: 100_000_000)
        XCTAssertNil(stats.bytesPerSecond)
        stats.record(progress: 0.1, at: 100)
        stats.record(progress: 0.2, at: 100.5)
        XCTAssertNil(stats.bytesPerSecond, "跨度不足 1s")
        var stalled = DownloadStats(totalBytes: 100_000_000)
        stalled.record(progress: 0.3, at: 0)
        stalled.record(progress: 0.3, at: 3)
        XCTAssertNil(stalled.bytesPerSecond, "没有进展")
    }

    func testSpeedUsesOnlyTheLastEightSeconds() {
        var stats = DownloadStats(totalBytes: 100_000_000)
        stats.record(progress: 0.0, at: 0)
        stats.record(progress: 0.5, at: 1) // 很快的开头，之后会滑出窗口
        stats.record(progress: 0.5, at: 10)
        stats.record(progress: 0.6, at: 12) // 窗口 [4,12]：从 0.5@10 到 0.6@12
        let speed = try? XCTUnwrap(stats.bytesPerSecond)
        XCTAssertEqual(speed ?? 0, 5_000_000, accuracy: 1)
    }

    // MARK: - RecordingHint 录音操作提示

    func testRecordingHintProducesKeycapBadge() {
        XCTAssertEqual(
            RecordingHint.badge(mode: .toggle, hotkeyDisplay: "Fn🌐", escShownCount: 99),
            HUDShortcutBadge(key: "Fn🌐", action: L("结束"))
        )
        XCTAssertEqual(
            RecordingHint.badge(mode: .hold, hotkeyDisplay: "Fn🌐", escShownCount: 0),
            HUDShortcutBadge(key: "Esc", action: L("取消"))
        )
        XCTAssertNil(
            RecordingHint.badge(mode: .hold, hotkeyDisplay: "Fn🌐", escShownCount: RecordingHint.escHintMaximumShows)
        )
        XCTAssertEqual(
            RecordingHint.skipCorrectionBadge(hotkeyDisplay: "Fn🌐"),
            HUDShortcutBadge(key: "Fn🌐", action: L("跳过"))
        )
        XCTAssertNil(RecordingHint.skipCorrectionBadge(hotkeyDisplay: "  "))
    }

    @MainActor
    // MARK: - ReauthorizationNotice 重新授权引导

    func testReauthorizationShownOnlyWhenVersionChangedPermissionsLostAndAdHoc() {
        func show(
            last: String? = "3.5.1", current: String = "3.5.2", was: Bool = true, now: Bool = false, adHoc: Bool = true
        ) -> Bool {
            ReauthorizationNotice.shouldShow(
                lastVersion: last, currentVersion: current,
                wereAllGranted: was, nowAllGranted: now, mayLosePermissionsOnUpdate: adHoc
            )
        }
        XCTAssertTrue(show())
        XCTAssertFalse(show(last: nil), "首次安装")
        XCTAssertFalse(show(last: "3.5.2"), "版本没变")
        XCTAssertFalse(show(was: false), "上次本来就没给齐")
        XCTAssertFalse(show(now: true), "这次权限仍然齐全")
        XCTAssertFalse(show(adHoc: false), "Developer ID 签名不显示")
    }

    // MARK: - HotkeyPhysicalState 卡键物理状态

    func testFnPhysicalState() {
        let fn = HotkeyConfig(modifiers: [], key: "fn", mode: .hold)
        XCTAssertTrue(HotkeyPhysicalState.isHeld(fn, flags: 0x800000))
        XCTAssertFalse(HotkeyPhysicalState.isHeld(fn, flags: 0))
    }

    func testModifierOnlyPhysicalStateUsesDeviceBit() {
        let rightCommand = HotkeyConfig(modifiers: [], key: "right_command", mode: .hold)
        XCTAssertTrue(HotkeyPhysicalState.isHeld(rightCommand, flags: 0x100000 | 0x10))
        XCTAssertFalse(HotkeyPhysicalState.isHeld(rightCommand, flags: 0x100000 | 0x08), "左 ⌘ 不算")
        XCTAssertFalse(HotkeyPhysicalState.isHeld(rightCommand, flags: 0))
    }

    func testComboPhysicalStateTracksMainKeyViaHIDState() {
        let combo = HotkeyConfig(modifiers: ["option", "control"], key: "d", mode: .hold)
        XCTAssertTrue(HotkeyPhysicalState.isHeld(combo, flags: 0x80000 | 0x40000, keyStateProvider: { _ in true }))
        XCTAssertTrue(HotkeyPhysicalState.isHeld(combo, flags: 0, keyStateProvider: { _ in true }), "激活后先松修饰键、仍按住主键")
        XCTAssertFalse(HotkeyPhysicalState.isHeld(combo, flags: 0x80000 | 0x40000, keyStateProvider: { _ in false }), "主键已松开即视为释放")
    }

    // MARK: - AX 回读判定

}
