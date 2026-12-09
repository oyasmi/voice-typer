import Carbon.HIToolbox
import Foundation

/// 带槽位归属的热键动作（RW-6 / RW-D11）。
struct SlottedHotkeyAction: Equatable, Sendable {
    let slot: HotkeySlot
    let action: HotkeyEventFilter.Action
}

/// 单 `CGEventTap` 双槽位热键协调器（纯值类型状态机，不依赖 `CGEvent`，可脱离系统单测）。
///
/// 职责：
/// - 同时管理主听写槽位（`.dictation`）与可选专属改写槽位（`.rewrite`）；
/// - 保证跨槽位互斥：任一槽位处于物理按住态时，忽略另一槽位的按下事件；
/// - Esc 取消统一路由：活跃态或 `acceptsCancelWhenInactive == true` 时消费 Esc 并发出单次 `.cancel`。
struct MultiHotkeyEventFilter {
    struct Decision: Equatable {
        var actions: [SlottedHotkeyAction] = []
        var consume = false
    }

    private var primary: HotkeyEventFilter
    private var secondary: HotkeyEventFilter?
    /// 当前物理上处于活跃态的槽位（仅记录单次按键按住期；toggle 录音的跨槽互斥由控制器兜底）。
    private var activeSlot: HotkeySlot?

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

        // 若某槽位当前处于物理按住态：优先只路由给活跃槽位，同时对另一槽位仅放行配对 keyUp（防止漏清已吞键码），
        // 绝不发射另一槽位的 .press（RW-6 跨槽位互斥）。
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
                return Decision(
                    actions: d.actions.map { SlottedHotkeyAction(slot: .dictation, action: $0) },
                    consume: d.consume
                )
            case .rewrite:
                let d = secondary!.handle(input, acceptsCancelWhenInactive: acceptsCancelWhenInactive)
                updateActiveSlot(slot: .rewrite, actions: d.actions)
                if case .keyUp = input {
                    let pri = primary.handle(input, acceptsCancelWhenInactive: false)
                    return Decision(
                        actions: d.actions.map { SlottedHotkeyAction(slot: .rewrite, action: $0) },
                        consume: d.consume || pri.consume
                    )
                }
                return Decision(
                    actions: d.actions.map { SlottedHotkeyAction(slot: .rewrite, action: $0) },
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
        updateActiveSlot(slot: .rewrite, actions: secDecision.actions)
        return Decision(
            actions: secDecision.actions.map { SlottedHotkeyAction(slot: .rewrite, action: $0) },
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
}
