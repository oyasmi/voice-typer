import AppKit
import ApplicationServices
import Carbon
import CoreGraphics
import Foundation

/// 选区捕获来源（度量 `sel_src`）。
enum SelectionSource: String, Equatable, Sendable {
    case accessibility = "ax"
    case clipboard = "clip"
}

/// 选区可编辑性三档置信度：
/// - `editable`：存在明确正向可编辑信号；
/// - `readOnly`：存在明确只读信号（附 `<editability>readonly</editability>`）；
/// - `uncertain`：无正向可编辑信号也无只读信号（如自绘应用 L2 捕获）。
enum EditabilityConfidence: String, Equatable, Sendable {
    case editable = "edit"
    case readOnly = "ro"
    case uncertain = "unk"
}

/// 捕获到的前台选区上下文。
struct SelectionContext: Equatable, Sendable {
    /// 保留原始缩进与换行的选中文本。
    let text: String
    let charCount: Int
    let source: SelectionSource
    let frontmostPID: pid_t?
    /// macOS L1 可用时记录的选区位置/长度，供写回前复核选区是否仍存在。
    let expectedRangeLocation: Int?
    let expectedRangeLength: Int?
    /// 选区可编辑性三档置信度。
    let editability: EditabilityConfidence

    /// 是否确认只读控件（仅用于 `<editability>` 与 HUD 只读后缀；结果去向由 `ResultDisposition.decide` 裁决）。
    var isReadOnly: Bool { editability == .readOnly }

    init(
        text: String,
        source: SelectionSource,
        frontmostPID: pid_t? = nil,
        expectedRangeLocation: Int? = nil,
        expectedRangeLength: Int? = nil,
        isReadOnly: Bool = false,
        editability: EditabilityConfidence? = nil
    ) {
        self.text = text
        self.charCount = text.count
        self.source = source
        self.frontmostPID = frontmostPID
        self.expectedRangeLocation = expectedRangeLocation
        self.expectedRangeLength = expectedRangeLength
        self.editability = editability ?? (isReadOnly ? .readOnly : .editable)
    }

    /// 折叠空白与换行并截取选区开头摘要（仅用于 HUD 瞬态展示，绝不落盘日志或度量）。
    static func hudSnippet(for text: String, maxChars: Int = 12) -> String? {
        guard maxChars > 0 else { return nil }
        var collapsed = ""
        collapsed.reserveCapacity(min(text.count, maxChars + 2))
        var pendingSpace = false
        var count = 0
        var truncated = false

        for ch in text {
            if ch.isWhitespace || ch.isNewline {
                if !collapsed.isEmpty {
                    pendingSpace = true
                }
                continue
            }
            if pendingSpace {
                if count >= maxChars {
                    truncated = true
                    break
                }
                collapsed.append(" ")
                count += 1
                pendingSpace = false
            }
            if count >= maxChars {
                truncated = true
                break
            }
            collapsed.append(ch)
            count += 1
        }
        guard !collapsed.isEmpty else { return nil }
        let trimmed = collapsed.trimmingCharacters(in: .whitespaces)
        guard !trimmed.isEmpty else { return nil }
        return truncated ? trimmed + "…" : trimmed
    }
}

/// 选区捕获结果（含 L1/L2 安全拦截与超限判定）。
enum SelectionCaptureResult: Equatable, Sendable {
    case captured(SelectionContext)
    case none
    case unavailable
    case conflict
    case whitespaceOnly
    case oversized(charCount: Int)
    case secureField
    case blockedSensitiveClipboard

    var probeOutcome: SelectionProbeOutcome {
        switch self {
        case .captured(let ctx): return .valid(charCount: ctx.charCount)
        case .none: return .none
        case .unavailable: return .unavailable
        case .conflict: return .conflict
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

/// macOS L1/L2 分级选区安全捕获服务：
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
    /// 单个 AX 元素的四态只读信号（纯逻辑可单测；区分强只读与弱只读）。
    enum ReadOnlySignal: String, Equatable, Sendable {
        case editable
        case readOnly
        /// 仅文本输入类角色（AXTextArea/AXTextField/AXComboBox）属性不可写时的弱只读信号，
        /// 对非浏览器/非终端应用可再参考菜单栏 `Cut && Paste` 裁决。
        case weakReadOnly = "weak_ro"
        case indeterminate
    }

    /// 零文本诊断日志用的可编辑性裁决依据枚举。
    enum EditabilityBasis: String, Equatable, Sendable {
        case ancestorEditable = "ancestor"
        case editableAttr = "attr"
        case role = "role"
        case settable = "settable"
        case weakMenu = "weak_menu"
        case chromiumNoFocus = "chromium_nofocus"
        case menuCut = "menu_cut"
        case unknown = "unknown"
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

    /// L2 安全复制合成事件的 `eventSourceUserData` 魔数（"VTCP"），供 `HotkeyService` 识别放行。
    nonisolated static let syntheticCopyEventUserData: Int64 = 0x5654_4350

    /// L1 AX 只读探测单次调用超时（80ms）。
    private static let l1Timeout: Float = 0.08
    /// 首次激活 Chromium/Electron AX 树后的重试次数与调度预算。
    private static let axActivationRetryCount = 3
    private static let activationRetryNanos: UInt64 = 30_000_000
    private static let activationBudgetNanos: UInt64 = 220_000_000
    /// 网页 TextMarker 与祖先爬树预算（60ms）。
    private static let webProbeBudgetNanos: UInt64 = 60_000_000
    /// 菜单栏编辑项探针单次超时（40ms）与总预算（30ms）。
    private static let menuBarElementTimeout: Float = 0.04
    private static let menuBarProbeBudgetNanos: UInt64 = 30_000_000
    /// 写回前选区存活复核超时（50ms）。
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

    /// 已知密码管理器 Bundle ID 黑名单（小写）。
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

    /// 已知 Chromium / Gecko 系浏览器 Bundle ID 集合（小写）：需按需设置 `AXEnhancedUserInterface = true` 激活网页 AX 树。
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
        "org.mozilla.firefox",
        "app.zen-browser.zen",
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
        "com.bytedance.lark",
        "com.bytedance.feishu",
        "com.hnc.discord",
        "com.linear",
        "com.figma.desktop",
        "com.anthropic.claudefordesktop",
    ]

    /// 已知无选区按 `⌘C` 会复制整行的代码编辑器 / IDE Bundle ID 集合（小写）：
    /// 在 `shared_hotkey` 下严禁自动走条件 L2 兜底，避免普通听写误复制当前行。
    nonisolated static let copyWholeLineEditorBundleIDs: Set<String> = [
        "com.microsoft.vscode",
        "com.microsoft.vscodeinsiders",
        "com.todesktop.230313mzl4w4u92", // Cursor
        "com.exafunction.windsurf",
        "dev.zed.zed",
        "md.obsidian",
        "com.sublimetext.3",
        "com.sublimetext.4",
    ]

    /// 整行复制编辑器 Bundle ID 前缀集合（小写，覆盖全部 JetBrains 与 Sublime 变体）。
    nonisolated static let copyWholeLineEditorBundlePrefixes: [String] = [
        "com.jetbrains.",
        "com.sublimetext.",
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
        let editabilityBasis: EditabilityBasis
    }

    private let focusInspector: FocusInspecting
    private let textInsertionService: TextInsertionService
    private let pasteboard: NSPasteboard
    /// 紧接同步 L1 探测后的短命快照，供同一次按键的 `shouldFallbackToClipboardInSharedMode` 与异步 L2 复用，避免重复跨进程 IPC。
    private var pendingL1Snapshot: PendingL1Snapshot?
    private var activationDeadline: UInt64?
    var activationPending: Bool { activationDeadline != nil }
    /// 已尝试过 AX 树按需激活的进程 PID 集合，防止部分不回显该属性的应用每次按键都重复 90ms 重试等待。
    private var attemptedAXActivationPIDs: Set<pid_t> = []
    /// 通用框架探测（Electron / CEF）按 PID 缓存结果，避免每次按键做文件系统访问。
    private var frameworkActivationCache: [pid_t: String?] = [:]
    /// L2 模拟复制超时/取消后短窗（150ms）守望任务，防止迟到剪贴板污染用户原剪贴板或被后续 `prepareForInsert` 误当作原剪贴板。
    private var lateCopyRestoreTask: Task<Void, Never>?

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

    nonisolated static func isCopyWholeLineEditorBundleID(_ bundleID: String?) -> Bool {
        guard let id = normalizedBundleID(bundleID) else { return false }
        if copyWholeLineEditorBundleIDs.contains(id) { return true }
        return copyWholeLineEditorBundlePrefixes.contains { id.hasPrefix($0) }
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

    /// 明确只读的 AX 角色集合：仅在无任何可编辑信号时判为只读。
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

    /// 需结合 `IsAttributeSettable` 双重确认才判弱只读的文本输入角色（非浏览器/非终端可参考菜单 `Cut && Paste`）。
    nonisolated private static let weakReadOnlyTextRoles: Set<String> = [
        kAXTextFieldRole as String,
        kAXTextAreaRole as String,
        kAXComboBoxRole as String,
    ]

    /// 需结合 `IsAttributeSettable` 双重确认即判强只读的容器角色集合（含 `AXWebArea`，防止 Edge 菜单 `Cut` 常亮误翻）。
    nonisolated private static let strongConditionalReadOnlyRoles: Set<String> = [
        "AXWebArea",
        kAXGroupRole as String,
        "AXDocument",
        kAXScrollAreaRole as String,
    ]

    /// 单个 AX 元素的四态只读分类（可脱离真实系统单测）。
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
        if weakReadOnlyTextRoles.contains(role) {
            return (isValueSettable == false && isSelectedTextSettable == false) ? .weakReadOnly : .indeterminate
        }
        if strongConditionalReadOnlyRoles.contains(role) {
            return (isValueSettable == false && isSelectedTextSettable == false) ? .readOnly : .indeterminate
        }
        return .indeterminate
    }

    /// 纯逻辑只读选区分类（兼容保留）：存在强或弱只读证据时返回 true。
    nonisolated static func classifyReadOnly(
        role: String?,
        isValueSettable: Bool?,
        isSelectedTextSettable: Bool?,
        isEditableAttribute: Bool?
    ) -> Bool {
        let signal = classifyElementReadOnlySignal(
            role: role,
            isValueSettable: isValueSettable,
            isSelectedTextSettable: isSelectedTextSettable,
            isEditableAttribute: isEditableAttribute
        )
        return signal == .readOnly || signal == .weakReadOnly
    }

    /// 融合多源信号的三档可编辑性置信度裁决：
    /// - 明确正向可编辑证据（祖先可编辑 / 元素可编辑 / 非浏览器非终端弱只读且菜单 `Cut && Paste` 均可用 / 菜单 `Cut==true`）→ `.editable`；
    /// - 明确只读证据（强只读 / 未被菜单翻盘的弱只读 / Chromium 无焦点捕获 / 菜单 `Cut==false`）→ `.readOnly`；
    /// - 其余无正向证据也无只读证据 → `.uncertain`（走安全浮卡而非盲目空粘贴）。
    nonisolated static func resolveEditabilityConfidence(
        elementSignal: ReadOnlySignal,
        ancestorHasEditable: Bool = false,
        menuState: MenuBarEditState? = nil,
        hasCapturedSelection: Bool = true,
        bundleID: String? = nil,
        hasFocusedElement: Bool = true
    ) -> (confidence: EditabilityConfidence, basis: EditabilityBasis) {
        if ancestorHasEditable {
            return (.editable, .ancestorEditable)
        }
        switch elementSignal {
        case .editable:
            return (.editable, .editableAttr)
        case .readOnly:
            return (.readOnly, .role)
        case .weakReadOnly:
            if !isChromiumBundleID(bundleID)
                && !isTerminalBundleID(bundleID)
                && menuState?.cutEnabled == true
                && menuState?.pasteEnabled == true {
                return (.editable, .weakMenu)
            }
            return (.readOnly, .settable)
        case .indeterminate:
            if hasCapturedSelection && !hasFocusedElement && isChromiumBundleID(bundleID) {
                return (.readOnly, .chromiumNoFocus)
            }
            if menuState?.cutEnabled == true {
                return (.editable, .menuCut)
            }
            if hasCapturedSelection && menuState?.cutEnabled == false {
                return (.readOnly, .menuCut)
            }
            return (.uncertain, .unknown)
        }
    }

    /// 兼容保留的二值只读便捷入口：等价于 `resolveEditabilityConfidence(...).confidence == .readOnly`。
    nonisolated static func resolveReadOnly(
        elementSignal: ReadOnlySignal,
        ancestorHasEditable: Bool = false,
        menuState: MenuBarEditState? = nil,
        hasCapturedSelection: Bool = true,
        bundleID: String? = nil,
        hasFocusedElement: Bool = true
    ) -> Bool {
        resolveEditabilityConfidence(
            elementSignal: elementSignal,
            ancestorHasEditable: ancestorHasEditable,
            menuState: menuState,
            hasCapturedSelection: hasCapturedSelection,
            bundleID: bundleID,
            hasFocusedElement: hasFocusedElement
        ).confidence == .readOnly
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
        case .captured, .oversized, .conflict, .secureField, .blockedSensitiveClipboard:
            return false
        case .none, .unavailable, .whitespaceOnly:
            break
        }
        if isPasswordManagerBundleID(bundleID)
            || isTerminalBundleID(bundleID)
            || isCopyWholeLineEditorBundleID(bundleID) {
            return false
        }
        if let copyEnabled = menuState?.copyEnabled {
            return copyEnabled
        }
        return isSharedModeClipboardFallbackBundleID(bundleID)
    }

    /// 独立热键在 L1 已确证空选区且目标属于整行复制型编辑器时跳过 L2 `⌘C`，
    /// 避免在 IDE 空光标处误复制当前行，确保可直接触发无选区生成。
    nonisolated static func shouldSkipDedicatedClipboardFallback(
        bundleID: String?,
        confirmedEmptyByAX: Bool
    ) -> Bool {
        confirmedEmptyByAX && isCopyWholeLineEditorBundleID(bundleID)
    }

    /// L2 模拟复制退出后，短窗内观察到剪贴板序列号迟到变化时是否应恢复原快照。
    nonisolated static func shouldRestoreLateCopy(
        baselineChangeCount: Int,
        currentChangeCount: Int,
        sameTarget: Bool,
        hasSensitiveTypes: Bool
    ) -> Bool {
        sameTarget && !hasSensitiveTypes && currentChangeCount != baselineChangeCount
    }

    nonisolated static func classifyCapturedText(
        _ rawText: String?,
        maxChars: Int,
        source: SelectionSource,
        frontmostPID: pid_t? = nil,
        rangeLocation: Int? = nil,
        rangeLength: Int? = nil,
        isReadOnly: Bool = false,
        editability: EditabilityConfidence? = nil
    ) -> SelectionCaptureResult {
        guard let rawText, !rawText.isEmpty else {
            return .none
        }
        if rawText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            return .whitespaceOnly
        }
        // 超限选区绝不截断，直接返回 .oversized 拒止。
        if rawText.count > maxChars {
            return .oversized(charCount: rawText.count)
        }
        return .captured(SelectionContext(
            text: rawText,
            source: source,
            frontmostPID: frontmostPID,
            expectedRangeLocation: rangeLocation,
            expectedRangeLength: rangeLength,
            isReadOnly: isReadOnly,
            editability: editability
        ))
    }

    /// 写回前选区存活与内容复核纯函数：
    /// - 仅在明确读到 Range 或当前选中文本且与捕获时不一致时返回 false；
    /// - 读不到（nil）时保守返回 true，避免跨查询不支持 AX 的应用误降级。
    nonisolated static func isVerifiedSelectionMatch(
        expectedText: String,
        expectedRangeLocation: Int?,
        expectedRangeLength: Int?,
        currentRangeLocation: Int?,
        currentRangeLength: Int?,
        currentText: String?
    ) -> Bool {
        if let currentRangeLength {
            if currentRangeLength <= 0 {
                return false
            }
            if let expectedRangeLocation, let currentRangeLocation, currentRangeLocation != expectedRangeLocation {
                return false
            }
            if let expectedRangeLength, currentRangeLength != expectedRangeLength {
                return false
            }
        }
        if let currentText {
            return currentText == expectedText
        }
        return true
    }

    // MARK: - L1 同步只读探测

    func captureSyncL1(maxChars: Int) -> SelectionCaptureResult {
        activationDeadline = nil
        return rememberProbe(runSyncL1Probe(maxChars: maxChars))
    }

    private func rememberProbe(_ snapshot: PendingL1Snapshot) -> SelectionCaptureResult {
        switch snapshot.result {
        case .captured, .oversized, .conflict, .secureField:
            pendingL1Snapshot = nil
        case .none, .unavailable, .whitespaceOnly, .blockedSensitiveClipboard:
            pendingL1Snapshot = snapshot
        }
        return snapshot.result
    }

    /// 重试只挂起当前任务。每次醒来先核对取消与前台，旧任务不得消费新一轮快照。
    func retryActivatedSelection(maxChars: Int) async -> SelectionCaptureResult {
        guard let deadline = activationDeadline, let initial = pendingL1Snapshot else { return .unavailable }
        activationDeadline = nil
        var result = initial.result
        for _ in 0..<Self.axActivationRetryCount {
            if DispatchTime.now().uptimeNanoseconds &+ Self.activationRetryNanos > deadline { break }
            do { try await Task.sleep(nanoseconds: Self.activationRetryNanos) }
            catch { return .unavailable }
            guard !Task.isCancelled,
                  NSWorkspace.shared.frontmostApplication?.processIdentifier == initial.pid else { return .conflict }
            if DispatchTime.now().uptimeNanoseconds >= deadline { break }
            result = rememberProbe(runSyncL1Probe(maxChars: maxChars, afterActivation: true))
            if pendingL1Snapshot == nil || pendingL1Snapshot?.confirmedEmptyByAX == true { break }
        }
        return result
    }

    func shouldFallbackToClipboardInSharedMode(after l1Result: SelectionCaptureResult) -> Bool {
        guard var snapshot = consumeFreshL1SnapshotIfValid(matchingCurrentFrontmost: true) else {
            return false
        }
        if snapshot.confirmedEmptyByAX
            || Self.isPasswordManagerBundleID(snapshot.bundleID)
            || Self.isTerminalBundleID(snapshot.bundleID)
            || Self.isCopyWholeLineEditorBundleID(snapshot.bundleID) {
            return false
        }
        switch l1Result {
        case .captured, .oversized, .conflict, .secureField, .blockedSensitiveClipboard:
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
                basis: nil,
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

    private func runSyncL1Probe(maxChars: Int, afterActivation: Bool = false) -> PendingL1Snapshot {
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

        let probe = Self.probeL1Once(pid: pid, bundleID: bundleID, maxChars: maxChars)
        if !probe.confirmedEmptyByAX, let pid, !attemptedAXActivationPIDs.contains(pid) {
            switch probe.result {
            case .none, .unavailable, .whitespaceOnly:
                if let attr = resolveActivationAttribute(pid: pid, bundleID: bundleID, bundleURL: frontApp?.bundleURL) {
                    if attemptedAXActivationPIDs.count > 64 { attemptedAXActivationPIDs.removeAll() }
                    attemptedAXActivationPIDs.insert(pid)
                    if Self.activateAccessibilityIfNeeded(pid: pid, attribute: attr) {
                        activationDeadline = nowNanos &+ Self.activationBudgetNanos
                    }
                }
            default: break
            }
        }

        if case .captured = probe.result {
            Self.logDiagnostic(
                phase: "l1_hit",
                bundleID: bundleID,
                role: probe.role,
                signal: probe.elementSignal,
                usedMarker: probe.usedTextMarker,
                activatedAX: afterActivation || activationDeadline != nil,
                menuState: probe.menuState,
                basis: probe.editabilityBasis,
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
        if allowClipboardFallback {
            guard !Task.isCancelled,
                  let cached = consumeFreshL1SnapshotIfValid(matchingCurrentFrontmost: true) else {
                return .unavailable
            }
            snapshot = cached
        } else {
            snapshot = runSyncL1Probe(maxChars: maxChars)
        }
        guard allowClipboardFallback else { return snapshot.result }

        switch snapshot.result {
        case .captured, .oversized, .conflict, .secureField:
            return snapshot.result
        case .none, .unavailable, .whitespaceOnly, .blockedSensitiveClipboard:
            break
        }

        if !snapshot.isSharedModeFallback,
           Self.shouldSkipDedicatedClipboardFallback(
               bundleID: snapshot.bundleID,
               confirmedEmptyByAX: snapshot.confirmedEmptyByAX
           ) {
            Self.logDiagnostic(
                phase: "l2_dedicated_skip",
                bundleID: snapshot.bundleID,
                role: snapshot.role,
                signal: snapshot.elementSignal,
                usedMarker: false,
                activatedAX: false,
                menuState: snapshot.menuState,
                basis: nil,
                result: .none
            )
            return .none
        }

        return await captureUsingClipboardFallback(
            maxChars: maxChars,
            l1Snapshot: snapshot
        )
    }

    /// 优先查静态表；未命中时按 PID 缓存探测应用包内 Electron / CEF 框架。
    private func resolveActivationAttribute(pid: pid_t, bundleID: String?, bundleURL: URL?) -> String? {
        if let staticAttr = Self.accessibilityActivationAttribute(for: bundleID) {
            return staticAttr
        }
        if let cached = frameworkActivationCache[pid] {
            return cached
        }
        if frameworkActivationCache.count > 64 {
            frameworkActivationCache.removeAll()
        }
        let detected = Self.detectFrameworkActivationAttribute(bundleURL: bundleURL)
        frameworkActivationCache[pid] = detected
        return detected
    }

    /// 检查应用包内是否包含 Electron / CEF 框架（仅在首次未命中 L1 时执行一次，按 PID 缓存）。
    nonisolated static func detectFrameworkActivationAttribute(bundleURL: URL?) -> String? {
        guard let bundleURL else { return nil }
        let frameworksDir = bundleURL.appendingPathComponent("Contents/Frameworks", isDirectory: true)
        let fm = FileManager.default
        if fm.fileExists(atPath: frameworksDir.appendingPathComponent("Electron Framework.framework").path)
            || fm.fileExists(atPath: frameworksDir.appendingPathComponent("Chromium Embedded Framework.framework").path) {
            return "AXManualAccessibility"
        }
        return nil
    }

    /// 写回前复核选区存活与内容匹配：
    /// - 仅对通过 AX L1 捕获的选区做 ≤50ms 轻量复核（不做不稳定的 `CFEqual` 身份比对）；
    /// - 可读到 Range 时要求 `location`/`length` 与捕获一致且 `length > 0`；
    /// - 可读到当前选区文本（含网页 TextMarker 路径）时要求与捕获时逐字一致；
    /// - AX 不可读或超时时保守返回 true，绝不误拦截正常改写。
    func isSelectionStillPresent(for context: SelectionContext) -> Bool {
        if let expectedPID = context.frontmostPID,
           let currentPID = NSWorkspace.shared.frontmostApplication?.processIdentifier,
           currentPID != expectedPID {
            return false
        }
        guard AXIsProcessTrusted(),
              let element = AXMessaging.focusedElement(timeout: Self.verifyAliveTimeout)
                ?? context.frontmostPID.flatMap({ Self.focusedElementOfApplication(pid: $0, timeout: Self.verifyAliveTimeout) }) else {
            return true
        }
        let deadline = DispatchTime.now().uptimeNanoseconds &+ 40_000_000
        let role = Self.axRole(of: element)
        let isWebVerifyPath = role == "AXWebArea" || context.expectedRangeLength == nil
        let initialSignal = Self.inspectReadOnlySignal(of: element)
        if initialSignal == .readOnly {
            let editableAncestor = Self.hasEditableAncestor(
                startingAt: element,
                startingRole: role,
                stopAtWebArea: true,
                deadline: deadline
            )
            // 网页 contenteditable 场景下焦点元素常为 AXWebArea/AXStaticText（自身报告只读），
            // 须继续经 TextMarker 或祖先链确认可编辑性，避免误杀合法的原地改写。
            if !editableAncestor && !isWebVerifyPath {
                return false
            }
        }

        // 复制来源也可能在等待期间恢复 AX 能力，已知选区消失时不可追加到光标。
        guard !Self.hasMultipleRanges(element) else { return false }
        let currentRange = Self.selectedRange(of: element)
        var currentText: String?

        var selectedObj: CFTypeRef?
        let textStatus = AXUIElementCopyAttributeValue(
            element,
            kAXSelectedTextAttribute as CFString,
            &selectedObj
        )
        if textStatus == .success, let str = selectedObj as? String {
            if !str.isEmpty || context.expectedRangeLength != nil {
                currentText = str
            }
        }

        // 网页 TextMarker 捕获路径（expectedRangeLength == nil）若标准属性未读到文本，再做一次短预算 TextMarker 复读。
        if currentText == nil, context.expectedRangeLength == nil {
            if let webHit = Self.extractWebTextMarkerSelection(from: element, initialRole: role, deadline: deadline) {
                if webHit.elementSignal == .readOnly && !webHit.ancestorHasEditable {
                    return false
                }
                currentText = webHit.text
            } else if initialSignal == .readOnly {
                return false
            }
        } else if initialSignal == .readOnly && isWebVerifyPath
                    && !Self.hasEditableAncestor(startingAt: element, startingRole: role, stopAtWebArea: true, deadline: deadline) {
            // 若未进入 TextMarker 且自身与祖先均不可编辑，仍拒绝原地写回。
            if role == "AXWebArea" {
                let marker = Self.copyAttribute(element, "AXSelectedTextMarkerRange")
                let (_, nodeSignal, nodeAncestorEditable) = Self.resolveWebSelectionReadOnlyContext(
                    markerOwner: element,
                    markerRange: marker,
                    fallbackElement: element,
                    deadline: deadline
                )
                if nodeSignal == .readOnly && !nodeAncestorEditable {
                    return false
                }
            } else {
                return false
            }
        }

        return Self.isVerifiedSelectionMatch(
            expectedText: context.text,
            expectedRangeLocation: context.expectedRangeLocation,
            expectedRangeLength: context.expectedRangeLength,
            currentRangeLocation: currentRange?.location,
            currentRangeLength: currentRange?.length,
            currentText: currentText
        )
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

        let initialCount = pasteboard.changeCount
        let currentTypes = (pasteboard.pasteboardItems ?? []).flatMap { $0.types.map(\.rawValue) }
        if Self.hasSensitivePasteboardTypes(currentTypes) {
            return .blockedSensitiveClipboard
        }

        guard AXIsProcessTrusted() else {
            return .unavailable
        }

        let snapshot = textInsertionService.takePasteboardSnapshot()
        let baselineChangeCount = pasteboard.changeCount
        guard !Task.isCancelled, pid != nil, pid == l1Snapshot.pid,
              pid == NSWorkspace.shared.frontmostApplication?.processIdentifier,
              initialCount == snapshot.changeCount,
              initialCount == baselineChangeCount else { return .conflict }
        if snapshot.skipRestore || snapshot.items.contains(where: { $0.dataByType.isEmpty }) {
            // 共享热键下发送 Ctrl/Cmd+C 前即发现旧剪贴板不可完整快照，退回普通听写而不阻断用户说话。
            return l1Snapshot.isSharedModeFallback ? .unavailable : .conflict
        }
        guard simulateCopy() else {
            return .unavailable
        }

        let maxPolls = l1Snapshot.isSharedModeFallback
            ? Self.l2MaxPollIterationsShared
            : Self.l2MaxPollIterationsDedicated
        for _ in 0..<maxPolls {
            if Task.isCancelled || pasteboard.changeCount != baselineChangeCount { break }
            do { try await Task.sleep(nanoseconds: Self.l2PollIntervalNanos) }
            catch { break }
        }
        let observed = pasteboard.changeCount
        var copiedText: String?
        if observed != baselineChangeCount {
            let types = (pasteboard.pasteboardItems ?? []).flatMap { $0.types.map(\.rawValue) }
            guard pid == NSWorkspace.shared.frontmostApplication?.processIdentifier,
                  !Self.hasSensitivePasteboardTypes(types), pasteboard.changeCount == observed else { return .conflict }
            if !Task.isCancelled { copiedText = pasteboard.string(forType: .string) }
            guard pid == NSWorkspace.shared.frontmostApplication?.processIdentifier,
                  textInsertionService.restorePasteboardSnapshotImmediately(snapshot, expectedCount: observed) else {
                return .conflict
            }
        } else {
            // 已发出模拟 ⌘C 但轮询超时或被取消时，在 150ms 短窗内守望迟到复制并自动恢复原剪贴板，
            // 防止随后启动的 `prepareForInsert` 将迟到选区误当作用户原剪贴板。
            scheduleLateCopyRestoreWatch(
                snapshot: snapshot,
                baselineChangeCount: baselineChangeCount,
                targetPID: pid
            )
        }
        if Task.isCancelled { return .none }

        guard let copiedText else {
            Self.logDiagnostic(
                phase: l1Snapshot.isSharedModeFallback ? "l2_shared_empty" : "l2_dedicated_empty",
                bundleID: bundleID,
                role: l1Snapshot.pid == pid ? l1Snapshot.role : nil,
                signal: l1Snapshot.pid == pid ? l1Snapshot.elementSignal : .indeterminate,
                usedMarker: false,
                activatedAX: false,
                menuState: l1Snapshot.pid == pid ? l1Snapshot.menuState : nil,
                basis: nil,
                result: .unavailable
            )
            return .unavailable
        }

        let sameProcess = l1Snapshot.pid != nil && pid == l1Snapshot.pid
        let elementSignal: ReadOnlySignal = sameProcess ? l1Snapshot.elementSignal : .indeterminate
        let ancestorEditable: Bool = sameProcess ? l1Snapshot.ancestorHasEditable : false
        let hasFocusedElement: Bool = sameProcess ? l1Snapshot.hasFocusedElement : false
        var menuState: MenuBarEditState? = sameProcess ? l1Snapshot.menuState : nil

        // 若 L1 未能确定可编辑性且尚未查过菜单栏（例如 dedicated_hotkey 或 weakReadOnly），补查一次 Edit 菜单项状态。
        let needsMenuCheck = (elementSignal == .indeterminate || elementSignal == .weakReadOnly)
            && !ancestorEditable
            && menuState == nil
        if needsMenuCheck, let pid {
            menuState = Self.inspectMenuBarEditState(pid: pid)
        }

        let (editability, basis) = Self.resolveEditabilityConfidence(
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
            editability: editability
        )
        Self.logDiagnostic(
            phase: l1Snapshot.isSharedModeFallback ? "l2_shared" : "l2_dedicated",
            bundleID: bundleID,
            role: sameProcess ? l1Snapshot.role : nil,
            signal: elementSignal,
            usedMarker: false,
            activatedAX: false,
            menuState: menuState,
            basis: basis,
            result: result
        )
        return result
    }

    private func scheduleLateCopyRestoreWatch(
        snapshot: PasteboardSnapshot,
        baselineChangeCount: Int,
        targetPID: pid_t?
    ) {
        lateCopyRestoreTask?.cancel()
        lateCopyRestoreTask = nil
        guard !snapshot.skipRestore, let targetPID else { return }
        lateCopyRestoreTask = Task { @MainActor [weak self] in
            // 最多守望 150ms（6 × 25ms）：仅处理本轮 ⌘C 迟到到达的剪贴板写入。
            for _ in 0..<6 {
                do { try await Task.sleep(nanoseconds: 25_000_000) }
                catch { return }
                guard let self, !Task.isCancelled else { return }
                let sameTarget = NSWorkspace.shared.frontmostApplication?.processIdentifier == targetPID
                if !sameTarget { return }
                let currentCount = self.pasteboard.changeCount
                if currentCount == baselineChangeCount { continue }
                let types = (self.pasteboard.pasteboardItems ?? []).flatMap { $0.types.map(\.rawValue) }
                if Self.shouldRestoreLateCopy(
                    baselineChangeCount: baselineChangeCount,
                    currentChangeCount: currentCount,
                    sameTarget: sameTarget,
                    hasSensitiveTypes: Self.hasSensitivePasteboardTypes(types)
                ) {
                    _ = self.textInsertionService.restoreLateCopySnapshotIfSafe(snapshot, expectedCount: currentCount)
                }
                return
            }
        }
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
                menuState: nil,
                editabilityBasis: .unknown
            )
        }

        let focusedRole = axRole(of: element)
        let focusedSignal = inspectReadOnlySignal(of: element)

        // 1) 标准路径：`kAXSelectedTextAttribute`
        // 先读选区长度拦截超大选区（保留 4× UTF-16 代理对/组合字符余量），避免通过 AX IPC 序列化数 MB 文本。
        let preRange = selectedRange(of: element)
        if let preRange, maxChars > 0, preRange.length > maxChars * 4 {
            return L1ElementProbe(
                result: .oversized(charCount: preRange.length),
                role: focusedRole,
                hasFocusedElement: true,
                confirmedEmptyByAX: false,
                elementSignal: focusedSignal,
                ancestorHasEditable: false,
                usedTextMarker: false,
                menuState: nil,
                editabilityBasis: .unknown
            )
        }
        var selectedObject: CFTypeRef?
        let textStatus = AXUIElementCopyAttributeValue(
            element,
            kAXSelectedTextAttribute as CFString,
            &selectedObject
        )
        if textStatus == .success, let selectedText = selectedObject as? String, !selectedText.isEmpty {
            let range = preRange ?? selectedRange(of: element)
            let ancestorEditable = focusedSignal == .editable
                ? false
                : hasEditableAncestor(
                    startingAt: element,
                    startingRole: focusedRole,
                    stopAtWebArea: true,
                    deadline: DispatchTime.now().uptimeNanoseconds &+ Self.webProbeBudgetNanos
                )
            var menuState: MenuBarEditState?
            let needsMenu = (focusedSignal == .indeterminate
                || (focusedSignal == .weakReadOnly && !isChromiumBundleID(bundleID) && !isTerminalBundleID(bundleID)))
                && !ancestorEditable
            if needsMenu, let pid {
                menuState = inspectMenuBarEditState(pid: pid)
            }
            let (editability, basis) = resolveEditabilityConfidence(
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
                editability: editability == .editable && hasMultipleRanges(element) ? .uncertain : editability
            )
            return L1ElementProbe(
                result: result,
                role: focusedRole,
                hasFocusedElement: true,
                confirmedEmptyByAX: false,
                elementSignal: focusedSignal,
                ancestorHasEditable: ancestorEditable,
                usedTextMarker: false,
                menuState: menuState,
                editabilityBasis: basis
            )
        }

        // 2) 网页跨节点 / 只读区回退：`AXSelectedTextMarkerRange` + `AXStringForTextMarkerRange`（含上溯 AXWebArea）
        let deadline = DispatchTime.now().uptimeNanoseconds &+ Self.webProbeBudgetNanos
        if let webHit = extractWebTextMarkerSelection(from: element, initialRole: focusedRole, deadline: deadline) {
            var menuState: MenuBarEditState?
            let needsMenu = (webHit.elementSignal == .indeterminate
                || (webHit.elementSignal == .weakReadOnly && !isChromiumBundleID(bundleID) && !isTerminalBundleID(bundleID)))
                && !webHit.ancestorHasEditable
            if needsMenu, let pid {
                menuState = inspectMenuBarEditState(pid: pid)
            }
            let (editability, basis) = resolveEditabilityConfidence(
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
                editability: editability == .editable && hasMultipleRanges(element) ? .uncertain : editability
            )
            return L1ElementProbe(
                result: result,
                role: webHit.resolvedRole ?? focusedRole,
                hasFocusedElement: true,
                confirmedEmptyByAX: false,
                elementSignal: webHit.elementSignal,
                ancestorHasEditable: webHit.ancestorHasEditable,
                usedTextMarker: true,
                menuState: menuState,
                editabilityBasis: basis
            )
        }

        // 焦点是明确可编辑控件或文本输入类角色（AXTextArea/AXTextField/AXComboBox）且 AX 明确返回空串（""），
        // 说明当前确实无选区，避免被 IDE/Electron 常亮的 Copy 菜单误带入 80ms L2 或触发整行复制。
        let isTextInputRole = focusedRole.map { weakReadOnlyTextRoles.contains($0) } ?? false
        let confirmedEmptyByAX = (focusedSignal == .editable || isTextInputRole)
            && textStatus == .success
            && (selectedObject as? String)?.isEmpty == true
        let rangeLength = selectedRange(of: element)?.length
        let fallbackResult = emptyProbe(rangeLength: rangeLength, confirmedEmpty: confirmedEmptyByAX)
        return L1ElementProbe(
            result: fallbackResult,
            role: focusedRole,
            hasFocusedElement: true,
            confirmedEmptyByAX: confirmedEmptyByAX,
            elementSignal: focusedSignal,
            ancestorHasEditable: false,
            usedTextMarker: false,
            menuState: nil,
            editabilityBasis: .unknown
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

            // 若宿主支持 AXLengthForTextMarkerRange 且返回 0，直接跳过高开销字符串读取。
            var lengthObj: CFTypeRef?
            if AXUIElementCopyParameterizedAttributeValue(
                target,
                "AXLengthForTextMarkerRange" as CFString,
                markerRange,
                &lengthObj
            ) == .success,
               let lengthNum = lengthObj as? NSNumber,
               lengthNum.intValue == 0 {
                continue
            }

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

        // 跳过索引 0（ Apple 菜单）；绝大多数 macOS 应用将「编辑」菜单放在索引 3，优先探测以减少 IPC。
        var probeIndices: [Int] = []
        probeIndices.reserveCapacity(max(0, barItems.count - 1))
        if barItems.count > 3 {
            probeIndices.append(3)
        }
        for index in 1..<barItems.count where index != 3 {
            probeIndices.append(index)
        }
        for index in probeIndices {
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

    private static func hasMultipleRanges(_ element: AXUIElement) -> Bool {
        let ranges = copyAttribute(element, kAXSelectedTextRangesAttribute as String) as? [Any]
        return (ranges?.count ?? 0) > 1
    }

    nonisolated static func emptyProbe(rangeLength: Int?, confirmedEmpty: Bool) -> SelectionCaptureResult {
        if let rangeLength, rangeLength > 0 { return .conflict }
        return confirmedEmpty || rangeLength == 0 ? .none : .unavailable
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
        basis: EditabilityBasis?,
        result: SelectionCaptureResult
    ) {
        let bundle = bundleID ?? "-"
        let roleTag = role ?? "-"
        let menuC = menuState?.copyEnabled.map { $0 ? "1" : "0" } ?? "-"
        let menuX = menuState?.cutEnabled.map { $0 ? "1" : "0" } ?? "-"
        let basisTag = basis?.rawValue ?? "-"
        let outcomeTag: String
        let chars: Int
        let roTag: String
        let confTag: String
        switch result {
        case .captured(let ctx):
            outcomeTag = "captured:\(ctx.source.rawValue)"
            chars = ctx.charCount
            roTag = ctx.isReadOnly ? "1" : "0"
            confTag = ctx.editability.rawValue
        case .none:
            outcomeTag = "none"; chars = 0; roTag = "-"; confTag = "-"
        case .conflict:
            outcomeTag = "conflict"; chars = 0; roTag = "-"; confTag = "-"
        case .unavailable:
            outcomeTag = "unavailable"; chars = 0; roTag = "-"; confTag = "-"
        case .whitespaceOnly:
            outcomeTag = "whitespace"; chars = 0; roTag = "-"; confTag = "-"
        case .oversized(let n):
            outcomeTag = "oversized"; chars = n; roTag = "-"; confTag = "-"
        case .secureField:
            outcomeTag = "secure"; chars = 0; roTag = "-"; confTag = "-"
        case .blockedSensitiveClipboard:
            outcomeTag = "sensitive_clip"; chars = 0; roTag = "-"; confTag = "-"
        }
        AppLog.app.notice(
            "selection phase=\(phase, privacy: .public) bundle=\(bundle, privacy: .public) role=\(roleTag, privacy: .public) sig=\(signal.rawValue, privacy: .public) marker=\(usedMarker ? 1 : 0, privacy: .public) ax_act=\(activatedAX ? 1 : 0, privacy: .public) menu_c=\(menuC, privacy: .public) menu_x=\(menuX, privacy: .public) out=\(outcomeTag, privacy: .public) chars=\(chars, privacy: .public) ro=\(roTag, privacy: .public) conf=\(confTag, privacy: .public) basis=\(basisTag, privacy: .public)"
        )
    }
}
