import Foundation

/// 配置变更影响的运行时子域集合（P2-1）：
/// 用细粒度差异取代"非 UI 即整机重建控制器"，使语言、词汇、麦克风、LLM 设置与 API Key 变更
/// 都能原地热更新，仅热键变更才重启 `HotkeyService`（`CGEventTap`）。
struct ConfigChangeScope: OptionSet, Equatable, Sendable {
    let rawValue: UInt32

    static let ui = ConfigChangeScope(rawValue: 1 << 0)
    static let audio = ConfigChangeScope(rawValue: 1 << 1)
    static let asr = ConfigChangeScope(rawValue: 1 << 2)
    static let vocabulary = ConfigChangeScope(rawValue: 1 << 3)
    static let llm = ConfigChangeScope(rawValue: 1 << 4)
    static let hotkey = ConfigChangeScope(rawValue: 1 << 5)
    static let assist = ConfigChangeScope(rawValue: 1 << 6)

    /// 除纯界面设置外，其余任一子域变更都不允许在听写进行中保存，避免中途改变当前会话契约。
    var blocksDuringDictation: Bool {
        !subtracting(.ui).isEmpty
    }

    /// 只有热键本身改变时才需要停止并重新安装全局事件 tap。
    var requiresHotkeyRestart: Bool {
        contains(.hotkey)
    }

    /// 是否需要原地刷新 `VoiceTyperController` 持有的运行时配置快照（音频策略 / 词汇替换 / LLM 校对器 / 改写器 / 热键）。
    var requiresControllerHotUpdate: Bool {
        !intersection([.audio, .asr, .vocabulary, .llm, .assist, .hotkey]).isEmpty
    }

    /// 纯函数：比对新旧配置与 Keychain API Key 变化，返回最小影响子域集合（P2-1 / AS-2 §4.5）。
    static func diff(
        from old: AppConfig,
        to new: AppConfig,
        llmAPIKeyChanged: Bool,
        assistAPIKeyChanged: Bool = false
    ) -> ConfigChangeScope {
        var scope: ConfigChangeScope = []
        if old.ui != new.ui { scope.insert(.ui) }
        if old.audio != new.audio { scope.insert(.audio) }
        if old.asr != new.asr { scope.insert(.asr) }
        if old.vocabulary != new.vocabulary { scope.insert(.vocabulary) }
        if old.llm != new.llm || (new.llm.enabled && llmAPIKeyChanged) {
            scope.insert(.llm)
        }

        let assistHotkeyChanged = old.assist.enabled != new.assist.enabled
            || old.assist.trigger != new.assist.trigger
            || (new.assist.trigger == .dedicatedHotkey && old.assist.hotkey != new.assist.hotkey)
        if old.hotkey != new.hotkey || assistHotkeyChanged {
            scope.insert(.hotkey)
        }

        let assistSharedProviderChanged = new.assist.enabled && new.assist.llmSource != .custom
            && (old.llm.baseURL != new.llm.baseURL || old.llm.model != new.llm.model || llmAPIKeyChanged)
        let assistOwnKeyChanged = new.assist.enabled && new.assist.llmSource == .custom && assistAPIKeyChanged
        if old.assist != new.assist || assistSharedProviderChanged || assistOwnKeyChanged {
            scope.insert(.assist)
        }

        return scope
    }
}
