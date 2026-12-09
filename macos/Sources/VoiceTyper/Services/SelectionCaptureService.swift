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

    init(
        text: String,
        source: SelectionSource,
        frontmostPID: pid_t? = nil,
        expectedRangeLocation: Int? = nil,
        expectedRangeLength: Int? = nil
    ) {
        self.text = text
        self.charCount = text.count
        self.source = source
        self.frontmostPID = frontmostPID
        self.expectedRangeLocation = expectedRangeLocation
        self.expectedRangeLength = expectedRangeLength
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

    nonisolated static func classifyCapturedText(
        _ rawText: String?,
        maxChars: Int,
        source: SelectionSource,
        frontmostPID: pid_t? = nil,
        rangeLocation: Int? = nil,
        rangeLength: Int? = nil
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
            expectedRangeLength: rangeLength
        ))
    }

    // MARK: - L1 同步只读探测

    func captureSyncL1(maxChars: Int) -> SelectionCaptureResult {
        let frontApp = NSWorkspace.shared.frontmostApplication
        if focusInspector.isFocusedElementSecure() || Self.isPasswordManagerBundleID(frontApp?.bundleIdentifier) {
            return .secureField
        }
        guard AXIsProcessTrusted(),
              let element = AXMessaging.focusedElement(timeout: Self.l1Timeout) else {
            return .unavailable
        }

        var selectedObject: CFTypeRef?
        let textStatus = AXUIElementCopyAttributeValue(
            element,
            kAXSelectedTextAttribute as CFString,
            &selectedObject
        )
        guard textStatus == .success else {
            return textStatus == .noValue ? .none : .unavailable
        }
        guard let selectedText = selectedObject as? String else {
            return .none
        }

        let range = Self.selectedRange(of: element)
        return Self.classifyCapturedText(
            selectedText,
            maxChars: maxChars,
            source: .accessibility,
            frontmostPID: frontApp?.processIdentifier,
            rangeLocation: range?.location,
            rangeLength: range?.length
        )
    }

    // MARK: - L1 → L2 分级捕获

    func capture(allowClipboardFallback: Bool, maxChars: Int) async -> SelectionCaptureResult {
        let l1 = captureSyncL1(maxChars: maxChars)
        guard allowClipboardFallback else { return l1 }

        switch l1 {
        case .captured, .oversized, .secureField:
            return l1
        case .none, .unavailable, .whitespaceOnly, .blockedSensitiveClipboard:
            break
        }

        return await captureUsingClipboardFallback(maxChars: maxChars)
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

    private func captureUsingClipboardFallback(maxChars: Int) async -> SelectionCaptureResult {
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
        return Self.classifyCapturedText(
            copiedText,
            maxChars: maxChars,
            source: .clipboard,
            frontmostPID: frontApp?.processIdentifier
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
}
