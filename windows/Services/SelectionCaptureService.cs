using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using VoiceTyper.Core;
using VoiceTyper.Support;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.Services;

internal enum SelectionVerification { Match, Changed, Unknown }

/// <summary>选区捕获来源（度量 <c>sel_src</c>）。</summary>
internal enum SelectionSource
{
    UiAutomation,
    Clipboard,
}

internal static class SelectionSourceExtensions
{
    public static string ToMetricsTag(this SelectionSource source) => source switch
    {
        SelectionSource.UiAutomation => "uia",
        SelectionSource.Clipboard => "clip",
        _ => "-",
    };
}

/// <summary>单个 UIA 元素的三态只读信号（纯逻辑可单测，对齐 macOS <c>ReadOnlySignal</c>）。</summary>
internal enum ReadOnlySignal
{
    Editable,
    ReadOnly,
    Indeterminate,
}

/// <summary>选区可编辑性三档置信度（与 macOS <c>EditabilityConfidence</c> 对齐）。</summary>
internal enum EditabilityConfidence
{
    Editable,
    ReadOnly,
    Uncertain,
}

internal static class EditabilityConfidenceExtensions
{
    public static string ToMetricsTag(this EditabilityConfidence confidence) => confidence switch
    {
        EditabilityConfidence.Editable => "edit",
        EditabilityConfidence.ReadOnly => "ro",
        _ => "unk",
    };
}

/// <summary>零文本诊断日志用的可编辑性裁决依据。</summary>
internal enum EditabilityBasis
{
    RangeAttr,
    Enclosing,
    Focused,
    BrowserDoc,
    /// <summary>前台系统光标证明自绘应用的文本输入持有键盘焦点（无障碍树不可用时的正面证据）。</summary>
    Caret,
    Unknown,
}

internal static class EditabilityBasisExtensions
{
    public static string ToLogTag(this EditabilityBasis basis) => basis switch
    {
        EditabilityBasis.RangeAttr => "range_attr",
        EditabilityBasis.Enclosing => "enclosing",
        EditabilityBasis.Focused => "focused",
        EditabilityBasis.BrowserDoc => "browser_doc",
        EditabilityBasis.Caret => "caret",
        _ => "unknown",
    };
}

/// <summary>前台窗口所属线程的系统光标状态（零文本诊断日志 <c>caret</c>）。</summary>
internal enum ForegroundCaretState
{
    /// <summary>读不到（无前台窗口、线程已退出或无权读取）。</summary>
    NotAvailable,
    /// <summary>前台线程当前没有系统光标句柄。</summary>
    None,
    /// <summary>光标句柄仍在，但已被 <c>HideCaret</c> 隐藏。</summary>
    Hidden,
    /// <summary>光标句柄存活且处于显示状态，并归属前台窗口或其子窗口。</summary>
    Visible,
    /// <summary>光标存活，但归属前台窗口之外的其他窗口。</summary>
    OtherWindow,
}

internal static class ForegroundCaretStateExtensions
{
    public static string ToLogTag(this ForegroundCaretState state) => state switch
    {
        ForegroundCaretState.None => "none",
        ForegroundCaretState.Hidden => "hidden",
        ForegroundCaretState.Visible => "visible",
        ForegroundCaretState.OtherWindow => "other",
        _ => "-",
    };
}

/// <summary>捕获到的前台选区上下文。</summary>
internal sealed record SelectionContext
{
    public string Text { get; init; }
    public int CharCount { get; init; }
    public SelectionSource Source { get; init; }
    public ForegroundTarget Target { get; init; }
    public EditabilityConfidence Editability { get; init; }

    /// <summary>
    /// 可编辑性的裁决依据。仅系统光标确认（<see cref="EditabilityBasis.Caret"/>）的选区会在写回前
    /// 复核光标是否仍存活，其余剪贴板来源沿用读不到即放行的兼容策略。
    /// </summary>
    public EditabilityBasis? EditabilityBasis { get; init; }
    public IntPtr FocusWindow { get; init; }
    public IntPtr CaretWindow { get; init; }

    /// <summary>是否确认只读控件（仅用于拼装 <c>&lt;editability&gt;</c> 与 HUD 只读后缀；结果去向统一由 <see cref="ResultDisposition"/> 裁决）。</summary>
    public bool IsReadOnly => Editability == EditabilityConfidence.ReadOnly;

    public SelectionContext(
        string Text,
        int CharCount,
        SelectionSource Source,
        ForegroundTarget Target,
        bool IsReadOnly = false,
        EditabilityConfidence? Editability = null,
        EditabilityBasis? EditabilityBasis = null)
    {
        this.Text = Text;
        this.CharCount = CharCount;
        this.Source = Source;
        this.Target = Target;
        this.Editability = Editability ?? (IsReadOnly ? EditabilityConfidence.ReadOnly : EditabilityConfidence.Editable);
        this.EditabilityBasis = EditabilityBasis;
    }

    /// <summary>折叠空白与换行并截取选区开头摘要（仅用于 HUD 瞬态展示，绝不落盘日志或度量）。</summary>
    public static string? HudSnippet(string? text, int maxChars = 12)
    {
        if (string.IsNullOrEmpty(text) || maxChars <= 0) return null;
        var sb = new StringBuilder(Math.Min(text.Length, maxChars + 2));
        bool pendingSpace = false;
        int count = 0;
        bool truncated = false;

        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                if (count >= maxChars)
                {
                    truncated = true;
                    break;
                }
                sb.Append(' ');
                count++;
                pendingSpace = false;
            }
            if (count >= maxChars)
            {
                truncated = true;
                break;
            }
            sb.Append(c);
            count++;
        }

        if (sb.Length > 0 && char.IsHighSurrogate(sb[^1])) sb.Length--;
        if (sb.Length == 0) return null;
        var trimmed = sb.ToString().Trim();
        if (trimmed.Length == 0) return null;
        return truncated ? trimmed + "…" : trimmed;
    }
}

/// <summary>选区捕获结果（含 L1/L2 安全拦截与超限判定）。</summary>
internal sealed record SelectionCaptureResult(
    SelectionProbeOutcome ProbeOutcome,
    SelectionContext? Context = null,
    SelectionSource? Source = null)
{
    public static SelectionCaptureResult Captured(SelectionContext ctx) =>
        new(SelectionProbeOutcome.Valid(ctx.CharCount), ctx, ctx.Source);
    public static SelectionCaptureResult Conflict => new(new SelectionProbeOutcome(SelectionProbeKind.Conflict));
    public static SelectionCaptureResult None => new(SelectionProbeOutcome.None);
    public static SelectionCaptureResult Unavailable => new(SelectionProbeOutcome.Unavailable);
    public static SelectionCaptureResult WhitespaceOnly => new(SelectionProbeOutcome.WhitespaceOnly);
    public static SelectionCaptureResult Oversized(int count) => new(SelectionProbeOutcome.Oversized(count));
    public static SelectionCaptureResult BlockedSensitiveClipboard => new(SelectionProbeOutcome.BlockedSensitiveClipboard);
    public static SelectionCaptureResult BlockedTerminal => new(SelectionProbeOutcome.BlockedTerminal);
}

/// <summary>
/// Windows L1/L2 分级选区安全捕获服务：
/// <list type="bullet">
/// <item>L1：在预热后的单一长寿命 MTA 后台线程上，通过轻量原生 COM（优先 <c>CUIAutomation8</c> + 短事务超时，零 WPF）
///   依次探测焦点元素 <c>TextPattern</c>、<c>TextChildPattern.TextContainer</c>、<c>ControlViewWalker</c> 祖先上溯与浏览器
///   <c>Document</c> 子树，并对 Chromium/Electron 进程做每 PID 一次的惰性激活短重试；</item>
/// <item>L2：在 UI/STA 线程异步执行安全 <c>Ctrl+C</c> 兜底（终端/密码管理器/提权窗口拦截、自身序列号豁免的敏感剪贴板检查、
///   左右修饰键精确清场 + <c>VTCP</c> 魔数、空窗容错轮询与立即恢复）。<c>dedicated_hotkey</c> 在 L1 落空时触发（≤120ms），
///   <c>shared_hotkey</c> 仅在 UIA 未确证空选区且命中安全门控（非终端/非密码管理器/非整行复制 IDE、命中自绘应用或浏览器）时条件触发（≤80ms）；</item>
/// <item>系统光标：完全不暴露 UIA 的自绘应用（微信 4.x）在 L2 命中后，仅当前台线程存在可见的系统光标
///   （文本输入持有键盘焦点的正面证据）时判可编辑，否则保持无法确认；写回前复核光标仍存活。</item>
/// </list>
/// 不恢复输入框/密码框拦截门禁，不引入 WPF；系统光标只用于放行原地替换，绝不阻断普通听写与上屏。
/// </summary>
internal sealed class SelectionCaptureService : ISelectionCapturing, IDisposable
{
    private const int L1NormalTimeoutMs = 90;
    private const int L1ActivationTimeoutMs = 220;
    private const int L1ActivationRetries = 2;
    private const int L1ActivationRetryDelayMs = 40;
    private const int L1UiaTransactionTimeoutMs = 80;
    private const int L1VerifyTimeoutMs = 50;
    private const int L1MaxAncestorHops = 16;
    private const int L1MaxEnclosingAncestorHops = 12;
    private const int L2PollIntervalMs = 10;
    private const int L2MaxPollIterationsDedicated = 12;
    private const int L2MaxPollIterationsShared = 8;
    private const long L1SnapshotTtlMs = 300;

    // UIA Pattern / Property / Attribute / ControlType IDs
    private const int UIA_TextPatternId = 10014;
    private const int UIA_TextChildPatternId = 10029;
    private const int UIA_ControlTypePropertyId = 30003;
    private const int UIA_ValueIsReadOnlyPropertyId = 30046;
    private const int UIA_AriaRolePropertyId = 30101;
    private const int UIA_IsReadOnlyAttributeId = 40015;

    internal const int UIA_ComboBoxControlTypeId = 50003;
    internal const int UIA_EditControlTypeId = 50004;
    internal const int UIA_HyperlinkControlTypeId = 50005;
    internal const int UIA_ImageControlTypeId = 50006;
    internal const int UIA_ListItemControlTypeId = 50007;
    internal const int UIA_StatusBarControlTypeId = 50017;
    internal const int UIA_TextControlTypeId = 50020;
    internal const int UIA_TreeItemControlTypeId = 50024;
    internal const int UIA_DataItemControlTypeId = 50029;
    internal const int UIA_DocumentControlTypeId = 50030;
    internal const int UIA_WindowControlTypeId = 50032;
    internal const int UIA_HeaderItemControlTypeId = 50035;

    private const int TreeScope_Descendants = 0x4;

    /// <summary>终端进程黑名单（小写无 .exe）：向其发送 Ctrl+C 会触发 SIGINT 中断运行中进程，严格禁止。</summary>
    internal static readonly HashSet<string> TerminalProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windowsterminal", "wt", "cmd", "powershell", "pwsh", "conhost",
        "mintty", "alacritty", "wezterm-gui", "kitty", "hyper", "putty",
        "mobaxterm", "xshell", "tabby", "electerm", "conemu", "conemu64", "cmder",
    };

    /// <summary>密码管理器进程黑名单（小写无 .exe）。</summary>
    internal static readonly HashSet<string> PasswordManagerProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "1password", "bitwarden", "keepass", "keepassxc", "enpass", "dashlane", "lastpass", "roboform",
    };

    /// <summary>
    /// 已知无选区按 <c>Ctrl+C</c> 会复制整行的 IDE / 代码编辑器（小写无 .exe）：
    /// 在 <c>shared_hotkey</c> 下严禁自动走 L2 兜底，避免无选区听写时误复制当前行并错进改写模式。
    /// </summary>
    internal static readonly HashSet<string> CopyWholeLineEditorProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "code", "code - insiders", "cursor", "windsurf", "devenv", "sublime_text",
        "idea64", "pycharm64", "goland64", "webstorm64", "clion64", "rider64",
        "phpstorm64", "rubymine64", "datagrip64", "studio64", "fleet", "zed",
        "notepad++", "obsidian",
    };

    /// <summary>主流桌面浏览器进程名（小写无 .exe）：网页选区通常位于 <c>Document</c> 节点，且无选区 <c>Ctrl+C</c> 无副作用。</summary>
    internal static readonly HashSet<string> BrowserProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "msedge_beta", "msedge_dev", "msedge_canary",
        "chrome", "chromium", "brave", "vivaldi", "opera", "arc", "comet", "helium",
        "firefox", "zen", "floorp", "waterfox", "librewolf",
    };

    /// <summary>UIA 树默认惰性激活的 Chromium / Electron 进程（小写无 .exe）：每 PID 首次落空允许一次短延迟重试。</summary>
    internal static readonly HashSet<string> ChromiumLazyActivationProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "msedge_beta", "msedge_dev", "msedge_canary",
        "chrome", "chromium", "brave", "vivaldi", "opera", "arc", "comet", "helium",
        "code", "code - insiders", "cursor", "windsurf",
        "slack", "notion", "obsidian", "feishu", "lark", "discord", "linear", "figma", "claude", "teams", "ms-teams",
    };

    /// <summary>
    /// 已知不完整暴露 UIA <c>TextPattern</c> 且无选区 <c>Ctrl+C</c> 不复制整行的自绘桌面应用（小写无 .exe）：
    /// 在 <c>shared_hotkey</c> 下若 L1 落空，允许触发短预算安全 L2 探测（含微信 3.x <c>wechat</c> 与 4.x <c>weixin</c>）。
    /// </summary>
    internal static readonly HashSet<string> SharedModeClipboardFallbackProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "weixin", "wechat", "wxwork", "qq", "tim", "dingtalk", "feishu", "lark", "telegram",
        "wps", "et", "wpp", "wpspdf",
        "acrobat", "acrord32", "foxitpdfreader", "foxitreader", "sumatrapdf",
        "notion", "slack", "discord", "teams", "ms-teams",
    };

    /// <summary>
    /// 完全不暴露 UIA、改由系统光标确认输入焦点的自绘应用（小写无 .exe）：
    /// 微信 4.x 的 Qt 外壳在 UIA 与 MSAA 下只剩主窗口和渲染子窗格两个节点，L1 必然落空，
    /// 输入框与聊天消息无法凭无障碍信号区分；其文本输入持有键盘焦点时会在前台线程创建系统光标，
    /// 故仅当 L2 命中且该光标存活可见时判可编辑，否则保持无法确认。
    /// </summary>
    internal static readonly HashSet<string> CaretConfirmedEditableProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "weixin",
    };

    private static readonly HashSet<string> EditableAriaRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "textbox", "searchbox", "combobox", "spinbutton",
    };

    private static readonly HashSet<string> StaticReadOnlyAriaRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "article", "heading", "link", "img", "listitem", "note", "blockquote", "paragraph", "code",
    };

    private static readonly HashSet<int> StaticReadOnlyControlTypes = new()
    {
        UIA_TextControlTypeId,
        UIA_HyperlinkControlTypeId,
        UIA_ImageControlTypeId,
        UIA_ListItemControlTypeId,
        UIA_DataItemControlTypeId,
        UIA_TreeItemControlTypeId,
        UIA_HeaderItemControlTypeId,
        UIA_StatusBarControlTypeId,
    };

    private static readonly Lazy<uint> FormatExcludeMonitor =
        new(() => RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing"));

    private sealed record PendingL1Snapshot(
        ForegroundTarget Target,
        string ProcessName,
        SelectionCaptureResult Result,
        bool ConfirmedEmptyByUia,
        ReadOnlySignal FocusedSignal,
        bool FocusedAncestorEditable,
        int? FocusedControlTypeId,
        string? FocusedAriaRole,
        bool FromDocumentContainer,
        long CapturedAtTicks,
        bool IsSharedModeFallback = false);

    private sealed record UiaProbeResult(
        bool Ok,
        string? Text,
        EditabilityConfidence Editability,
        EditabilityBasis Basis,
        bool ConfirmedEmpty,
        ReadOnlySignal FocusedSignal,
        bool FocusedAncestorEditable,
        int? FocusedControlTypeId,
        string? FocusedAriaRole,
        bool FromDocumentContainer,
        string PathTag,
        string? FailureTag = null,
        bool Conflict = false,
        bool Multiple = false)
    {
        public bool HasSelectionEvidence => Conflict || !string.IsNullOrEmpty(Text);
    }

    private readonly TextInsertionService _textInsertion;
    private readonly UiaMtaWorker _uiaWorker = new();
    private readonly HashSet<uint> _attemptedActivationPids = new();
    private PendingL1Snapshot? _pendingL1Snapshot;

    public SelectionCaptureService(TextInsertionService textInsertion)
    {
        _textInsertion = textInsertion;
    }

    public void Warmup() => _uiaWorker.Warmup();

    // ─── 纯逻辑安全边界与分类（脱离真机可单测） ──────────────────

    internal static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return "";
        var name = processName.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }
        return name.ToLowerInvariant();
    }

    internal static bool IsTerminalProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized.Length > 0 && TerminalProcessNames.Contains(normalized);
    }

    internal static bool IsPasswordManagerProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized.Length > 0 && PasswordManagerProcessNames.Contains(normalized);
    }

    internal static bool IsBrowserProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized.Length > 0 && BrowserProcessNames.Contains(normalized);
    }

    internal static bool IsChromiumLazyActivationProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized.Length > 0 && ChromiumLazyActivationProcessNames.Contains(normalized);
    }

    internal static bool IsCopyWholeLineEditorProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized.Length > 0 && CopyWholeLineEditorProcessNames.Contains(normalized);
    }

    internal static bool IsSharedModeClipboardFallbackProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized.Length > 0 && SharedModeClipboardFallbackProcessNames.Contains(normalized);
    }

    internal static bool IsCaretConfirmedEditableProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized.Length > 0 && CaretConfirmedEditableProcessNames.Contains(normalized);
    }

    internal static bool IsSensitiveClipboard(
        bool hasMonitorExcludeFormat,
        int? canIncludeInHistoryDword,
        int? canUploadToCloudDword) =>
        hasMonitorExcludeFormat
        || canIncludeInHistoryDword == 0
        || canUploadToCloudDword == 0;

    /// <summary>
    /// 结合自身序列号豁免判断剪贴板是否含第三方敏感内容（防止本进程写回/暂存的排除标记自锁 L2）。
    /// </summary>
    internal static bool IsThirdPartySensitiveClipboard(
        bool isSelfWrittenSequence,
        bool hasMonitorExcludeFormat,
        int? canIncludeInHistoryDword,
        int? canUploadToCloudDword) =>
        !isSelfWrittenSequence
        && IsSensitiveClipboard(hasMonitorExcludeFormat, canIncludeInHistoryDword, canUploadToCloudDword);

    /// <summary>
    /// 单个 UIA 元素的三态只读分类（纯逻辑可单测）：
    /// <paramref name="valueIsReadOnlyExplicit"/> 必须来自 <c>GetCurrentPropertyValueEx(..., ignoreDefaultValue: 1)</c>，
    /// 避免不支持 <c>ValuePattern</c> 的控件被 UIA 默认值 <c>true</c> 误判成只读。
    /// </summary>
    internal static ReadOnlySignal ClassifyElementReadOnlySignal(
        bool? valueIsReadOnlyExplicit,
        int? controlTypeId,
        string? ariaRole = null,
        bool? win32EditReadOnly = null)
    {
        if (win32EditReadOnly == false) return ReadOnlySignal.Editable;
        if (win32EditReadOnly == true) return ReadOnlySignal.ReadOnly;
        if (valueIsReadOnlyExplicit == false) return ReadOnlySignal.Editable;
        if (valueIsReadOnlyExplicit == true) return ReadOnlySignal.ReadOnly;

        if (!string.IsNullOrWhiteSpace(ariaRole))
        {
            var normalizedRole = ariaRole.Trim();
            if (EditableAriaRoles.Contains(normalizedRole)) return ReadOnlySignal.Editable;
            if (StaticReadOnlyAriaRoles.Contains(normalizedRole)) return ReadOnlySignal.ReadOnly;
        }

        if (controlTypeId is UIA_EditControlTypeId or UIA_ComboBoxControlTypeId)
        {
            return ReadOnlySignal.Editable;
        }
        if (controlTypeId is int ct && StaticReadOnlyControlTypes.Contains(ct))
        {
            return ReadOnlySignal.ReadOnly;
        }
        return ReadOnlySignal.Indeterminate;
    }

    /// <summary>
    /// 融合多源信号的三档可编辑性置信度裁决：
    /// <list type="bullet">
    /// <item>存在明确正向可编辑证据 → <see cref="EditabilityConfidence.Editable"/>；</item>
    /// <item>存在明确只读证据，或浏览器进程下命中 <c>Document</c> 容器 → <see cref="EditabilityConfidence.ReadOnly"/>；</item>
    /// <item>其余无正向证据也无只读证据（含非浏览器 <c>Document</c> 或自绘应用 L2 捕获）→ <see cref="EditabilityConfidence.Uncertain"/>。</item>
    /// </list>
    /// </summary>
    internal static (EditabilityConfidence Confidence, EditabilityBasis Basis) ResolveEditabilityConfidence(
        bool? rangeIsReadOnly,
        ReadOnlySignal enclosingSignal,
        bool enclosingAncestorEditable,
        ReadOnlySignal focusedSignal,
        bool focusedAncestorEditable,
        bool fromDocumentContainer,
        int? focusedControlTypeId = null,
        bool isBrowserProcess = false)
    {
        if (rangeIsReadOnly == false) return (EditabilityConfidence.Editable, EditabilityBasis.RangeAttr);
        if (rangeIsReadOnly == true) return (EditabilityConfidence.ReadOnly, EditabilityBasis.RangeAttr);

        if (enclosingSignal == ReadOnlySignal.Editable || enclosingAncestorEditable)
            return (EditabilityConfidence.Editable, EditabilityBasis.Enclosing);
        if (enclosingSignal == ReadOnlySignal.ReadOnly)
            return (EditabilityConfidence.ReadOnly, EditabilityBasis.Enclosing);

        if (focusedSignal == ReadOnlySignal.Editable || focusedAncestorEditable)
            return (EditabilityConfidence.Editable, EditabilityBasis.Focused);
        if (focusedSignal == ReadOnlySignal.ReadOnly)
            return (EditabilityConfidence.ReadOnly, EditabilityBasis.Focused);

        // 网页 Document 选区仅限定对浏览器进程判只读，避免误伤 Word / WPS / Win11 记事本等 Document 编辑器。
        if (isBrowserProcess && (fromDocumentContainer || focusedControlTypeId == UIA_DocumentControlTypeId))
        {
            return (EditabilityConfidence.ReadOnly, EditabilityBasis.BrowserDoc);
        }

        return (EditabilityConfidence.Uncertain, EditabilityBasis.Unknown);
    }

    /// <summary>
    /// 兼容保留的二值只读便捷入口（默认按浏览器上下文以兼容旧单测；新代码应直接调 <see cref="ResolveEditabilityConfidence"/>）。
    /// </summary>
    internal static bool ResolveReadOnly(
        bool? rangeIsReadOnly,
        ReadOnlySignal enclosingSignal,
        bool enclosingAncestorEditable,
        ReadOnlySignal focusedSignal,
        bool focusedAncestorEditable,
        bool fromDocumentContainer,
        int? focusedControlTypeId = null,
        bool isBrowserProcess = true) =>
        ResolveEditabilityConfidence(
            rangeIsReadOnly,
            enclosingSignal,
            enclosingAncestorEditable,
            focusedSignal,
            focusedAncestorEditable,
            fromDocumentContainer,
            focusedControlTypeId,
            isBrowserProcess).Confidence == EditabilityConfidence.ReadOnly;

    /// <summary>
    /// 兼容保留的简化纯逻辑只读判定（供既有单测与极简调用点使用）。
    /// </summary>
    internal static bool ClassifyReadOnly(bool? rangeIsReadOnly, bool? valueIsReadOnly, int? controlTypeId)
    {
        if (rangeIsReadOnly == false || valueIsReadOnly == false) return false;
        if (rangeIsReadOnly == true || valueIsReadOnly == true) return true;
        return controlTypeId is int ct && StaticReadOnlyControlTypes.Contains(ct);
    }

    /// <summary>
    /// <c>shared_hotkey</c> 在 L1 落空时是否允许触发安全条件 L2 剪贴板探测（纯逻辑可单测）：
    /// <list type="bullet">
    /// <item>L1 已命中有效选区 / 超限 / 安全拦截，或已由明确可编辑控件确证空选区 → 不发 Ctrl+C；</item>
    /// <item>终端 / 密码管理器 / 提权窗口 / 整行复制型 IDE → 严禁自动发 Ctrl+C；</item>
    /// <item>已知无完整 UIA 的自绘桌面应用（微信/QQ/钉钉/WPS/PDF 等）或浏览器进程 → 放行短预算安全 L2。</item>
    /// </list>
    /// </summary>
    internal static bool ShouldAttemptSharedModeClipboardFallback(
        string? processName,
        SelectionCaptureResult l1Result,
        bool confirmedEmptyByUia,
        ForegroundElevation foregroundElevation = ForegroundElevation.NotElevated)
    {
        if (confirmedEmptyByUia) return false;

        if (l1Result.ProbeOutcome.Kind is SelectionProbeKind.Valid
            or SelectionProbeKind.Conflict
            or SelectionProbeKind.Oversized
            or SelectionProbeKind.SecureField
            or SelectionProbeKind.BlockedSensitiveClipboard
            or SelectionProbeKind.BlockedTerminal)
        {
            return false;
        }

        if (foregroundElevation == ForegroundElevation.Elevated) return false;
        if (IsTerminalProcess(processName) || IsPasswordManagerProcess(processName)) return false;
        if (IsCopyWholeLineEditorProcess(processName)) return false;

        return IsSharedModeClipboardFallbackProcess(processName) || IsBrowserProcess(processName);
    }

    internal static SelectionCaptureResult ClassifyCapturedText(
        string? rawText,
        int maxChars,
        SelectionSource source,
        ForegroundTarget target,
        bool isReadOnly = false,
        EditabilityConfidence? editability = null,
        EditabilityBasis? editabilityBasis = null)
    {
        if (string.IsNullOrEmpty(rawText)) return SelectionCaptureResult.None;
        if (string.IsNullOrWhiteSpace(rawText)) return SelectionCaptureResult.WhitespaceOnly;
        // 超限选区绝不截断，直接拒止。
        if (rawText.Length > maxChars) return SelectionCaptureResult.Oversized(rawText.Length);
        return SelectionCaptureResult.Captured(new SelectionContext(rawText, rawText.Length, source, target, isReadOnly, editability, editabilityBasis));
    }

    /// <summary>
    /// 系统光标状态分类（纯逻辑可单测）：仅凭句柄无法区分「已隐藏」与「显示中」，
    /// 而隐藏态不能证明文本输入仍持有键盘焦点，故三项缺一不可。
    /// </summary>
    internal static ForegroundCaretState ClassifyCaretState(bool hasCaretHandle, bool caretVisible, bool caretWithinForeground)
    {
        if (!hasCaretHandle) return ForegroundCaretState.None;
        if (!caretWithinForeground) return ForegroundCaretState.OtherWindow;
        return caretVisible ? ForegroundCaretState.Visible : ForegroundCaretState.Hidden;
    }

    /// <summary>只有前台窗口内显示中的系统光标才构成「文本输入持有键盘焦点」的正面证据。</summary>
    internal static bool IsCaretFocusEvidence(ForegroundCaretState state) => state == ForegroundCaretState.Visible;

    /// <summary>
    /// 读取前台窗口所属线程的系统光标状态（公开 Win32 契约 <c>GetGUIThreadInfo</c>，零 <c>SendMessage</c>、零密码框检测）。
    /// </summary>
    internal static ForegroundCaretState ProbeForegroundCaret(IntPtr foregroundHwnd) =>
        ProbeForegroundCaret(foregroundHwnd, out _, out _);

    private static ForegroundCaretState ProbeForegroundCaret(IntPtr foregroundHwnd, out IntPtr focus, out IntPtr caret)
    {
        focus = caret = IntPtr.Zero;
        if (foregroundHwnd == IntPtr.Zero) return ForegroundCaretState.NotAvailable;
        var threadId = GetWindowThreadProcessId(foregroundHwnd, out _);
        if (threadId == 0) return ForegroundCaretState.NotAvailable;
        var gui = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(threadId, ref gui)) return ForegroundCaretState.NotAvailable;
        focus = gui.hwndFocus;
        caret = gui.hwndCaret;
        return ClassifyCaretState(
            hasCaretHandle: gui.hwndCaret != IntPtr.Zero,
            caretVisible: (gui.flags & GUI_CARETBLINKING) != 0,
            caretWithinForeground: gui.hwndCaret == foregroundHwnd || IsChild(foregroundHwnd, gui.hwndCaret));
    }

    /// <summary>
    /// L2 剪贴板兜底命中后的三档可编辑性裁决（纯逻辑可单测）：
    /// 先按既有 UIA 弱信号裁决；仍为无法确认、且目标未切换、系统光标又证明文本输入持有焦点时升为可编辑。
    /// 明确的只读信号优先，不会被光标证据覆盖。
    /// </summary>
    internal static (EditabilityConfidence Confidence, EditabilityBasis Basis) ResolveClipboardFallbackEditability(
        bool sameTarget,
        ReadOnlySignal focusedSignal,
        bool focusedAncestorEditable,
        bool fromDocumentContainer,
        int? focusedControlTypeId,
        bool isBrowserProcess,
        bool caretFocusConfirmed)
    {
        var (confidence, basis) = sameTarget
            ? ResolveEditabilityConfidence(
                rangeIsReadOnly: null,
                enclosingSignal: ReadOnlySignal.Indeterminate,
                enclosingAncestorEditable: false,
                focusedSignal: focusedSignal,
                focusedAncestorEditable: focusedAncestorEditable,
                fromDocumentContainer: fromDocumentContainer,
                focusedControlTypeId: focusedControlTypeId,
                isBrowserProcess: isBrowserProcess)
            : (EditabilityConfidence.Uncertain, EditabilityBasis.Unknown);
        if (confidence == EditabilityConfidence.Uncertain && sameTarget && caretFocusConfirmed)
        {
            return (EditabilityConfidence.Editable, EditabilityBasis.Caret);
        }
        return (confidence, basis);
    }

    /// <summary>
    /// 系统光标确认过的剪贴板来源选区的写回前复核（纯逻辑可单测）：选区内容读不到，沿用兼容策略按未知放行；
    /// 光标已销毁或被隐藏则按「键盘焦点已离开文本输入」处理，等同选区变化，停止替换。
    /// </summary>
    internal static SelectionVerification VerifyCaretConfirmedSelection(bool caretStillVisible) =>
        caretStillVisible ? SelectionVerification.Unknown : SelectionVerification.Changed;

    internal static SelectionVerification VerifyClipboardFocus(SelectionContext context, IntPtr focus,
        IntPtr caret, ForegroundCaretState state)
    {
        if (context.FocusWindow != IntPtr.Zero && focus != IntPtr.Zero && focus != context.FocusWindow)
            return SelectionVerification.Changed;
        if (context.EditabilityBasis != EditabilityBasis.Caret) return SelectionVerification.Unknown;
        return VerifyCaretConfirmedSelection(IsCaretFocusEvidence(state)
            && (context.CaretWindow == IntPtr.Zero || context.CaretWindow == caret));
    }

    /// <summary>写回前 UIA 选区内容复核纯函数：UIA 读不到时保守放行，明确不一致时返回 false。</summary>
    internal static bool IsVerifiedSelectionMatch(string expectedText, bool probeOk, string? currentText)
    {
        return VerifyText(expectedText, probeOk, currentText) != SelectionVerification.Changed;
    }

    internal static SelectionVerification VerifyText(string expectedText, bool probeOk, string? currentText,
        EditabilityConfidence? currentEditability = null)
    {
        if (!probeOk) return SelectionVerification.Unknown;
        if (currentEditability == EditabilityConfidence.ReadOnly) return SelectionVerification.Changed;
        return string.Equals(currentText, expectedText, StringComparison.Ordinal)
            ? SelectionVerification.Match : SelectionVerification.Changed;
    }

    /// <summary>通过顶层窗口类名识别任意 Chromium / Electron 窗口（零名单通用惰性激活）。</summary>
    internal static bool IsChromiumWindowClassName(string? className) =>
        string.Equals(className, "Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase)
        || string.Equals(className, "Chrome_WidgetWin_0", StringComparison.OrdinalIgnoreCase);

    /// <summary>多段 UIA TextRange 拼接（防单词粘连与重复空行）。</summary>
    internal static void AppendRangePart(StringBuilder sb, string part, ref int remaining)
    {
        if (string.IsNullOrEmpty(part) || remaining <= 0) return;
        if (sb.Length > 0 && remaining > 0)
        {
            char last = sb[^1];
            char first = part[0];
            if (last is not ('\n' or '\r') && first is not ('\n' or '\r'))
            {
                sb.Append('\n');
                remaining--;
                if (remaining <= 0) return;
            }
        }
        int take = Math.Min(part.Length, remaining);
        sb.Append(part, 0, take);
        remaining -= take;
    }

    /// <summary>
    /// 构造 L2 安全 <c>Ctrl+C</c> 的基础按键序列（兼容保留供既有单测调用）。
    /// </summary>
    internal static (ushort Vk, bool KeyUp)[] BuildSafeCopySequence(
        bool ctrlDown,
        bool altDown,
        bool shiftDown,
        bool lWinDown,
        bool rWinDown)
    {
        var list = new List<(ushort Vk, bool KeyUp)>(8);
        if (altDown) list.Add(((ushort)VK_MENU, true));
        if (shiftDown) list.Add(((ushort)VK_SHIFT, true));
        if (lWinDown) list.Add(((ushort)VK_LWIN, true));
        if (rWinDown) list.Add(((ushort)VK_RWIN, true));
        if (!ctrlDown) list.Add(((ushort)VK_CONTROL, false));
        list.Add(((ushort)VK_C, false));
        list.Add(((ushort)VK_C, true));
        if (!ctrlDown) list.Add(((ushort)VK_CONTROL, true));
        return list.ToArray();
    }

    /// <summary>
    /// 构造精确区分左右修饰键与扩展键标志的 L2 安全 <c>Ctrl+C</c> 序列：
    /// 清场 Alt 前先注入 <see cref="VK_NOOP_MASK"/> 防止目标窗口激活菜单栏；
    /// 物理左/右 Ctrl 任一已按住时不重复按放 Ctrl（兼容默认右 Ctrl 按住热键）。
    /// </summary>
    internal static (ushort Vk, bool KeyUp, bool Extended)[] BuildSafeCopyKeySteps(
        bool lCtrlDown,
        bool rCtrlDown,
        bool lAltDown,
        bool rAltDown,
        bool lShiftDown,
        bool rShiftDown,
        bool lWinDown,
        bool rWinDown)
    {
        var list = new List<(ushort Vk, bool KeyUp, bool Extended)>(12);
        if (lAltDown || rAltDown)
        {
            // 先打一对哑键掩码，阻止随后 Alt KEYUP 触发目标窗口的菜单栏焦点跳转。
            list.Add((VK_NOOP_MASK, false, false));
            list.Add((VK_NOOP_MASK, true, false));
        }
        if (lAltDown) list.Add(((ushort)VK_LMENU, true, false));
        if (rAltDown) list.Add(((ushort)VK_RMENU, true, true));
        if (lShiftDown) list.Add(((ushort)VK_LSHIFT, true, false));
        if (rShiftDown) list.Add(((ushort)VK_RSHIFT, true, false));
        if (lWinDown) list.Add(((ushort)VK_LWIN, true, true));
        if (rWinDown) list.Add(((ushort)VK_RWIN, true, true));

        bool anyCtrlDown = lCtrlDown || rCtrlDown;
        if (!anyCtrlDown) list.Add(((ushort)VK_LCONTROL, false, false));
        list.Add(((ushort)VK_C, false, false));
        list.Add(((ushort)VK_C, true, false));
        if (!anyCtrlDown) list.Add(((ushort)VK_LCONTROL, true, false));
        return list.ToArray();
    }

    internal static bool IsWin32EditClassName(string? className)
    {
        if (string.IsNullOrWhiteSpace(className)) return false;
        return string.Equals(className, "Edit", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("RICHEDIT", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase);
    }

    // ─── L1 异步只读探测（须从 UI/STA 线程发起） ──────────────────

    public async Task<SelectionCaptureResult> CaptureL1Async(int maxChars, CancellationToken cancellationToken)
    {
        _pendingL1Snapshot = null;
        var snapshot = await RunL1ProbeAsync(maxChars, cancellationToken).ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot.Result.ProbeOutcome.Kind is SelectionProbeKind.Valid
            or SelectionProbeKind.Conflict
            or SelectionProbeKind.Oversized
            or SelectionProbeKind.BlockedSensitiveClipboard)
        {
            _pendingL1Snapshot = null;
        }
        else
        {
            _pendingL1Snapshot = snapshot;
        }
        return snapshot.Result;
    }

    public bool ShouldFallbackToClipboardInSharedMode(SelectionCaptureResult l1Result)
    {
        var snapshot = ConsumeFreshL1SnapshotIfValid(matchingCurrentFrontmost: true);
        if (snapshot is null) return false;

        var elevation = TextInsertionService.CheckForegroundWindowElevation();
        bool shouldFallback = ShouldAttemptSharedModeClipboardFallback(
            snapshot.ProcessName,
            l1Result,
            snapshot.ConfirmedEmptyByUia,
            elevation);

        if (shouldFallback)
        {
            _pendingL1Snapshot = snapshot with { IsSharedModeFallback = true };
        }
        else
        {
            LogDiagnostic(
                phase: "l1_skip_l2",
                procName: snapshot.ProcessName,
                ctrlType: snapshot.FocusedControlTypeId,
                ariaRole: snapshot.FocusedAriaRole,
                signal: snapshot.FocusedSignal,
                pathTag: snapshot.ConfirmedEmptyByUia ? "confirmed_empty" : (elevation == ForegroundElevation.Elevated ? "elevated" : "blocked"),
                result: l1Result,
                elapsedMs: 0);
        }
        return shouldFallback;
    }

    private PendingL1Snapshot? ConsumeFreshL1SnapshotIfValid(bool matchingCurrentFrontmost)
    {
        var snapshot = _pendingL1Snapshot;
        _pendingL1Snapshot = null;
        if (snapshot is null) return null;

        var ageMs = Stopwatch.GetElapsedTime(snapshot.CapturedAtTicks).TotalMilliseconds;
        if (ageMs > L1SnapshotTtlMs) return null;

        if (matchingCurrentFrontmost)
        {
            var current = _textInsertion.CaptureForegroundTarget();
            if (current.Window != snapshot.Target.Window || current.ProcessId != snapshot.Target.ProcessId)
            {
                return null;
            }
        }
        return snapshot;
    }

    private async Task<PendingL1Snapshot> RunL1ProbeAsync(int maxChars, CancellationToken cancellationToken)
    {
        var startTicks = Stopwatch.GetTimestamp();
        var target = _textInsertion.CaptureForegroundTarget();
        var procName = NormalizeProcessName(ResolveProcessName(target.ProcessId));
        if (IsPasswordManagerProcess(procName))
        {
            return new PendingL1Snapshot(
                target, procName, SelectionCaptureResult.BlockedSensitiveClipboard,
                ConfirmedEmptyByUia: false, ReadOnlySignal.Indeterminate, false, null, null, false, Stopwatch.GetTimestamp());
        }

        bool? win32EditReadOnly = TryInspectWin32FocusedEditReadOnly(target.Window);
        bool isChromiumWindow = IsChromiumLazyActivationProcess(procName)
            || IsChromiumWindowClassName(TryGetWindowClassName(target.Window));
        bool allowActivationRetry = target.ProcessId != 0
            && isChromiumWindow
            && !_attemptedActivationPids.Contains(target.ProcessId);

        int timeoutMs = allowActivationRetry ? L1ActivationTimeoutMs : L1NormalTimeoutMs;
        int retries = allowActivationRetry ? L1ActivationRetries : 0;

        var probe = await _uiaWorker.ReadSelectionAsync(
            target.Window,
            procName,
            maxChars + 1,
            timeoutMs,
            retries,
            win32EditReadOnly, cancellationToken).ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();

        if (allowActivationRetry)
        {
            if (_attemptedActivationPids.Count > 64) _attemptedActivationPids.Clear();
            _attemptedActivationPids.Add(target.ProcessId);
        }

        SelectionCaptureResult result = probe.Conflict ? SelectionCaptureResult.Conflict
            : !probe.Ok || (string.IsNullOrEmpty(probe.Text) && !probe.ConfirmedEmpty)
            ? SelectionCaptureResult.Unavailable
            : ClassifyCapturedText(probe.Text, maxChars, SelectionSource.UiAutomation, target, editability: probe.Editability);

        var elapsedMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
        LogDiagnostic(
            phase: result.ProbeOutcome.Kind == SelectionProbeKind.Valid ? "l1_hit" : "l1_miss",
            procName: procName,
            ctrlType: probe.FocusedControlTypeId,
            ariaRole: probe.FocusedAriaRole,
            signal: probe.FocusedSignal,
            pathTag: probe.FailureTag is not null ? $"{probe.PathTag}:{probe.FailureTag}" : probe.PathTag,
            basis: result.ProbeOutcome.Kind == SelectionProbeKind.Valid ? probe.Basis : null,
            result: result,
            elapsedMs: elapsedMs);

        return new PendingL1Snapshot(
            target,
            procName,
            result,
            probe.ConfirmedEmpty,
            probe.FocusedSignal,
            probe.FocusedAncestorEditable,
            probe.FocusedControlTypeId,
            probe.FocusedAriaRole,
            probe.FromDocumentContainer,
            Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// 写回前轻量复核（预算 50ms）：UIA 来源读选区内容是否一致；系统光标确认的剪贴板来源复核光标是否仍存活；
    /// 其余剪贴板来源或 UIA 不可读时明确报告未知，不冒充已核对。
    /// </summary>
    public SelectionVerification VerifySelection(SelectionContext context)
    {
        if (context.Source != SelectionSource.UiAutomation)
        {
            if (_textInsertion.CaptureForegroundTarget() != context.Target) return SelectionVerification.Changed;
            var state = ProbeForegroundCaret(context.Target.Window, out var focus, out var caret);
            return VerifyClipboardFocus(context, focus, caret, state);
        }
        var target = _textInsertion.CaptureForegroundTarget();
        if (context.Target.Window != IntPtr.Zero
            && (target.Window != context.Target.Window || target.ProcessId != context.Target.ProcessId))
        {
            return SelectionVerification.Changed;
        }
        var procName = NormalizeProcessName(ResolveProcessName(target.ProcessId));
        var probe = _uiaWorker.ReadSelectionAsync(
            target.Window,
            procName,
            Math.Max(1, context.CharCount + 2),
            L1VerifyTimeoutMs,
            activationRetries: 0,
            win32EditReadOnly: TryInspectWin32FocusedEditReadOnly(target.Window), CancellationToken.None).GetAwaiter().GetResult();
        if (probe.Multiple || probe.Conflict) return SelectionVerification.Changed;
        return VerifyText(context.Text, probe.Ok, probe.Text, probe.Editability);
    }

    // ─── L1 → L2 分级捕获（必须在 UI/STA 线程调用，全程 ConfigureAwait(true)） ──

    public async Task<SelectionCaptureResult> CaptureAsync(
        bool allowClipboardFallback,
        int maxChars,
        CancellationToken cancellationToken = default)
    {
        var snapshot = allowClipboardFallback
            ? ConsumeFreshL1SnapshotIfValid(matchingCurrentFrontmost: true)
            : null;
        // L2 只处理同一次按键的快照，失焦或过期不能改读其他窗口。
        if (allowClipboardFallback && snapshot is null) return SelectionCaptureResult.Unavailable;
        snapshot ??= await RunL1ProbeAsync(maxChars, cancellationToken).ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();

        if (!allowClipboardFallback) return snapshot.Result;

        if (snapshot.Result.ProbeOutcome.Kind is SelectionProbeKind.Valid
            or SelectionProbeKind.Conflict
            or SelectionProbeKind.Oversized
            or SelectionProbeKind.BlockedSensitiveClipboard)
        {
            return snapshot.Result;
        }

        return await CaptureUsingClipboardFallbackAsync(maxChars, snapshot, cancellationToken).ConfigureAwait(true);
    }

    private async Task<SelectionCaptureResult> CaptureUsingClipboardFallbackAsync(
        int maxChars,
        PendingL1Snapshot l1Snapshot,
        CancellationToken cancellationToken)
    {
        var startTicks = Stopwatch.GetTimestamp();
        var target = _textInsertion.CaptureForegroundTarget();
        var procName = NormalizeProcessName(ResolveProcessName(target.ProcessId));
        var phasePrefix = l1Snapshot.IsSharedModeFallback ? "l2_shared" : "l2_dedicated";

        if (IsTerminalProcess(procName))
        {
            LogDiagnostic(phasePrefix + "_blocked", procName, l1Snapshot.FocusedControlTypeId, l1Snapshot.FocusedAriaRole, l1Snapshot.FocusedSignal, "terminal", SelectionCaptureResult.BlockedTerminal, 0);
            return SelectionCaptureResult.BlockedTerminal;
        }
        if (IsPasswordManagerProcess(procName))
        {
            LogDiagnostic(phasePrefix + "_blocked", procName, l1Snapshot.FocusedControlTypeId, l1Snapshot.FocusedAriaRole, l1Snapshot.FocusedSignal, "pwdmgr", SelectionCaptureResult.BlockedSensitiveClipboard, 0);
            return SelectionCaptureResult.BlockedSensitiveClipboard;
        }
        if (TextInsertionService.CheckForegroundWindowElevation() == ForegroundElevation.Elevated)
        {
            LogDiagnostic(phasePrefix + "_blocked", procName, l1Snapshot.FocusedControlTypeId, l1Snapshot.FocusedAriaRole, l1Snapshot.FocusedSignal, "uipi_elevated", SelectionCaptureResult.Unavailable, 0);
            return SelectionCaptureResult.Unavailable;
        }

        // 先刷新挂起的剪贴板延迟恢复，避免新旧快照交错。
        _textInsertion.FlushPendingRestore();

        var baselineSeq = GetClipboardSequenceNumber();
        if (CheckCurrentClipboardIsSensitive())
        {
            LogDiagnostic(phasePrefix + "_blocked", procName, l1Snapshot.FocusedControlTypeId, l1Snapshot.FocusedAriaRole, l1Snapshot.FocusedSignal, "sensitive_clip", SelectionCaptureResult.BlockedSensitiveClipboard, 0);
            return SelectionCaptureResult.BlockedSensitiveClipboard;
        }

        var snapshot = TextInsertionService.SnapshotClipboard();
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot.ReadFailed || baselineSeq != GetClipboardSequenceNumber()
            || target != l1Snapshot.Target || target != _textInsertion.CaptureForegroundTarget())
            return SelectionCaptureResult.Conflict;

        // 系统光标反映的是按键瞬间哪个文本输入持有键盘焦点，必须在发送 Ctrl+C 之前采样。
        var caretState = ProbeForegroundCaret(target.Window, out var focusWindow, out var caretWindow);
        bool caretFocusConfirmed = IsCaretConfirmedEditableProcess(procName) && IsCaretFocusEvidence(caretState);

        if (!SendSafeCtrlC())
        {
            LogDiagnostic(phasePrefix + "_fail", procName, l1Snapshot.FocusedControlTypeId, l1Snapshot.FocusedAriaRole, l1Snapshot.FocusedSignal, "sendinput_fail", SelectionCaptureResult.Unavailable, Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds);
            return SelectionCaptureResult.Unavailable;
        }

        int maxPolls = l1Snapshot.IsSharedModeFallback ? L2MaxPollIterationsShared : L2MaxPollIterationsDedicated;
        string? copiedText = null;
        uint? observed = null;
        for (int i = 0; i <= maxPolls; i++)
        {
            var sequence = GetClipboardSequenceNumber();
            if (sequence != baselineSeq)
            {
                observed ??= sequence;
                if (!CanUseCopy(target, observed.Value) || CheckCurrentClipboardIsSensitive()
                    || GetClipboardSequenceNumber() != observed.Value) return SelectionCaptureResult.Conflict;
                if (!cancellationToken.IsCancellationRequested) copiedText = TryReadClipboardText();
                if (copiedText is not null) break;
            }
            if (i == maxPolls || cancellationToken.IsCancellationRequested) break;
            try { await Task.Delay(L2PollIntervalMs, cancellationToken).ConfigureAwait(true); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 取消后只在前台、来源和版本仍一致时恢复，不再读取正文。
            }
        }

        bool seqChanged = observed.HasValue;
        if (observed is uint version)
        {
            if (!CanUseCopy(target, version)) return SelectionCaptureResult.Conflict;
            RestoreAndMarkSelfExcluded(snapshot);
        }
        if (cancellationToken.IsCancellationRequested) return SelectionCaptureResult.None;

        bool sameTarget = l1Snapshot.Target.ProcessId != 0
            && l1Snapshot.Target.ProcessId == target.ProcessId
            && l1Snapshot.Target.Window == target.Window;

        var (editability, basis) = ResolveClipboardFallbackEditability(
            sameTarget,
            l1Snapshot.FocusedSignal,
            l1Snapshot.FocusedAncestorEditable,
            l1Snapshot.FromDocumentContainer,
            l1Snapshot.FocusedControlTypeId,
            IsBrowserProcess(procName),
            caretFocusConfirmed);

        var result = copiedText is null ? SelectionCaptureResult.Unavailable
            : ClassifyCapturedText(copiedText, maxChars, SelectionSource.Clipboard, target,
                editability: editability, editabilityBasis: basis);
        if (result.Context is { } context)
            result = result with { Context = context with { FocusWindow = focusWindow, CaretWindow = caretWindow } };
        LogDiagnostic(
            phase: result.ProbeOutcome.Kind == SelectionProbeKind.Valid ? phasePrefix + "_hit" : phasePrefix + "_empty",
            procName: procName,
            ctrlType: sameTarget ? l1Snapshot.FocusedControlTypeId : null,
            ariaRole: sameTarget ? l1Snapshot.FocusedAriaRole : null,
            signal: sameTarget ? l1Snapshot.FocusedSignal : ReadOnlySignal.Indeterminate,
            pathTag: seqChanged ? "seq_changed" : "seq_unchanged",
            basis: result.ProbeOutcome.Kind == SelectionProbeKind.Valid ? basis : null,
            result: result,
            elapsedMs: Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds,
            caret: caretState);
        return result;
    }

    // 多段或窗口级回退缺乏单一替换目标，不能继承焦点控件的写入权限。
    internal static EditabilityConfidence LimitRangeEditability(EditabilityConfidence confidence, int count, bool windowDocument) =>
        confidence == EditabilityConfidence.Editable && (count > 1 || windowDocument)
            ? EditabilityConfidence.Uncertain : confidence;

    internal static bool IsCopyCurrent(uint observed, uint current, uint targetPid, uint ownerPid, bool sameTarget) =>
        sameTarget && observed != 0 && current == observed && targetPid != 0 && ownerPid == targetPid;

    private bool CanUseCopy(ForegroundTarget target, uint version)
    {
        var owner = GetClipboardOwner();
        if (owner == IntPtr.Zero) return false;
        GetWindowThreadProcessId(owner, out var ownerPid);
        return IsCopyCurrent(version, GetClipboardSequenceNumber(), target.ProcessId, ownerPid,
            target == _textInsertion.CaptureForegroundTarget());
    }

    private void RestoreAndMarkSelfExcluded(TextInsertionService.ClipboardSnapshot snapshot)
    {
        if (TextInsertionService.RestoreClipboardSnapshotUnconditionally(snapshot, applyExclusionFormats: true))
            _textInsertion.MarkSelfExcludedClipboardSequence(GetClipboardSequenceNumber());
    }

    private static string? TryReadClipboardText()
    {
        try
        {
            return Clipboard.ContainsText(TextDataFormat.UnicodeText)
                ? Clipboard.GetText(TextDataFormat.UnicodeText)
                : (Clipboard.ContainsText() ? Clipboard.GetText() : null);
        }
        catch (ThreadStateException ex)
        {
            AppLog.Warn("selection", $"读取剪贴板线程模型异常（需 STA）: {ex.Message}");
            return null;
        }
        catch
        {
            return null;
        }
    }

    private bool CheckCurrentClipboardIsSensitive()
    {
        try
        {
            var currentSeq = GetClipboardSequenceNumber();
            bool isSelfOwned = _textInsertion.IsSelfExcludedClipboardSequence(currentSeq);
            if (isSelfOwned) return false;

            bool hasMonitorExclude = FormatExcludeMonitor.Value != 0
                && IsClipboardFormatAvailable(FormatExcludeMonitor.Value);
            int? historyFlag = TryReadClipboardDword("CanIncludeInClipboardHistory");
            int? cloudFlag = TryReadClipboardDword("CanUploadToCloudClipboard");
            return IsThirdPartySensitiveClipboard(isSelfOwned, hasMonitorExclude, historyFlag, cloudFlag);
        }
        catch (Exception ex)
        {
            AppLog.Warn("selection", $"剪贴板标记检查失败: {ex.GetType().Name}");
            return true;
        }
    }

    private static int? TryReadClipboardDword(string formatName)
    {
        try
        {
            var dataObj = Clipboard.GetDataObject();
            if (dataObj is null || !dataObj.GetDataPresent(formatName, false)) return null;
            var raw = dataObj.GetData(formatName, false);
            if (raw is MemoryStream ms && ms.Length >= 4)
            {
                var buf = new byte[4];
                ms.Position = 0;
                if (ms.Read(buf, 0, 4) == 4) return BitConverter.ToInt32(buf, 0);
            }
            else if (raw is byte[] bytes && bytes.Length >= 4)
            {
                return BitConverter.ToInt32(bytes, 0);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("selection", $"读取剪贴板保护标记失败: {ex.GetType().Name}");
            return 0;
        }
        return null;
    }

    private static bool SendSafeCtrlC()
    {
        static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

        var steps = BuildSafeCopyKeySteps(
            lCtrlDown: IsDown(VK_LCONTROL),
            rCtrlDown: IsDown(VK_RCONTROL),
            lAltDown: IsDown(VK_LMENU),
            rAltDown: IsDown(VK_RMENU),
            lShiftDown: IsDown(VK_LSHIFT),
            rShiftDown: IsDown(VK_RSHIFT),
            lWinDown: IsDown(VK_LWIN),
            rWinDown: IsDown(VK_RWIN));

        var inputs = new INPUT[steps.Length];
        for (int i = 0; i < steps.Length; i++)
        {
            var (vk, keyUp, extended) = steps[i];
            uint flags = (keyUp ? KEYEVENTF_KEYUP : 0) | (extended ? KEYEVENTF_EXTENDEDKEY : 0);
            inputs[i] = new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = vk == VK_NOOP_MASK ? (ushort)0 : (ushort)MapVirtualKeyW(vk, 0),
                        dwFlags = flags,
                        time = 0,
                        dwExtraInfo = SyntheticCopyMagic,
                    },
                },
            };
        }
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return sent == inputs.Length;
    }

    /// <summary>
    /// 轻量读取经典 Win32 Edit / RichEdit 焦点控件的 <c>ES_READONLY</c> 样式（零 SendMessage、零密码框检测）。
    /// 非经典 Edit 控件返回 null。
    /// </summary>
    private static bool? TryInspectWin32FocusedEditReadOnly(IntPtr foregroundHwnd)
    {
        if (foregroundHwnd == IntPtr.Zero) return null;
        try
        {
            var threadId = GetWindowThreadProcessId(foregroundHwnd, out _);
            if (threadId == 0) return null;
            var gui = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
            if (!GetGUIThreadInfo(threadId, ref gui) || gui.hwndFocus == IntPtr.Zero) return null;

            var buf = new char[64];
            int len = GetClassNameW(gui.hwndFocus, buf, buf.Length);
            if (len <= 0) return null;
            var className = new string(buf, 0, len);
            if (!IsWin32EditClassName(className)) return null;

            int style = GetWindowLong(gui.hwndFocus, GWL_STYLE);
            return (style & ES_READONLY) != 0;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetWindowClassName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        try
        {
            var buf = new char[64];
            int len = GetClassNameW(hwnd, buf, buf.Length);
            return len > 0 ? new string(buf, 0, len) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveProcessName(uint processId)
    {
        if (processId == 0) return null;
        try
        {
            using var proc = Process.GetProcessById((int)processId);
            return proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>严格零文本的选区探测诊断日志（只记录进程名、控件类型、只读信号、系统光标状态与耗时，绝不记录选区正文）。</summary>
    private static void LogDiagnostic(
        string phase,
        string? procName,
        int? ctrlType,
        string? ariaRole,
        ReadOnlySignal signal,
        string pathTag,
        SelectionCaptureResult result,
        double elapsedMs,
        EditabilityBasis? basis = null,
        ForegroundCaretState? caret = null)
    {
        var proc = string.IsNullOrEmpty(procName) ? "-" : procName;
        var ct = ctrlType.HasValue ? ctrlType.Value.ToString() : "-";
        var aria = string.IsNullOrWhiteSpace(ariaRole) ? "-" : ariaRole.Trim();
        var sig = signal switch
        {
            ReadOnlySignal.Editable => "edit",
            ReadOnlySignal.ReadOnly => "ro",
            _ => "unk",
        };
        var outTag = result.ProbeOutcome.Kind switch
        {
            SelectionProbeKind.Valid => $"captured:{result.Source?.ToMetricsTag() ?? "-"}",
            SelectionProbeKind.None => "none",
            SelectionProbeKind.Unavailable => "unavailable",
            SelectionProbeKind.WhitespaceOnly => "whitespace",
            SelectionProbeKind.Oversized => "oversized",
            SelectionProbeKind.BlockedSensitiveClipboard => "sensitive_clip",
            SelectionProbeKind.BlockedTerminal => "terminal",
            _ => "other",
        };
        var chars = result.ProbeOutcome.CharCount;
        var roTag = result.Context is { } ctx ? (ctx.IsReadOnly ? "1" : "0") : "-";
        var confTag = result.Context is { } ctxConf ? ctxConf.Editability.ToMetricsTag() : "-";
        var basisTag = basis is { } b ? b.ToLogTag() : "-";
        var caretTag = caret is { } c ? $" caret={c.ToLogTag()}" : "";
        AppLog.Info(
            "selection",
            $"phase={phase} proc={proc} ct={ct} aria={aria} sig={sig} path={pathTag} out={outTag} chars={chars} ro={roTag} conf={confTag} basis={basisTag}{caretTag} ms={elapsedMs:F0}");
    }

    public void Dispose()
    {
        _uiaWorker.Dispose();
    }

    // ─── 单一长寿命 MTA COM 工作线程（优先 CUIAutomation8，零 WPF，硬超时隔离） ──

    private sealed class UiaMtaWorker : IDisposable
    {
        private sealed record WorkItem(
            IntPtr ForegroundHwnd,
            string ProcessName,
            int MaxChars,
            int BudgetMs,
            long DeadlineTicks,
            int ActivationRetries,
            bool? Win32EditReadOnly,
            TaskCompletionSource<UiaProbeResult> Completion,
            CancellationToken CancellationToken);

        private readonly BlockingCollection<WorkItem> _queue = new(boundedCapacity: 2);
        private Thread? _thread;
        private readonly object _initLock = new();
        private bool _disposed;

        private static UiaProbeResult FailureResult(string failureTag) =>
            new(false, null, EditabilityConfidence.Uncertain, EditabilityBasis.Unknown, false, ReadOnlySignal.Indeterminate, false, null, null, false, "uia", failureTag);

        public void Warmup()
        {
            if (_disposed) return;
            EnsureThreadStarted();
        }

        public async Task<UiaProbeResult> ReadSelectionAsync(
            IntPtr foregroundHwnd,
            string processName,
            int maxChars,
            int timeoutMs,
            int activationRetries,
            bool? win32EditReadOnly,
            CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                return FailureResult("disposed");
            }
            EnsureThreadStarted();
            var done = new TaskCompletionSource<UiaProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            long deadlineTicks = Stopwatch.GetTimestamp() + (long)(timeoutMs * (Stopwatch.Frequency / 1000.0));
            var item = new WorkItem(foregroundHwnd, processName, maxChars, timeoutMs, deadlineTicks, activationRetries, win32EditReadOnly, done, cancellationToken);
            if (!_queue.TryAdd(item))
            {
                return FailureResult("busy");
            }
            try
            {
                // 写回前的短预算同步复核也复用此方法，完成时不能依赖 UI 消息泵。
                return await done.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return FailureResult("timeout");
            }
        }

        private void EnsureThreadStarted()
        {
            if (_thread is not null) return;
            lock (_initLock)
            {
                if (_thread is not null || _disposed) return;
                _thread = new Thread(RunLoop)
                {
                    IsBackground = true,
                    Name = "VoiceTyper.UiaSelectionWorker",
                };
                _thread.SetApartmentState(ApartmentState.MTA);
                _thread.Start();
            }
        }

        private void RunLoop()
        {
            IUIAutomation? uia = null;
            IUIAutomationTreeWalker? walker = null;
            IUIAutomationCondition? documentCondition = null;
            try
            {
                uia = CreateUiaInstance();
                if (uia is not null)
                {
                    try { walker = uia.ControlViewWalker; } catch { }
                    try { documentCondition = uia.CreatePropertyCondition(UIA_ControlTypePropertyId, UIA_DocumentControlTypeId); } catch { }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("selection", $"初始化原生 COM UIAutomation 失败: {ex.Message}");
            }

            try
            {
                foreach (var item in _queue.GetConsumingEnumerable())
                {
                    if (item.CancellationToken.IsCancellationRequested)
                    {
                        item.Completion.TrySetCanceled(item.CancellationToken);
                        continue;
                    }
                    UiaProbeResult result;
                    try
                    {
                        if (Stopwatch.GetTimestamp() >= item.DeadlineTicks)
                        {
                            result = FailureResult("expired");
                        }
                        else if (uia is null)
                        {
                            result = FailureResult("init_null");
                        }
                        else
                        {
                            result = ReadSelectionWithRetry(uia, walker, documentCondition, item);
                        }
                    }
                    catch (Exception ex)
                    {
                        result = FailureResult(ex.GetType().Name);
                    }
                    item.Completion.TrySetResult(result);
                }
            }
            finally
            {
                SafeRelease(documentCondition);
                SafeRelease(walker);
                SafeRelease(uia);
            }
        }

        private static IUIAutomation? CreateUiaInstance()
        {
            try
            {
                var uia8 = (IUIAutomation)new CUIAutomation8();
                if (uia8 is IUIAutomation2 uia2)
                {
                    try
                    {
                        uia2.SetConnectionTimeout(L1UiaTransactionTimeoutMs);
                        uia2.SetTransactionTimeout(L1UiaTransactionTimeoutMs);
                    }
                    catch
                    {
                        // 忽略不支持超时设置的旧环境
                    }
                }
                return uia8;
            }
            catch
            {
                return (IUIAutomation)new CUIAutomation();
            }
        }

        private static UiaProbeResult ReadSelectionWithRetry(
            IUIAutomation uia,
            IUIAutomationTreeWalker? walker,
            IUIAutomationCondition? documentCondition,
            WorkItem item)
        {
            var deadlineTicks = item.DeadlineTicks;
            if (GetForegroundWindow() != item.ForegroundHwnd)
                return FailureResult("focus_changed") with { Conflict = true };
            var result = ReadSelectionOnce(uia, walker, documentCondition, item.ForegroundHwnd, item.ProcessName, item.MaxChars, item.Win32EditReadOnly, deadlineTicks);

            if (item.ActivationRetries <= 0 || result.HasSelectionEvidence || result.ConfirmedEmpty)
            {
                return result;
            }

            // Chromium/Electron 首次接触 UIA 会触发渲染器异步构建 AX 树：做至多 2 次短间隔重试。
            for (int attempt = 0; attempt < item.ActivationRetries; attempt++)
            {
                var remainingMs = (deadlineTicks - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
                if (remainingMs <= L1ActivationRetryDelayMs + 10) break;

                // 取消时尽早让出唯一的 UIA 工作线程，不在超时或切窗后重新读取。
                if (item.CancellationToken.IsCancellationRequested
                    || item.CancellationToken.WaitHandle.WaitOne(L1ActivationRetryDelayMs)
                    || Stopwatch.GetTimestamp() >= deadlineTicks) break;
                if (GetForegroundWindow() != item.ForegroundHwnd)
                    return FailureResult("focus_changed") with { Conflict = true };
                var retry = ReadSelectionOnce(uia, walker, documentCondition, item.ForegroundHwnd, item.ProcessName, item.MaxChars, item.Win32EditReadOnly, deadlineTicks);
                result = retry;
                if (retry.HasSelectionEvidence || retry.ConfirmedEmpty)
                {
                    return retry with { PathTag = $"{retry.PathTag}+act{attempt + 1}" };
                }
            }

            return result;
        }

        private static UiaProbeResult ReadSelectionOnce(
            IUIAutomation uia,
            IUIAutomationTreeWalker? walker,
            IUIAutomationCondition? documentCondition,
            IntPtr foregroundHwnd,
            string processName,
            int maxChars,
            bool? win32EditReadOnly,
            long deadlineTicks)
        {
            IUIAutomationElement? focused = null;
            try
            {
                focused = uia.GetFocusedElement();
                bool isBrowser = IsBrowserProcess(processName);
                bool? valueIsReadOnly = focused is not null ? TryReadExplicitBoolProperty(focused, UIA_ValueIsReadOnlyPropertyId) : null;
                int? focusedCtrlType = focused is not null ? TryReadIntProperty(focused, UIA_ControlTypePropertyId) : null;
                string? focusedAriaRole = focused is not null ? TryReadStringProperty(focused, UIA_AriaRolePropertyId) : null;
                var focusedSignal = ClassifyElementReadOnlySignal(valueIsReadOnly, focusedCtrlType, focusedAriaRole, win32EditReadOnly);

                // 1) 直接查焦点元素自身的 TextPattern
                UiaProbeResult? directEmptyHit = null;
                if (focused is not null)
                {
                    var directHit = TryExtractSelectionFromElement(
                        focused,
                        walker,
                        maxChars,
                        focusedSignal,
                        focusedAncestorEditable: false,
                        focusedCtrlType,
                        focusedAriaRole,
                        fromDocumentContainer: focusedCtrlType == UIA_DocumentControlTypeId,
                        isBrowserProcess: isBrowser,
                        pathTag: "focused",
                        deadlineTicks);

                    if (directHit is not null)
                    {
                        if (directHit.HasSelectionEvidence) return directHit;
                        if (directHit.ConfirmedEmpty && focusedSignal == ReadOnlySignal.Editable)
                        {
                            return directHit;
                        }
                        // 焦点自身实现 TextPattern 且明确空选区：先记录，待祖先与 Document 均无选区后再确证空选区。
                        directEmptyHit = directHit;
                    }

                    // 2) TextChildPattern.TextContainer（网页/富文本内嵌子节点指向其 TextPattern 容器）
                    if (Stopwatch.GetTimestamp() < deadlineTicks)
                    {
                        var childHit = TryExtractViaTextChildContainer(
                            focused,
                            walker,
                            maxChars,
                            focusedSignal,
                            focusedCtrlType,
                            focusedAriaRole,
                            isBrowser,
                            deadlineTicks);
                        if (childHit is not null && childHit.HasSelectionEvidence)
                        {
                            return childHit;
                        }
                    }

                    // 3) 沿 ControlViewWalker 向上爬树（停在 Window）寻找实现 TextPattern 的祖先（如 Edge/Chrome Document）
                    if (walker is not null && Stopwatch.GetTimestamp() < deadlineTicks)
                    {
                        var (ancestorHit, focusedAncestorEditable) = TryExtractViaAncestors(
                            focused,
                            walker,
                            maxChars,
                            focusedSignal,
                            focusedCtrlType,
                            focusedAriaRole,
                            isBrowser,
                            deadlineTicks);
                        if (ancestorHit is not null && ancestorHit.HasSelectionEvidence)
                        {
                            return ancestorHit;
                        }

                        // 若祖先未命中，继续看第 4 步前先保留已采到的祖先可编辑信号
                        if (isBrowser
                            && documentCondition is not null
                            && foregroundHwnd != IntPtr.Zero
                            && Stopwatch.GetTimestamp() < deadlineTicks)
                        {
                            var docHit = TryExtractFromWindowDocument(
                                uia,
                                walker,
                                documentCondition,
                                foregroundHwnd,
                                maxChars,
                                focusedSignal,
                                focusedAncestorEditable,
                                focusedCtrlType,
                                focusedAriaRole,
                                deadlineTicks);
                            if (docHit is not null && docHit.HasSelectionEvidence)
                            {
                                return docHit;
                            }
                        }

                        if (directEmptyHit is not null)
                        {
                            return directEmptyHit;
                        }

                        if (ancestorHit is not null)
                        {
                            return ancestorHit;
                        }

                        var (fallbackConf, fallbackBasis) = ResolveEditabilityConfidence(
                            null, ReadOnlySignal.Indeterminate, false, focusedSignal, focusedAncestorEditable,
                            focusedCtrlType == UIA_DocumentControlTypeId, focusedCtrlType, isBrowser);
                        return new UiaProbeResult(
                            Ok: false,
                            Text: null,
                            Editability: fallbackConf,
                            Basis: fallbackBasis,
                            ConfirmedEmpty: false,
                            FocusedSignal: focusedSignal,
                            FocusedAncestorEditable: focusedAncestorEditable,
                            FocusedControlTypeId: focusedCtrlType,
                            FocusedAriaRole: focusedAriaRole,
                            FromDocumentContainer: focusedCtrlType == UIA_DocumentControlTypeId,
                            PathTag: "focused",
                            FailureTag: "no_text_pattern");
                    }
                }

                // 4) 焦点元素为空（或无 walker）时，对浏览器从前台窗口找 Document
                if (isBrowser
                    && documentCondition is not null
                    && foregroundHwnd != IntPtr.Zero
                    && Stopwatch.GetTimestamp() < deadlineTicks)
                {
                    var docHit = TryExtractFromWindowDocument(
                        uia,
                        walker,
                        documentCondition,
                        foregroundHwnd,
                        maxChars,
                        focusedSignal,
                        focusedAncestorEditable: false,
                        focusedCtrlType,
                        focusedAriaRole,
                        deadlineTicks);
                    if (docHit is not null && docHit.HasSelectionEvidence)
                    {
                        return docHit;
                    }
                }

                if (directEmptyHit is not null)
                {
                    return directEmptyHit;
                }

                var (endConf, endBasis) = ResolveEditabilityConfidence(
                    null, ReadOnlySignal.Indeterminate, false, focusedSignal, false,
                    focusedCtrlType == UIA_DocumentControlTypeId, focusedCtrlType, isBrowser);
                return new UiaProbeResult(
                    Ok: false,
                    Text: null,
                    Editability: endConf,
                    Basis: endBasis,
                    ConfirmedEmpty: false,
                    FocusedSignal: focusedSignal,
                    FocusedAncestorEditable: false,
                    FocusedControlTypeId: focusedCtrlType,
                    FocusedAriaRole: focusedAriaRole,
                    FromDocumentContainer: focusedCtrlType == UIA_DocumentControlTypeId,
                    PathTag: focused is null ? "no_focus" : "focused",
                    FailureTag: focused is null ? "focused_null" : "no_text_pattern");
            }
            catch (COMException ex)
            {
                return FailureResult($"com_0x{ex.HResult:X8}");
            }
            finally
            {
                SafeRelease(focused);
            }
        }

        private static UiaProbeResult? TryExtractViaTextChildContainer(
            IUIAutomationElement focused,
            IUIAutomationTreeWalker? walker,
            int maxChars,
            ReadOnlySignal focusedSignal,
            int? focusedCtrlType,
            string? focusedAriaRole,
            bool isBrowserProcess,
            long deadlineTicks)
        {
            object? rawChildPattern = null;
            IUIAutomationElement? container = null;
            try
            {
                rawChildPattern = focused.GetCurrentPattern(UIA_TextChildPatternId);
                if (rawChildPattern is not IUIAutomationTextChildPattern textChild) return null;

                container = textChild.TextContainer;
                if (container is null || ReferenceEquals(container, focused)) return null;

                int? containerType = TryReadIntProperty(container, UIA_ControlTypePropertyId);
                return TryExtractSelectionFromElement(
                    container,
                    walker,
                    maxChars,
                    focusedSignal,
                    focusedAncestorEditable: false,
                    focusedCtrlType,
                    focusedAriaRole,
                    fromDocumentContainer: containerType == UIA_DocumentControlTypeId,
                    isBrowserProcess: isBrowserProcess,
                    pathTag: "text_child",
                    deadlineTicks);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (container is not null && !ReferenceEquals(container, focused)) SafeRelease(container);
                SafeRelease(rawChildPattern);
            }
        }

        private static (UiaProbeResult? Hit, bool FocusedAncestorEditable) TryExtractViaAncestors(
            IUIAutomationElement focused,
            IUIAutomationTreeWalker walker,
            int maxChars,
            ReadOnlySignal focusedSignal,
            int? focusedCtrlType,
            string? focusedAriaRole,
            bool isBrowserProcess,
            long deadlineTicks)
        {
            bool ancestorEditable = false;
            bool passedDocument = focusedCtrlType == UIA_DocumentControlTypeId;
            IUIAutomationElement current = focused;
            UiaProbeResult? emptyResult = null;

            for (int hop = 0; hop < L1MaxAncestorHops && Stopwatch.GetTimestamp() < deadlineTicks; hop++)
            {
                IUIAutomationElement? parent = null;
                try
                {
                    parent = walker.GetParentElement(current);
                }
                catch
                {
                    break;
                }

                if (!ReferenceEquals(current, focused)) SafeRelease(current);
                if (parent is null) return (emptyResult, ancestorEditable);
                current = parent;

                int? ct = TryReadIntProperty(current, UIA_ControlTypePropertyId);
                if (ct == UIA_WindowControlTypeId)
                {
                    SafeRelease(current);
                    return (emptyResult, ancestorEditable);
                }

                if (!passedDocument && ct != UIA_DocumentControlTypeId)
                {
                    bool? valRo = TryReadExplicitBoolProperty(current, UIA_ValueIsReadOnlyPropertyId);
                    string? aria = TryReadStringProperty(current, UIA_AriaRolePropertyId);
                    if (ClassifyElementReadOnlySignal(valRo, ct, aria) == ReadOnlySignal.Editable)
                    {
                        ancestorEditable = true;
                    }
                }

                bool isDoc = ct == UIA_DocumentControlTypeId;
                var hit = TryExtractSelectionFromElement(
                    current,
                    walker,
                    maxChars,
                    focusedSignal,
                    ancestorEditable,
                    focusedCtrlType,
                    focusedAriaRole,
                    fromDocumentContainer: isDoc,
                    isBrowserProcess: isBrowserProcess,
                    pathTag: isDoc ? "ancestor_doc" : "ancestor",
                    deadlineTicks);

                if (hit is not null)
                {
                    if (hit.HasSelectionEvidence)
                    {
                        SafeRelease(current);
                        return (hit, ancestorEditable);
                    }
                    emptyResult ??= hit;
                }

                if (isDoc) passedDocument = true;
            }

            if (!ReferenceEquals(current, focused)) SafeRelease(current);
            return (emptyResult, ancestorEditable);
        }

        private static UiaProbeResult? TryExtractFromWindowDocument(
            IUIAutomation uia,
            IUIAutomationTreeWalker? walker,
            IUIAutomationCondition documentCondition,
            IntPtr foregroundHwnd,
            int maxChars,
            ReadOnlySignal focusedSignal,
            bool focusedAncestorEditable,
            int? focusedCtrlType,
            string? focusedAriaRole,
            long deadlineTicks)
        {
            IUIAutomationElement? windowEl = null;
            IUIAutomationElement? docEl = null;
            try
            {
                windowEl = uia.ElementFromHandle(foregroundHwnd);
                if (windowEl is null || Stopwatch.GetTimestamp() >= deadlineTicks) return null;

                docEl = windowEl.FindFirst(TreeScope_Descendants, documentCondition);
                if (docEl is null || Stopwatch.GetTimestamp() >= deadlineTicks) return null;

                var result = TryExtractSelectionFromElement(
                    docEl,
                    walker,
                    maxChars,
                    focusedSignal,
                    focusedAncestorEditable,
                    focusedCtrlType,
                    focusedAriaRole,
                    fromDocumentContainer: true,
                    isBrowserProcess: true,
                    pathTag: "win_doc",
                    deadlineTicks);
                // 焦点输入框与窗口内首个文档没有可证明的归属关系。
                if (result is { HasSelectionEvidence: true }
                    && (focusedSignal == ReadOnlySignal.Editable || focusedAncestorEditable))
                    return result with { Text = null, Conflict = true };
                return result;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (docEl is not null && !ReferenceEquals(docEl, windowEl)) SafeRelease(docEl);
                SafeRelease(windowEl);
            }
        }

        private static UiaProbeResult? TryExtractSelectionFromElement(
            IUIAutomationElement providerElement,
            IUIAutomationTreeWalker? walker,
            int maxChars,
            ReadOnlySignal focusedSignal,
            bool focusedAncestorEditable,
            int? focusedCtrlType,
            string? focusedAriaRole,
            bool fromDocumentContainer,
            bool isBrowserProcess,
            string pathTag,
            long deadlineTicks)
        {
            object? rawPattern = null;
            IUIAutomationTextRangeArray? ranges = null;
            try
            {
                rawPattern = providerElement.GetCurrentPattern(UIA_TextPatternId);
                if (rawPattern is not IUIAutomationTextPattern textPattern) return null;

                ranges = textPattern.GetSelection();
                // 空集合没有插入点证据。只有同一范围首尾重合才可确认空选区。
                if (ranges is null || ranges.Length <= 0) return null;
                int count = ranges.Length;
                bool missingText = false;
                bool degenerate = false;

                var sb = new StringBuilder();
                int remaining = maxChars;
                bool? rangeIsReadOnly = null;
                ReadOnlySignal enclosingSignal = ReadOnlySignal.Indeterminate;
                bool enclosingAncestorEditable = false;
                bool inspectedEnclosing = false;

                for (int i = 0; i < count && remaining > 0; i++)
                {
                    IUIAutomationTextRange? range = null;
                    try
                    {
                        range = ranges.GetElement(i);
                        if (range is null) return null;

                        var part = range.GetText(remaining);
                        if (string.IsNullOrEmpty(part))
                        {
                            // UIA 的 Start 和 End 端点分别为 0、1。
                            if (range.CompareEndpoints(0, range, 1) == 0) degenerate = true;
                            else missingText = true;
                            continue;
                        }

                        AppendRangePart(sb, part, ref remaining);

                        if (rangeIsReadOnly is null)
                        {
                            rangeIsReadOnly = TryReadBoolTextAttribute(range, UIA_IsReadOnlyAttributeId);
                        }
                        if (rangeIsReadOnly is null && !inspectedEnclosing && Stopwatch.GetTimestamp() < deadlineTicks)
                        {
                            inspectedEnclosing = true;
                            (enclosingSignal, enclosingAncestorEditable) = InspectRangeEnclosingReadOnly(range, walker, deadlineTicks);
                        }
                    }
                    finally
                    {
                        SafeRelease(range);
                    }
                }

                var text = sb.ToString();
                var (editability, basis) = text.Length > 0
                    ? ResolveEditabilityConfidence(
                        rangeIsReadOnly,
                        enclosingSignal,
                        enclosingAncestorEditable,
                        focusedSignal,
                        focusedAncestorEditable,
                        fromDocumentContainer,
                        focusedCtrlType,
                        isBrowserProcess)
                    : (EditabilityConfidence.Uncertain, EditabilityBasis.Unknown);

                return new UiaProbeResult(
                    Ok: true,
                    Text: text,
                    Editability: LimitRangeEditability(editability, count, pathTag == "win_doc"),
                    Basis: basis,
                    ConfirmedEmpty: degenerate && text.Length == 0 && !missingText,
                    FocusedSignal: focusedSignal,
                    FocusedAncestorEditable: focusedAncestorEditable,
                    FocusedControlTypeId: focusedCtrlType,
                    FocusedAriaRole: focusedAriaRole,
                    FromDocumentContainer: fromDocumentContainer,
                    PathTag: pathTag,
                    Conflict: missingText,
                    Multiple: count > 1);
            }
            catch
            {
                return null;
            }
            finally
            {
                SafeRelease(ranges);
                SafeRelease(rawPattern);
            }
        }

        /// <summary>
        /// 定位选区最内层包裹元素并向上检查至 <c>Document</c>/<c>Window</c>（严禁越界爬入浏览器外壳），
        /// 对齐 macOS <c>resolveWebSelectionReadOnlyContext</c> 与 <c>hasEditableAncestor(stopAtWebArea: true)</c>。
        /// </summary>
        private static (ReadOnlySignal EnclosingSignal, bool AncestorEditable) InspectRangeEnclosingReadOnly(
            IUIAutomationTextRange range,
            IUIAutomationTreeWalker? walker,
            long deadlineTicks)
        {
            IUIAutomationElement? enclosing = null;
            try
            {
                enclosing = range.GetEnclosingElement();
                if (enclosing is null) return (ReadOnlySignal.Indeterminate, false);

                bool? valRo = TryReadExplicitBoolProperty(enclosing, UIA_ValueIsReadOnlyPropertyId);
                int? ct = TryReadIntProperty(enclosing, UIA_ControlTypePropertyId);
                string? aria = TryReadStringProperty(enclosing, UIA_AriaRolePropertyId);
                var signal = ClassifyElementReadOnlySignal(valRo, ct, aria);

                if (signal == ReadOnlySignal.Editable) return (signal, false);
                if (walker is null || ct is UIA_DocumentControlTypeId or UIA_WindowControlTypeId)
                {
                    return (signal, false);
                }

                IUIAutomationElement current = enclosing;
                for (int hop = 0; hop < L1MaxEnclosingAncestorHops && Stopwatch.GetTimestamp() < deadlineTicks; hop++)
                {
                    IUIAutomationElement? parent = null;
                    try { parent = walker.GetParentElement(current); }
                    catch { break; }

                    if (!ReferenceEquals(current, enclosing)) SafeRelease(current);
                    if (parent is null) return (signal, false);
                    current = parent;

                    int? pct = TryReadIntProperty(current, UIA_ControlTypePropertyId);
                    if (pct is UIA_DocumentControlTypeId or UIA_WindowControlTypeId)
                    {
                        SafeRelease(current);
                        return (signal, false);
                    }

                    bool? pValRo = TryReadExplicitBoolProperty(current, UIA_ValueIsReadOnlyPropertyId);
                    string? pAria = TryReadStringProperty(current, UIA_AriaRolePropertyId);
                    if (ClassifyElementReadOnlySignal(pValRo, pct, pAria) == ReadOnlySignal.Editable)
                    {
                        SafeRelease(current);
                        return (signal, true);
                    }
                }
                if (!ReferenceEquals(current, enclosing)) SafeRelease(current);
                return (signal, false);
            }
            catch
            {
                return (ReadOnlySignal.Indeterminate, false);
            }
            finally
            {
                SafeRelease(enclosing);
            }
        }

        /// <summary>
        /// 使用 <c>GetCurrentPropertyValueEx(..., ignoreDefaultValue: 1)</c> 读取显式布尔属性：
        /// 控件不支持该属性时 UIA 返回 <c>ReservedNotSupportedValue</c>（COM 对象，非 bool），从而安全映射为 <c>null</c>，
        /// 彻底避免 <c>UIA_ValueIsReadOnlyPropertyId</c> 在无 ValuePattern 时默认返回 <c>true</c> 的陷阱。
        /// </summary>
        private static bool? TryReadExplicitBoolProperty(IUIAutomationElement element, int propertyId)
        {
            object? value = null;
            try
            {
                value = element.GetCurrentPropertyValueEx(propertyId, ignoreDefaultValue: 1);
                return value is bool b ? b : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                SafeRelease(value);
            }
        }

        private static int? TryReadIntProperty(IUIAutomationElement element, int propertyId)
        {
            object? value = null;
            try
            {
                value = element.GetCurrentPropertyValue(propertyId);
                return value is int i ? i : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                SafeRelease(value);
            }
        }

        private static string? TryReadStringProperty(IUIAutomationElement element, int propertyId)
        {
            object? value = null;
            try
            {
                value = element.GetCurrentPropertyValueEx(propertyId, ignoreDefaultValue: 1);
                return value is string s && !string.IsNullOrWhiteSpace(s) ? s : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                SafeRelease(value);
            }
        }

        private static bool? TryReadBoolTextAttribute(IUIAutomationTextRange range, int attributeId)
        {
            object? value = null;
            try
            {
                value = range.GetAttributeValue(attributeId);
                return value is bool b ? b : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                SafeRelease(value);
            }
        }

        private static void SafeRelease(object? comObject)
        {
            if (comObject is not null && Marshal.IsComObject(comObject))
            {
                try { Marshal.ReleaseComObject(comObject); } catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _queue.CompleteAdding();
        }
    }

    // ─── 最小原生 COM UIAutomation 声明（严格对齐 UIAutomationClient.h vtable 顺序） ──

    [ComImport, Guid("E22AD333-B25F-460C-83D0-0581107395C9")]
    private class CUIAutomation8 { }

    [ComImport, Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E")]
    private class CUIAutomation { }

    [ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCondition { }

    [ComImport, Guid("4042C624-389C-4AFC-A630-9DF854A541FC")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTreeWalker
    {
        IUIAutomationElement? GetParentElement(IUIAutomationElement element);
    }

    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        void _Slot0_CompareElements();
        void _Slot1_CompareRuntimeIds();
        void _Slot2_GetRootElement();
        IUIAutomationElement? ElementFromHandle(IntPtr hwnd);
        void _Slot4_ElementFromPoint();
        IUIAutomationElement? GetFocusedElement();
        void _Slot6_GetRootElementBuildCache();
        void _Slot7_ElementFromHandleBuildCache();
        void _Slot8_ElementFromPointBuildCache();
        void _Slot9_GetFocusedElementBuildCache();
        void _Slot10_CreateTreeWalker();
        IUIAutomationTreeWalker? ControlViewWalker { get; }
        void _Slot12_ContentViewWalker();
        void _Slot13_RawViewWalker();
        void _Slot14_RawViewCondition();
        void _Slot15_ControlViewCondition();
        void _Slot16_ContentViewCondition();
        void _Slot17_CreateCacheRequest();
        void _Slot18_CreateTrueCondition();
        void _Slot19_CreateFalseCondition();
        IUIAutomationCondition? CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value);
    }

    /// <summary>
    /// <c>IUIAutomation2</c>（继承自 <c>IUIAutomation</c> 的 55 个方法：vtable 索引 3..57，扩展属性位于 58..63）。
    /// </summary>
    [ComImport, Guid("34723AFF-0C9D-49D0-9896-7AB52DF8CD8A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation2
    {
        void _Base00(); void _Base01(); void _Base02(); void _Base03(); void _Base04();
        void _Base05(); void _Base06(); void _Base07(); void _Base08(); void _Base09();
        void _Base10(); void _Base11(); void _Base12(); void _Base13(); void _Base14();
        void _Base15(); void _Base16(); void _Base17(); void _Base18(); void _Base19();
        void _Base20(); void _Base21(); void _Base22(); void _Base23(); void _Base24();
        void _Base25(); void _Base26(); void _Base27(); void _Base28(); void _Base29();
        void _Base30(); void _Base31(); void _Base32(); void _Base33(); void _Base34();
        void _Base35(); void _Base36(); void _Base37(); void _Base38(); void _Base39();
        void _Base40(); void _Base41(); void _Base42(); void _Base43(); void _Base44();
        void _Base45(); void _Base46(); void _Base47(); void _Base48(); void _Base49();
        void _Base50(); void _Base51(); void _Base52(); void _Base53(); void _Base54();
        int GetAutoSetFocus();
        void SetAutoSetFocus(int autoSetFocus);
        uint GetConnectionTimeout();
        void SetConnectionTimeout(uint timeout);
        uint GetTransactionTimeout();
        void SetTransactionTimeout(uint timeout);
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void _Slot0_SetFocus();
        void _Slot1_GetRuntimeId();
        IUIAutomationElement? FindFirst(int scope, IUIAutomationCondition condition);
        void _Slot3_FindAll();
        void _Slot4_FindFirstBuildCache();
        void _Slot5_FindAllBuildCache();
        void _Slot6_BuildUpdatedCache();
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetCurrentPropertyValue(int propertyId);
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue);
        void _Slot9_GetCachedPropertyValue();
        void _Slot10_GetCachedPropertyValueEx();
        void _Slot11_GetCurrentPatternAs();
        void _Slot12_GetCachedPatternAs();
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object? GetCurrentPattern(int patternId);
    }

    [ComImport, Guid("32EBA289-3583-42C9-9C59-3B6D9A1E9B6A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTextPattern
    {
        void _Slot0_RangeFromPoint();
        void _Slot1_RangeFromChild();
        IUIAutomationTextRangeArray? GetSelection();
    }

    [ComImport, Guid("6552B038-AE05-40C8-ABFD-AA08352AAB86")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTextChildPattern
    {
        IUIAutomationElement? TextContainer { get; }
        IUIAutomationTextRange? TextRange { get; }
    }

    [ComImport, Guid("CE4AE76A-E717-4C98-81EA-47371D028EB6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTextRangeArray
    {
        int Length { get; }
        IUIAutomationTextRange? GetElement(int index);
    }

    [ComImport, Guid("A543CC6A-F4AE-494B-8239-C814481187A8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTextRange
    {
        void _Slot0_Clone();
        void _Slot1_Compare();
        int CompareEndpoints(int sourceEndpoint, IUIAutomationTextRange target, int targetEndpoint);
        void _Slot3_ExpandToEnclosingUnit();
        void _Slot4_FindAttribute();
        void _Slot5_FindText();
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetAttributeValue(int attributeId);
        void _Slot7_GetBoundingRectangles();
        IUIAutomationElement? GetEnclosingElement();
        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetText(int maxLength);
    }
}
