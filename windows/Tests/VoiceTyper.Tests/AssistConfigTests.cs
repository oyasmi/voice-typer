using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Services;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>
/// 读取跨平台必需共享夹具 <c>Fixtures/assist_cases.json</c>，验证 Windows 侧的
/// 路由真值表、三档 LLM 解析、XML 组装与防逃逸、输出安全熔断及动态预算与 macOS 完全一致。
/// </summary>
public class AssistConfigTests
{
    private static JsonDocument LoadFixture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "assist_cases.json");
        Assert.True(File.Exists(path), $"缺少必需共享夹具: {path}");
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    [Fact]
    public void SharedRoutingCases_MatchSpecTruthTable()
    {
        using var doc = LoadFixture();
        var cases = doc.RootElement.GetProperty("routing_cases");
        Assert.True(cases.GetArrayLength() >= 16);

        foreach (var item in cases.EnumerateArray())
        {
            var id = item.GetProperty("id").GetString()!;
            var enabled = item.GetProperty("rewrite_enabled").GetBoolean();
            var slot = item.GetProperty("slot").GetString() == "rewrite" ? HotkeySlot.Assist : HotkeySlot.Dictation;
            var trigger = AssistTriggerExtensions.Parse(item.GetProperty("trigger").GetString());
            var isSecure = item.GetProperty("is_secure_field").GetBoolean();
            int count = item.TryGetProperty("probe_char_count", out var cntEl) && cntEl.ValueKind == JsonValueKind.Number
                ? cntEl.GetInt32() : 10;
            var probe = ParseProbe(item.GetProperty("probe").GetString()!, count);
            var allowWithout = item.GetProperty("generate_without_selection").GetBoolean();
            var llmConfigured = item.GetProperty("llm_configured").GetBoolean();

            var decision = AssistTriggerRouter.Route(
                enabled, trigger, slot, isSecure, probe, allowWithout, llmConfigured);

            var expected = item.GetProperty("expected_decision").GetString();
            switch (expected)
            {
                case "dictate":
                    Assert.True(decision.Kind == AssistRouteKind.Dictate, $"case {id}: actual={decision}");
                    break;
                case "rewrite":
                    Assert.True(decision.Kind == AssistRouteKind.Selection, $"case {id}: actual={decision}");
                    break;
                case "generate":
                    Assert.True(decision.Kind == AssistRouteKind.Generate, $"case {id}: actual={decision}");
                    break;
                case "reject":
                    Assert.True(decision.Kind == AssistRouteKind.Reject, $"case {id}: actual={decision}");
                    var expectedReason = item.GetProperty("expected_reject_reason").GetString();
                    Assert.Equal(expectedReason, decision.RejectReason.ToCode());
                    break;
                default:
                    Assert.Fail($"未知 expected_decision: {expected}");
                    break;
            }
        }
    }

    private static SelectionProbeOutcome ParseProbe(string raw, int count) => raw switch
    {
        "conflict" => new SelectionProbeOutcome(SelectionProbeKind.Conflict),
        "none" => SelectionProbeOutcome.None,
        "unavailable" => SelectionProbeOutcome.Unavailable,
        "whitespace_only" => SelectionProbeOutcome.WhitespaceOnly,
        "valid" => SelectionProbeOutcome.Valid(count),
        "oversized" => SelectionProbeOutcome.Oversized(count),
        "secure_field" => SelectionProbeOutcome.SecureField,
        "blocked_sensitive_clipboard" => SelectionProbeOutcome.BlockedSensitiveClipboard,
        "blocked_terminal" => SelectionProbeOutcome.BlockedTerminal,
        _ => throw new InvalidOperationException($"未知 probe: {raw}"),
    };

    [Fact]
    public void SharedResolverCases_MatchSpec()
    {
        using var doc = LoadFixture();
        foreach (var item in doc.RootElement.GetProperty("resolver_cases").EnumerateArray())
        {
            var id = item.GetProperty("id").GetString()!;
            var correction = new LlmConfig
            {
                Enabled = item.GetProperty("correction_enabled").GetBoolean(),
                BaseUrl = item.GetProperty("correction_base_url").GetString()!,
                Model = item.GetProperty("correction_model").GetString()!,
            };
            var rewrite = new AssistConfig
            {
                LlmSource = item.GetProperty("llm_source").GetString()!,
                Llm = new AssistLlmConfig
                {
                    BaseUrl = item.GetProperty("rewrite_base_url").GetString()!,
                    Model = item.GetProperty("rewrite_model").GetString()!,
                },
            };

            var result = AssistLlmResolver.Resolve(
                correction,
                item.GetProperty("correction_key").GetString()!,
                rewrite,
                item.GetProperty("rewrite_key").GetString()!);

            bool expectedOk = item.GetProperty("expected_ok").GetBoolean();
            Assert.Equal(expectedOk, result.IsOk);
            if (expectedOk)
            {
                Assert.NotNull(result.Config);
                Assert.Equal(item.GetProperty("expected_url").GetString(), result.Config!.ChatCompletionsUrl.ToString());
                Assert.Equal(item.GetProperty("expected_model").GetString(), result.Config.Model);
                Assert.Equal(item.GetProperty("expected_key").GetString(), result.Config.ApiKey);
            }
            else
            {
                Assert.Equal(item.GetProperty("expected_issue").GetString(), result.IssueCode);
            }
        }
    }

    [Fact]
    public void SharedPromptAssemblyCases_MatchSpec()
    {
        using var doc = LoadFixture();
        foreach (var item in doc.RootElement.GetProperty("prompt_assembly_cases").EnumerateArray())
        {
            var mode = item.GetProperty("mode").GetString()!;
            var scene = item.GetProperty("scene").GetString() switch
            {
                "code" => AppSceneCategory.Code,
                "chat" => AppSceneCategory.Chat,
                "document" => AppSceneCategory.Document,
                _ => AppSceneCategory.General,
            };
            var glossary = new List<string>();
            foreach (var g in item.GetProperty("glossary").EnumerateArray())
            {
                glossary.Add(g.GetString()!);
            }
            string? selectedText = item.GetProperty("selected_text").ValueKind == JsonValueKind.String
                ? item.GetProperty("selected_text").GetString()
                : null;
            var instruction = item.GetProperty("instruction").GetString()!;

            var isReadOnly = item.TryGetProperty("read_only", out var roProp) && roProp.ValueKind == JsonValueKind.True;
            int? maxOutputTokens = item.TryGetProperty("max_output_tokens", out var limitProp) && limitProp.ValueKind == JsonValueKind.Number
                ? limitProp.GetInt32()
                : null;
            var actual = LlmAssistant.UserMessage(
                mode == "rewrite" ? selectedText : null,
                instruction,
                glossary,
                scene,
                isReadOnly,
                maxOutputTokens);
            Assert.Equal(item.GetProperty("expected").GetString(), actual);
        }
    }

    [Fact]
    public void SharedOutputValidationCases_MatchSpec()
    {
        using var doc = LoadFixture();
        foreach (var item in doc.RootElement.GetProperty("output_validation_cases").EnumerateArray())
        {
            var raw = item.GetProperty("raw_content").GetString()!;
            string? original = item.GetProperty("original_selected_text").ValueKind == JsonValueKind.String
                ? item.GetProperty("original_selected_text").GetString()
                : null;
            string? finishReason = item.GetProperty("finish_reason").ValueKind == JsonValueKind.String
                ? item.GetProperty("finish_reason").GetString()
                : null;

            var allowPartialOnLength = item.TryGetProperty("allow_partial_on_length", out var partialProp)
                && partialProp.ValueKind == JsonValueKind.True;
            var (ok, cleaned, parsedMode, _, failReason) = LlmAssistant.ValidateOutput(raw, original, finishReason, allowPartialOnLength, AssistTask.Selection);
            bool expectedOk = item.GetProperty("expected_ok").GetBoolean();
            var id = item.GetProperty("id").GetString()!;
            Assert.True(expectedOk == ok, $"case {id}: expectedOk={expectedOk}, actualOk={ok}, fail={failReason}");
            if (expectedOk)
            {
                Assert.Equal(item.GetProperty("expected_text").GetString(), cleaned);
                if (item.TryGetProperty("expected_mode", out var modeProp))
                {
                    AssistMode? expectedMode = modeProp.ValueKind == JsonValueKind.String
                        ? ParseAssistMode(modeProp.GetString())
                        : null;
                    Assert.Equal(expectedMode, parsedMode);
                }
            }
            else
            {
                Assert.Equal(item.GetProperty("expected_failure").GetString(), failReason.ToCode());
            }
        }
    }

    [Fact]
    public void SharedBudgetCases_MatchSpec()
    {
        using var doc = LoadFixture();
        foreach (var item in doc.RootElement.GetProperty("budget_cases").EnumerateArray())
        {
            var mode = item.GetProperty("mode").GetString() == "generate"
                ? AssistTask.Generate
                : AssistTask.Selection;
            var chars = item.GetProperty("selection_chars").GetInt32();
            var cfgTokens = item.GetProperty("configured_max_tokens").GetInt32();
            var cfgTimeout = item.GetProperty("configured_timeout").GetDouble();
            var allowThinking = item.GetProperty("allow_thinking").GetBoolean();

            Assert.Equal(
                item.GetProperty("expected_max_tokens").GetInt32(),
                LlmAssistant.EffectiveMaxTokens(cfgTokens, chars, mode));
            Assert.Equal(
                item.GetProperty("expected_timeout").GetDouble(),
                LlmAssistant.EffectiveTimeout(cfgTimeout, chars, mode, allowThinking),
                4);
        }
    }

    [Fact]
    public void SharedEnvelopeRestoreCases_MatchSpec()
    {
        using var doc = LoadFixture();
        var cases = doc.RootElement.GetProperty("envelope_restore_cases");
        Assert.True(cases.GetArrayLength() > 0);

        foreach (var item in cases.EnumerateArray())
        {
            var id = item.GetProperty("id").GetString()!;
            var original = item.GetProperty("original").GetString()!;
            var rewritten = item.GetProperty("rewritten").GetString()!;
            var expected = item.GetProperty("expected").GetString()!;
            var actual = LlmAssistant.RestoreSelectionEnvelope(rewritten, original);
            Assert.Equal(expected, actual);
            Assert.False(string.IsNullOrEmpty(id));
        }
    }

    [Fact]
    public void SharedAssistModeParseCases_MatchSpec()
    {
        using var doc = LoadFixture();
        var cases = doc.RootElement.GetProperty("assist_mode_parse_cases");
        Assert.True(cases.GetArrayLength() >= 18);

        foreach (var item in cases.EnumerateArray())
        {
            var id = item.GetProperty("id").GetString()!;
            var kind = item.GetProperty("kind").GetString()!;
            var input = item.GetProperty("input").GetString()!;
            AssistMode? expectedMode = item.GetProperty("expected_mode").ValueKind == JsonValueKind.String
                ? ParseAssistMode(item.GetProperty("expected_mode").GetString())
                : null;

            if (kind == "final")
            {
                var parsed = AssistModeParser.ParseHeader(input);
                Assert.True(expectedMode == parsed.Mode, $"case {id}: expected mode={expectedMode}, actual={parsed.Mode}");
                Assert.Equal(item.GetProperty("expected_body").GetString(), parsed.Body);
                Assert.Equal(item.GetProperty("expected_stripped_unknown").GetBoolean(), parsed.StrippedUnknownTag);
            }
            else if (kind == "stream")
            {
                var inspected = AssistStreamParser.Inspect(input);
                Assert.True(item.GetProperty("expected_decided").GetBoolean() == inspected.IsModeDecided, $"case {id}: decided mismatch");
                Assert.True(expectedMode == inspected.Mode, $"case {id}: expected mode={expectedMode}, actual={inspected.Mode}");
                string? expectedPreview = item.GetProperty("expected_preview").ValueKind == JsonValueKind.String
                    ? item.GetProperty("expected_preview").GetString()
                    : null;
                Assert.Equal(expectedPreview, inspected.Preview);
            }
            else
            {
                Assert.Fail($"未知 assist_mode_parse kind: {kind}");
            }
        }
    }

    [Fact]
    public void SharedDispositionCases_MatchSpec()
    {
        using var doc = LoadFixture();
        var cases = doc.RootElement.GetProperty("disposition_cases");
        Assert.True(cases.GetArrayLength() >= 16);

        foreach (var item in cases.EnumerateArray())
        {
            var id = item.GetProperty("id").GetString()!;
            var editability = item.GetProperty("editability").GetString() switch
            {
                "editable" => EditabilityConfidence.Editable,
                "read_only" or "readonly" => EditabilityConfidence.ReadOnly,
                "uncertain" => EditabilityConfidence.Uncertain,
                var other => throw new InvalidOperationException($"未知 editability: {other}"),
            };
            AssistMode? mode = item.GetProperty("mode").ValueKind == JsonValueKind.String
                ? ParseAssistMode(item.GetProperty("mode").GetString())
                : null;
            AssistMode? fallback = item.GetProperty("fallback").ValueKind == JsonValueKind.String
                ? ParseAssistMode(item.GetProperty("fallback").GetString())
                : null;
            bool isTruncated = item.GetProperty("is_truncated").GetBoolean();

            var plan = ResultDisposition.Decide(editability, mode, fallback, isTruncated);

            var expectedDest = item.GetProperty("expected_destination").GetString() switch
            {
                "replace" => ResultDestination.ReplaceInPlace,
                "card" => ResultDestination.ResultCard,
                "insert" => ResultDestination.InsertAtCursor,
                var other => throw new InvalidOperationException($"未知 destination: {other}"),
            };
            ResultCardTitleKind? expectedTitle = item.GetProperty("expected_title").ValueKind == JsonValueKind.String
                ? item.GetProperty("expected_title").GetString() switch
                {
                    "rewrite_copied" => ResultCardTitleKind.RewriteCopied,
                    "reply_copied" => ResultCardTitleKind.ReplyCopied,
                    "rewrite_incomplete" => ResultCardTitleKind.RewriteIncomplete,
                    "reply_incomplete" => ResultCardTitleKind.ReplyIncomplete,
                    var other => throw new InvalidOperationException($"未知 title: {other}"),
                }
                : null;
            ResultCardKeycapKind? expectedKeycap = item.GetProperty("expected_keycap").ValueKind == JsonValueKind.String
                ? item.GetProperty("expected_keycap").GetString() switch
                {
                    "enter_or_esc" => ResultCardKeycapKind.EnterOrEscClose,
                    "paste_and_esc" => ResultCardKeycapKind.PasteAndEscClose,
                    "replace_and_esc" => ResultCardKeycapKind.ReplaceAndEscClose,
                    var other => throw new InvalidOperationException($"未知 keycap: {other}"),
                }
                : null;
            var expectedReason = item.GetProperty("expected_reason").GetString() switch
            {
                "mode" => AssistDispositionReason.Mode,
                "fallback" => AssistDispositionReason.Fallback,
                "editability" => AssistDispositionReason.Editability,
                var other => throw new InvalidOperationException($"未知 reason: {other}"),
            };
            var expectedHistoryMode = ParseAssistMode(item.GetProperty("expected_history_mode").GetString())!.Value;

            Assert.True(expectedDest == plan.Destination, $"case {id}: dest mismatch");
            Assert.True(expectedTitle == plan.CardTitle, $"case {id}: title mismatch");
            Assert.True(expectedKeycap == plan.CardKeycap, $"case {id}: keycap mismatch");
            Assert.True(item.GetProperty("expected_enter_armed").GetBoolean() == plan.EnterArmed, $"case {id}: enterArmed mismatch");
            Assert.True(expectedReason == plan.DecisionReason, $"case {id}: reason mismatch");
            Assert.True(expectedHistoryMode == plan.EffectiveModeForHistory, $"case {id}: historyMode mismatch");
        }
    }

    [Fact]
    public void SharedModeFallbackCases_MatchSpec()
    {
        using var doc = LoadFixture();
        var cases = doc.RootElement.GetProperty("mode_fallback_cases");
        Assert.True(cases.GetArrayLength() >= 18);

        foreach (var item in cases.EnumerateArray())
        {
            var id = item.GetProperty("id").GetString()!;
            var instruction = item.GetProperty("instruction").GetString()!;
            AssistMode? expected = item.GetProperty("expected").ValueKind == JsonValueKind.String
                ? ParseAssistMode(item.GetProperty("expected").GetString())
                : null;
            var actual = AssistModeFallback.Infer(instruction);
            Assert.True(expected == actual, $"case {id}: instruction='{instruction}', expected={expected}, actual={actual}");
        }
    }

    private static AssistMode? ParseAssistMode(string? raw) => raw switch
    {
        "rewrite" => AssistMode.Rewrite,
        "reply" => AssistMode.Reply,
        _ => null,
    };

    [Fact]
    public void IntentTasksSeparateRoutingFromCommitAndFaultInjection()
    {
        using var doc = LoadFixture();
        var tasks = doc.RootElement.GetProperty("intent_tasks");
        Assert.Equal(40, tasks.GetArrayLength());
        var groups = new HashSet<int>();
        int holdout = 0, protectedDev = 0, protectedHoldout = 0;
        foreach (var row in tasks.EnumerateArray())
        {
            Assert.True(groups.Add(row.GetProperty("group").GetInt32()));
            var blind = row.GetProperty("split").GetString() == "holdout";
            if (blind) holdout++;
            var selection = row.GetProperty("selection").GetString()!;
            foreach (var intent in new[] { "dictate", "rewrite", "reply" })
            {
                var instruction = row.GetProperty(intent).GetString()!;
                Assert.False(string.IsNullOrWhiteSpace(instruction));
                var probe = intent == "dictate" ? SelectionProbeOutcome.None : SelectionProbeOutcome.Valid(selection.Length);
                var route = AssistTriggerRouter.Route(true, AssistTrigger.SharedHotkey, HotkeySlot.Dictation, false, probe, false, true);
                Assert.Equal(intent == "dictate" ? AssistRouteKind.Dictate : AssistRouteKind.Selection, route.Kind);
                if (intent == "dictate") continue;

                var tag = ParseAssistMode(intent);
                foreach (var confidence in Enum.GetValues<EditabilityConfidence>())
                {
                    ResultDestination Commit(AssistMode? mode, bool truncated = false) =>
                        ResultDisposition.DecideForCommit(confidence, mode, instruction, truncated).Destination;
                    var canReplace = confidence == EditabilityConfidence.Editable && tag == AssistMode.Rewrite;
                    Assert.Equal(canReplace ? ResultDestination.ReplaceInPlace : ResultDestination.ResultCard, Commit(tag));
                    Assert.Equal(ResultDestination.ResultCard, Commit(null));
                    Assert.Equal(ResultDestination.ResultCard, Commit(tag, true));
                    if (confidence == EditabilityConfidence.Editable && tag == AssistMode.Reply &&
                        Commit(AssistMode.Rewrite) == ResultDestination.ResultCard)
                    {
                        if (blind) protectedHoldout++;
                        else protectedDev++;
                    }
                }
            }
        }
        Assert.Equal(14, holdout);
        // 错标注入只衡量本地保护覆盖，不能代表模型准确率。
        Assert.True(protectedDev >= 18 && protectedHoldout >= 6, $"protected: dev={protectedDev}/26 holdout={protectedHoldout}/14");
    }

    [Theory]
    [InlineData("请帮我回复他，周五可以", true)]
    [InlineData("请解释一下这段代码", true)]
    [InlineData("翻译，不对，替我回她说改天", true)]
    [InlineData("把帮我回她说改天改得委婉", false)]
    [InlineData("不要回复他", false)]
    [InlineData("帮我回复他，不对，翻译成中文", false)]
    [InlineData("改成「回复他」", false)]
    public void ReplyGuardRespectsReversalsAndQuotes(string request, bool expected) =>
        Assert.Equal(expected, ResultDisposition.IsExplicitReply(request));

    [Fact]
    public void CommitChecks()
    {
        using var doc = LoadFixture();
        foreach (var row in doc.RootElement.GetProperty("commit_checks").EnumerateArray())
        {
            var instruction = row.GetProperty("instruction").GetString()!;
            var plan = ResultDisposition.DecideForCommit(EditabilityConfidence.Editable, AssistMode.Rewrite,
                instruction, false,
                row.TryGetProperty("original", out var original) ? original.GetString() : null,
                row.TryGetProperty("output", out var output) ? output.GetString() : null);
            var expected = row.GetProperty("expected").GetString() == "replace"
                ? ResultDestination.ReplaceInPlace : ResultDestination.ResultCard;
            Assert.True(expected == plan.Destination, instruction);
        }
    }

    // 固定模型误标，逐题检查漏拦和误降级，不能用其他题的改善抵消回退。
    [Fact]
    public void OralVariantsUnderForcedRewrite()
    {
        using var doc = LoadFixture();
        foreach (var row in doc.RootElement.GetProperty("intent_tasks").EnumerateArray())
        {
            foreach (var intent in new[] { "reply", "rewrite" })
            {
                var text = row.GetProperty(intent).GetString()!;
                var variants = new List<string> { text, string.Concat(text.Where(c => !"，。？！、,.!?：:；;".Contains(c))) };
                if (!char.IsAscii(text[0]))
                {
                    variants.Add("那个，" + text);
                    variants.Add(text.Trim('。', '.', '!', '！', '?', '？') + "吧");
                }
                var expected = intent == "rewrite" ? ResultDestination.ReplaceInPlace : ResultDestination.ResultCard;
                foreach (var instruction in variants)
                {
                    var plan = ResultDisposition.DecideForCommit(EditabilityConfidence.Editable,
                        AssistMode.Rewrite, instruction, false);
                    Assert.True(expected == plan.Destination, instruction);
                }
            }
        }
    }
}
