import AppKit
import Carbon
import Foundation
import IOKit

/// 系统「安全输入」（Secure Event Input）状态（R8-B2）。
///
/// 密码框、终端的「安全键盘输入」、1Password 等开启它时，事件 tap 收不到 `keyDown/keyUp`，
/// 组合键热键会静默失效；修饰键的 `flagsChanged` 通常仍能收到（待真机确认）。
enum SecureInput {
    static func isEnabled() -> Bool {
        IsSecureEventInputEnabled()
    }

    /// 开启安全输入的进程。尽力而为：读 IORegistry 根节点的 `IOConsoleUsers`，取当前控制台用户字典里的
    /// `kCGSSessionSecureInputPID`；任何一步失败返回 nil（字段是否存在需真机确认）。
    static func ownerPID() -> pid_t? {
        let root = IORegistryGetRootEntry(kIOMainPortDefault)
        guard root != 0 else { return nil }
        defer { IOObjectRelease(root) }
        guard let users = IORegistryEntryCreateCFProperty(
            root, "IOConsoleUsers" as CFString, kCFAllocatorDefault, 0
        )?.takeRetainedValue() as? [[String: Any]] else {
            return nil
        }
        let current = users.first { ($0["kCGSSessionOnConsoleKey"] as? Bool) == true } ?? users.first
        guard let pid = (current?["kCGSSessionSecureInputPID"] as? NSNumber)?.int32Value, pid > 0 else { return nil }
        return pid_t(pid)
    }

    /// 当前热键下是否需要向用户说明安全输入（现算，成本是一次 IORegistry 读取）。
    @MainActor
    static func currentWarning(for hotkey: HotkeyConfig) -> String? {
        guard isEnabled() else { return nil }
        let name = ownerPID().flatMap { NSRunningApplication(processIdentifier: $0)?.localizedName }
        return warning(isEnabled: true, ownerName: name, hotkeyKind: hotkey.kind)
    }

    /// 菜单头 / 设置页 / 引导共用的说明文案。`nil` = 不需要说明。
    ///
    /// - 组合键：收不到 `keyDown`，热键完全失效；
    /// - 单独修饰键：收不到 `keyDown`，无法将 `右⌘+C` 与单击区分，容易误触听写且 Esc 取消不可用；
    /// - `Fn`：通常不受影响（仍建议提示 Esc 取消在安全输入下不可用，但不过度告警）。
    static func warning(isEnabled: Bool, ownerName: String?, hotkeyKind: DictationMetrics.HotkeyKind) -> String? {
        guard isEnabled else { return nil }
        switch hotkeyKind {
        case .combo:
            return LF("「%@」开启了安全输入，组合键热键暂时收不到", ownerName ?? L("某个应用"))
        case .modifier:
            return LF("「%@」开启了安全输入，单独修饰键易与快捷键冲突且 Esc 取消暂不可用", ownerName ?? L("某个应用"))
        case .fn:
            return nil
        }
    }

    /// 兼容旧调用点与单测的布尔重载。
    static func warning(isEnabled: Bool, ownerName: String?, hotkeyIsCombo: Bool) -> String? {
        warning(isEnabled: isEnabled, ownerName: ownerName, hotkeyKind: hotkeyIsCombo ? .combo : .fn)
    }
}
