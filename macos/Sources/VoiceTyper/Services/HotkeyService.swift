import ApplicationServices
import Carbon.HIToolbox
import CoreGraphics
import Foundation

enum HotkeyServiceError: LocalizedError {
    case unsupportedKey(String)
    case inputMonitoringDenied
    case startupTimedOut
    case startupFailed(String)

    var errorDescription: String? {
        switch self {
        case .unsupportedKey(let key):
            return LF("不支持的热键: %@", key)
        case .inputMonitoringDenied:
            return L("输入监控权限缺失，无法启动热键监听")
        case .startupTimedOut:
            return L("热键监听启动超时")
        case .startupFailed(let message):
            return message
        }
    }
}

private final class StartupResultBox: @unchecked Sendable {
    let semaphore = DispatchSemaphore(value: 0)
    var error: Error?
}

/// 单次 `start()` 独占的 worker 线程状态：
/// 所有成员仅由归属的 worker 线程读写，主线程绝不直接清空或修改，彻底消除 `stop()`/`start()`
/// 超时后主线程置 `filter = nil` 与滞留 worker 并发读写导致的数据竞争。
private final class WorkerSession: @unchecked Sendable {
    let primaryHotkey: HotkeyConfig
    let secondaryHotkey: HotkeyConfig?
    var filter: MultiHotkeyEventFilter
    var resultCardFilter = ResultCardKeyFilter()
    var eventTap: CFMachPort?
    var tapIsActive = false

    init(primary: HotkeyConfig, secondary: HotkeyConfig?) {
        self.primaryHotkey = primary
        self.secondaryHotkey = secondary
        self.filter = MultiHotkeyEventFilter(primary: primary, secondary: secondary)
    }
}

/// 每次 `start()` 独立创建的 worker 生命周期句柄（不跨 start/stop 复用对象级信号量）：
/// 避免陈旧的信号量计数让下一次 `stop()` 的 wait 立即返回、在 worker 真正退出前清空共享引用，
/// 从而留下孤立监听线程与仍启用的 tap。
private final class WorkerLifecycle: @unchecked Sendable {
    let shutdownSemaphore = DispatchSemaphore(value: 0)
    private let lock = NSLock()
    private var _cancelled = false
    private var _stopping = false
    private var _runLoop: CFRunLoop?
    private var _tap: CFMachPort?
    private var _tapIsActive = false

    var cancelled: Bool {
        lock.lock(); defer { lock.unlock() }; return _cancelled
    }

    var isStoppingOrCancelled: Bool {
        lock.lock(); defer { lock.unlock() }; return _cancelled || _stopping
    }

    var isActiveTap: Bool {
        lock.lock(); defer { lock.unlock() }; return _tapIsActive && !_cancelled && !_stopping
    }

    /// 启动超时时调用：若 worker 已登记 runLoop/tap，立即停掉并唤醒，消除超时与进入 RunLoop 的 TOCTOU 竞态。
    func cancel() {
        lock.lock()
        _cancelled = true
        let tap = _tap
        let rl = _runLoop
        lock.unlock()
        if let tap { CGEvent.tapEnable(tap: tap, enable: false) }
        if let rl {
            // 若 cancel() 恰好落在 registerRunning 之后、CFRunLoopRun() 进入之前，
            // 单纯 CFRunLoopStop 可能被错过；额外排入一个 block 确保进入 RunLoop 后立刻退出。
            CFRunLoopPerformBlock(rl, CFRunLoopMode.commonModes.rawValue) {
                CFRunLoopStop(rl)
            }
            CFRunLoopStop(rl)
            CFRunLoopWakeUp(rl)
        }
    }

    /// `stop()` 主动停机前先置位，并同步关闭已登记的 tap 与退出 RunLoop。
    func requestStop() {
        lock.lock()
        _stopping = true
        let tap = _tap
        let rl = _runLoop
        lock.unlock()
        if let tap { CGEvent.tapEnable(tap: tap, enable: false) }
        if let rl {
            CFRunLoopPerformBlock(rl, CFRunLoopMode.commonModes.rawValue) {
                CFRunLoopStop(rl)
            }
            CFRunLoopStop(rl)
            CFRunLoopWakeUp(rl)
        }
    }

    /// 在 worker 线程 RunLoop 上调度一块代码（例如复位状态机）。
    func performOnWorker(_ block: @escaping @Sendable () -> Void) {
        lock.lock()
        let rl = (!_cancelled && !_stopping) ? _runLoop : nil
        lock.unlock()
        guard let rl else { return }
        CFRunLoopPerformBlock(rl, CFRunLoopMode.commonModes.rawValue) {
            block()
        }
        CFRunLoopWakeUp(rl)
    }

    /// worker 进入 `CFRunLoopRun()` 前原子登记；若此时已被取消则返回 false。
    func registerRunning(runLoop: CFRunLoop, tap: CFMachPort, isActiveTap: Bool) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        guard !_cancelled, !_stopping else { return false }
        _runLoop = runLoop
        _tap = tap
        _tapIsActive = isActiveTap
        return true
    }
}

/// 事件 tap 回调上下文。通过 weak 引用避免悬空指针崩溃。
/// 内存由 `Unmanaged.passRetained` 管理，在 worker 线程退出时释放。
private final class TapContext: @unchecked Sendable {
    weak var service: HotkeyService?
    let lifecycle: WorkerLifecycle
    let session: WorkerSession
    init(_ service: HotkeyService, lifecycle: WorkerLifecycle, session: WorkerSession) {
        self.service = service
        self.lifecycle = lifecycle
        self.session = session
    }
}

final class HotkeyService: @unchecked Sendable {
    /// 热键按下回调（兼容单槽调用方）。保证在主线程触发。
    var onPress: (() -> Void)?
    /// 热键松开回调（兼容单槽调用方）。保证在主线程触发。
    var onRelease: (() -> Void)?
    /// 录音进行中按下 Esc 的取消回调。保证在主线程触发。
    var onCancel: (() -> Void)?
    /// 单独修饰键或 Fn 被按住期间又按了别的键 / 点了鼠标（兼容单槽调用方）。保证在主线程触发。
    var onGestureCancelled: (() -> Void)?
    /// 双槽位热键按下回调。保证在主线程触发。
    var onSlotPress: ((HotkeySlot) -> Void)?
    /// 双槽位热键松开回调。保证在主线程触发。
    var onSlotRelease: ((HotkeySlot) -> Void)?
    /// 双槽位手势作废回调。保证在主线程触发。
    var onSlotGestureCancelled: ((HotkeySlot) -> Void)?
    /// 事件 tap 被系统禁用且重新启用失败时回调（主线程），供协调器重新评估权限。
    var onTapInvalidated: (() -> Void)?
    /// 结果卡片全局键控回调。保证在主线程触发。
    var onResultCardDismiss: ((ResultCardDismissReason) -> Void)?
    var onResultCardEnterDisarmed: (() -> Void)?

    /// 当前监听是否处于主动拦截（`.defaultTap`）模式；权限从只监听补齐辅助功能后据此判断是否需要升级。
    var isActiveTap: Bool {
        workerLifecycle?.isActiveTap ?? false
    }

    /// 松开热键之后（识别中）是否仍然接受 Esc 取消。
    /// 跨线程：读发生在事件 tap 的 worker 线程，写发生在主线程，故用锁保护而不是裸字段。
    var acceptsCancelWhenInactive: Bool {
        get { stateLock.lock(); defer { stateLock.unlock() }; return _acceptsCancelWhenInactive }
        set { stateLock.lock(); _acceptsCancelWhenInactive = newValue; stateLock.unlock() }
    }

    private let stateLock = NSLock()
    private var _acceptsCancelWhenInactive = false

    private var workerThread: Thread?
    private var isRunning = false
    /// 当前 worker 对应的生命周期句柄与独占会话；主线程仅通过 `lifecycle` 向 worker 发指令，不直接修改 `session.filter`。
    private var workerLifecycle: WorkerLifecycle?
    private var activeSession: WorkerSession?
    /// 上一次 start() / stop() 超时后被放弃的 worker 句柄。
    private var abandonedLifecycle: WorkerLifecycle?

    func start(with hotkey: HotkeyConfig) throws {
        try start(primary: hotkey, secondary: nil)
    }

    /// 启动单 `CGEventTap` 双槽位热键监听。
    func start(primary: HotkeyConfig, secondary: HotkeyConfig?) throws {
        // 上一次超时留下的 worker 可能仍未退出；先做有限等待，且因 session 彼此隔离，即使超时也不存在共享数据竞争。
        if let abandoned = abandonedLifecycle {
            _ = abandoned.shutdownSemaphore.wait(timeout: .now() + 0.5)
            abandonedLifecycle = nil
        }

        stop()

        guard Self.isSupportedKey(primary.key) else {
            throw HotkeyServiceError.unsupportedKey(primary.key)
        }
        if let secondary, !Self.isSupportedKey(secondary.key) {
            throw HotkeyServiceError.unsupportedKey(secondary.key)
        }

        let startupBox = StartupResultBox()
        let lifecycle = WorkerLifecycle()
        let session = WorkerSession(primary: primary, secondary: secondary)
        let context = TapContext(self, lifecycle: lifecycle, session: session)
        workerLifecycle = lifecycle
        activeSession = session
        self.workerThread = Thread { [weak self] in
            self?.runEventLoop(startupBox: startupBox, lifecycle: lifecycle, context: context)
        }
        workerThread?.name = "VoiceTyper.HotkeyService"
        workerThread?.start()

        if startupBox.semaphore.wait(timeout: .now() + 2) == .timedOut {
            lifecycle.cancel()
            abandonedLifecycle = lifecycle
            workerLifecycle = nil
            activeSession = nil
            workerThread = nil
            isRunning = false
            throw HotkeyServiceError.startupTimedOut
        }

        if let error = startupBox.error {
            workerLifecycle = nil
            activeSession = nil
            workerThread = nil
            isRunning = false
            throw error
        }

        isRunning = true
    }

    deinit {
        stop()
    }

    func stop() {
        let lifecycle = workerLifecycle
        lifecycle?.requestStop()

        // 等待 worker 线程完成清理（缩短单次同步等待上限，防止 HID 繁忙时长时间冻结主线程；
        // 即便超时，新旧 WorkerSession 完全隔离，不存在主线程清空共享 filter 的数据竞争）。
        if workerThread != nil, let lifecycle {
            if lifecycle.shutdownSemaphore.wait(timeout: .now() + 0.8) == .timedOut {
                abandonedLifecycle = lifecycle
            }
        }

        workerThread = nil
        workerLifecycle = nil
        activeSession = nil
        isRunning = false
        acceptsCancelWhenInactive = false
    }

    /// 在 worker 线程上复位激活态：状态机只允许在归属的 worker 线程读写。
    func resetActiveState() {
        guard let lifecycle = workerLifecycle, let session = activeSession else { return }
        lifecycle.performOnWorker {
            session.filter.reset()
        }
    }

    /// 同步结果卡片的按键拦截状态到 worker 线程。
    func setResultCardKeyState(visible: Bool, enterArmed: Bool, dismissOnPaste: Bool) {
        guard let lifecycle = workerLifecycle, let session = activeSession else { return }
        lifecycle.performOnWorker {
            session.resultCardFilter.setState(visible: visible, enterArmed: enterArmed, dismissOnPaste: dismissOnPaste)
        }
    }

    private func runEventLoop(startupBox: StartupResultBox, lifecycle: WorkerLifecycle, context: TapContext) {
        let mask =
            (1 << CGEventType.keyDown.rawValue) |
            (1 << CGEventType.keyUp.rawValue) |
            (1 << CGEventType.flagsChanged.rawValue) |
            // 鼠标按下与滚轮只用于让"单独修饰键/Fn + 点击或滚轮缩放"作废本次手势；永不吞鼠标/滚轮事件。
            (1 << CGEventType.leftMouseDown.rawValue) |
            (1 << CGEventType.rightMouseDown.rawValue) |
            (1 << CGEventType.otherMouseDown.rawValue) |
            (1 << CGEventType.scrollWheel.rawValue)

        // 使用 passRetained 确保 context 在事件 tap 存活期间不会被释放
        let contextPtr = Unmanaged.passRetained(context).toOpaque()

        // 回调里只允许 O(1) 计算与 `DispatchQueue.main.async`：主动 tap 的回调延迟会拖慢全系统输入，
        // 不得加锁竞争、不得 sync 到主线程。
        let callback: CGEventTapCallBack = { _, type, event, userInfo in
            guard let userInfo else {
                return Unmanaged.passUnretained(event)
            }
            let ctx = Unmanaged<TapContext>.fromOpaque(userInfo).takeUnretainedValue()
            if ctx.lifecycle.isStoppingOrCancelled {
                return Unmanaged.passUnretained(event)
            }
            // 系统在回调超时等情况下会禁用 tap；重新启用后立即校验是否真的恢复，并在超时丢事件后按物理态复位。
            if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
                ctx.service?.reenableTap(session: ctx.session, reason: type)
                return Unmanaged.passUnretained(event)
            }
            // 忽略本应用自己发出的模拟粘贴（VTPA）与安全复制（VTCP）合成事件，避免回环污染热键状态机。
            let userData = event.getIntegerValueField(.eventSourceUserData)
            if userData == TextInsertionService.syntheticPasteEventUserData
                || userData == SelectionCaptureService.syntheticCopyEventUserData {
                return Unmanaged.passUnretained(event)
            }
            if ctx.service?.handle(eventType: type, event: event, session: ctx.session) == true {
                return nil
            }
            return Unmanaged.passUnretained(event)
        }

        // 有辅助功能权限（本应用必需权限之一）时用主动 tap，才能吞掉被我们消费的按键；
        // 创建失败或没有权限则退回 listenOnly，行为与之前一致。
        var tapOptions: CGEventTapOptions = AXIsProcessTrusted() ? .defaultTap : .listenOnly
        var tap = CGEvent.tapCreate(
            tap: .cgSessionEventTap,
            place: .headInsertEventTap,
            options: tapOptions,
            eventsOfInterest: CGEventMask(mask),
            callback: callback,
            userInfo: contextPtr
        )
        if tap == nil, tapOptions == .defaultTap {
            AppLog.hotkey.warning("主动事件监听创建失败，退回只监听模式")
            tapOptions = .listenOnly
            tap = CGEvent.tapCreate(
                tap: .cgSessionEventTap,
                place: .headInsertEventTap,
                options: tapOptions,
                eventsOfInterest: CGEventMask(mask),
                callback: callback,
                userInfo: contextPtr
            )
        }

        guard let tap else {
            AppLog.hotkey.error("无法创建事件监听，通常意味着输入监控权限缺失")
            Unmanaged<TapContext>.fromOpaque(contextPtr).release()
            if !lifecycle.cancelled {
                startupBox.error = HotkeyServiceError.inputMonitoringDenied
                startupBox.semaphore.signal()
            }
            lifecycle.shutdownSemaphore.signal()
            return
        }

        if lifecycle.isStoppingOrCancelled {
            CFMachPortInvalidate(tap)
            Unmanaged<TapContext>.fromOpaque(contextPtr).release()
            lifecycle.shutdownSemaphore.signal()
            return
        }

        let isActive = (tapOptions == .defaultTap)
        context.session.tapIsActive = isActive
        context.session.eventTap = tap
        AppLog.hotkey.info("热键监听模式: \(isActive ? "主动（吞掉被消费的按键）" : "只监听", privacy: .public)")

        let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0)
        guard let source else {
            CFMachPortInvalidate(tap)
            Unmanaged<TapContext>.fromOpaque(contextPtr).release()
            if !lifecycle.cancelled {
                startupBox.error = HotkeyServiceError.startupFailed(L("无法创建热键事件源"))
                startupBox.semaphore.signal()
            }
            lifecycle.shutdownSemaphore.signal()
            return
        }

        let currentRunLoop = RunLoop.current.getCFRunLoop()
        guard lifecycle.registerRunning(runLoop: currentRunLoop, tap: tap, isActiveTap: isActive) else {
            CFMachPortInvalidate(tap)
            Unmanaged<TapContext>.fromOpaque(contextPtr).release()
            lifecycle.shutdownSemaphore.signal()
            return
        }

        CFRunLoopAddSource(currentRunLoop, source, .commonModes)
        CGEvent.tapEnable(tap: tap, enable: true)
        startupBox.semaphore.signal()
        CFRunLoopRun()

        // worker 线程退出，执行所有本地资源清理
        CFRunLoopRemoveSource(currentRunLoop, source, .commonModes)
        CFMachPortInvalidate(tap)
        context.session.eventTap = nil
        Unmanaged<TapContext>.fromOpaque(contextPtr).release()
        lifecycle.shutdownSemaphore.signal()
    }

    /// 重新启用被系统禁用的事件 tap，并核验是否生效及在超时窗丢失事件后复位陈旧状态机。
    fileprivate func reenableTap(session: WorkerSession, reason: CGEventType) {
        guard let tap = session.eventTap else { return }
        CGEvent.tapEnable(tap: tap, enable: true)
        let enabled = CGEvent.tapIsEnabled(tap: tap)
        if !enabled {
            AppLog.hotkey.error("事件监听重新启用失败（可能权限已被撤销），通知上层重评")
            DispatchQueue.main.async { [weak self] in
                self?.onTapInvalidated?()
            }
            return
        }
        AppLog.hotkey.warning("事件监听被系统禁用，已重新启用")
        if reason == .tapDisabledByTimeout {
            // 被禁用的窗口内可能漏过了 keyUp/flagsChanged，若双槽物理按键均已松开则复位状态机防卡死。
            let flags = HotkeyPhysicalState.currentFlags()
            let primaryHeld = HotkeyPhysicalState.isHeld(session.primaryHotkey, flags: flags)
            let secondaryHeld = session.secondaryHotkey.map { HotkeyPhysicalState.isHeld($0, flags: flags) } ?? false
            if !primaryHeld && !secondaryHeld {
                let staleSlot = session.filter.activeSlot
                session.filter.reset()
                if let staleSlot {
                    DispatchQueue.main.async { [weak self] in
                        guard let self else { return }
                        if let onSlotRelease = self.onSlotRelease {
                            onSlotRelease(staleSlot)
                        } else if staleSlot == .dictation {
                            self.onRelease?()
                        }
                    }
                }
            }
        }
    }

    /// 把 `CGEvent` 交给状态机，并把动作派发到主线程。运行在 tap 回调线程（worker 线程）。
    /// 返回是否应该吞掉该事件（只在主动 tap 下才可能为 true）。
    private func handle(eventType: CGEventType, event: CGEvent, session: WorkerSession) -> Bool {
        let input: HotkeyEventFilter.Input
        switch eventType {
        case .keyDown:
            input = .keyDown(
                keyCode: event.getIntegerValueField(.keyboardEventKeycode),
                flags: event.flags.rawValue,
                isRepeat: event.getIntegerValueField(.keyboardEventAutorepeat) != 0
            )
        case .keyUp:
            input = .keyUp(keyCode: event.getIntegerValueField(.keyboardEventKeycode))
        case .flagsChanged:
            input = .flagsChanged(
                keyCode: event.getIntegerValueField(.keyboardEventKeycode),
                flags: event.flags.rawValue
            )
        case .leftMouseDown, .rightMouseDown, .otherMouseDown, .scrollWheel:
            input = .mouseDown
        default:
            return false
        }

        let decision = session.filter.handle(input, acceptsCancelWhenInactive: acceptsCancelWhenInactive)
        if !decision.actions.isEmpty || decision.consume {
            if !decision.actions.isEmpty {
                DispatchQueue.main.async { [weak self] in
                    guard let self else { return }
                    for slotted in decision.actions {
                        switch slotted.action {
                        case .press:
                            if let onSlotPress = self.onSlotPress {
                                onSlotPress(slotted.slot)
                            } else if slotted.slot == .dictation {
                                self.onPress?()
                            }
                        case .release:
                            if let onSlotRelease = self.onSlotRelease {
                                onSlotRelease(slotted.slot)
                            } else if slotted.slot == .dictation {
                                self.onRelease?()
                            }
                        case .cancel:
                            self.onCancel?()
                        case .gestureCancelled:
                            if let onSlotGestureCancelled = self.onSlotGestureCancelled {
                                onSlotGestureCancelled(slotted.slot)
                            } else if slotted.slot == .dictation {
                                self.onGestureCancelled?()
                            }
                        }
                    }
                }
            }
            return decision.consume && session.tapIsActive
        }

        // 无热键动作且未处于活跃热键按住态时，把事件交给结果卡片键控过滤器。
        if !session.filter.isAnySlotActive {
            let cardDecision = session.resultCardFilter.handle(input)
            if let action = cardDecision.action {
                DispatchQueue.main.async { [weak self] in
                    guard let self else { return }
                    switch action {
                    case .dismiss(let reason):
                        self.onResultCardDismiss?(reason)
                    case .enterDisarmed:
                        self.onResultCardEnterDisarmed?()
                    }
                }
            }
            return cardDecision.consume && session.tapIsActive
        }

        return false
    }

    /// 支持作为热键主键的键名 → 虚拟键码。"fn" 不在此表中，走独立的
    /// flagsChanged 处理路径（见 `handleFn`）。
    private static let keyCodeMap: [String: CGKeyCode] = [
        "a": CGKeyCode(kVK_ANSI_A), "b": CGKeyCode(kVK_ANSI_B), "c": CGKeyCode(kVK_ANSI_C),
        "d": CGKeyCode(kVK_ANSI_D), "e": CGKeyCode(kVK_ANSI_E), "f": CGKeyCode(kVK_ANSI_F),
        "g": CGKeyCode(kVK_ANSI_G), "h": CGKeyCode(kVK_ANSI_H), "i": CGKeyCode(kVK_ANSI_I),
        "j": CGKeyCode(kVK_ANSI_J), "k": CGKeyCode(kVK_ANSI_K), "l": CGKeyCode(kVK_ANSI_L),
        "m": CGKeyCode(kVK_ANSI_M), "n": CGKeyCode(kVK_ANSI_N), "o": CGKeyCode(kVK_ANSI_O),
        "p": CGKeyCode(kVK_ANSI_P), "q": CGKeyCode(kVK_ANSI_Q), "r": CGKeyCode(kVK_ANSI_R),
        "s": CGKeyCode(kVK_ANSI_S), "t": CGKeyCode(kVK_ANSI_T), "u": CGKeyCode(kVK_ANSI_U),
        "v": CGKeyCode(kVK_ANSI_V), "w": CGKeyCode(kVK_ANSI_W), "x": CGKeyCode(kVK_ANSI_X),
        "y": CGKeyCode(kVK_ANSI_Y), "z": CGKeyCode(kVK_ANSI_Z),
        "0": CGKeyCode(kVK_ANSI_0), "1": CGKeyCode(kVK_ANSI_1), "2": CGKeyCode(kVK_ANSI_2),
        "3": CGKeyCode(kVK_ANSI_3), "4": CGKeyCode(kVK_ANSI_4), "5": CGKeyCode(kVK_ANSI_5),
        "6": CGKeyCode(kVK_ANSI_6), "7": CGKeyCode(kVK_ANSI_7), "8": CGKeyCode(kVK_ANSI_8),
        "9": CGKeyCode(kVK_ANSI_9),
        "space": CGKeyCode(kVK_Space), "tab": CGKeyCode(kVK_Tab), "enter": CGKeyCode(kVK_Return),
        "f1": CGKeyCode(kVK_F1), "f2": CGKeyCode(kVK_F2), "f3": CGKeyCode(kVK_F3),
        "f4": CGKeyCode(kVK_F4), "f5": CGKeyCode(kVK_F5), "f6": CGKeyCode(kVK_F6),
        "f7": CGKeyCode(kVK_F7), "f8": CGKeyCode(kVK_F8), "f9": CGKeyCode(kVK_F9),
        "f10": CGKeyCode(kVK_F10), "f11": CGKeyCode(kVK_F11), "f12": CGKeyCode(kVK_F12),
    ]

    private static func keyCode(for key: String) -> CGKeyCode? {
        keyCodeMap[key.lowercased()]
    }

    /// 供 `HotkeyEventFilter` 取目标键码（`Int64`，与 `CGEvent` 字段同型）。
    static func keyCodeValue(for key: String) -> Int64? {
        keyCode(for: key).map { Int64($0) }
    }

    /// 虚拟键码 → 支持的热键主键名（供设置界面的按键录制器反查）。
    /// 不在支持表中的键返回 nil。"fn" 走独立路径，不在此表中。
    static func keyName(for keyCode: UInt16) -> String? {
        keyCodeMap.first { $0.value == CGKeyCode(keyCode) }?.key
    }

    /// 该键名是否可作为热键（供设置界面在保存前做校验，避免落盘无法启动的配置）。
    /// "fn" 视为合法（独立处理路径）。
    static func isSupportedKey(_ key: String) -> Bool {
        let normalized = key.lowercased()
        return normalized == "fn" || ModifierHotkey(rawValue: normalized) != nil || keyCodeMap[normalized] != nil
    }
}
