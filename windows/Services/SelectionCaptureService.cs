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
internal sealed partial class SelectionCaptureService : ISelectionCapturing, IDisposable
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
    private const int UIA_NamePropertyId = 30005;
    private const int UIA_AutomationIdPropertyId = 30011;
    private const int UIA_ClassNamePropertyId = 30012;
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
        "warp", "rio",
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
    /// 在 <c>shared_hotkey</c> 下若 L1 落空，允许触发短预算安全 L2 探测（含微信 3.x <c>wechat</c> 与 4.x <c>weixin</c>、Microsoft Office）。
    /// </summary>
    internal static readonly HashSet<string> SharedModeClipboardFallbackProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "weixin", "wechat", "wxwork", "qq", "tim", "dingtalk", "feishu", "lark", "telegram",
        "wps", "et", "wpp", "wpspdf",
        "winword", "excel", "powerpnt", "outlook", "olk", "onenote",
        "acrobat", "acrord32", "foxitpdfreader", "foxitreader", "sumatrapdf",
        "notion", "slack", "discord", "teams", "ms-teams", "claude", "linear", "figma",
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
        bool IsSharedModeFallback = false,
        string? FocusedClassName = null,
        string? FocusedName = null,
        string? FocusedAutomationId = null);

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
        bool Multiple = false,
        string? FocusedClassName = null,
        string? FocusedName = null,
        string? FocusedAutomationId = null)
    {
        public bool HasSelectionEvidence => Conflict || !string.IsNullOrEmpty(Text);
    }

    private readonly TextInsertionService _textInsertion;
    private readonly UiaMtaWorker _uiaWorker = new();
    private readonly HashSet<uint> _attemptedActivationPids = new();
    private PendingL1Snapshot? _pendingL1Snapshot;
    private CancellationTokenSource? _lateCopyWatchCts;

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

    /// <summary>
    /// 独立热键在 L1 已确证空选区且目标属于整行复制型编辑器时跳过 L2 <c>Ctrl+C</c>，
    /// 避免在 IDE 空光标处误复制当前行，确保可直接触发无选区生成。
    /// </summary>
    internal static bool ShouldSkipDedicatedClipboardFallback(string? processName, bool confirmedEmptyByUia) =>
        confirmedEmptyByUia && IsCopyWholeLineEditorProcess(processName);

    /// <summary>
    /// 识别 IDE 内置集成终端焦点特征（如 VS Code / Cursor / Windsurf 的 xterm 面板、JetBrains JediTerm 等），
    /// 在发送 L2 <c>Ctrl+C</c> 前拦截防止误发 <c>SIGINT</c> 中断运行中命令。焦点名称仅在内存中分类，绝不落日志。
    /// </summary>
    internal static bool IsIntegratedTerminalFocus(
        string? processName,
        string? focusedAriaRole,
        string? focusedClassName,
        string? focusedName,
        string? focusedAutomationId = null)
    {
        static bool ContainsAny(string? value, params string[] needles)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            foreach (var needle in needles)
            {
                if (value.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        if (ContainsAny(focusedClassName, "xterm", "jediterm")
            || ContainsAny(focusedAriaRole, "xterm")
            || ContainsAny(focusedAutomationId, "xterm", "jediterm"))
        {
            return true;
        }

        if (!IsCopyWholeLineEditorProcess(processName)) return false;

        if (ContainsAny(focusedClassName, "terminal", "console", "conpty")
            || ContainsAny(focusedAutomationId, "terminal", "console", "conpty")
            || ContainsAny(focusedAriaRole, "terminal"))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(focusedName))
        {
            var trimmed = focusedName.Trim();
            // 排除以常见源码扩展名结尾的文件标签页（如 TerminalService.cs）。
            bool looksLikeCodeFile = trimmed.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith(".swift", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith(".py", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
            if (!looksLikeCodeFile)
            {
                if (trimmed.StartsWith("terminal", StringComparison.OrdinalIgnoreCase)
                    || trimmed.StartsWith("终端", StringComparison.Ordinal)
                    || ContainsAny(trimmed, "integrated terminal", "集成终端", "powershell", "pwsh", "command prompt", "cmd.exe", "git bash"))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static bool ShouldRestoreLateCopy(
        uint baselineSequence,
        uint currentSequence,
        bool sameTarget,
        bool isSensitive,
        bool hasPendingRestore) =>
        sameTarget && !isSensitive && !hasPendingRestore && currentSequence != baselineSequence;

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

    public Task<SelectionCaptureResult> CaptureL1Async(int maxChars, CancellationToken cancellationToken) =>
        CaptureL1Async(maxChars, allowActivationRetry: true, cancellationToken);

    public async Task<SelectionCaptureResult> CaptureL1Async(int maxChars, bool allowActivationRetry, CancellationToken cancellationToken)
    {
        _pendingL1Snapshot = null;
        var snapshot = await RunL1ProbeAsync(maxChars, allowActivationRetry, cancellationToken).ConfigureAwait(true);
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

    private async Task<PendingL1Snapshot> RunL1ProbeAsync(int maxChars, bool allowActivationRetryPolicy, CancellationToken cancellationToken)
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
        bool allowActivationRetry = allowActivationRetryPolicy
            && target.ProcessId != 0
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
            Stopwatch.GetTimestamp(),
            IsSharedModeFallback: false,
            FocusedClassName: probe.FocusedClassName,
            FocusedName: probe.FocusedName,
            FocusedAutomationId: probe.FocusedAutomationId);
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
        snapshot ??= await RunL1ProbeAsync(maxChars, allowActivationRetryPolicy: true, cancellationToken).ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();

        if (!allowClipboardFallback) return snapshot.Result;

        if (snapshot.Result.ProbeOutcome.Kind is SelectionProbeKind.Valid
            or SelectionProbeKind.Conflict
            or SelectionProbeKind.Oversized
            or SelectionProbeKind.BlockedSensitiveClipboard)
        {
            return snapshot.Result;
        }

        if (!snapshot.IsSharedModeFallback
            && ShouldSkipDedicatedClipboardFallback(snapshot.ProcessName, snapshot.ConfirmedEmptyByUia))
        {
            LogDiagnostic(
                phase: "l2_dedicated_skip",
                procName: snapshot.ProcessName,
                ctrlType: snapshot.FocusedControlTypeId,
                ariaRole: snapshot.FocusedAriaRole,
                signal: snapshot.FocusedSignal,
                pathTag: "confirmed_empty_ide",
                result: SelectionCaptureResult.None,
                elapsedMs: 0);
            return SelectionCaptureResult.None;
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
        bool sameL1Target = l1Snapshot.Target.ProcessId != 0
            && l1Snapshot.Target.ProcessId == target.ProcessId
            && l1Snapshot.Target.Window == target.Window;
        if (sameL1Target && IsIntegratedTerminalFocus(
                procName,
                l1Snapshot.FocusedAriaRole,
                l1Snapshot.FocusedClassName,
                l1Snapshot.FocusedName,
                l1Snapshot.FocusedAutomationId))
        {
            LogDiagnostic(phasePrefix + "_blocked", procName, l1Snapshot.FocusedControlTypeId, l1Snapshot.FocusedAriaRole, l1Snapshot.FocusedSignal, "integrated_terminal", SelectionCaptureResult.BlockedTerminal, 0);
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

        // 前一行已校验过第三方敏感剪贴板，这里传 false 以允许本进程自排除序列号对应的已恢复剪贴板正常快照。
        var snapshot = TextInsertionService.SnapshotClipboard(treatExclusionAsSensitive: false);
        cancellationToken.ThrowIfCancellationRequested();
        if (baselineSeq != GetClipboardSequenceNumber()
            || target != l1Snapshot.Target || target != _textInsertion.CaptureForegroundTarget())
            return SelectionCaptureResult.Conflict;
        if (snapshot.ReadFailed)
            // 共享热键下发送 Ctrl+C 前即发现旧剪贴板不可快照，退回普通听写而不阻断用户说话。
            return l1Snapshot.IsSharedModeFallback ? SelectionCaptureResult.Unavailable : SelectionCaptureResult.Conflict;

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
        bool abortedByConflict = false;
        for (int i = 0; i <= maxPolls; i++)
        {
            var sequence = GetClipboardSequenceNumber();
            if (sequence != baselineSeq)
            {
                // 宿主应用常分两步写入剪贴板（EmptyClipboard 递增一次，随后 SetClipboardData 再递增一次）：
                // 在仍无第三方进程介入、前台目标未变且尚未读到正文前，允许更新到最新序列号继续读取。
                if (observed is null || (copiedText is null && sequence != observed.Value))
                {
                    if (!CanAcceptIntermediateCopyOwner(target))
                    {
                        abortedByConflict = true;
                        break;
                    }
                    observed = sequence;
                }
                else if (sequence != observed.Value)
                {
                    abortedByConflict = true;
                    break;
                }
                if (CheckCurrentClipboardIsSensitive())
                {
                    abortedByConflict = true;
                    break;
                }
                if (GetClipboardSequenceNumber() != observed.Value)
                {
                    if (copiedText is not null)
                    {
                        abortedByConflict = true;
                        break;
                    }
                    continue;
                }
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
            // 若观察到敏感内容或第三方明确抢写，绝不回滚新剪贴板；
            // 若只是两阶段写入未完成或前台目标一致的空所有者写完，则尽力恢复原剪贴板。
            if (!abortedByConflict && CanAcceptIntermediateCopyOwner(target) && GetClipboardSequenceNumber() == version)
            {
                RestoreAndMarkSelfExcluded(snapshot);
            }
            else if (abortedByConflict)
            {
                return SelectionCaptureResult.Conflict;
            }
            else if (!CanUseCopy(target, version))
            {
                return SelectionCaptureResult.Conflict;
            }
        }
        else if (!abortedByConflict)
        {
            // 已发出模拟 Ctrl+C 但轮询超时或被取消时，在 150ms 短窗内守望迟到复制并自动恢复原剪贴板，
            // 防止随后启动的 PrepareForInsert 将迟到选区误当作用户原剪贴板。
            ScheduleLateCopyRestoreWatch(snapshot, baselineSeq, target);
        }
        if (abortedByConflict) return SelectionCaptureResult.Conflict;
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

    /// <summary>允许 OpenClipboard(NULL) 产生的空所有者或目标进程本身写入，但严格拒绝其他非空第三方进程抢写。</summary>
    private bool CanAcceptIntermediateCopyOwner(ForegroundTarget target)
    {
        if (target != _textInsertion.CaptureForegroundTarget()) return false;
        var owner = GetClipboardOwner();
        if (owner == IntPtr.Zero) return true;
        GetWindowThreadProcessId(owner, out var ownerPid);
        return ownerPid == 0 || ownerPid == target.ProcessId;
    }

    private void ScheduleLateCopyRestoreWatch(
        TextInsertionService.ClipboardSnapshot snapshot,
        uint baselineSequence,
        ForegroundTarget target)
    {
        CancelLateCopyWatch();
        if (snapshot.ReadFailed || snapshot.SkipRestore) return;
        var cts = new CancellationTokenSource();
        _lateCopyWatchCts = cts;
        _ = WatchLateCopyAsync(snapshot, baselineSequence, target, cts);
    }

    private void CancelLateCopyWatch()
    {
        if (_lateCopyWatchCts is not { } old) return;
        _lateCopyWatchCts = null;
        try { old.Cancel(); } catch { }
        old.Dispose();
    }

    private async Task WatchLateCopyAsync(
        TextInsertionService.ClipboardSnapshot snapshot,
        uint baselineSequence,
        ForegroundTarget target,
        CancellationTokenSource cts)
    {
        try
        {
            // 最多守望 150ms（6 × 25ms），仅在 UI/STA 线程检查并恢复同目标的迟到复制。
            for (int i = 0; i < 6; i++)
            {
                await Task.Delay(25, cts.Token).ConfigureAwait(true);
                bool sameTarget = _textInsertion.CaptureForegroundTarget() == target;
                if (!sameTarget) return;
                var currentSeq = GetClipboardSequenceNumber();
                if (currentSeq == baselineSequence) continue;
                bool sensitive = CheckCurrentClipboardIsSensitive();
                if (ShouldRestoreLateCopy(baselineSequence, currentSeq, sameTarget, sensitive, _textInsertion.HasPendingRestore)
                    && CanAcceptIntermediateCopyOwner(target)
                    && GetClipboardSequenceNumber() == currentSeq)
                {
                    RestoreAndMarkSelfExcluded(snapshot);
                    _textInsertion.DiscardPreparedBackup();
                }
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Debug("selection", $"迟到剪贴板恢复守望异常（忽略）: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_lateCopyWatchCts, cts))
            {
                _lateCopyWatchCts = null;
                cts.Dispose();
            }
        }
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
                var origPos = ms.Position;
                var buf = new byte[4];
                ms.Position = 0;
                try
                {
                    if (ms.Read(buf, 0, 4) == 4) return BitConverter.ToInt32(buf, 0);
                }
                finally
                {
                    if (ms.CanSeek) ms.Position = origPos;
                }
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
        CancelLateCopyWatch();
        _uiaWorker.Dispose();
    }
}
