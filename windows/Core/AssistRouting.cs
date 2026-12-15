using VoiceTyper.Support;

namespace VoiceTyper.Core;

/// <summary>选区探测的纯逻辑结果（供 <see cref="AssistTriggerRouter"/> 决策与共享夹具校验）。</summary>
internal enum SelectionProbeKind
{
    None,
    Unavailable,
    Conflict,
    WhitespaceOnly,
    Valid,
    Oversized,
    SecureField,
    BlockedSensitiveClipboard,
    BlockedTerminal,
}

internal readonly record struct SelectionProbeOutcome(SelectionProbeKind Kind, int CharCount = 0)
{
    public static SelectionProbeOutcome None => new(SelectionProbeKind.None);
    public static SelectionProbeOutcome Unavailable => new(SelectionProbeKind.Unavailable);
    public static SelectionProbeOutcome WhitespaceOnly => new(SelectionProbeKind.WhitespaceOnly);
    public static SelectionProbeOutcome Valid(int charCount) => new(SelectionProbeKind.Valid, charCount);
    public static SelectionProbeOutcome Oversized(int charCount) => new(SelectionProbeKind.Oversized, charCount);
    public static SelectionProbeOutcome SecureField => new(SelectionProbeKind.SecureField);
    public static SelectionProbeOutcome BlockedSensitiveClipboard => new(SelectionProbeKind.BlockedSensitiveClipboard);
    public static SelectionProbeOutcome BlockedTerminal => new(SelectionProbeKind.BlockedTerminal);
}

internal enum AssistRouteKind
{
    Dictate,
    Selection,
    Generate,
    Reject,
}

internal enum AssistRejectReason
{
    None,
    SecureField,
    NoSelection,
    Conflict,
    SelectionTooLong,
    AssistNotConfigured,
    SensitiveClipboard,
    TerminalBlocked,
}

internal static class AssistRejectReasonExtensions
{
    public static string ToCode(this AssistRejectReason reason) => reason switch
    {
        AssistRejectReason.SecureField => "secure_field",
        AssistRejectReason.Conflict => "selection_conflict",
        AssistRejectReason.NoSelection => "no_selection",
        AssistRejectReason.SelectionTooLong => "selection_too_long",
        AssistRejectReason.AssistNotConfigured => "rewrite_not_configured",
        AssistRejectReason.SensitiveClipboard => "sensitive_clipboard",
        AssistRejectReason.TerminalBlocked => "terminal_blocked",
        _ => "",
    };
}

internal readonly record struct AssistRouteDecision(AssistRouteKind Kind, AssistRejectReason RejectReason = AssistRejectReason.None)
{
    public static AssistRouteDecision Dictate => new(AssistRouteKind.Dictate);
    public static AssistRouteDecision Selection => new(AssistRouteKind.Selection);
    public static AssistRouteDecision Generate => new(AssistRouteKind.Generate);
    public static AssistRouteDecision Reject(AssistRejectReason reason) => new(AssistRouteKind.Reject, reason);
}

/// <summary>改写与回复触发路由纯函数（双端共享夹具真值表）。</summary>
internal static class AssistTriggerRouter
{
    public static AssistRouteDecision Route(
        bool assistEnabled,
        AssistTrigger trigger,
        HotkeySlot slot,
        bool isSecureField,
        SelectionProbeOutcome probe,
        bool allowWithoutSelection,
        bool llmConfigured)
    {
        if (isSecureField || probe.Kind == SelectionProbeKind.SecureField)
        {
            return AssistRouteDecision.Reject(AssistRejectReason.SecureField);
        }

        if (!assistEnabled)
        {
            return slot == HotkeySlot.Dictation
                ? AssistRouteDecision.Dictate
                : AssistRouteDecision.Reject(AssistRejectReason.NoSelection);
        }

        if (slot == HotkeySlot.Dictation && trigger == AssistTrigger.DedicatedHotkey)
        {
            return AssistRouteDecision.Dictate;
        }

        if (probe.Kind == SelectionProbeKind.Conflict) return AssistRouteDecision.Reject(AssistRejectReason.Conflict);

        if (slot == HotkeySlot.Dictation)
        {
            return probe.Kind switch
            {
                SelectionProbeKind.Valid => llmConfigured
                    ? AssistRouteDecision.Selection
                    : AssistRouteDecision.Reject(AssistRejectReason.AssistNotConfigured),
                SelectionProbeKind.Oversized => AssistRouteDecision.Reject(AssistRejectReason.SelectionTooLong),
                SelectionProbeKind.SecureField => AssistRouteDecision.Reject(AssistRejectReason.SecureField),
                _ => AssistRouteDecision.Dictate,
            };
        }

        return probe.Kind switch
        {
            SelectionProbeKind.Valid => llmConfigured
                ? AssistRouteDecision.Selection
                : AssistRouteDecision.Reject(AssistRejectReason.AssistNotConfigured),
            SelectionProbeKind.Oversized => AssistRouteDecision.Reject(AssistRejectReason.SelectionTooLong),
            SelectionProbeKind.SecureField => AssistRouteDecision.Reject(AssistRejectReason.SecureField),
            SelectionProbeKind.BlockedSensitiveClipboard => AssistRouteDecision.Reject(AssistRejectReason.SensitiveClipboard),
            SelectionProbeKind.BlockedTerminal => allowWithoutSelection
                ? (llmConfigured
                    ? AssistRouteDecision.Generate
                    : AssistRouteDecision.Reject(AssistRejectReason.AssistNotConfigured))
                : AssistRouteDecision.Reject(AssistRejectReason.TerminalBlocked),
            _ => allowWithoutSelection
                ? (llmConfigured
                    ? AssistRouteDecision.Generate
                    : AssistRouteDecision.Reject(AssistRejectReason.AssistNotConfigured))
                : AssistRouteDecision.Reject(AssistRejectReason.NoSelection),
        };
    }
}
