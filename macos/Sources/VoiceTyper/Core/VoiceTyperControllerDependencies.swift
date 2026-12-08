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
    /// 松开热键之后（识别中）是否仍接受 Esc 取消。见 `HotkeyService` 上的同名属性。
    var acceptsCancelWhenInactive: Bool { get set }
    /// 当前事件监听是否为主动拦截模式（`.defaultTap`，可吞掉组合键主键与 Esc）。
    var isActiveTap: Bool { get }
    /// 系统禁用 tap 且重新启用失败时在主线程触发，供上层重新评估权限与恢复监听。
    var onTapInvalidated: (() -> Void)? { get set }
    func start(with hotkey: HotkeyConfig) throws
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
    func copyToClipboard(text: String)
    /// 最近一次插入的 AX 回读判定（R8-A3a），稍后在主线程回调；未走 AX 时回调 nil。
    func verifyLastInsertion(_ completion: @escaping (InsertionVerification?) -> Void)
    /// 进入识别阶段时按需提前备份剪贴板，返回耗时（纳秒）；没有备份返回 nil（R8-A5）。
    @discardableResult func prepareForInsert() -> UInt64?
    /// 不再插入时丢弃提前备份。
    func discardPreparedBackup()
}

extension TextInserting {
    func verifyLastInsertion(_ completion: @escaping (InsertionVerification?) -> Void) { completion(nil) }
    func prepareForInsert() -> UInt64? { nil }
    func discardPreparedBackup() {}
}

extension HotkeyService: HotkeyListening {}
extension AudioCaptureService: AudioCapturing {}
extension TextInsertionService: TextInserting {}
