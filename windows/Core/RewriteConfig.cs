using System;
using System.Collections.Generic;
using VoiceTyper.Llm;
using VoiceTyper.Support;
using YamlDotNet.Serialization;

namespace VoiceTyper.Core;

/// <summary>全局热键槽位（RW-6 / RW-D11）：同一时刻至多只有一个槽位处于活跃会话。</summary>
internal enum HotkeySlot
{
    Dictation,
    Rewrite,
}

/// <summary>改写模式的触发方式（RW-D2）。</summary>
internal enum RewriteTriggerMode
{
    SharedHotkey,
    DedicatedHotkey,
}

internal static class RewriteTriggerModeExtensions
{
    public static string ToYamlValue(this RewriteTriggerMode mode) => mode switch
    {
        RewriteTriggerMode.DedicatedHotkey => "dedicated_hotkey",
        _ => "shared_hotkey",
    };

    public static RewriteTriggerMode Parse(string? raw, bool warnUnknown = false)
    {
        var normalized = (raw ?? "").Trim().ToLowerInvariant();
        if (normalized.Length == 0 || normalized == "shared_hotkey") return RewriteTriggerMode.SharedHotkey;
        if (normalized == "dedicated_hotkey") return RewriteTriggerMode.DedicatedHotkey;
        if (warnUnknown)
        {
            AppLog.Warn("config", $"配置字段 rewrite.trigger 未知({raw})，已回落 shared_hotkey");
        }
        return RewriteTriggerMode.SharedHotkey;
    }
}

/// <summary>改写模式的 LLM 来源档位（RW-D5）。</summary>
internal enum RewriteLlmSource
{
    ReuseCorrection,
    SameProviderModel,
    Custom,
}

internal static class RewriteLlmSourceExtensions
{
    public static string ToYamlValue(this RewriteLlmSource source) => source switch
    {
        RewriteLlmSource.SameProviderModel => "same_provider_model",
        RewriteLlmSource.Custom => "custom",
        _ => "reuse_correction",
    };

    public static RewriteLlmSource Parse(string? raw, bool warnUnknown = false)
    {
        var normalized = (raw ?? "").Trim().ToLowerInvariant();
        if (normalized.Length == 0 || normalized == "reuse_correction") return RewriteLlmSource.ReuseCorrection;
        if (normalized == "same_provider_model") return RewriteLlmSource.SameProviderModel;
        if (normalized == "custom") return RewriteLlmSource.Custom;
        if (warnUnknown)
        {
            AppLog.Warn("config", $"配置字段 rewrite.llm_source 未知({raw})，已回落 reuse_correction");
        }
        return RewriteLlmSource.ReuseCorrection;
    }
}

/// <summary>改写专属 LLM 参数配置（RW-2）。API Key 独立存于 DPAPI 槽 <c>rewrite_llm_api_key.dat</c>。</summary>
internal sealed class RewriteLlmConfig
{
    [YamlMember(Alias = "base_url")]
    public string BaseUrl { get; set; } = "";

    [YamlMember(Alias = "model")]
    public string Model { get; set; } = "";

    [YamlMember(Alias = "temperature")]
    public double Temperature { get; set; } = 0.3;

    [YamlMember(Alias = "max_tokens")]
    public int MaxTokens { get; set; } = 2048;

    [YamlMember(Alias = "timeout")]
    public double Timeout { get; set; } = 20.0;

    /// <summary>独立 SSE 流式预览开关，不与 <c>llm.stream</c> 耦合。</summary>
    [YamlMember(Alias = "stream")]
    public bool Stream { get; set; } = false;

    /// <summary>是否允许推理模型开启思考（RW-D7）：false 发送 thinking:disabled，true 省略该字段。</summary>
    [YamlMember(Alias = "allow_thinking")]
    public bool AllowThinking { get; set; } = false;

    public RewriteLlmConfig Clone() => new()
    {
        BaseUrl = BaseUrl ?? "",
        Model = Model ?? "",
        Temperature = Temperature,
        MaxTokens = MaxTokens,
        Timeout = Timeout,
        Stream = Stream,
        AllowThinking = AllowThinking,
    };

    public bool ValueEquals(RewriteLlmConfig? other)
    {
        if (other is null) return false;
        return string.Equals(BaseUrl ?? "", other.BaseUrl ?? "", StringComparison.Ordinal)
            && string.Equals(Model ?? "", other.Model ?? "", StringComparison.Ordinal)
            && Math.Abs(Temperature - other.Temperature) < 1e-9
            && MaxTokens == other.MaxTokens
            && Math.Abs(Timeout - other.Timeout) < 1e-9
            && Stream == other.Stream
            && AllowThinking == other.AllowThinking;
    }
}

/// <summary>「选中文本 + 语音指令改写」模式配置段（RW-2 / RW-D1）。</summary>
internal sealed class RewriteConfig
{
    public const int DefaultMaxSelectionChars = 8000;

    /// <summary>Windows 默认专属改写热键：<c>Ctrl + Alt + Space</c>（RW-D11）。</summary>
    public static HotkeyConfig CreateDefaultHotkey(HotkeyMode mode = HotkeyMode.Hold) => new()
    {
        Modifiers = new List<string> { "ctrl", "alt" },
        Key = "space",
        ModeValue = mode,
    };

    [YamlMember(Alias = "enabled")]
    public bool Enabled { get; set; } = false;

    [YamlMember(Alias = "trigger")]
    public string Trigger { get; set; } = "shared_hotkey";

    [YamlIgnore]
    public RewriteTriggerMode TriggerValue
    {
        get => RewriteTriggerModeExtensions.Parse(Trigger);
        set => Trigger = value.ToYamlValue();
    }

    [YamlMember(Alias = "allow_without_selection")]
    public bool AllowWithoutSelection { get; set; } = false;

    [YamlMember(Alias = "max_selection_chars")]
    public int MaxSelectionChars { get; set; } = DefaultMaxSelectionChars;

    [YamlMember(Alias = "hotkey")]
    public HotkeyConfig Hotkey { get; set; } = CreateDefaultHotkey();

    [YamlMember(Alias = "llm_source")]
    public string LlmSource { get; set; } = "reuse_correction";

    [YamlIgnore]
    public RewriteLlmSource LlmSourceValue
    {
        get => RewriteLlmSourceExtensions.Parse(LlmSource);
        set => LlmSource = value.ToYamlValue();
    }

    [YamlMember(Alias = "llm")]
    public RewriteLlmConfig Llm { get; set; } = new();

    public RewriteConfig Clone() => new()
    {
        Enabled = Enabled,
        Trigger = Trigger ?? "shared_hotkey",
        AllowWithoutSelection = AllowWithoutSelection,
        MaxSelectionChars = MaxSelectionChars,
        Hotkey = (Hotkey ?? CreateDefaultHotkey()).Clone(),
        LlmSource = LlmSource ?? "reuse_correction",
        Llm = (Llm ?? new RewriteLlmConfig()).Clone(),
    };

    public bool ValueEquals(RewriteConfig? other)
    {
        if (other is null) return false;
        return Enabled == other.Enabled
            && TriggerValue == other.TriggerValue
            && AllowWithoutSelection == other.AllowWithoutSelection
            && MaxSelectionChars == other.MaxSelectionChars
            && HotkeyEquals(Hotkey, other.Hotkey)
            && LlmSourceValue == other.LlmSourceValue
            && (Llm ?? new RewriteLlmConfig()).ValueEquals(other.Llm ?? new RewriteLlmConfig());
    }

    private static bool HotkeyEquals(HotkeyConfig? a, HotkeyConfig? b)
    {
        a ??= CreateDefaultHotkey();
        b ??= CreateDefaultHotkey();
        return a.ConflictsWith(b) && a.ModeValue == b.ModeValue;
    }
}

/// <summary>经三档解析后的最终改写 LLM 配置（RW-2 / RW-D5）。</summary>
internal sealed record ResolvedLlmConfig(
    Uri ChatCompletionsUrl,
    string BaseUrl,
    string ApiKey,
    string Model,
    double Temperature,
    int MaxTokens,
    double Timeout,
    bool Stream,
    bool AllowThinking,
    RewriteLlmSource Source);

internal enum RewriteConfigIssueKind
{
    None,
    MissingBaseUrl,
    InvalidBaseUrl,
    MissingModel,
    MissingApiKey,
}

internal readonly record struct RewriteResolveResult(
    ResolvedLlmConfig? Config,
    RewriteConfigIssueKind Issue,
    string? DetailMessage = null)
{
    public bool IsOk => Config is not null && Issue == RewriteConfigIssueKind.None;

    public string IssueCode => Issue switch
    {
        RewriteConfigIssueKind.MissingBaseUrl => "missing_base_url",
        RewriteConfigIssueKind.InvalidBaseUrl => "invalid_base_url",
        RewriteConfigIssueKind.MissingModel => "missing_model",
        RewriteConfigIssueKind.MissingApiKey => "missing_api_key",
        _ => "",
    };
}

/// <summary>三档改写 LLM 配置解析器（纯函数，双端共享夹具校验，绝不检查 <c>correction.Enabled</c>）。</summary>
internal static class RewriteLlmResolver
{
    public static RewriteResolveResult Resolve(
        LlmConfig correction,
        string correctionKey,
        RewriteConfig rewrite,
        string rewriteKey)
    {
        var source = rewrite.LlmSourceValue;
        var rewriteLlm = rewrite.Llm ?? new RewriteLlmConfig();

        string rawBaseUrl;
        string rawModel;
        string rawKey;

        switch (source)
        {
            case RewriteLlmSource.ReuseCorrection:
                rawBaseUrl = correction.BaseUrl ?? "";
                rawModel = correction.Model ?? "";
                rawKey = correctionKey ?? "";
                break;
            case RewriteLlmSource.SameProviderModel:
                rawBaseUrl = correction.BaseUrl ?? "";
                rawModel = rewriteLlm.Model ?? "";
                rawKey = correctionKey ?? "";
                break;
            case RewriteLlmSource.Custom:
                rawBaseUrl = rewriteLlm.BaseUrl ?? "";
                rawModel = rewriteLlm.Model ?? "";
                rawKey = rewriteKey ?? "";
                break;
            default:
                rawBaseUrl = correction.BaseUrl ?? "";
                rawModel = correction.Model ?? "";
                rawKey = correctionKey ?? "";
                break;
        }

        var trimmedBaseUrl = rawBaseUrl.Trim();
        if (trimmedBaseUrl.Length == 0)
        {
            return new RewriteResolveResult(null, RewriteConfigIssueKind.MissingBaseUrl);
        }

        var endpoint = LlmEndpoint.Resolve(trimmedBaseUrl);
        if (endpoint.Url is null)
        {
            return new RewriteResolveResult(null, RewriteConfigIssueKind.InvalidBaseUrl, endpoint.ErrorMessage);
        }

        var trimmedModel = rawModel.Trim();
        if (trimmedModel.Length == 0)
        {
            return new RewriteResolveResult(null, RewriteConfigIssueKind.MissingModel);
        }

        var trimmedKey = rawKey.Trim();
        if (trimmedKey.Length == 0)
        {
            return new RewriteResolveResult(null, RewriteConfigIssueKind.MissingApiKey);
        }

        var resolved = new ResolvedLlmConfig(
            ChatCompletionsUrl: endpoint.Url,
            BaseUrl: trimmedBaseUrl,
            ApiKey: trimmedKey,
            Model: trimmedModel,
            Temperature: rewriteLlm.Temperature,
            MaxTokens: rewriteLlm.MaxTokens,
            Timeout: rewriteLlm.Timeout,
            Stream: rewriteLlm.Stream,
            AllowThinking: rewriteLlm.AllowThinking,
            Source: source);
        return new RewriteResolveResult(resolved, RewriteConfigIssueKind.None);
    }
}

/// <summary>选区探测的纯逻辑结果（供 <see cref="RewriteTriggerRouter"/> 决策与共享夹具校验）。</summary>
internal enum SelectionProbeKind
{
    None,
    Unavailable,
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

internal enum RewriteRouteKind
{
    Dictate,
    Rewrite,
    Generate,
    Reject,
}

internal enum RewriteRejectReason
{
    None,
    SecureField,
    NoSelection,
    SelectionTooLong,
    RewriteNotConfigured,
    SensitiveClipboard,
    TerminalBlocked,
}

internal static class RewriteRejectReasonExtensions
{
    public static string ToCode(this RewriteRejectReason reason) => reason switch
    {
        RewriteRejectReason.SecureField => "secure_field",
        RewriteRejectReason.NoSelection => "no_selection",
        RewriteRejectReason.SelectionTooLong => "selection_too_long",
        RewriteRejectReason.RewriteNotConfigured => "rewrite_not_configured",
        RewriteRejectReason.SensitiveClipboard => "sensitive_clipboard",
        RewriteRejectReason.TerminalBlocked => "terminal_blocked",
        _ => "",
    };
}

internal readonly record struct RewriteRouteDecision(RewriteRouteKind Kind, RewriteRejectReason RejectReason = RewriteRejectReason.None)
{
    public static RewriteRouteDecision Dictate => new(RewriteRouteKind.Dictate);
    public static RewriteRouteDecision Rewrite => new(RewriteRouteKind.Rewrite);
    public static RewriteRouteDecision Generate => new(RewriteRouteKind.Generate);
    public static RewriteRouteDecision Reject(RewriteRejectReason reason) => new(RewriteRouteKind.Reject, reason);
}

/// <summary>触发状态路由纯函数（严格对应 REWRITE_MODE_SPEC.md §3.2 16 行真值表）。</summary>
internal static class RewriteTriggerRouter
{
    public static RewriteRouteDecision Route(
        bool rewriteEnabled,
        RewriteTriggerMode trigger,
        HotkeySlot slot,
        bool isSecureField,
        SelectionProbeOutcome probe,
        bool allowWithoutSelection,
        bool llmConfigured)
    {
        if (isSecureField || probe.Kind == SelectionProbeKind.SecureField)
        {
            return RewriteRouteDecision.Reject(RewriteRejectReason.SecureField);
        }

        if (!rewriteEnabled)
        {
            return slot == HotkeySlot.Dictation
                ? RewriteRouteDecision.Dictate
                : RewriteRouteDecision.Reject(RewriteRejectReason.NoSelection);
        }

        if (slot == HotkeySlot.Dictation && trigger == RewriteTriggerMode.DedicatedHotkey)
        {
            return RewriteRouteDecision.Dictate;
        }

        if (slot == HotkeySlot.Dictation)
        {
            return probe.Kind switch
            {
                SelectionProbeKind.Valid => llmConfigured
                    ? RewriteRouteDecision.Rewrite
                    : RewriteRouteDecision.Reject(RewriteRejectReason.RewriteNotConfigured),
                SelectionProbeKind.Oversized => RewriteRouteDecision.Reject(RewriteRejectReason.SelectionTooLong),
                SelectionProbeKind.SecureField => RewriteRouteDecision.Reject(RewriteRejectReason.SecureField),
                _ => RewriteRouteDecision.Dictate,
            };
        }

        return probe.Kind switch
        {
            SelectionProbeKind.Valid => llmConfigured
                ? RewriteRouteDecision.Rewrite
                : RewriteRouteDecision.Reject(RewriteRejectReason.RewriteNotConfigured),
            SelectionProbeKind.Oversized => RewriteRouteDecision.Reject(RewriteRejectReason.SelectionTooLong),
            SelectionProbeKind.SecureField => RewriteRouteDecision.Reject(RewriteRejectReason.SecureField),
            SelectionProbeKind.BlockedSensitiveClipboard => RewriteRouteDecision.Reject(RewriteRejectReason.SensitiveClipboard),
            SelectionProbeKind.BlockedTerminal => allowWithoutSelection
                ? (llmConfigured
                    ? RewriteRouteDecision.Generate
                    : RewriteRouteDecision.Reject(RewriteRejectReason.RewriteNotConfigured))
                : RewriteRouteDecision.Reject(RewriteRejectReason.TerminalBlocked),
            _ => allowWithoutSelection
                ? (llmConfigured
                    ? RewriteRouteDecision.Generate
                    : RewriteRouteDecision.Reject(RewriteRejectReason.RewriteNotConfigured))
                : RewriteRouteDecision.Reject(RewriteRejectReason.NoSelection),
        };
    }
}
