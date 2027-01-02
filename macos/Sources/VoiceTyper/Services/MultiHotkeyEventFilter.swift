import Carbon.HIToolbox
import CoreGraphics
import Foundation

/// 带槽位归属的热键动作。
struct SlottedHotkeyAction: Equatable, Sendable {
    let slot: HotkeySlot
    let action: HotkeyEventFilter.Action
}

/// 单 `CGEventTap` 双槽位热键协调器（纯值类型状态机，不依赖 `CGEvent`，可脱离系统单测）。
///
/// 职责：
/// - 同时管理主听写槽位（`.dictation`）与可选专属热键槽位（`.assist`）；
/// - 保证跨槽位互斥：任一槽位处于物理按住态时，忽略另一槽位的按下事件；
/// - Esc 取消统一路由：活跃态或 `acceptsCancelWhenInactive == true` 时消费 Esc 并发出单次 `.cancel`。
struct MultiHotkeyEventFilter {
    struct Decision: Equatable {
        var actions: [SlottedHotkeyAction] = []
        var consume = false
    }

    private var primary: HotkeyEventFilter
    private var secondary: HotkeyEventFilter?
    private(set) var activeSlot: HotkeySlot?

    init(primary: HotkeyConfig, secondary: HotkeyConfig? = nil) {
        self.primary = HotkeyEventFilter(hotkey: primary)
        self.secondary = secondary.map(HotkeyEventFilter.init)
    }

    mutating func reset() {
        primary.reset()
        secondary?.reset()
        activeSlot = nil
    }

    mutating func handle(_ input: HotkeyEventFilter.Input, acceptsCancelWhenInactive: Bool) -> Decision {
        // 无第二槽位时直接委派给主状态机，保证单槽行为 100% 等价。
        guard secondary != nil else {
            let d = primary.handle(input, acceptsCancelWhenInactive: acceptsCancelWhenInactive)
            updateActiveSlot(slot: .dictation, actions: d.actions)
            return Decision(
                actions: d.actions.map { SlottedHotkeyAction(slot: .dictation, action: $0) },
                consume: d.consume
            )
        }

        // 若某槽位当前处于物理按住态：优先只路由给活跃槽位，同时对另一槽位放行配对 keyUp / flagsChanged
        // （丢弃其动作），防止漏清已吞键码或修饰键卡死在 invalidated 状态，绝不发射另一槽位的 .press。
        if let active = activeSlot {
            switch active {
            case .dictation:
                let d = primary.handle(input, acceptsCancelWhenInactive: acceptsCancelWhenInactive)
                updateActiveSlot(slot: .dictation, actions: d.actions)
                if case .keyUp = input {
                    let sec = secondary!.handle(input, acceptsCancelWhenInactive: false)
                    return Decision(
                        actions: d.actions.map { SlottedHotkeyAction(slot: .dictation, action: $0) },
                        consume: d.consume || sec.consume
                    )
                }
                if case .flagsChanged = input {
                    _ = secondary!.handle(input, acceptsCancelWhenInactive: false)
                }
                return Decision(
                    actions: d.actions.map { SlottedHotkeyAction(slot: .dictation, action: $0) },
                    consume: d.consume
                )
            case .assist:
                let d = secondary!.handle(input, acceptsCancelWhenInactive: acceptsCancelWhenInactive)
                updateActiveSlot(slot: .assist, actions: d.actions)
                if case .keyUp = input {
                    let pri = primary.handle(input, acceptsCancelWhenInactive: false)
                    return Decision(
                        actions: d.actions.map { SlottedHotkeyAction(slot: .assist, action: $0) },
                        consume: d.consume || pri.consume
                    )
                }
                if case .flagsChanged = input {
                    _ = primary.handle(input, acceptsCancelWhenInactive: false)
                }
                return Decision(
                    actions: d.actions.map { SlottedHotkeyAction(slot: .assist, action: $0) },
                    consume: d.consume
                )
            }
        }

        // 无活跃槽位时：先检查主槽位（含 acceptsCancelWhenInactive 时的 Esc 取消）。
        let priDecision = primary.handle(input, acceptsCancelWhenInactive: acceptsCancelWhenInactive)
        if !priDecision.actions.isEmpty || priDecision.consume {
            updateActiveSlot(slot: .dictation, actions: priDecision.actions)
            return Decision(
                actions: priDecision.actions.map { SlottedHotkeyAction(slot: .dictation, action: $0) },
                consume: priDecision.consume
            )
        }

        // 主槽位未消费/未触发：交给副槽位（此时 Esc 若需取消已由主槽位消费，传 false 避免双发 .cancel）。
        let secDecision = secondary!.handle(input, acceptsCancelWhenInactive: false)
        updateActiveSlot(slot: .assist, actions: secDecision.actions)
        return Decision(
            actions: secDecision.actions.map { SlottedHotkeyAction(slot: .assist, action: $0) },
            consume: secDecision.consume
        )
    }

    private mutating func updateActiveSlot(slot: HotkeySlot, actions: [HotkeyEventFilter.Action]) {
        for action in actions {
            switch action {
            case .press:
                activeSlot = slot
            case .release, .cancel, .gestureCancelled:
                if activeSlot == slot {
                    activeSlot = nil
                }
            }
        }
    }

    var isAnySlotActive: Bool {
        activeSlot != nil
    }
}

/// 结果卡片的安全全局键控过滤器：
/// - 卡片刚展示时武装 `Enter`（`Return` / 小键盘 `Enter`）与 `Esc`：无修饰键按 `Enter` 或 `Esc` 均只关闭卡片（不影响 30s 剪贴板暂存）；
/// - 一旦用户按下任意其他非修饰键（开始在外部应用打字），立即自动解除 `Enter` 拦截并放行原键，绝不劫持外部回车；
/// - 严格遵守配对不变量：消费了 `keyDown` 就必须配对消费对应 `keyUp`。
struct ResultCardKeyFilter {
    enum Action: Equatable, Sendable {
        case dismiss(ResultCardDismissReason)
        case enterDisarmed
    }

    struct Decision: Equatable, Sendable {
        var action: Action?
        var consume = false
    }

    private(set) var isVisible = false
    private(set) var isEnterArmed = false
    private var dismissOnPaste = false
    private var consumedKeyCodes: Set<Int64> = []
    private let pasteKeyCodeResolver: @Sendable () -> Int64

    init(pasteKeyCodeResolver: @escaping @Sendable () -> Int64 = { Int64(PasteKeyResolver.cachedPasteKeyCode()) }) {
        self.pasteKeyCodeResolver = pasteKeyCodeResolver
    }

    private static let modifierMask: UInt64 =
        CGEventFlags.maskCommand.rawValue
        | CGEventFlags.maskControl.rawValue
        | CGEventFlags.maskAlternate.rawValue
        | CGEventFlags.maskShift.rawValue

    mutating func setState(visible: Bool, enterArmed: Bool, dismissOnPaste: Bool = true) {
        self.dismissOnPaste = dismissOnPaste
        isVisible = visible
        isEnterArmed = visible && enterArmed
    }

    mutating func reset() {
        isVisible = false
        isEnterArmed = false
        consumedKeyCodes.removeAll()
    }

    mutating func handle(_ input: HotkeyEventFilter.Input) -> Decision {
        switch input {
        case .keyUp(let keyCode):
            if consumedKeyCodes.remove(keyCode) != nil {
                return Decision(action: nil, consume: true)
            }
            return Decision()
        case .keyDown(let keyCode, let flags, let isRepeat):
            if consumedKeyCodes.contains(keyCode) {
                if isRepeat {
                    return Decision(action: nil, consume: true)
                }
                consumedKeyCodes.remove(keyCode)
            }
            guard isVisible else { return Decision() }

            let maskedModifiers = flags & Self.modifierMask
            let hasModifier = maskedModifiers != 0
            if !hasModifier, keyCode == Int64(kVK_Escape) {
                isVisible = false
                isEnterArmed = false
                consumedKeyCodes.insert(keyCode)
                return Decision(action: .dismiss(.esc), consume: true)
            }

            let isEnterKey = keyCode == Int64(kVK_Return) || keyCode == Int64(kVK_ANSI_KeypadEnter)
            if !hasModifier, isEnterArmed, isEnterKey {
                isVisible = false
                isEnterArmed = false
                consumedKeyCodes.insert(keyCode)
                return Decision(action: .dismiss(.enter), consume: true)
            }

            // 用户按纯 ⌘V 粘贴时放行按键（不消费），同时自动关闭结果卡片（兼容 Dvorak/Colemak 布局）。
            if dismissOnPaste, maskedModifiers == CGEventFlags.maskCommand.rawValue,
               keyCode == pasteKeyCodeResolver() {
                isVisible = false
                isEnterArmed = false
                return Decision(action: .dismiss(.paste), consume: false)
            }

            // 用户按下任意其他键（包括快捷键组合或开始打字）：立即解除 Enter 拦截并放行原键。
            if isEnterArmed {
                isEnterArmed = false
                return Decision(action: .enterDisarmed, consume: false)
            }
            return Decision()
        case .flagsChanged, .mouseDown:
            return Decision()
        }
    }
}
