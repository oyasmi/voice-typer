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
/// - L1（纯只读 AX，80ms 单调预算）：
///   - 标准 `kAXSelectedTextAttribute`；
///   - 按需惰性激活 Chromium（`AXEnhancedUserInterface`）与 Electron（`AXManualAccessibility`）无障碍树；
///   - 网页 `AXWebArea` 上溯与 `AXSelectedTextMarkerRange` + `AXStringForTextMarkerRange` 跨节点选区提取，
///     配合 `AXUIElementForTextMarker` 祖先链精准区分只读网页正文与 `contenteditable` 富文本输入框。
/// - L2（安全 `⌘C` 兜底，敏感剪贴板/密码管理器拦截、`VTCP` 魔数、异步短轮询、立即无损恢复剪贴板）：
///   - `dedicated_hotkey`：L1 落空时触发（≤120ms）；
///   - `shared_hotkey`：L1 落空且经 `AXMenuBar` 门控确认（`Copy` 可用，或属于已知无 AX 选区的自绘聊天应用如微信 4.x 且非终端/密码管理器）时条件触发（≤80ms）；
///   - 结合 L1 信号与 `AXMenuBar` `Cut (⌘X)` 启用状态精准判定只读态，避免无 AX 应用误走空粘贴。
@MainActor
final class SelectionCaptureService {
    /// 单个 AX 元素的三态只读信号（纯逻辑可单测）。
    enum ReadOnlySignal: String, Equatable, Sendable {
        case editable
        case readOnly
        case indeterminate
    }

    /// 前台应用顶部菜单栏「编辑」菜单项的可用状态快照（按 `⌘C`/`⌘X`/`⌘V` 语言无关匹配）。
    struct MenuBarEditState: Equatable, Sendable {
        let copyEnabled: Bool?
        let cutEnabled: Bool?
        let pasteEnabled: Bool?

        var hasAnySignal: Bool {
            copyEnabled != nil || cutEnabled != nil || pasteEnabled != nil
        }
    }

    /// L2 安全复制合成事件的 `eventSourceUserData` 魔数（"VTCP"），供 `HotkeyService` 识别放行（RW-6）。
    nonisolated static let syntheticCopyEventUserData: Int64 = 0x5654_4350

    /// L1 AX 只读探测单次调用超时（80ms，RW-D3）。
    private static let l1Timeout: Float = 0.08
    /// 首次激活 Chromium/Electron AX 树后的短重试次数与间隔（仅每个未激活进程首次触发一次）。
    private static let axActivationRetryCount = 3
    private static let axActivationRetryIntervalSeconds: TimeInterval = 0.03
    /// 网页 TextMarker 与祖先爬树预算（60ms）。
    private static let webProbeBudgetNanos: UInt64 = 60_000_000
    /// 菜单栏编辑项探针超时与总预算（30ms）。
    private static let menuBarElementTimeout: Float = 0.04
    private static let menuBarProbeBudgetNanos: UInt64 = 30_000_000
    /// 写回前选区存活复核超时（50ms，§7.4）。
    private static let verifyAliveTimeout: Float = 0.05
    /// L2 轮询间隔（10ms）与最大轮询次数（dedicated 120ms / shared 条件兜底 80ms）。
    private static let l2PollIntervalNanos: UInt64 = 10_000_000
    private static let l2MaxPollIterationsDedicated = 12
    private static let l2MaxPollIterationsShared = 8
    /// 同步 L1 快照供紧随其后的条件 L2 复用的有效期（300ms）。
    private static let l1SnapshotTTL: UInt64 = 300_000_000

    nonisolated static let sensitivePasteboardTypes: Set<String> = [
        "org.nspasteboard.ConcealedType",
        "org.nspasteboard.TransientType",
    ]

    /// 已知密码管理器 Bundle ID 黑名单（INV-3，小写）。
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

    /// 已知终端模拟器 Bundle ID 集合（小写）：禁止在 `shared_hotkey` 下走条件 L2 `⌘C`。
    nonisolated static let terminalBundleIDs: Set<String> = [
        "com.mitchellh.ghostty",
        "com.apple.terminal",
        "com.googlecode.iterm2",
        "dev.warp.warp-stable",
        "net.kovidgoyal.kitty",
        "org.alacritty",
        "com.github.wez.wezterm",
        "org.tabby",
        "co.zeit.hyper",
        "com.raphaelamorim.rio",
    ]

    /// 已知 Chromium 系浏览器 Bundle ID 集合（小写）：需按需设置 `AXEnhancedUserInterface = true` 激活网页 AX 树。
    nonisolated static let chromiumBundleIDs: Set<String> = [
        "com.microsoft.edgemac",
        "com.microsoft.edgemac.beta",
        "com.microsoft.edgemac.dev",
        "com.microsoft.edgemac.canary",
        "com.google.chrome",
        "com.google.chrome.canary",
        "com.google.chrome.beta",
        "com.google.chrome.dev",
        "company.thebrowser.browser",
        "company.thebrowser.dia",
        "com.brave.browser",
        "com.brave.browser.beta",
        "com.brave.browser.nightly",
        "com.vivaldi.vivaldi",
        "com.operasoftware.opera",
        "org.chromium.chromium",
        "ai.perplexity.comet",
        "com.sigmaos.sigmaos.macos",
        "net.imput.helium",
    ]

    /// 已知 Electron / CEF 应用 Bundle ID 集合（小写）：需按需设置 `AXManualAccessibility = true` 激活 AX 树。
    nonisolated static let electronBundleIDs: Set<String> = [
        "com.microsoft.vscode",
        "com.microsoft.vscodeinsiders",
        "com.todesktop.230313mzl4w4u92", // Cursor
        "com.exafunction.windsurf",
        "com.tinyspeck.slackmacgap",
        "notion.id",
        "md.obsidian",
        "com.electron.lark",
        "com.bytedance.feishu",
        "com.hnc.discord",
        "com.linear",
        "com.figma.desktop",
        "com.anthropic.claudefordesktop",
    ]

    /// 已知不完整暴露 AX 选区协议（且可能不暴露标准 `AXMenuBar` Copy 状态）的非终端自绘桌面应用（小写）：
    /// 在 `shared_hotkey` 下若 L1 落空且菜单栏未明确报告 `copyEnabled == false`，允许触发安全条件 L2 探测。
    nonisolated static let sharedModeClipboardFallbackBundleIDs: Set<String> = [
        "com.tencent.xinwechat",
        "com.tencent.weworkmac",
        "com.tencent.qq",
        "com.alibaba.dingtalkmac",
        "ru.keepcoder.telegram",
        "org.telegram.desktop",
        "com.kingsoft.wpsoffice.mac",
    ]

    private struct PendingL1Snapshot {
        let pid: pid_t?
        let bundleID: String?
        let role: String?
        let hasFocusedElement: Bool
        let confirmedEmptyByAX: Bool
        let elementSignal: ReadOnlySignal
        let ancestorHasEditable: Bool
        var menuState: MenuBarEditState?
        var menuBarQueried: Bool
        let result: SelectionCaptureResult
        let capturedAtNanos: UInt64
        var isSharedModeFallback: Bool
    }

    private struct L1ElementProbe {
        let result: SelectionCaptureResult
        let role: String?
        let hasFocusedElement: Bool
        let confirmedEmptyByAX: Bool
        let elementSignal: ReadOnlySignal
        let ancestorHasEditable: Bool
        let usedTextMarker: Bool
        let menuState: MenuBarEditState?
    }

    private let focusInspector: FocusInspecting
    private let textInsertionService: TextInsertionService
    private let pasteboard: NSPasteboard
    /// 紧接同步 L1 探测后的短命快照，供同一次按键的 `shouldFallbackToClipboardInSharedMode` 与异步 L2 复用，避免重复跨进程 IPC。
    private var pendingL1Snapshot: PendingL1Snapshot?
    /// 已尝试过 AX 树按需激活的进程 PID 集合，防止部分不回显该属性的应用每次按键都重复 90ms 重试等待。
    private var attemptedAXActivationPIDs: Set<pid_t> = []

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

    nonisolated private static func normalizedBundleID(_ bundleID: String?) -> String? {
        guard let raw = bundleID?.trimmingCharacters(in: .whitespacesAndNewlines), !raw.isEmpty else {
            return nil
        }
        return raw.lowercased()
    }

    nonisolated static func isPasswordManagerBundleID(_ bundleID: String?) -> Bool {
        guard let id = normalizedBundleID(bundleID) else { return false }
        return passwordManagerBundleIDs.contains(id)
    }

    nonisolated static func isTerminalBundleID(_ bundleID: String?) -> Bool {
        guard let id = normalizedBundleID(bundleID) else { return false }
        return terminalBundleIDs.contains(id)
    }

    nonisolated static func isSharedModeClipboardFallbackBundleID(_ bundleID: String?) -> Bool {
        guard let id = normalizedBundleID(bundleID) else { return false }
        return sharedModeClipboardFallbackBundleIDs.contains(id)
    }

    nonisolated static func isChromiumBundleID(_ bundleID: String?) -> Bool {
        guard let id = normalizedBundleID(bundleID) else { return false }
        return chromiumBundleIDs.contains(id)
    }

    /// 返回按需激活目标应用无障碍树应写入的应用级 AX 属性名（仅 Chromium / Electron 返回非 nil）。
    nonisolated static func accessibilityActivationAttribute(for bundleID: String?) -> String? {
        guard let id = normalizedBundleID(bundleID) else { return nil }
        if chromiumBundleIDs.contains(id) {
            return "AXEnhancedUserInterface"
        }
        if electronBundleIDs.contains(id) {
            return "AXManualAccessibility"
        }
        return nil
    }

    nonisolated static func hasSensitivePasteboardTypes(_ rawTypes: [String]) -> Bool {
        rawTypes.contains { sensitivePasteboardTypes.contains($0) }
    }

    /// 明确只读的 AX 角色集合（P0-1 / RW-D15）：仅在无任何可编辑信号时判为只读。
    nonisolated private static let staticReadOnlyRoles: Set<String> = [
        kAXStaticTextRole as String,
        "AXHeading",
        "AXLink",
        kAXImageRole as String,
        kAXListRole as String,
        kAXRowRole as String,
        kAXCellRole as String,
        kAXTableRole as String,
        kAXOutlineRole as String,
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

    /// 单个 AX 元素的三态只读分类（可脱离真实系统单测）。
    nonisolated static func classifyElementReadOnlySignal(
        role: String?,
        isValueSettable: Bool?,
        isSelectedTextSettable: Bool?,
        isEditableAttribute: Bool?
    ) -> ReadOnlySignal {
        if isEditableAttribute == true {
            return .editable
        }
        if isValueSettable == true || isSelectedTextSettable == true {
            return .editable
        }
        if isEditableAttribute == false {
            return .readOnly
        }
        guard let role, !role.isEmpty else {
            return .indeterminate
        }
        if staticReadOnlyRoles.contains(role) {
            return .readOnly
        }
        if conditionalReadOnlyRoles.contains(role) {
            return (isValueSettable == false && isSelectedTextSettable == false) ? .readOnly : .indeterminate
        }
        return .indeterminate
    }

    /// 纯逻辑只读选区分类（P0-1 / RW-D15）：保守策略——仅在存在明确 AX 只读证据时返回 true，
    /// 任一可编辑信号为 true 或状态不确定时一律返回 false（避免误拦可编辑输入框）。
    nonisolated static func classifyReadOnly(
        role: String?,
        isValueSettable: Bool?,
        isSelectedTextSettable: Bool?,
        isEditableAttribute: Bool?
    ) -> Bool {
        classifyElementReadOnlySignal(
            role: role,
            isValueSettable: isValueSettable,
            isSelectedTextSettable: isSelectedTextSettable,
            isEditableAttribute: isEditableAttribute
        ) == .readOnly
    }

    /// 融合多源信号的最终只读判定（元素 AX 信号 + 网页祖先可编辑信号 + 顶部菜单栏 `Cut` 信号 + Chromium 无焦点网页兜底）：
    /// - 任一明确可编辑信号（祖先可编辑 / 元素可编辑）优先判 `false`（改写）；
    /// - 若元素明确只读，判 `true`（解读）；
    /// - 若元素信号不确定且已捕获非空选区：
    ///   - Chromium 浏览器中完全没有焦点控件（`hasFocusedElement == false`）但捕获到选区，几乎必为未聚焦的只读网页正文
    ///     （Chromium 顶部 Edit → Cut 菜单项常亮，不能据此误判可编辑），判 `true`（解读）；
    ///   - 其余应用以菜单栏 `Cut (⌘X)` 裁决：`true` 判可编辑、`false` 判只读；未知则保守回落 `false`。
    nonisolated static func resolveReadOnly(
        elementSignal: ReadOnlySignal,
        ancestorHasEditable: Bool = false,
        menuState: MenuBarEditState? = nil,
        hasCapturedSelection: Bool = true,
        bundleID: String? = nil,
        hasFocusedElement: Bool = true
    ) -> Bool {
        if ancestorHasEditable {
            return false
        }
        switch elementSignal {
        case .editable:
            return false
        case .readOnly:
            return true
        case .indeterminate:
            if hasCapturedSelection && !hasFocusedElement && isChromiumBundleID(bundleID) {
                return true
            }
            if menuState?.cutEnabled == true {
                return false
            }
            if hasCapturedSelection && menuState?.cutEnabled == false {
                return true
            }
            return false
        }
    }

    /// `shared_hotkey` 在 L1 落空时是否应触发条件安全 L2 剪贴板探测（纯逻辑可单测）：
    /// - L1 已有明确结论（捕获 / 超限 / 密码框 / 敏感剪贴板）→ 绝不重复探测；
    /// - L1 已从明确可编辑的文本控件直接读到空选区（`confirmedEmptyByAX == true`）→ 绝不再发 `⌘C`（避免 IDE/Electron 菜单 `Copy` 常亮拖慢普通听写或误复制整行）；
    /// - 密码管理器或终端模拟器 → 绝不发 `⌘C`；
    /// - 菜单栏 `Copy (⌘C)` 明确为 `true` → 当前确有选区，放行条件 L2；
    /// - 菜单栏 `Copy (⌘C)` 明确为 `false` → 当前确无选区，0 副作用直接进听写；
    /// - 菜单栏状态未知（`nil`）→ 仅对已知无 AX 自绘应用白名单（如微信 4.x）放行条件 L2。
    nonisolated static func shouldAttemptSharedModeClipboardFallback(
        bundleID: String?,
        l1Result: SelectionCaptureResult,
        menuState: MenuBarEditState?,
        confirmedEmptyByAX: Bool = false
    ) -> Bool {
        if confirmedEmptyByAX {
            return false
        }
        switch l1Result {
        case .captured, .oversized, .secureField, .blockedSensitiveClipboard:
            return false
        case .none, .unavailable, .whitespaceOnly:
            break
        }
        if isPasswordManagerBundleID(bundleID) || isTerminalBundleID(bundleID) {
            return false
        }
        if let copyEnabled = menuState?.copyEnabled {
            return copyEnabled
        }
        return isSharedModeClipboardFallbackBundleID(bundleID)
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
        let snapshot = runSyncL1Probe(maxChars: maxChars)
        switch snapshot.result {
        case .captured, .oversized, .secureField:
            pendingL1Snapshot = nil
        case .none, .unavailable, .whitespaceOnly, .blockedSensitiveClipboard:
            pendingL1Snapshot = snapshot
        }
        return snapshot.result
    }

    func shouldFallbackToClipboardInSharedMode(after l1Result: SelectionCaptureResult) -> Bool {
        guard var snapshot = consumeFreshL1SnapshotIfValid(matchingCurrentFrontmost: true) else {
            return false
        }
        if snapshot.confirmedEmptyByAX
            || Self.isPasswordManagerBundleID(snapshot.bundleID)
            || Self.isTerminalBundleID(snapshot.bundleID) {
            return false
        }
        switch l1Result {
        case .captured, .oversized, .secureField, .blockedSensitiveClipboard:
            return false
        case .none, .unavailable, .whitespaceOnly:
            break
        }

        if !snapshot.menuBarQueried, let pid = snapshot.pid, AXIsProcessTrusted() {
            snapshot.menuState = Self.inspectMenuBarEditState(pid: pid)
            snapshot.menuBarQueried = true
        }

        let shouldFallback = Self.shouldAttemptSharedModeClipboardFallback(
            bundleID: snapshot.bundleID,
            l1Result: l1Result,
            menuState: snapshot.menuState,
            confirmedEmptyByAX: snapshot.confirmedEmptyByAX
        )
        if shouldFallback {
            snapshot.isSharedModeFallback = true
            pendingL1Snapshot = snapshot
        } else {
            Self.logDiagnostic(
                phase: "l1_skip_l2",
                bundleID: snapshot.bundleID,
                role: snapshot.role,
                signal: snapshot.elementSignal,
                usedMarker: false,
                activatedAX: false,
                menuState: snapshot.menuState,
                result: l1Result
            )
        }
        return shouldFallback
    }

    private func consumeFreshL1SnapshotIfValid(matchingCurrentFrontmost: Bool) -> PendingL1Snapshot? {
        guard let snapshot = pendingL1Snapshot else { return nil }
        pendingL1Snapshot = nil
        let age = DispatchTime.now().uptimeNanoseconds &- snapshot.capturedAtNanos
        guard age <= Self.l1SnapshotTTL else { return nil }
        if matchingCurrentFrontmost {
            let currentPID = NSWorkspace.shared.frontmostApplication?.processIdentifier
            guard currentPID == snapshot.pid else { return nil }
        }
        return snapshot
    }

    private func runSyncL1Probe(maxChars: Int) -> PendingL1Snapshot {
        let frontApp = NSWorkspace.shared.frontmostApplication
        let pid = frontApp?.processIdentifier
        let bundleID = frontApp?.bundleIdentifier
        let nowNanos = DispatchTime.now().uptimeNanoseconds

        if focusInspector.isFocusedElementSecure() || Self.isPasswordManagerBundleID(bundleID) {
            return PendingL1Snapshot(
                pid: pid,
                bundleID: bundleID,
                role: nil,
                hasFocusedElement: false,
                confirmedEmptyByAX: false,
                elementSignal: .indeterminate,
                ancestorHasEditable: false,
                menuState: nil,
                menuBarQueried: false,
                result: .secureField,
                capturedAtNanos: nowNanos,
                isSharedModeFallback: false
            )
        }
        guard AXIsProcessTrusted() else {
            return PendingL1Snapshot(
                pid: pid,
                bundleID: bundleID,
                role: nil,
                hasFocusedElement: false,
                confirmedEmptyByAX: false,
                elementSignal: .indeterminate,
                ancestorHasEditable: false,
                menuState: nil,
                menuBarQueried: false,
                result: .unavailable,
                capturedAtNanos: nowNanos,
                isSharedModeFallback: false
            )
        }

        var probe = Self.probeL1Once(pid: pid, bundleID: bundleID, maxChars: maxChars)
        var activatedAX = false

        // 仅当首次 L1 未捕获到非空选区、且当前进程尚未尝试激活过时，按需激活 Chromium / Electron 无障碍树（INV-1）。
        if case .captured = probe.result {
            // 已命中，无需激活
        } else if case .oversized = probe.result {
            // 已命中超限选区，直接拒止
        } else if !probe.confirmedEmptyByAX,
                  let pid,
                  !attemptedAXActivationPIDs.contains(pid),
                  let attrName = Self.accessibilityActivationAttribute(for: bundleID) {
            if attemptedAXActivationPIDs.count > 64 {
                attemptedAXActivationPIDs.removeAll()
            }
            attemptedAXActivationPIDs.insert(pid)
            if Self.activateAccessibilityIfNeeded(pid: pid, attribute: attrName) {
                activatedAX = true
                for _ in 0..<Self.axActivationRetryCount {
                    Thread.sleep(forTimeInterval: Self.axActivationRetryIntervalSeconds)
                    let retryProbe = Self.probeL1Once(pid: pid, bundleID: bundleID, maxChars: maxChars)
                    probe = retryProbe
                    if case .captured = retryProbe.result { break }
                    if case .oversized = retryProbe.result { break }
                    if retryProbe.confirmedEmptyByAX { break }
                }
            }
        }

        if case .captured = probe.result {
            Self.logDiagnostic(
                phase: "l1_hit",
                bundleID: bundleID,
                role: probe.role,
                signal: probe.elementSignal,
                usedMarker: probe.usedTextMarker,
                activatedAX: activatedAX,
                menuState: probe.menuState,
                result: probe.result
            )
        }

        return PendingL1Snapshot(
            pid: pid,
            bundleID: bundleID,
            role: probe.role,
            hasFocusedElement: probe.hasFocusedElement,
            confirmedEmptyByAX: probe.confirmedEmptyByAX,
            elementSignal: probe.elementSignal,
            ancestorHasEditable: probe.ancestorHasEditable,
            menuState: probe.menuState,
            menuBarQueried: probe.menuState != nil,
            result: probe.result,
            capturedAtNanos: DispatchTime.now().uptimeNanoseconds,
            isSharedModeFallback: false
        )
    }

    // MARK: - L1 → L2 分级捕获

    func capture(allowClipboardFallback: Bool, maxChars: Int) async -> SelectionCaptureResult {
        let snapshot: PendingL1Snapshot
        if allowClipboardFallback, let cached = consumeFreshL1SnapshotIfValid(matchingCurrentFrontmost: true) {
            snapshot = cached
        } else {
            snapshot = runSyncL1Probe(maxChars: maxChars)
        }
        guard allowClipboardFallback else { return snapshot.result }

        switch snapshot.result {
        case .captured, .oversized, .secureField:
            return snapshot.result
        case .none, .unavailable, .whitespaceOnly, .blockedSensitiveClipboard:
            break
        }

        return await captureUsingClipboardFallback(
            maxChars: maxChars,
            l1Snapshot: snapshot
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
        l1Snapshot: PendingL1Snapshot
    ) async -> SelectionCaptureResult {
        let frontApp = NSWorkspace.shared.frontmostApplication
        let pid = frontApp?.processIdentifier
        let bundleID = frontApp?.bundleIdentifier
        if focusInspector.isFocusedElementSecure() || Self.isPasswordManagerBundleID(bundleID) {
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

        let maxPolls = l1Snapshot.isSharedModeFallback
            ? Self.l2MaxPollIterationsShared
            : Self.l2MaxPollIterationsDedicated
        var copiedText: String?
        for _ in 0..<maxPolls {
            if Task.isCancelled {
                if pasteboard.changeCount != baselineChangeCount {
                    textInsertionService.restorePasteboardSnapshotImmediately(snapshot)
                }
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
            Self.logDiagnostic(
                phase: l1Snapshot.isSharedModeFallback ? "l2_shared_empty" : "l2_dedicated_empty",
                bundleID: bundleID,
                role: l1Snapshot.pid == pid ? l1Snapshot.role : nil,
                signal: l1Snapshot.pid == pid ? l1Snapshot.elementSignal : .indeterminate,
                usedMarker: false,
                activatedAX: false,
                menuState: l1Snapshot.pid == pid ? l1Snapshot.menuState : nil,
                result: .none
            )
            return .none
        }

        let sameProcess = l1Snapshot.pid != nil && pid == l1Snapshot.pid
        let elementSignal: ReadOnlySignal = sameProcess ? l1Snapshot.elementSignal : .indeterminate
        let ancestorEditable: Bool = sameProcess ? l1Snapshot.ancestorHasEditable : false
        let hasFocusedElement: Bool = sameProcess ? l1Snapshot.hasFocusedElement : false
        var menuState: MenuBarEditState? = sameProcess ? l1Snapshot.menuState : nil

        // 若 L1 未能确定只读态且此前未查过菜单栏（例如 dedicated_hotkey 路径），补查一次 Edit 菜单项状态。
        if elementSignal == .indeterminate && !ancestorEditable && menuState == nil, let pid {
            menuState = Self.inspectMenuBarEditState(pid: pid)
        }

        let isReadOnly = Self.resolveReadOnly(
            elementSignal: elementSignal,
            ancestorHasEditable: ancestorEditable,
            menuState: menuState,
            hasCapturedSelection: !copiedText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
            bundleID: bundleID,
            hasFocusedElement: hasFocusedElement
        )
        let result = Self.classifyCapturedText(
            copiedText,
            maxChars: maxChars,
            source: .clipboard,
            frontmostPID: pid,
            isReadOnly: isReadOnly
        )
        Self.logDiagnostic(
            phase: l1Snapshot.isSharedModeFallback ? "l2_shared" : "l2_dedicated",
            bundleID: bundleID,
            role: sameProcess ? l1Snapshot.role : nil,
            signal: elementSignal,
            usedMarker: false,
            activatedAX: false,
            menuState: menuState,
            result: result
        )
        return result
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
        // 与 TextInsertionService.simulatePaste 一致使用 `.cghidEventTap`，确保 Qt/自绘/Electron 应用均能可靠收到 ⌘C。
        keyDown.post(tap: .cghidEventTap)
        keyUp.post(tap: .cghidEventTap)
        return true
    }

    // MARK: - L1 AX 读取与网页 TextMarker / 菜单栏探针

    /// 执行单次同步 L1 探测（先试 `kAXSelectedText`，失败时对网页走 `AXWebArea` + `AXSelectedTextMarkerRange`）。
    private static func probeL1Once(pid: pid_t?, bundleID: String?, maxChars: Int) -> L1ElementProbe {
        let element = AXMessaging.focusedElement(timeout: Self.l1Timeout)
            ?? pid.flatMap { focusedElementOfApplication(pid: $0, timeout: Self.l1Timeout) }

        guard let element else {
            return L1ElementProbe(
                result: .unavailable,
                role: nil,
                hasFocusedElement: false,
                confirmedEmptyByAX: false,
                elementSignal: .indeterminate,
                ancestorHasEditable: false,
                usedTextMarker: false,
                menuState: nil
            )
        }

        let focusedRole = axRole(of: element)
        let focusedSignal = inspectReadOnlySignal(of: element)

        // 1) 标准路径：`kAXSelectedTextAttribute`
        var selectedObject: CFTypeRef?
        let textStatus = AXUIElementCopyAttributeValue(
            element,
            kAXSelectedTextAttribute as CFString,
            &selectedObject
        )
        if textStatus == .success, let selectedText = selectedObject as? String, !selectedText.isEmpty {
            let range = selectedRange(of: element)
            let ancestorEditable = focusedSignal == .editable
                ? false
                : hasEditableAncestor(
                    startingAt: element,
                    startingRole: focusedRole,
                    stopAtWebArea: true,
                    deadline: DispatchTime.now().uptimeNanoseconds &+ Self.webProbeBudgetNanos
                )
            var menuState: MenuBarEditState?
            if focusedSignal == .indeterminate && !ancestorEditable, let pid {
                menuState = inspectMenuBarEditState(pid: pid)
            }
            let isReadOnly = resolveReadOnly(
                elementSignal: focusedSignal,
                ancestorHasEditable: ancestorEditable,
                menuState: menuState,
                hasCapturedSelection: !selectedText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
                bundleID: bundleID,
                hasFocusedElement: true
            )
            let result = classifyCapturedText(
                selectedText,
                maxChars: maxChars,
                source: .accessibility,
                frontmostPID: pid,
                rangeLocation: range?.location,
                rangeLength: range?.length,
                isReadOnly: isReadOnly
            )
            return L1ElementProbe(
                result: result,
                role: focusedRole,
                hasFocusedElement: true,
                confirmedEmptyByAX: false,
                elementSignal: focusedSignal,
                ancestorHasEditable: ancestorEditable,
                usedTextMarker: false,
                menuState: menuState
            )
        }

        // 2) 网页跨节点 / 只读区回退：`AXSelectedTextMarkerRange` + `AXStringForTextMarkerRange`（含上溯 AXWebArea）
        let deadline = DispatchTime.now().uptimeNanoseconds &+ Self.webProbeBudgetNanos
        if let webHit = extractWebTextMarkerSelection(from: element, initialRole: focusedRole, deadline: deadline) {
            var menuState: MenuBarEditState?
            if webHit.elementSignal == .indeterminate && !webHit.ancestorHasEditable, let pid {
                menuState = inspectMenuBarEditState(pid: pid)
            }
            let isReadOnly = resolveReadOnly(
                elementSignal: webHit.elementSignal,
                ancestorHasEditable: webHit.ancestorHasEditable,
                menuState: menuState,
                hasCapturedSelection: !webHit.text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
                bundleID: bundleID,
                hasFocusedElement: true
            )
            let result = classifyCapturedText(
                webHit.text,
                maxChars: maxChars,
                source: .accessibility,
                frontmostPID: pid,
                rangeLocation: nil,
                rangeLength: nil,
                isReadOnly: isReadOnly
            )
            return L1ElementProbe(
                result: result,
                role: webHit.resolvedRole ?? focusedRole,
                hasFocusedElement: true,
                confirmedEmptyByAX: false,
                elementSignal: webHit.elementSignal,
                ancestorHasEditable: webHit.ancestorHasEditable,
                usedTextMarker: true,
                menuState: menuState
            )
        }

        // 焦点是明确可编辑控件且 AX 明确返回空串（""），说明当前确实无选区，避免被 IDE/Electron 常亮的 Copy 菜单误带入 80ms L2。
        let confirmedEmptyByAX = focusedSignal == .editable
            && textStatus == .success
            && (selectedObject as? String)?.isEmpty == true
        let fallbackResult: SelectionCaptureResult = (textStatus == .noValue || textStatus == .success) ? .none : .unavailable
        return L1ElementProbe(
            result: fallbackResult,
            role: focusedRole,
            hasFocusedElement: true,
            confirmedEmptyByAX: confirmedEmptyByAX,
            elementSignal: focusedSignal,
            ancestorHasEditable: false,
            usedTextMarker: false,
            menuState: nil
        )
    }

    private struct WebMarkerSelectionHit {
        let text: String
        let resolvedRole: String?
        let elementSignal: ReadOnlySignal
        let ancestorHasEditable: Bool
    }

    /// 在当前元素或最近的祖先 `AXWebArea` 上读取 `AXSelectedTextMarkerRange` 并提取选区纯文本与起点节点只读态。
    private static func extractWebTextMarkerSelection(
        from element: AXUIElement,
        initialRole: String?,
        deadline: UInt64
    ) -> WebMarkerSelectionHit? {
        guard DispatchTime.now().uptimeNanoseconds < deadline else { return nil }

        var candidates: [AXUIElement] = [element]
        if initialRole != "AXWebArea", let webArea = findWebAreaAncestor(of: element, deadline: deadline) {
            candidates.append(webArea)
        }

        for target in candidates {
            guard DispatchTime.now().uptimeNanoseconds < deadline else { break }

            // 若祖先 AXWebArea 直接支持 kAXSelectedTextAttribute 且非空，优先采用。
            if target !== element {
                var webTextObj: CFTypeRef?
                if AXUIElementCopyAttributeValue(target, kAXSelectedTextAttribute as CFString, &webTextObj) == .success,
                   let webText = webTextObj as? String, !webText.isEmpty {
                    let (role, signal, ancestorEditable) = resolveWebSelectionReadOnlyContext(
                        markerOwner: target,
                        markerRange: copyAttribute(target, "AXSelectedTextMarkerRange"),
                        fallbackElement: element,
                        deadline: deadline
                    )
                    return WebMarkerSelectionHit(
                        text: webText,
                        resolvedRole: role,
                        elementSignal: signal,
                        ancestorHasEditable: ancestorEditable
                    )
                }
            }

            guard let markerRange = copyAttribute(target, "AXSelectedTextMarkerRange") else {
                continue
            }
            guard DispatchTime.now().uptimeNanoseconds < deadline else { break }

            var textObj: CFTypeRef?
            let status = AXUIElementCopyParameterizedAttributeValue(
                target,
                "AXStringForTextMarkerRange" as CFString,
                markerRange,
                &textObj
            )
            guard status == .success, let text = textObj as? String, !text.isEmpty else {
                continue
            }

            let (role, signal, ancestorEditable) = resolveWebSelectionReadOnlyContext(
                markerOwner: target,
                markerRange: markerRange,
                fallbackElement: element,
                deadline: deadline
            )
            return WebMarkerSelectionHit(
                text: text,
                resolvedRole: role,
                elementSignal: signal,
                ancestorHasEditable: ancestorEditable
            )
        }

        return nil
    }

    /// 针对网页 TextMarker 选区定位真实起点 DOM 节点，检查其自身与祖先链是否位于 `contenteditable` / 输入控件内。
    private static func resolveWebSelectionReadOnlyContext(
        markerOwner: AXUIElement,
        markerRange: CFTypeRef?,
        fallbackElement: AXUIElement,
        deadline: UInt64
    ) -> (role: String?, signal: ReadOnlySignal, ancestorHasEditable: Bool) {
        if let markerRange, DispatchTime.now().uptimeNanoseconds < deadline {
            var startMarkerObj: CFTypeRef?
            if AXUIElementCopyParameterizedAttributeValue(
                markerOwner,
                "AXStartTextMarkerForTextMarkerRange" as CFString,
                markerRange,
                &startMarkerObj
            ) == .success, let startMarker = startMarkerObj, DispatchTime.now().uptimeNanoseconds < deadline {
                var nodeObj: CFTypeRef?
                if AXUIElementCopyParameterizedAttributeValue(
                    markerOwner,
                    "AXUIElementForTextMarker" as CFString,
                    startMarker,
                    &nodeObj
                ) == .success, let nodeObj, CFGetTypeID(nodeObj) == AXUIElementGetTypeID() {
                    let node = nodeObj as! AXUIElement
                    AXUIElementSetMessagingTimeout(node, Self.l1Timeout)
                    let nodeRole = axRole(of: node)
                    let nodeSignal = inspectReadOnlySignal(of: node)
                    let ancestorEditable = nodeSignal == .editable
                        ? false
                        : hasEditableAncestor(
                            startingAt: node,
                            startingRole: nodeRole,
                            stopAtWebArea: true,
                            deadline: deadline
                        )
                    return (nodeRole, nodeSignal, ancestorEditable)
                }
            }
        }

        let fallbackRole = axRole(of: fallbackElement)
        let fallbackSignal = inspectReadOnlySignal(of: fallbackElement)
        let ancestorEditable = fallbackSignal == .editable
            ? false
            : hasEditableAncestor(
                startingAt: fallbackElement,
                startingRole: fallbackRole,
                stopAtWebArea: true,
                deadline: deadline
            )
        return (fallbackRole, fallbackSignal, ancestorEditable)
    }

    private static func findWebAreaAncestor(of element: AXUIElement, deadline: UInt64) -> AXUIElement? {
        var current = element
        for _ in 0..<32 {
            guard DispatchTime.now().uptimeNanoseconds < deadline else { return nil }
            var parentObj: CFTypeRef?
            guard AXUIElementCopyAttributeValue(current, kAXParentAttribute as CFString, &parentObj) == .success,
                  let parentObj, CFGetTypeID(parentObj) == AXUIElementGetTypeID() else {
                return nil
            }
            let parent = parentObj as! AXUIElement
            AXUIElementSetMessagingTimeout(parent, Self.l1Timeout)
            let role = axRole(of: parent)
            if role == "AXWebArea" {
                return parent
            }
            if role == (kAXApplicationRole as String) || role == (kAXWindowRole as String) {
                return nil
            }
            current = parent
        }
        return nil
    }

    /// 向上检查祖先链是否存在明确可编辑容器（例如 `contenteditable` 富文本编辑器中的 `AXStaticText` 叶子节点）。
    /// 当起点本身已是 `AXWebArea` / `AXWindow` / `AXApplication` 时，严禁向上越界爬入浏览器外壳容器（否则会误将只读网页翻转为可编辑）。
    nonisolated static func shouldTraverseAncestorsForEditable(
        startingRole: String?,
        stopAtWebArea: Bool
    ) -> Bool {
        guard let role = startingRole else { return true }
        if stopAtWebArea && role == "AXWebArea" {
            return false
        }
        if role == (kAXApplicationRole as String) || role == (kAXWindowRole as String) {
            return false
        }
        return true
    }

    private static func hasEditableAncestor(
        startingAt element: AXUIElement,
        startingRole: String?,
        stopAtWebArea: Bool,
        deadline: UInt64
    ) -> Bool {
        guard shouldTraverseAncestorsForEditable(startingRole: startingRole, stopAtWebArea: stopAtWebArea) else {
            return false
        }
        var current = element
        for _ in 0..<12 {
            guard DispatchTime.now().uptimeNanoseconds < deadline else { return false }
            var parentObj: CFTypeRef?
            guard AXUIElementCopyAttributeValue(current, kAXParentAttribute as CFString, &parentObj) == .success,
                  let parentObj, CFGetTypeID(parentObj) == AXUIElementGetTypeID() else {
                return false
            }
            let parent = parentObj as! AXUIElement
            AXUIElementSetMessagingTimeout(parent, Self.l1Timeout)
            let role = axRole(of: parent)
            if role == (kAXApplicationRole as String) || role == (kAXWindowRole as String) {
                return false
            }
            if stopAtWebArea && role == "AXWebArea" {
                return false
            }
            if inspectReadOnlySignal(of: parent) == .editable {
                return true
            }
            current = parent
        }
        return false
    }

    /// 按需对 Chromium / Electron 应用激活无障碍树：若属性已为 `true` 则跳过，仅在本次首次写入成功时返回 `true`。
    private static func activateAccessibilityIfNeeded(pid: pid_t, attribute: String) -> Bool {
        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, Self.l1Timeout)

        var existing: CFTypeRef?
        if AXUIElementCopyAttributeValue(app, attribute as CFString, &existing) == .success,
           let number = existing as? NSNumber, number.boolValue {
            return false
        }

        let status = AXUIElementSetAttributeValue(app, attribute as CFString, kCFBooleanTrue)
        return status == .success
    }

    private static func focusedElementOfApplication(pid: pid_t, timeout: Float) -> AXUIElement? {
        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, timeout)
        var focusedObj: CFTypeRef?
        guard AXUIElementCopyAttributeValue(app, kAXFocusedUIElementAttribute as CFString, &focusedObj) == .success,
              let focusedObj, CFGetTypeID(focusedObj) == AXUIElementGetTypeID() else {
            return nil
        }
        let element = focusedObj as! AXUIElement
        AXUIElementSetMessagingTimeout(element, timeout)
        return element
    }

    /// 语言无关地读取前台应用菜单栏「编辑」菜单中的 `⌘C` / `⌘X` / `⌘V` 启用状态（硬时间预算 30ms）。
    private static func inspectMenuBarEditState(pid: pid_t) -> MenuBarEditState? {
        let deadline = DispatchTime.now().uptimeNanoseconds &+ Self.menuBarProbeBudgetNanos
        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, Self.menuBarElementTimeout)

        var menuBarObj: CFTypeRef?
        guard AXUIElementCopyAttributeValue(app, kAXMenuBarAttribute as CFString, &menuBarObj) == .success,
              let menuBarObj, CFGetTypeID(menuBarObj) == AXUIElementGetTypeID() else {
            return nil
        }
        let menuBar = menuBarObj as! AXUIElement
        AXUIElementSetMessagingTimeout(menuBar, Self.menuBarElementTimeout)

        var barItemsObj: CFTypeRef?
        guard DispatchTime.now().uptimeNanoseconds < deadline,
              AXUIElementCopyAttributeValue(menuBar, kAXChildrenAttribute as CFString, &barItemsObj) == .success,
              let barItems = barItemsObj as? [AXUIElement], !barItems.isEmpty else {
            return nil
        }

        var copyEnabled: Bool?
        var cutEnabled: Bool?
        var pasteEnabled: Bool?

        // 跳过索引 0（ Apple 菜单），遍历顶层菜单；命中含 ⌘C 或 ⌘X 的「编辑」菜单后立刻收尾返回。
        for index in 1..<barItems.count {
            guard DispatchTime.now().uptimeNanoseconds < deadline else { break }
            let barItem = barItems[index]
            AXUIElementSetMessagingTimeout(barItem, Self.menuBarElementTimeout)

            var subMenusObj: CFTypeRef?
            guard AXUIElementCopyAttributeValue(barItem, kAXChildrenAttribute as CFString, &subMenusObj) == .success,
                  let subMenus = subMenusObj as? [AXUIElement], let menu = subMenus.first else {
                continue
            }
            AXUIElementSetMessagingTimeout(menu, Self.menuBarElementTimeout)

            var itemsObj: CFTypeRef?
            guard DispatchTime.now().uptimeNanoseconds < deadline,
                  AXUIElementCopyAttributeValue(menu, kAXChildrenAttribute as CFString, &itemsObj) == .success,
                  let items = itemsObj as? [AXUIElement] else {
                continue
            }

            var matchedEditMenu = false
            for item in items {
                guard DispatchTime.now().uptimeNanoseconds < deadline else { break }
                AXUIElementSetMessagingTimeout(item, Self.menuBarElementTimeout)

                guard let cmdChar = (copyAttribute(item, "AXMenuItemCmdChar") as? String)?.uppercased(),
                      cmdChar == "C" || cmdChar == "X" || cmdChar == "V" else {
                    continue
                }
                // 严格匹配纯 ⌘ 修饰（kAXMenuItemModifierNone == 0，排除 ⇧⌘C / ⌥⌘C 等其他快捷键）。
                let modifiers = (copyAttribute(item, "AXMenuItemCmdModifiers") as? NSNumber)?.intValue ?? 0
                guard modifiers == 0 else { continue }

                let enabled = (copyAttribute(item, kAXEnabledAttribute as String) as? NSNumber)?.boolValue
                switch cmdChar {
                case "C":
                    copyEnabled = enabled
                    matchedEditMenu = true
                case "X":
                    cutEnabled = enabled
                    matchedEditMenu = true
                case "V":
                    pasteEnabled = enabled
                default:
                    break
                }
            }
            if matchedEditMenu {
                break
            }
        }

        let state = MenuBarEditState(
            copyEnabled: copyEnabled,
            cutEnabled: cutEnabled,
            pasteEnabled: pasteEnabled
        )
        return state.hasAnySignal ? state : nil
    }

    private static func copyAttribute(_ element: AXUIElement, _ attribute: String) -> CFTypeRef? {
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(element, attribute as CFString, &value) == .success else {
            return nil
        }
        return value
    }

    private static func axRole(of element: AXUIElement) -> String? {
        copyAttribute(element, kAXRoleAttribute as String) as? String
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

    private static func inspectReadOnlySignal(of element: AXUIElement) -> ReadOnlySignal {
        let role = axRole(of: element)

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

        let editableAttr = (copyAttribute(element, "AXEditable") as? NSNumber)?.boolValue

        return classifyElementReadOnlySignal(
            role: role,
            isValueSettable: valueSettable,
            isSelectedTextSettable: selSettable,
            isEditableAttribute: editableAttr
        )
    }

    /// 严格零文本的选区探测诊断日志（只输出元数据与枚举，严禁记录选区正文）。
    private static func logDiagnostic(
        phase: String,
        bundleID: String?,
        role: String?,
        signal: ReadOnlySignal,
        usedMarker: Bool,
        activatedAX: Bool,
        menuState: MenuBarEditState?,
        result: SelectionCaptureResult
    ) {
        let bundle = bundleID ?? "-"
        let roleTag = role ?? "-"
        let menuC = menuState?.copyEnabled.map { $0 ? "1" : "0" } ?? "-"
        let menuX = menuState?.cutEnabled.map { $0 ? "1" : "0" } ?? "-"
        let outcomeTag: String
        let chars: Int
        let roTag: String
        switch result {
        case .captured(let ctx):
            outcomeTag = "captured:\(ctx.source.rawValue)"
            chars = ctx.charCount
            roTag = ctx.isReadOnly ? "1" : "0"
        case .none:
            outcomeTag = "none"; chars = 0; roTag = "-"
        case .unavailable:
            outcomeTag = "unavailable"; chars = 0; roTag = "-"
        case .whitespaceOnly:
            outcomeTag = "whitespace"; chars = 0; roTag = "-"
        case .oversized(let n):
            outcomeTag = "oversized"; chars = n; roTag = "-"
        case .secureField:
            outcomeTag = "secure"; chars = 0; roTag = "-"
        case .blockedSensitiveClipboard:
            outcomeTag = "sensitive_clip"; chars = 0; roTag = "-"
        }
        AppLog.app.info(
            "selection phase=\(phase, privacy: .public) bundle=\(bundle, privacy: .public) role=\(roleTag, privacy: .public) sig=\(signal.rawValue, privacy: .public) marker=\(usedMarker ? 1 : 0, privacy: .public) ax_act=\(activatedAX ? 1 : 0, privacy: .public) menu_c=\(menuC, privacy: .public) menu_x=\(menuX, privacy: .public) out=\(outcomeTag, privacy: .public) chars=\(chars, privacy: .public) ro=\(roTag, privacy: .public)"
        )
    }
}
