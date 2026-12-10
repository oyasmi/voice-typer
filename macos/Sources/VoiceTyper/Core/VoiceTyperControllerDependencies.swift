import Foundation

/// `VoiceTyperController` 依赖的三个具体服务各抽一个只含控制器实际用到的成员的协议，
/// 供测试注入假实现——原先三者都是 `final class` 具体类型，导致控制器（承载
/// R2-01/R2-03/R2-04 全部状态机逻辑的地方）完全没有单元测试覆盖（§3.9）。
@MainActor
protocol HotkeyListening: AnyObject {
    var onPress: (() -> Void)? { get set }
    var onRelease: (() -> Void)? { get set }
    var onCancel: (() -> Void)? { get set }
    var onGestureCancelled: (() -> Void)? { get set }
    /// 双槽位热键回调（AS-6）。默认实现为空，保持单槽测试替身零改动兼容。
    var onSlotPress: ((HotkeySlot) -> Void)? { get set }
    var onSlotRelease: ((HotkeySlot) -> Void)? { get set }
    var onSlotGestureCancelled: ((HotkeySlot) -> Void)? { get set }
    /// 松开热键之后（识别中）是否仍接受 Esc 取消。见 `HotkeyService` 上的同名属性。
    var acceptsCancelWhenInactive: Bool { get set }
    /// 当前事件监听是否为主动拦截模式（`.defaultTap`，可吞掉组合键主键与 Esc）。
    var isActiveTap: Bool { get }
    /// 系统禁用 tap 且重新启用失败时在主线程触发，供上层重新评估权限与恢复监听。
    var onTapInvalidated: (() -> Void)? { get set }
    /// 只读选区结果浮卡键控回调（P0-1 / AS-D15）。
    var onResultCardDismiss: ((ResultCardDismissReason) -> Void)? { get set }
    var onResultCardEnterDisarmed: (() -> Void)? { get set }
    func setResultCardKeyState(visible: Bool, enterArmed: Bool)
    func start(with hotkey: HotkeyConfig) throws
    func start(primary: HotkeyConfig, secondary: HotkeyConfig?) throws
    func stop()
    /// 复位热键的激活态（卡键看门狗确认物理上已松开后调用）。
    func resetActiveState()
}

extension HotkeyListening {
    var isActiveTap: Bool { true }
    var onTapInvalidated: (() -> Void)? {
        get { nil }
        set {}
    }
    var onSlotPress: ((HotkeySlot) -> Void)? {
        get { nil }
        set {}
    }
    var onSlotRelease: ((HotkeySlot) -> Void)? {
        get { nil }
        set {}
    }
    var onSlotGestureCancelled: ((HotkeySlot) -> Void)? {
        get { nil }
        set {}
    }
    var onResultCardDismiss: ((ResultCardDismissReason) -> Void)? {
        get { nil }
        set {}
    }
    var onResultCardEnterDisarmed: (() -> Void)? {
        get { nil }
        set {}
    }
    func setResultCardKeyState(visible: Bool, enterArmed: Bool) {}
    func start(primary: HotkeyConfig, secondary: HotkeyConfig?) throws {
        try start(with: primary)
    }
}

@MainActor
protocol AudioCapturing: AnyObject {
    var onChunk: (@Sendable ([Float]) -> Void)? { get set }
    var onTailChunk: (@Sendable ([Float]) -> Void)? { get set }
    var onLevel: ((Float) -> Void)? { get set }
    var onDeviceChanged: (() -> Void)? { get set }
    /// 录音开始后实际使用的输入设备；未在录音或取不到时为 nil。
    var activeInputDevice: ActiveInputDevice? { get }
    func start(inputPolicy: AudioInputPolicy) throws
    func stop()
    func stopWithoutResult()
}

@MainActor
protocol TextInserting: AnyObject {
    func insert(text: String, expectedFrontmostPID: pid_t?) -> TextInsertionResult
    /// 改写模式原子替换选区（跳过 AX 直走安全剪贴板粘贴以保障一步 `⌘Z` 撤销，INV-4 / AS-D12）。
    func replaceSelection(text: String, expectedFrontmostPID: pid_t?) -> TextInsertionResult
    func copyToClipboard(text: String)
    /// 将浮卡解读/改写结果临时暂存到剪贴板并在 `restoreAfter` 秒后自动恢复原剪贴板（AS-D15）。
    @discardableResult func copyTemporarilyToClipboard(text: String, restoreAfter: TimeInterval) -> Bool
    /// 支持卡片关闭后再开始倒计时的剪贴板暂存重载（AS-D18）。
    @discardableResult func copyTemporarilyToClipboard(
        text: String,
        restoreAfter: TimeInterval,
        deferRestoreUntilDismiss: Bool
    ) -> Bool
    /// 浮卡关闭后启动延迟恢复倒计时（AS-D18）。
    func scheduleDeferredClipboardRestore(after delay: TimeInterval)
    /// 最近一次插入的 AX 回读判定（R8-A3a），稍后在主线程回调；未走 AX 时回调 nil。
    func verifyLastInsertion(_ completion: @escaping (InsertionVerification?) -> Void)
    /// 进入识别阶段时按需提前备份剪贴板，返回耗时（纳秒）；没有备份返回 nil（R8-A5）。
    @discardableResult func prepareForInsert() -> UInt64?
    /// 不再插入时丢弃提前备份。
    func discardPreparedBackup()
}

extension TextInserting {
    func replaceSelection(text: String, expectedFrontmostPID: pid_t?) -> TextInsertionResult {
        insert(text: text, expectedFrontmostPID: expectedFrontmostPID)
    }
    @discardableResult func copyTemporarilyToClipboard(text: String, restoreAfter: TimeInterval) -> Bool {
        copyToClipboard(text: text)
        return true
    }
    @discardableResult func copyTemporarilyToClipboard(
        text: String,
        restoreAfter: TimeInterval,
        deferRestoreUntilDismiss: Bool
    ) -> Bool {
        copyTemporarilyToClipboard(text: text, restoreAfter: restoreAfter)
    }
    func scheduleDeferredClipboardRestore(after delay: TimeInterval) {}
    func verifyLastInsertion(_ completion: @escaping (InsertionVerification?) -> Void) { completion(nil) }
    func prepareForInsert() -> UInt64? { nil }
    func discardPreparedBackup() {}
}

@MainActor
protocol SelectionCapturing: AnyObject {
    func captureSyncL1(maxChars: Int) -> SelectionCaptureResult
    /// `shared_hotkey` 在 L1 未拿到选区时，是否允许按条件进一步执行异步安全剪贴板 L2 兜底
    ///（例如目标应用菜单栏明确报告 `Copy` 可用，或属于已知无 AX 选区支持的自绘聊天应用）。
    func shouldFallbackToClipboardInSharedMode(after l1Result: SelectionCaptureResult) -> Bool
    func capture(allowClipboardFallback: Bool, maxChars: Int) async -> SelectionCaptureResult
    func isSelectionStillPresent(for context: SelectionContext) -> Bool
}

extension SelectionCapturing {
    func shouldFallbackToClipboardInSharedMode(after l1Result: SelectionCaptureResult) -> Bool { false }
    func isSelectionStillPresent(for context: SelectionContext) -> Bool { true }
}

/// 改写/生成执行器抽象（AS-3），供 `VoiceTyperController` 脱离真实网络单测。
protocol AssistExecuting: Sendable {
    var sourceTag: DictationMetrics.AssistSourceTag { get }
    func assist(
        selectedText: String,
        instruction: String,
        glossary: [String],
        scene: AppSceneCategory,
        isReadOnly: Bool,
        onDelta: (@Sendable (String) -> Void)?
    ) async -> AssistOutcome
    func assist(
        selectedText: String,
        instruction: String,
        glossary: [String],
        scene: AppSceneCategory,
        isReadOnly: Bool,
        allowPartialOnLength: Bool,
        onDelta: (@Sendable (String) -> Void)?
    ) async -> AssistOutcome
    func generate(
        instruction: String,
        glossary: [String],
        scene: AppSceneCategory,
        onDelta: (@Sendable (String) -> Void)?
    ) async -> AssistOutcome
}

extension AssistExecuting {
    func assist(
        selectedText: String,
        instruction: String,
        glossary: [String],
        scene: AppSceneCategory,
        isReadOnly: Bool,
        allowPartialOnLength: Bool,
        onDelta: (@Sendable (String) -> Void)?
    ) async -> AssistOutcome {
        await assist(
            selectedText: selectedText,
            instruction: instruction,
            glossary: glossary,
            scene: scene,
            isReadOnly: isReadOnly,
            onDelta: onDelta
        )
    }

    func assist(
        selectedText: String,
        instruction: String,
        glossary: [String],
        scene: AppSceneCategory,
        onDelta: (@Sendable (String) -> Void)?
    ) async -> AssistOutcome {
        await assist(
            selectedText: selectedText,
            instruction: instruction,
            glossary: glossary,
            scene: scene,
            isReadOnly: false,
            onDelta: onDelta
        )
    }
}

extension LLMAssistant: AssistExecuting {
    nonisolated var sourceTag: DictationMetrics.AssistSourceTag {
        DictationMetrics.AssistSourceTag(source: config.source)
    }
}

extension HotkeyService: HotkeyListening {}
extension AudioCaptureService: AudioCapturing {}
extension TextInsertionService: TextInserting {}
extension SelectionCaptureService: SelectionCapturing {}
