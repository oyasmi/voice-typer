using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>
/// 读取跨平台必需共享夹具 <c>Fixtures/rewrite_cases.json</c>（RW-D13），验证 Windows 侧的
/// 路由真值表、三档 LLM 解析、XML 组装与防逃逸、输出安全熔断及动态预算与 macOS 完全一致。
/// </summary>
public class RewriteConfigTests
{
    private static JsonDocument LoadFixture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "rewrite_cases.json");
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
            var slot = item.GetProperty("slot").GetString() == "rewrite" ? HotkeySlot.Rewrite : HotkeySlot.Dictation;
            var trigger = RewriteTriggerModeExtensions.Parse(item.GetProperty("trigger").GetString());
            var isSecure = item.GetProperty("is_secure_field").GetBoolean();
            int count = item.TryGetProperty("probe_char_count", out var cntEl) && cntEl.ValueKind == JsonValueKind.Number
                ? cntEl.GetInt32() : 10;
            var probe = ParseProbe(item.GetProperty("probe").GetString()!, count);
            var allowWithout = item.GetProperty("allow_without_selection").GetBoolean();
            var llmConfigured = item.GetProperty("llm_configured").GetBoolean();

            var decision = RewriteTriggerRouter.Route(
                enabled, trigger, slot, isSecure, probe, allowWithout, llmConfigured);

            var expected = item.GetProperty("expected_decision").GetString();
            switch (expected)
            {
                case "dictate":
                    Assert.True(decision.Kind == RewriteRouteKind.Dictate, $"case {id}: actual={decision}");
                    break;
                case "rewrite":
                    Assert.True(decision.Kind == RewriteRouteKind.Rewrite, $"case {id}: actual={decision}");
                    break;
                case "generate":
                    Assert.True(decision.Kind == RewriteRouteKind.Generate, $"case {id}: actual={decision}");
                    break;
                case "reject":
                    Assert.True(decision.Kind == RewriteRouteKind.Reject, $"case {id}: actual={decision}");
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
            var rewrite = new RewriteConfig
            {
                LlmSource = item.GetProperty("llm_source").GetString()!,
                Llm = new RewriteLlmConfig
                {
                    BaseUrl = item.GetProperty("rewrite_base_url").GetString()!,
                    Model = item.GetProperty("rewrite_model").GetString()!,
                },
            };

            var result = RewriteLlmResolver.Resolve(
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
            var actual = LlmRewriter.UserMessage(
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
            var (ok, cleaned, failReason) = LlmRewriter.ValidateOutput(raw, original, finishReason, allowPartialOnLength);
            bool expectedOk = item.GetProperty("expected_ok").GetBoolean();
            Assert.Equal(expectedOk, ok);
            if (expectedOk)
            {
                Assert.Equal(item.GetProperty("expected_text").GetString(), cleaned);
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
                ? RewriteMode.Generate
                : RewriteMode.Rewrite;
            var chars = item.GetProperty("selection_chars").GetInt32();
            var cfgTokens = item.GetProperty("configured_max_tokens").GetInt32();
            var cfgTimeout = item.GetProperty("configured_timeout").GetDouble();
            var allowThinking = item.GetProperty("allow_thinking").GetBoolean();

            Assert.Equal(
                item.GetProperty("expected_max_tokens").GetInt32(),
                LlmRewriter.EffectiveMaxTokens(cfgTokens, chars, mode));
            Assert.Equal(
                item.GetProperty("expected_timeout").GetDouble(),
                LlmRewriter.EffectiveTimeout(cfgTimeout, chars, mode, allowThinking),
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
            var actual = LlmRewriter.RestoreSelectionEnvelope(rewritten, original);
            Assert.Equal(expected, actual);
            Assert.False(string.IsNullOrEmpty(id));
        }
    }
}
