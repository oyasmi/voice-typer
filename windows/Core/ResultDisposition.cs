using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using VoiceTyper.Services;

namespace VoiceTyper.Core;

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
    private static readonly Regex ReplyRequest = new(@"^(?:(?:用(?:中|英)文)?(?:委婉(?:地)?|礼貌(?:地)?)?(?:(?:回(?:复)?|答复)(?:他|她|对方|客户|老板|领导|同事|老师|同学|朋友|(?:老|小)[\u4e00-\u9fff]{1,2}|[\u4e00-\u9fff]{1,3}(?:总|哥|姐|老师|经理|工|兄)).*|回(?:复)?(?:一下|一句.+)|(?:拒绝|婉拒)(?:他|她|对方|这次邀请|客户|老板|领导|同事|老师|同学|朋友|(?:老|小)[\u4e00-\u9fff]{1,2}|[\u4e00-\u9fff]{1,3}(?:总|哥|姐|老师|经理|工|兄)))|(?:please )?(?:reply to (?:him|her|this)|draft a reply(?: .*)?))$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex DirectQuestion = new(@"^(?:(?:解释|说明)(?:一下|下|这| ).*|总结一下(?:这(?:段|句)(?:话|代码)?|我该做什么)?|(?:这|那|他|她|这里|这个|这段|这句|这句话|这段话|这个函数|这段代码|这段报错|这句话到底)?(?:是)?(?:什么意思|干嘛的)|(?:有没有|有什么)语病吗?|(?:这里|这个|这段|这句|它|他|她).*(?:为什么.+|有什么.+|是什么|吗|多少人|哪天)|(?:please )?(?:explain |what does |what is |why ).+)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex AdviceOrFacts = new(@"^(?:(?:我|我们)?(?:应该|该|要)?(?:怎么|如何)(?:称呼|回复|理解|回答|处理|判断|使用).*|(?:你觉得|你认为|你建议).+(?:合适|更好|可行|怎么样|吗)|(?:一共|总共|总计)(?:有|是|需要)?(?:多少|几).{1,8}|(?:有|包含|包括)哪些.{1,16})$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex EditRequest = new(@"改成|改为|改写|替换|翻译|翻成|润色|缩写|精简|扩写|续写|重构|整理成|转成|加注释|改错别字|修正标点|改得|改一下|总结成|\b(?:translate|rewrite|polish|rephrase|refactor|proofread|shorten|expand)\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex PreserveTokens = new(@"翻译|翻成|润色|校对|translate|proofread|polish",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    // 无索引位置占位符（如 %@、%d、%.2f）要求顺序与数量严格一致；命名/索引占位符允许重排但禁止增删改名。
    private static readonly Regex PositionalPlaceholder = new(@"%(?!\d+\$)[-+ #0]*(?:\d+)?(?:\.\d+)?(?:ll|hh|l|h|z|t)?[@dDuUxXoOfeEgGcCsSp]",
        RegexOptions.CultureInvariant);
    private static readonly Regex NamedOrIndexedPlaceholder = new(@"%\d+\$[-+ #0]*(?:\d+)?(?:\.\d+)?(?:ll|hh|l|h|z|t)?[@dDuUxXoOfeEgGcCsSp]|\$?\{[a-zA-Z0-9_]+(?::[^}\r\n]+)?\}",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // 仅处理判断副本，保留原始口述供模型理解引文与自纠。
    internal static bool IsExplicitReply(string instruction)
    {
        var request = instruction.Trim().ToLowerInvariant();
        if (request.Length > 512) return false;
        request = Quotes.Replace(request, "…");
        var corrections = Correction.Matches(request);
        if (corrections.Count > 0)
        {
            var last = corrections[^1];
            request = request[(last.Index + last.Length)..];
        }
        var trimmedBeforePunct = request.Trim();
        bool hasExplicitQuestionMark = trimmedBeforePunct.EndsWith('?') || trimmedBeforePunct.EndsWith('？');
        request = request.TrimEnd('。', '.', '!', '！', '?', '？', '呢', '吧');
        request = Preface.Replace(request, "");
        if (NoEditPreface.IsMatch(request))
            request = Preface.Replace(NoEditPreface.Replace(request, ""), "");
        if (ReplyRequest.IsMatch(request)) return true;
        if (EditRequest.IsMatch(request)) return false;
        if (hasExplicitQuestionMark && request.Length > 0 && request != "…") return true;
        return DirectQuestion.IsMatch(request) || AdviceOrFacts.IsMatch(request);
    }

    private static bool LostPlaceholders(string instruction, string? original, string? output)
    {
        var command = instruction.ToLowerInvariant();
        if (original is null || output is null || !PreserveTokens.IsMatch(command)) return false;
        var unquoted = Quotes.Replace(command, "…");
        if (ReplacePlaceholder.IsMatch(unquoted) && !KeepPlaceholder.IsMatch(unquoted)) return false;
        var expectedPositional = PositionalPlaceholder.Matches(original).Select(m => m.Value).ToList();
        if (expectedPositional.Count > 0
            && !expectedPositional.SequenceEqual(PositionalPlaceholder.Matches(output).Select(m => m.Value), StringComparer.Ordinal))
        {
            return true;
        }
        var expectedNamed = NamedOrIndexedPlaceholder.Matches(original).Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal).ToList();
        if (expectedNamed.Count > 0
            && !expectedNamed.SequenceEqual(NamedOrIndexedPlaceholder.Matches(output).Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal), StringComparer.Ordinal))
        {
            return true;
        }
        return false;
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
