import CoreGraphics
import Foundation

/// 热键此刻在物理上是否仍被按住（供卡键看门狗检测）。
///
/// 事件 tap 偶尔会丢事件（被系统短暂禁用、睡眠唤醒…），于是「松开」永远没到，hold 模式的录音
/// 会一直录下去。看门狗每 250ms 读一次修饰键的物理状态，连续两次判定已松开就按松键处理。
enum HotkeyPhysicalState {
    /// 当前修饰键状态（含设备相关的左右位）。
    static func currentFlags() -> UInt64 {
        CGEventSource.flagsState(.combinedSessionState).rawValue
    }

    /// - Fn：`maskSecondaryFn`。
    /// - 单独修饰键：设备相关的左右位（复用 `ModifierHotkey` 的位定义）。
    /// - 组合键：以主键底层 HID 物理状态为准（`.hidSystemState` 不受主动 tap 吞事件影响），
    ///   主键已松开时立即返回 `false`，避免修饰键尚未松开导致看门狗误判仍按住。
    static func isHeld(
        _ hotkey: HotkeyConfig,
        flags: UInt64,
        keyStateProvider: ((CGKeyCode) -> Bool)? = nil
    ) -> Bool {
        let key = hotkey.key.lowercased()
        if let modifier = ModifierHotkey(rawValue: key) {
            return flags & modifier.deviceMask != 0
        }
        if key == "fn" {
            return CGEventFlags(rawValue: flags).contains(.maskSecondaryFn)
        }
        if let code = HotkeyService.keyCodeValue(for: key) {
            let mainKeyDown = keyStateProvider?(CGKeyCode(code))
                ?? CGEventSource.keyState(.hidSystemState, key: CGKeyCode(code))
            return mainKeyDown
        }
        let required = Set(hotkey.modifiers.map { $0.lowercased() })
        let cgFlags = CGEventFlags(rawValue: flags)
        if (required.contains("cmd") || required.contains("command")) && !cgFlags.contains(.maskCommand) { return false }
        if (required.contains("ctrl") || required.contains("control")) && !cgFlags.contains(.maskControl) { return false }
        if (required.contains("alt") || required.contains("option")) && !cgFlags.contains(.maskAlternate) { return false }
        if required.contains("shift") && !cgFlags.contains(.maskShift) { return false }
        return true
    }
}
