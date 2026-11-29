import Foundation

/// HUD 顶部行右侧的键帽操作提示（HUD-3），例如 `[Esc] 取消`、`[Fn🌐] 结束`、`[Fn🌐] 跳过`。
struct HUDShortcutBadge: Equatable {
    let key: String
    let action: String
}

/// 录音状态行右侧的操作提示（R8-C4 / HUD-3）。
enum RecordingHint {
    /// hold 模式前几次录音提示 `[Esc] 取消`，之后用户已经知道了，不再占位。
    static let escHintMaximumShows = 5
    static let escShownCountDefaultsKey = "hint.escCancelShownCount"

    /// - Returns: 结构化键帽提示；`nil` 表示不提示。
    static func badge(mode: HotkeyMode, hotkeyDisplay: String, escShownCount: Int) -> HUDShortcutBadge? {
        switch mode {
        case .toggle:
            return HUDShortcutBadge(key: hotkeyDisplay, action: L("结束"))
        case .hold:
            return escShownCount < escHintMaximumShows
                ? HUDShortcutBadge(key: "Esc", action: L("取消"))
                : nil
        }
    }

    /// 校对中「跳过」键帽提示（R8-C2 / HUD-3）。
    static func skipCorrectionBadge(hotkeyDisplay: String?) -> HUDShortcutBadge? {
        guard let key = hotkeyDisplay?.trimmingCharacters(in: .whitespacesAndNewlines), !key.isEmpty else {
            return nil
        }
        return HUDShortcutBadge(key: key, action: L("跳过"))
    }
}

/// 更新后重新授权引导（R8-H1）：本机（ad-hoc）签名的版本更新后，系统把它当成新应用，权限失效。
enum ReauthorizationNotice {
    static let lastVersionKey = "reauth.lastLaunchedVersion"
    static let wereAllGrantedKey = "reauth.permissionsWereAllGranted"

    /// 启动时判定：版本号变化、上次权限齐全而这次不齐、且签名确实会丢授权（Developer ID 签名不显示）。
    static func shouldShow(
        lastVersion: String?, currentVersion: String,
        wereAllGranted: Bool, nowAllGranted: Bool, mayLosePermissionsOnUpdate: Bool
    ) -> Bool {
        guard mayLosePermissionsOnUpdate, let lastVersion, lastVersion != currentVersion else { return false }
        return wereAllGranted && !nowAllGranted
    }

    static func bannerText(version: String) -> String {
        LF("刚更新到 %@。本机签名的版本更新后，系统会把它当成新应用，需要重新授权：请在「系统设置 → 隐私与安全性」里先移除旧的 VoiceTyper 条目，再重新添加。", version)
    }
}
