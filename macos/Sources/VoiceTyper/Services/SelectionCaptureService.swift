import AppKit
import ApplicationServices
import Carbon
import CoreGraphics
import Foundation

/// 选区捕获来源（RW-5 / §10.1 度量 `sel_src`）。
enum SelectionSource: String, Equatable, Sendable {
    case accessibility = "ax"
    case clipboard = "clip"
}

/// 捕获到的前台选区上下文（RW-1 §3.1）。
struct SelectionContext: Equatable, Sendable {
    /// 保留原始缩进与换行的选中文本。
    let text: String
    let charCount: Int
    let source: SelectionSource
    let frontmostPID: pid_t?
    /// macOS L1 可用时记录的选区位置/长度，供写回前复核选区是否仍存在（INV-4）。
    let expectedRangeLocation: Int?
    let expectedRangeLength: Int?
    /// 目标选区是否来自只读控件（P0-1 / RW-D15）：为 true 时绝不粘贴覆盖，改由轻量结果浮卡展示。
    let isReadOnly: Bool

    init(
        text: String,
        source: SelectionSource,
        frontmostPID: pid_t? = nil,
        expectedRangeLocation: Int? = nil,
        expectedRangeLength: Int? = nil,
        isReadOnly: Bool = false
    ) {
        self.text = text
        self.charCount = text.count
        self.source = source
        self.frontmostPID = frontmostPID
        self.expectedRangeLocation = expectedRangeLocation
        self.expectedRangeLength = expectedRangeLength
        self.isReadOnly = isReadOnly
    }
}

/// 选区捕获结果（含 L1/L2 安全拦截与超限判定）。
enum SelectionCaptureResult: Equatable, Sendable {
    case captured(SelectionContext)
    case none
    case unavailable
    case whitespaceOnly
    case oversized(charCount: Int)
    case secureField
    case blockedSensitiveClipboard

    var probeOutcome: SelectionProbeOutcome {
        switch self {
        case .captured(let ctx): return .valid(charCount: ctx.charCount)
        case .none: return .none
        case .unavailable: return .unavailable
        case .whitespaceOnly: return .whitespaceOnly
        case .oversized(let count): return .oversized(charCount: count)
        case .secureField: return .secureField
        case .blockedSensitiveClipboard: return .blockedSensitiveClipboard
        }
    }

    var source: SelectionSource? {
        if case .captured(let ctx) = self { return ctx.source }
        return nil
    }
}

/// macOS L1/L2 分级选区安全捕获服务（RW-5 / INV-1 / INV-3 / INV-5）：
/// - `shared_hotkey`：仅走纯只读 L1 AX（80ms 硬超时），零剪贴板/按键副作用；
/// - `dedicated_hotkey`：L1 落空时走 L2 安全 `⌘C` 兜底（敏感剪贴板/密码管理器拦截、`VTCP` 魔数、≤120ms 异步轮询、立即恢复剪贴板）。
@MainActor
final class SelectionCaptureService {
    /// L2 安全复制合成事件的 `eventSourceUserData` 魔数（"VTCP"），供 `HotkeyService` 识别放行（RW-6）。
    nonisolated static let syntheticCopyEventUserData: Int64 = 0x5654_4350

    /// L1 AX 只读探测硬超时（80ms，RW-D3）。
    private static let l1Timeout: Float = 0.08
    /// 写回前选区存活复核超时（50ms，§7.4）。
    private static let verifyAliveTimeout: Float = 0.05
    /// L2 轮询间隔（10ms）与最大轮询次数（12 次 = 120ms，§7.2）。
    private static let l2PollIntervalNanos: UInt64 = 10_000_000
    private static let l2MaxPollIterations = 12

    nonisolated static let sensitivePasteboardTypes: Set<String> = [
        "org.nspasteboard.ConcealedType",
        "org.nspasteboard.TransientType",
    ]

    /// 已知密码管理器 Bundle ID 黑名单（INV-3）。
    nonisolated static let passwordManagerBundleIDs: Set<String> = [
        "com.1password.1password",
        "com.agilebits.onepassword7",
        "com.bitwarden.desktop",
        "org.keepassxc.keepassxc",
        "com.apple.passwords",
        "com.lastpass.lastpass",
        "com.dashlane.dashlane",
        "in.sinew.enpass-desktop",
    ]

    private let focusInspector: FocusInspecting
    private let textInsertionService: TextInsertionService
    private let pasteboard: NSPasteboard

    init(
        focusInspector: FocusInspecting = AXFocusInspector(),
        textInsertionService: TextInsertionService,
        pasteboard: NSPasteboard = .general
    ) {
        self.focusInspector = focusInspector
        self.textInsertionService = textInsertionService
        self.pasteboard = pasteboard
    }

    // MARK: - 纯逻辑判定（可脱离真实系统单测）

    nonisolated static func isPasswordManagerBundleID(_ bundleID: String?) -> Bool {
        guard let raw = bundleID?.trimmingCharacters(in: .whitespacesAndNewlines), !raw.isEmpty else {
            return false
        }
        return passwordManagerBundleIDs.contains(raw.lowercased())
    }

    nonisolated static func hasSensitivePasteboardTypes(_ rawTypes: [String]) -> Bool {
        rawTypes.contains { sensitivePasteboardTypes.contains($0) }
    }

    /// 明确只读的 AX 角色集合（P0-1 / RW-D15）。
    nonisolated private static let staticReadOnlyRoles: Set<String> = [
        kAXStaticTextRole as String,
        "AXHeading",
        "AXLink",
    ]

    /// 需结合 `IsAttributeSettable` 双重确认才判只读的容器/文本角色集合。
    nonisolated private static let conditionalReadOnlyRoles: Set<String> = [
        kAXTextFieldRole as String,
        kAXTextAreaRole as String,
        kAXComboBoxRole as String,
        "AXWebArea",
        kAXGroupRole as String,
        "AXDocument",
        kAXScrollAreaRole as String,
    ]

    /// 纯逻辑只读选区分类（P0-1 / RW-D15）：保守策略——仅在存在明确 AX 只读证据时返回 true，
    /// 任一可编辑信号为 true 或状态不确定时一律返回 false（避免误拦可编辑输入框）。
    nonisolated static func classifyReadOnly(
        role: String?,
        isValueSettable: Bool?,
        isSelectedTextSettable: Bool?,
        isEditableAttribute: Bool?
    ) -> Bool {
        if isEditableAttribute == true {
            return false
        }
        if isValueSettable == true || isSelectedTextSettable == true {
            return false
        }
        if isEditableAttribute == false {
            return true
        }
        guard let role, !role.isEmpty else {
            return false
        }
        if staticReadOnlyRoles.contains(role) {
            return true
        }
        if conditionalReadOnlyRoles.contains(role) {
            return isValueSettable == false && isSelectedTextSettable == false
        }
        return false
    }

    nonisolated static func classifyCapturedText(
        _ rawText: String?,
        maxChars: Int,
        source: SelectionSource,
        frontmostPID: pid_t? = nil,
        rangeLocation: Int? = nil,
        rangeLength: Int? = nil,
        isReadOnly: Bool = false
    ) -> SelectionCaptureResult {
        guard let rawText, !rawText.isEmpty else {
            return .none
        }
        if rawText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            return .whitespaceOnly
        }
        // INV-5：超限选区绝不截断，直接返回 .oversized 拒止。
        if rawText.count > maxChars {
            return .oversized(charCount: rawText.count)
        }
        return .captured(SelectionContext(
            text: rawText,
            source: source,
            frontmostPID: frontmostPID,
            expectedRangeLocation: rangeLocation,
            expectedRangeLength: rangeLength,
            isReadOnly: isReadOnly
        ))
    }

    // MARK: - L1 同步只读探测

    func captureSyncL1(maxChars: Int) -> SelectionCaptureResult {
        captureSyncL1WithReadOnlyHint(maxChars: maxChars).result
    }

    private func captureSyncL1WithReadOnlyHint(maxChars: Int) -> (result: SelectionCaptureResult, frontmostPID: pid_t?, readOnlyHint: Bool) {
        let frontApp = NSWorkspace.shared.frontmostApplication
        let pid = frontApp?.processIdentifier
        if focusInspector.isFocusedElementSecure() || Self.isPasswordManagerBundleID(frontApp?.bundleIdentifier) {
            return (.secureField, pid, false)
        }
        guard AXIsProcessTrusted(),
              let element = AXMessaging.focusedElement(timeout: Self.l1Timeout) else {
            return (.unavailable, pid, false)
        }

        let isReadOnly = Self.inspectReadOnly(of: element)

        var selectedObject: CFTypeRef?
        let textStatus = AXUIElementCopyAttributeValue(
            element,
            kAXSelectedTextAttribute as CFString,
            &selectedObject
        )
        guard textStatus == .success else {
            return (textStatus == .noValue ? .none : .unavailable, pid, isReadOnly)
        }
        guard let selectedText = selectedObject as? String else {
            return (.none, pid, isReadOnly)
        }

        let range = Self.selectedRange(of: element)
        let result = Self.classifyCapturedText(
            selectedText,
            maxChars: maxChars,
            source: .accessibility,
            frontmostPID: pid,
            rangeLocation: range?.location,
            rangeLength: range?.length,
            isReadOnly: isReadOnly
        )
        return (result, pid, isReadOnly)
    }

    // MARK: - L1 → L2 分级捕获

    func capture(allowClipboardFallback: Bool, maxChars: Int) async -> SelectionCaptureResult {
        let (l1, l1PID, l1ReadOnlyHint) = captureSyncL1WithReadOnlyHint(maxChars: maxChars)
        guard allowClipboardFallback else { return l1 }

        switch l1 {
        case .captured, .oversized, .secureField:
            return l1
        case .none, .unavailable, .whitespaceOnly, .blockedSensitiveClipboard:
            break
        }

        return await captureUsingClipboardFallback(
            maxChars: maxChars,
            l1PID: l1PID,
            l1ReadOnlyHint: l1ReadOnlyHint
        )
    }

    /// 写回前复核选区存活（INV-4 / §7.4）：
    /// 仅对通过 AX L1 捕获且记录过 range 的选区做 ≤50ms 轻量复核；
    /// 明确读到 `range.length == 0` 返回 false（选区已被取消），读不到时保守返回 true。
    func isSelectionStillPresent(for context: SelectionContext) -> Bool {
        guard context.source == .accessibility, context.expectedRangeLength != nil else {
            return true
        }
        guard AXIsProcessTrusted(),
              let element = AXMessaging.focusedElement(timeout: Self.verifyAliveTimeout),
              let currentRange = Self.selectedRange(of: element) else {
            return true
        }
        return currentRange.length > 0
    }

    // MARK: - L2 安全 ⌘C 兜底

    private func captureUsingClipboardFallback(
        maxChars: Int,
        l1PID: pid_t?,
        l1ReadOnlyHint: Bool
    ) async -> SelectionCaptureResult {
        let frontApp = NSWorkspace.shared.frontmostApplication
        if focusInspector.isFocusedElementSecure() || Self.isPasswordManagerBundleID(frontApp?.bundleIdentifier) {
            return .secureField
        }

        // 先刷新挂起的粘贴恢复，避免将上次听写的延迟恢复与本次快照混淆。
        textInsertionService.flushPendingRestoreImmediately()

        let currentTypes = (pasteboard.pasteboardItems ?? []).flatMap { $0.types.map(\.rawValue) }
        if Self.hasSensitivePasteboardTypes(currentTypes) {
            return .blockedSensitiveClipboard
        }

        guard AXIsProcessTrusted() else {
            return .unavailable
        }

        let snapshot = textInsertionService.takePasteboardSnapshot()
        let baselineChangeCount = pasteboard.changeCount
        guard simulateCopy() else {
            return .unavailable
        }

        var copiedText: String?
        for _ in 0..<Self.l2MaxPollIterations {
            if Task.isCancelled {
                textInsertionService.restorePasteboardSnapshotImmediately(snapshot)
                return .none
            }
            if pasteboard.changeCount != baselineChangeCount {
                copiedText = pasteboard.string(forType: .string)
                break
            }
            try? await Task.sleep(nanoseconds: Self.l2PollIntervalNanos)
        }
        if copiedText == nil, pasteboard.changeCount != baselineChangeCount {
            copiedText = pasteboard.string(forType: .string)
        }

        // 无论是否读到选区，只要发过 ⌘C 且剪贴板发生变化，立即同步恢复原剪贴板快照。
        if pasteboard.changeCount != baselineChangeCount {
            textInsertionService.restorePasteboardSnapshotImmediately(snapshot)
        }

        guard let copiedText else {
            return .none
        }
        let pid = frontApp?.processIdentifier
        let isReadOnly = l1ReadOnlyHint && l1PID != nil && pid == l1PID
        return Self.classifyCapturedText(
            copiedText,
            maxChars: maxChars,
            source: .clipboard,
            frontmostPID: pid,
            isReadOnly: isReadOnly
        )
    }

    private func simulateCopy() -> Bool {
        let keyCode = PasteKeyResolver.currentCopyKeyCode()
        guard let source = CGEventSource(stateID: .privateState),
              let keyDown = CGEvent(keyboardEventSource: source, virtualKey: keyCode, keyDown: true),
              let keyUp = CGEvent(keyboardEventSource: source, virtualKey: keyCode, keyDown: false) else {
            return false
        }
        keyDown.flags = .maskCommand
        keyUp.flags = .maskCommand
        keyDown.setIntegerValueField(.eventSourceUserData, value: Self.syntheticCopyEventUserData)
        keyUp.setIntegerValueField(.eventSourceUserData, value: Self.syntheticCopyEventUserData)
        keyDown.post(tap: .cgAnnotatedSessionEventTap)
        keyUp.post(tap: .cgAnnotatedSessionEventTap)
        return true
    }

    private static func selectedRange(of element: AXUIElement) -> CFRange? {
        var rangeObject: CFTypeRef?
        let status = AXUIElementCopyAttributeValue(element, kAXSelectedTextRangeAttribute as CFString, &rangeObject)
        guard status == .success, let rangeObject, CFGetTypeID(rangeObject) == AXValueGetTypeID() else {
            return nil
        }
        let value = rangeObject as! AXValue
        guard AXValueGetType(value) == .cfRange else { return nil }
        var range = CFRange()
        return AXValueGetValue(value, .cfRange, &range) ? range : nil
    }

    private static func inspectReadOnly(of element: AXUIElement) -> Bool {
        var roleObject: CFTypeRef?
        let role: String?
        if AXUIElementCopyAttributeValue(element, kAXRoleAttribute as CFString, &roleObject) == .success {
            role = roleObject as? String
        } else {
            role = nil
        }

        var valueSettableFlag = DarwinBoolean(false)
        let valueSettable: Bool? = AXUIElementIsAttributeSettable(
            element,
            kAXValueAttribute as CFString,
            &valueSettableFlag
        ) == .success ? valueSettableFlag.boolValue : nil

        var selSettableFlag = DarwinBoolean(false)
        let selSettable: Bool? = AXUIElementIsAttributeSettable(
            element,
            kAXSelectedTextAttribute as CFString,
            &selSettableFlag
        ) == .success ? selSettableFlag.boolValue : nil

        var editableObject: CFTypeRef?
        let editableAttr: Bool?
        if AXUIElementCopyAttributeValue(element, "AXEditable" as CFString, &editableObject) == .success {
            editableAttr = (editableObject as? NSNumber)?.boolValue
        } else {
            editableAttr = nil
        }

        return classifyReadOnly(
            role: role,
            isValueSettable: valueSettable,
            isSelectedTextSettable: selSettable,
            isEditableAttribute: editableAttr
        )
    }
}
