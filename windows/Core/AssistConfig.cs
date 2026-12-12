using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using VoiceTyper.Llm;
using VoiceTyper.Services;
using VoiceTyper.Support;
using YamlDotNet.Serialization;

namespace VoiceTyper.Core;

/// <summary>全局热键槽位：同一时刻至多只有一个槽位处于活跃会话。</summary>
internal enum HotkeySlot
{
    Dictation,
    Assist,
}

/// <summary>改写与回复的触发方式。</summary>
internal enum AssistTrigger
{
    SharedHotkey,
    DedicatedHotkey,
}

internal static class AssistTriggerExtensions
{
    public static string ToYamlValue(this AssistTrigger mode) => mode switch
    {
        AssistTrigger.DedicatedHotkey => "dedicated_hotkey",
        _ => "shared_hotkey",
    };

    public static AssistTrigger Parse(string? raw, bool warnUnknown = false)
    {
        var normalized = (raw ?? "").Trim().ToLowerInvariant();
        if (normalized.Length == 0 || normalized == "shared_hotkey") return AssistTrigger.SharedHotkey;
        if (normalized == "dedicated_hotkey") return AssistTrigger.DedicatedHotkey;
        if (warnUnknown)
        {
            AppLog.Warn("config", $"配置字段 rewrite.trigger 未知({raw})，已回落 shared_hotkey");
        }
        return AssistTrigger.SharedHotkey;
    }
}

/// <summary>改写与回复的 LLM 来源档位。</summary>
internal enum AssistLlmSource
{
    ReuseCorrection,
    SameProviderModel,
    Custom,
}

internal static class AssistLlmSourceExtensions
{
    public static string ToYamlValue(this AssistLlmSource source) => source switch
    {
        AssistLlmSource.SameProviderModel => "same_provider_model",
        AssistLlmSource.Custom => "custom",
        _ => "reuse_correction",
    };

    public static AssistLlmSource Parse(string? raw, bool warnUnknown = false)
    {
        var normalized = (raw ?? "").Trim().ToLowerInvariant();
        if (normalized.Length == 0 || normalized == "reuse_correction") return AssistLlmSource.ReuseCorrection;
        if (normalized == "same_provider_model") return AssistLlmSource.SameProviderModel;
        if (normalized == "custom") return AssistLlmSource.Custom;
        if (warnUnknown)
        {
            AppLog.Warn("config", $"配置字段 rewrite.llm_source 未知({raw})，已回落 reuse_correction");
        }
        return AssistLlmSource.ReuseCorrection;
    }
}

/// <summary>改写与回复专属 LLM 参数配置。API Key 独立存于 DPAPI 槽 <c>assist_llm_api_key.dat</c>。</summary>
internal sealed class AssistLlmConfig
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

    /// <summary>独立 SSE 流式预览开关，不与 <c>llm.stream</c> 耦合；新装默认开启。</summary>
    [YamlMember(Alias = "stream")]
    public bool Stream { get; set; } = true;

    /// <summary>是否允许推理模型开启思考：false 发送 thinking:disabled，true 省略该字段。</summary>
    [YamlMember(Alias = "allow_thinking")]
    public bool AllowThinking { get; set; } = false;

    public AssistLlmConfig Clone() => new()
    {
        BaseUrl = BaseUrl ?? "",
        Model = Model ?? "",
        Temperature = Temperature,
        MaxTokens = MaxTokens,
        Timeout = Timeout,
        Stream = Stream,
        AllowThinking = AllowThinking,
    };

    public bool ValueEquals(AssistLlmConfig? other)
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

/// <summary>「改写与回复」配置段。</summary>
internal sealed class AssistConfig
{
    public const int DefaultMaxSelectionChars = 8000;

    /// <summary>Windows 默认改写与回复独立热键：<c>Ctrl + Alt + Space</c>。</summary>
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
    public AssistTrigger TriggerValue
    {
        get => AssistTriggerExtensions.Parse(Trigger);
        set => Trigger = value.ToYamlValue();
    }

    [YamlMember(Alias = "generate_without_selection")]
    public bool GenerateWithoutSelection { get; set; } = false;

    [YamlMember(Alias = "max_selection_chars")]
    public int MaxSelectionChars { get; set; } = DefaultMaxSelectionChars;

    [YamlMember(Alias = "hotkey")]
    public HotkeyConfig Hotkey { get; set; } = CreateDefaultHotkey();

    [YamlMember(Alias = "llm_source")]
    public string LlmSource { get; set; } = "reuse_correction";

    [YamlIgnore]
    public AssistLlmSource LlmSourceValue
    {
        get => AssistLlmSourceExtensions.Parse(LlmSource);
        set => LlmSource = value.ToYamlValue();
    }

    [YamlMember(Alias = "llm")]
    public AssistLlmConfig Llm { get; set; } = new();

    public AssistConfig Clone() => new()
    {
        Enabled = Enabled,
        Trigger = Trigger ?? "shared_hotkey",
        GenerateWithoutSelection = GenerateWithoutSelection,
        MaxSelectionChars = MaxSelectionChars,
        Hotkey = (Hotkey ?? CreateDefaultHotkey()).Clone(),
        LlmSource = LlmSource ?? "reuse_correction",
        Llm = (Llm ?? new AssistLlmConfig()).Clone(),
    };

    public bool ValueEquals(AssistConfig? other)
    {
        if (other is null) return false;
        return Enabled == other.Enabled
            && TriggerValue == other.TriggerValue
            && GenerateWithoutSelection == other.GenerateWithoutSelection
            && MaxSelectionChars == other.MaxSelectionChars
            && HotkeyEquals(Hotkey, other.Hotkey)
            && LlmSourceValue == other.LlmSourceValue
            && (Llm ?? new AssistLlmConfig()).ValueEquals(other.Llm ?? new AssistLlmConfig());
    }

    private static bool HotkeyEquals(HotkeyConfig? a, HotkeyConfig? b)
    {
        a ??= CreateDefaultHotkey();
        b ??= CreateDefaultHotkey();
        return a.ConflictsWith(b) && a.ModeValue == b.ModeValue;
    }
}

/// <summary>旧版 <c>rewrite:</c> 段反序列化结构，仅供向前迁移到 <see cref="AssistConfig"/>。</summary>
internal sealed class LegacyRewriteLlmConfig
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

    /// <summary>旧配置缺省 <c>stream</c> 时保留原默认值 <c>false</c>。</summary>
    [YamlMember(Alias = "stream")]
    public bool Stream { get; set; } = false;

    [YamlMember(Alias = "allow_thinking")]
    public bool AllowThinking { get; set; } = false;
}

internal sealed class LegacyRewriteConfig
{
    [YamlMember(Alias = "enabled")]
    public bool Enabled { get; set; } = false;

    [YamlMember(Alias = "trigger")]
    public string Trigger { get; set; } = "shared_hotkey";

    [YamlMember(Alias = "allow_without_selection")]
    public bool AllowWithoutSelection { get; set; } = false;

    [YamlMember(Alias = "generate_without_selection")]
    public bool? GenerateWithoutSelection { get; set; }

    [YamlMember(Alias = "max_selection_chars")]
    public int MaxSelectionChars { get; set; } = AssistConfig.DefaultMaxSelectionChars;

    [YamlMember(Alias = "hotkey")]
    public HotkeyConfig? Hotkey { get; set; }

    [YamlMember(Alias = "llm_source")]
    public string LlmSource { get; set; } = "reuse_correction";

    [YamlMember(Alias = "llm")]
    public LegacyRewriteLlmConfig? Llm { get; set; }

    public AssistConfig ToAssistConfig()
    {
        var llm = Llm ?? new LegacyRewriteLlmConfig();
        return new AssistConfig
        {
            Enabled = Enabled,
            Trigger = Trigger ?? "shared_hotkey",
            GenerateWithoutSelection = GenerateWithoutSelection ?? AllowWithoutSelection,
            MaxSelectionChars = MaxSelectionChars,
            Hotkey = (Hotkey ?? AssistConfig.CreateDefaultHotkey()).Clone(),
            LlmSource = LlmSource ?? "reuse_correction",
            Llm = new AssistLlmConfig
            {
                BaseUrl = llm.BaseUrl ?? "",
                Model = llm.Model ?? "",
                Temperature = llm.Temperature,
                MaxTokens = llm.MaxTokens,
                Timeout = llm.Timeout,
                Stream = llm.Stream,
                AllowThinking = llm.AllowThinking,
            },
        };
    }
}

/// <summary>经三档解析后的最终改写与回复 LLM 配置。</summary>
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
    AssistLlmSource Source);

internal enum AssistConfigIssueKind
{
    None,
    MissingBaseUrl,
    InvalidBaseUrl,
    MissingModel,
    MissingApiKey,
}

internal readonly record struct AssistResolveResult(
    ResolvedLlmConfig? Config,
    AssistConfigIssueKind Issue,
    string? DetailMessage = null)
{
    public bool IsOk => Config is not null && Issue == AssistConfigIssueKind.None;

    public string IssueCode => Issue switch
    {
        AssistConfigIssueKind.MissingBaseUrl => "missing_base_url",
        AssistConfigIssueKind.InvalidBaseUrl => "invalid_base_url",
        AssistConfigIssueKind.MissingModel => "missing_model",
        AssistConfigIssueKind.MissingApiKey => "missing_api_key",
        _ => "",
    };
}

/// <summary>三档改写与回复 LLM 配置解析器（纯函数，双端共享夹具校验，绝不检查 <c>correction.Enabled</c>）。</summary>
internal static class AssistLlmResolver
{
    public static AssistResolveResult Resolve(
        LlmConfig correction,
        string correctionKey,
        AssistConfig rewrite,
        string assistKey)
    {
        var source = rewrite.LlmSourceValue;
        var assistLlm = rewrite.Llm ?? new AssistLlmConfig();

        string rawBaseUrl;
        string rawModel;
        string rawKey;

        switch (source)
        {
            case AssistLlmSource.ReuseCorrection:
                rawBaseUrl = correction.BaseUrl ?? "";
                rawModel = correction.Model ?? "";
                rawKey = correctionKey ?? "";
                break;
            case AssistLlmSource.SameProviderModel:
                rawBaseUrl = correction.BaseUrl ?? "";
                rawModel = assistLlm.Model ?? "";
                rawKey = correctionKey ?? "";
                break;
            case AssistLlmSource.Custom:
                rawBaseUrl = assistLlm.BaseUrl ?? "";
                rawModel = assistLlm.Model ?? "";
                rawKey = assistKey ?? "";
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
            return new AssistResolveResult(null, AssistConfigIssueKind.MissingBaseUrl);
        }

        var endpoint = LlmEndpoint.Resolve(trimmedBaseUrl);
        if (endpoint.Url is null)
        {
            return new AssistResolveResult(null, AssistConfigIssueKind.InvalidBaseUrl, endpoint.ErrorMessage);
        }

        var trimmedModel = rawModel.Trim();
        if (trimmedModel.Length == 0)
        {
            return new AssistResolveResult(null, AssistConfigIssueKind.MissingModel);
        }

        var trimmedKey = rawKey.Trim();
        if (trimmedKey.Length == 0)
        {
            return new AssistResolveResult(null, AssistConfigIssueKind.MissingApiKey);
        }

        var resolved = new ResolvedLlmConfig(
            ChatCompletionsUrl: endpoint.Url,
            BaseUrl: trimmedBaseUrl,
            ApiKey: trimmedKey,
            Model: trimmedModel,
            Temperature: assistLlm.Temperature,
            MaxTokens: assistLlm.MaxTokens,
            Timeout: assistLlm.Timeout,
            Stream: assistLlm.Stream,
            AllowThinking: assistLlm.AllowThinking,
            Source: source);
        return new AssistResolveResult(resolved, AssistConfigIssueKind.None);
    }
}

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

/// <summary>用户意图驱动的使用模式，对应模型首行 <c>&lt;mode&gt;</c> 标签。</summary>
internal enum AssistMode
{
    Rewrite,
    Reply,
}

internal static class AssistModeExtensions
{
    public static AssistModeTag ToMetricsTag(this AssistMode? mode) => mode switch
    {
        AssistMode.Rewrite => AssistModeTag.Rewrite,
        AssistMode.Reply => AssistModeTag.Reply,
        _ => AssistModeTag.Missing,
    };

    public static string ToProtocolValue(this AssistMode mode) => mode switch
    {
        AssistMode.Reply => "reply",
        _ => "rewrite",
    };
}

/// <summary>结果卡片标题语义变体。</summary>
internal enum ResultCardTitleKind
{
    ResultCopied,
    ResultIncomplete,
    RewriteCopied,
    ReplyCopied,
    RewriteIncomplete,
    ReplyIncomplete,
}

/// <summary>结果卡片底栏键帽变体。</summary>
internal enum ResultCardKeycapKind
{
    /// <summary><c>[Enter / Esc] 关闭</c>（<c>enterArmed = true</c>）。</summary>
    EnterOrEscClose,
    /// <summary><c>[Ctrl+V] 粘贴 · [Esc] 关闭</c>（<c>enterArmed = false</c>）。</summary>
    PasteAndEscClose,
    /// <summary>无法确认可编辑性时保留独立分类，显示「Ctrl+V 粘贴」与「Esc 关闭」。</summary>
    ReplaceAndEscClose,
}

/// <summary>由 <see cref="ResultDisposition.Decide"/> 唯一产出的完整执行与展示方案。</summary>
internal sealed record DispositionPlan(
    ResultDestination Destination,
    ResultCardTitleKind? CardTitle,
    ResultCardKeycapKind? CardKeycap,
    bool EnterArmed,
    AssistDispositionReason DecisionReason,
    AssistMode EffectiveModeForHistory);

/// <summary>
/// 本地保守模式兜底：仅在模型缺失 <c>&lt;mode&gt;</c> 标签时调用，
/// 只返回 <see cref="AssistMode.Reply"/> 或 <c>null</c>（宁可漏判，不可误判）。
/// </summary>
internal static class AssistModeFallback
{
    private static readonly string[] ChineseRewriteVerbs =
    {
        "改成", "改为", "改写", "翻译", "翻成", "润色", "缩写", "精简",
        "扩写", "续写", "重构", "整理成", "转成", "加注释", "改错别字", "修正标点",
    };

    private static readonly Regex EnglishRewriteVerbPattern = new(
        @"\b(translate|rewrite|polish|rephrase)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] ChineseQuestionPrefixes =
    {
        "什么", "为什么", "怎么", "是不是", "有没有", "能不能", "对不对",
    };

    private static readonly string[] EnglishQuestionPrefixes =
    {
        "what is ", "what does ", "why ",
    };

    private static readonly string[] ChineseReplyPhrases =
    {
        "什么意思", "解释", "讲讲", "帮我回", "回复他", "回复她", "回他", "回她", "回一下",
    };

    private static readonly string[] EnglishReplyPhrases =
    {
        "explain ", "reply to ",
    };

    private static readonly char[] TrailingPunctuation =
        { '。', '.', '！', '!', '，', ',', '、', '；', ';', '？', '?' };

    public static AssistMode? Infer(string? instruction)
    {
        var trimmed = (instruction ?? "").Trim();
        if (trimmed.Length == 0) return null;

        // 1. 明确改写动词优先让位
        foreach (var verb in ChineseRewriteVerbs)
        {
            if (trimmed.Contains(verb, StringComparison.Ordinal)) return null;
        }
        if (EnglishRewriteVerbPattern.IsMatch(trimmed)) return null;

        // 2a. 末尾问号，或去末尾标点后以「吗 / 呢」结尾
        if (trimmed.EndsWith('？') || trimmed.EndsWith('?'))
        {
            return AssistMode.Reply;
        }
        var stripped = trimmed.TrimEnd(TrailingPunctuation);
        if (stripped.EndsWith('吗') || stripped.EndsWith('呢'))
        {
            return AssistMode.Reply;
        }

        // 2b. 高精度疑问前缀
        foreach (var prefix in ChineseQuestionPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal)) return AssistMode.Reply;
        }
        var lowered = trimmed.ToLowerInvariant();
        foreach (var prefix in EnglishQuestionPrefixes)
        {
            if (lowered.StartsWith(prefix, StringComparison.Ordinal)) return AssistMode.Reply;
        }

        // 2c. 高精度问答 / 起草回复短语
        foreach (var phrase in ChineseReplyPhrases)
        {
            if (trimmed.Contains(phrase, StringComparison.Ordinal)) return AssistMode.Reply;
        }
        foreach (var phrase in EnglishReplyPhrases)
        {
            if (lowered.Contains(phrase, StringComparison.Ordinal)) return AssistMode.Reply;
        }

        return null;
    }
}

/// <summary>
/// 结果去向判定纯函数：
/// 可编辑性是硬上限；模式只能从原地替换降级为结果卡片，永不反向升级。
/// </summary>
internal static class ResultDisposition
{
    private static readonly Regex Quotes = new(@"「[^」]*」|『[^』]*』|“[^”]*”|‘[^’]*’|""[^""]*""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Preface = new(@"^(?:(?:嗯|呃|那个|麻烦|请问|请|帮我|替我|给我)[，, ]*)+",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Correction = new(@"(?:[，,。 ](?:不对|算了)[，,。 ]*(?:还是)?|不对)(?=(?:请|麻烦|帮我|替我|用|回|答复|翻译|改|翻成|润色|解释|总结|不要|只|直接))",
        RegexOptions.CultureInvariant);
    private static readonly Regex NoEditPreface = new(@"^(?:先)?(?:别|不要|不用|无需)(?:改写|改动|修改|改|替换|翻译|润色)(?:原文|这段话|这句话)?[，,。 ]*(?:只要|只需|只)?",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ReplacePlaceholder = new(@"(?:占位符(?:改成|改为|换成|替换成|替换为)|(?:替换|删除|去掉)(?:所有)?占位符|\b(?:replace|remove|change) (?:the |all )?placeholders?\b)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex KeepPlaceholder = new(@"保留|不要|别|不改|勿|不动|原样|不变|\b(?:keep|preserve|not|never|unchanged|don['’]t)\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ReplyRequest = new(@"^(?:(?:用(?:中|英)文)?(?:委婉(?:地)?|礼貌(?:地)?)?(?:(?:回(?:复)?|答复)(?:他|她|对方).*|回(?:复)?(?:一下|一句.+)|(?:拒绝|婉拒)(?:他|她|对方|这次邀请))|(?:please )?(?:reply to (?:him|her|this)|draft a reply(?: .*)?))$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex DirectQuestion = new(@"^(?:(?:解释|说明)(?:一下|下|这| ).*|总结一下(?:这(?:段|句)(?:话|代码)?|我该做什么)?|(?:这|那|他|她|这里|这个|这段|这句|这句话|这段话|这个函数|这段代码|这段报错|这句话到底)?(?:是)?(?:什么意思|干嘛的)|(?:有没有|有什么)语病吗?|(?:这里|这个|这段|这句|它|他|她).*(?:为什么.+|有什么.+|是什么|吗|多少人|哪天)|(?:please )?(?:explain |what does |what is |why ).+)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex AdviceOrFacts = new(@"^(?:(?:我|我们)?(?:应该|该|要)?(?:怎么|如何)(?:称呼|回复|理解|回答|处理|判断|使用).*|(?:你觉得|你认为|你建议).+(?:合适|更好|可行|怎么样|吗)|(?:一共|总共|总计)(?:有|是|需要)?(?:多少|几).{1,8}|(?:有|包含|包括)哪些.{1,16})$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex EditRequest = new(@"改成|改为|改写|替换|翻译|翻成|润色|缩写|扩写|改得|改一下|总结成",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex PreserveTokens = new(@"翻译|翻成|润色|校对|translate|proofread|polish",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Placeholder = new(@"%[@ds]|\$?\{[a-zA-Z0-9_]+\}",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // 仅处理判断副本，保留原始口述供模型理解引文与自纠。
    internal static bool IsExplicitReply(string instruction)
    {
        var request = instruction.Trim().ToLowerInvariant();
        if (request.Length > 512) return false;
        request = Quotes.Replace(request, "…").TrimEnd('。', '.', '!', '！', '?', '？', '呢', '吧');
        var corrections = Correction.Matches(request);
        if (corrections.Count > 0)
        {
            var last = corrections[^1];
            request = request[(last.Index + last.Length)..];
        }
        request = Preface.Replace(request, "");
        if (NoEditPreface.IsMatch(request))
            request = Preface.Replace(NoEditPreface.Replace(request, ""), "");
        return ReplyRequest.IsMatch(request)
            || (!EditRequest.IsMatch(request) && (DirectQuestion.IsMatch(request) || AdviceOrFacts.IsMatch(request)));
    }

    private static bool LostPlaceholders(string instruction, string? original, string? output)
    {
        var command = instruction.ToLowerInvariant();
        if (original is null || output is null || !PreserveTokens.IsMatch(command)) return false;
        var unquoted = Quotes.Replace(command, "…");
        if (ReplacePlaceholder.IsMatch(unquoted) && !KeepPlaceholder.IsMatch(unquoted)) return false;
        var expected = Placeholder.Matches(original);
        return expected.Count > 0 && !expected.Select(m => m.Value).SequenceEqual(Placeholder.Matches(output).Select(m => m.Value));
    }

    // 先按可编辑性和模式分类，再只向卡片降级。缺少标签不能证明用户授权改写。
    public static DispositionPlan DecideForCommit(
        EditabilityConfidence editability, AssistMode? mode, string instruction, bool isTruncated,
        string? original = null, string? output = null)
    {
        var fallback = mode is null ? AssistModeFallback.Infer(instruction) : null;
        var plan = Decide(editability, mode, fallback, isTruncated);
        if (mode == AssistMode.Reply || fallback == AssistMode.Reply) return plan;
        if (mode == AssistMode.Rewrite && !IsExplicitReply(instruction) && !LostPlaceholders(instruction, original, output)) return plan;
        return new DispositionPlan(ResultDestination.ResultCard,
            isTruncated ? ResultCardTitleKind.ResultIncomplete : ResultCardTitleKind.ResultCopied,
            ResultCardKeycapKind.PasteAndEscClose, false, AssistDispositionReason.Fallback, plan.EffectiveModeForHistory);
    }

    public static DispositionPlan Decide(
        EditabilityConfidence editability,
        AssistMode? mode,
        AssistMode? fallback,
        bool isTruncated = false)
    {
        switch (editability)
        {
            case EditabilityConfidence.Editable:
                if (mode == AssistMode.Rewrite)
                {
                    return isTruncated
                        ? new DispositionPlan(ResultDestination.ResultCard, ResultCardTitleKind.RewriteIncomplete, ResultCardKeycapKind.PasteAndEscClose, false, AssistDispositionReason.Mode, AssistMode.Rewrite)
                        : new DispositionPlan(ResultDestination.ReplaceInPlace, null, null, false, AssistDispositionReason.Mode, AssistMode.Rewrite);
                }
                if (mode == AssistMode.Reply)
                {
                    return new DispositionPlan(
                        ResultDestination.ResultCard,
                        isTruncated ? ResultCardTitleKind.ReplyIncomplete : ResultCardTitleKind.ReplyCopied,
                        ResultCardKeycapKind.EnterOrEscClose,
                        true,
                        AssistDispositionReason.Mode,
                        AssistMode.Reply);
                }
                // mode == null (missing)
                if (fallback == AssistMode.Reply)
                {
                    return new DispositionPlan(
                        ResultDestination.ResultCard,
                        isTruncated ? ResultCardTitleKind.ReplyIncomplete : ResultCardTitleKind.ReplyCopied,
                        ResultCardKeycapKind.EnterOrEscClose,
                        true,
                        AssistDispositionReason.Fallback,
                        AssistMode.Reply);
                }
                return isTruncated
                    ? new DispositionPlan(ResultDestination.ResultCard, ResultCardTitleKind.RewriteIncomplete, ResultCardKeycapKind.PasteAndEscClose, false, AssistDispositionReason.Editability, AssistMode.Rewrite)
                    : new DispositionPlan(ResultDestination.ReplaceInPlace, null, null, false, AssistDispositionReason.Editability, AssistMode.Rewrite);

            case EditabilityConfidence.ReadOnly:
                if (mode == AssistMode.Rewrite)
                {
                    return new DispositionPlan(
                        ResultDestination.ResultCard,
                        isTruncated ? ResultCardTitleKind.RewriteIncomplete : ResultCardTitleKind.RewriteCopied,
                        ResultCardKeycapKind.PasteAndEscClose,
                        false,
                        AssistDispositionReason.Editability,
                        AssistMode.Rewrite);
                }
                return new DispositionPlan(
                    ResultDestination.ResultCard,
                    isTruncated ? ResultCardTitleKind.ReplyIncomplete : ResultCardTitleKind.ReplyCopied,
                    ResultCardKeycapKind.EnterOrEscClose,
                    true,
                    AssistDispositionReason.Editability,
                    AssistMode.Reply);

            default: // EditabilityConfidence.Uncertain
                if (mode == AssistMode.Rewrite)
                {
                    return new DispositionPlan(
                        ResultDestination.ResultCard,
                        isTruncated ? ResultCardTitleKind.RewriteIncomplete : ResultCardTitleKind.RewriteCopied,
                        ResultCardKeycapKind.ReplaceAndEscClose,
                        false,
                        AssistDispositionReason.Editability,
                        AssistMode.Rewrite);
                }
                return new DispositionPlan(
                    ResultDestination.ResultCard,
                    isTruncated ? ResultCardTitleKind.ReplyIncomplete : ResultCardTitleKind.ReplyCopied,
                    ResultCardKeycapKind.EnterOrEscClose,
                    true,
                    AssistDispositionReason.Editability,
                    AssistMode.Reply);
        }
    }
}
