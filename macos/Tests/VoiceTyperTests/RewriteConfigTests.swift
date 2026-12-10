import XCTest
import Yams
@testable import VoiceTyper

/// 覆盖 `REWRITE_MODE_SPEC.md` §3.2（16 行路由真值表）、§4（配置解析与热更新作用域）、
/// §5.2（动态预算）、§6.1（XML 组装与防逃逸）、§5.3（输出安全熔断），全部由共享夹具 `rewrite_cases.json` 驱动。
final class RewriteConfigTests: XCTestCase {
    // MARK: - 共享夹具模型

    private struct RewriteFixture: Decodable {
        let version: Int
        let routing_cases: [RoutingCase]
        let resolver_cases: [ResolverCase]
        let prompt_assembly_cases: [PromptAssemblyCase]
        let output_validation_cases: [OutputValidationCase]
        let budget_cases: [BudgetCase]
        let envelope_restore_cases: [EnvelopeRestoreCase]
    }

    private struct RoutingCase: Decodable {
        let id: String
        let rewrite_enabled: Bool
        let slot: String
        let trigger: String
        let is_secure_field: Bool
        let probe: String
        let probe_char_count: Int?
        let allow_without_selection: Bool
        let llm_configured: Bool
        let expected_decision: String
        let expected_reject_reason: String?
    }

    private struct ResolverCase: Decodable {
        let id: String
        let correction_enabled: Bool
        let correction_base_url: String
        let correction_model: String
        let correction_key: String
        let llm_source: String
        let rewrite_base_url: String
        let rewrite_model: String
        let rewrite_key: String
        let expected_ok: Bool
        let expected_url: String?
        let expected_model: String?
        let expected_key: String?
        let expected_issue: String?
    }

    private struct PromptAssemblyCase: Decodable {
        let id: String
        let mode: String
        let scene: String
        let glossary: [String]
        let read_only: Bool?
        let max_output_tokens: Int?
        let selected_text: String?
        let instruction: String
        let expected: String
    }

    private struct OutputValidationCase: Decodable {
        let id: String
        let raw_content: String
        let original_selected_text: String?
        let finish_reason: String?
        let allow_partial_on_length: Bool?
        let expected_ok: Bool
        let expected_text: String?
        let expected_failure: String?
    }

    private struct BudgetCase: Decodable {
        let id: String
        let mode: String
        let selection_chars: Int
        let configured_max_tokens: Int
        let configured_timeout: Double
        let allow_thinking: Bool
        let expected_max_tokens: Int
        let expected_timeout: Double
    }

    private struct EnvelopeRestoreCase: Decodable {
        let id: String
        let original: String
        let rewritten: String
        let expected: String
    }

    private func loadFixture() throws -> RewriteFixture {
        let url = try XCTUnwrap(
            Bundle(for: type(of: self)).url(forResource: "rewrite_cases", withExtension: "json"),
            "缺少必需共享夹具 rewrite_cases.json"
        )
        let data = try Data(contentsOf: url)
        return try JSONDecoder().decode(RewriteFixture.self, from: data)
    }

    // MARK: - 1. 路由真值表（§3.2 16 行）

    func testSharedRoutingCasesMatchSpecTruthTable() throws {
        let fixture = try loadFixture()
        XCTAssertGreaterThanOrEqual(fixture.routing_cases.count, 16)

        for item in fixture.routing_cases {
            let slot = try XCTUnwrap(HotkeySlot(rawValue: item.slot), "未知 slot: \(item.slot)")
            let trigger = try XCTUnwrap(RewriteTriggerMode(rawValue: item.trigger), "未知 trigger: \(item.trigger)")
            let probe = parseProbe(item.probe, count: item.probe_char_count ?? 10)
            let decision = RewriteTriggerRouter.route(
                rewriteEnabled: item.rewrite_enabled,
                trigger: trigger,
                slot: slot,
                isSecureField: item.is_secure_field,
                probe: probe,
                allowWithoutSelection: item.allow_without_selection,
                llmConfigured: item.llm_configured
            )

            switch item.expected_decision {
            case "dictate":
                XCTAssertEqual(decision, .dictate, "case \(item.id)")
            case "rewrite":
                XCTAssertEqual(decision, .rewrite, "case \(item.id)")
            case "generate":
                XCTAssertEqual(decision, .generate, "case \(item.id)")
            case "reject":
                let reasonRaw = try XCTUnwrap(item.expected_reject_reason, "case \(item.id) 缺 expected_reject_reason")
                let reason = try XCTUnwrap(RewriteRouteDecision.RejectReason(rawValue: reasonRaw), "未知 reject_reason: \(reasonRaw)")
                XCTAssertEqual(decision, .reject(reason), "case \(item.id)")
            default:
                XCTFail("未知 expected_decision: \(item.expected_decision)")
            }
        }
    }

    private func parseProbe(_ raw: String, count: Int) -> SelectionProbeOutcome {
        switch raw {
        case "none": return .none
        case "unavailable": return .unavailable
        case "whitespace_only": return .whitespaceOnly
        case "valid": return .valid(charCount: count)
        case "oversized": return .oversized(charCount: count)
        case "secure_field": return .secureField
        case "blocked_sensitive_clipboard": return .blockedSensitiveClipboard
        case "blocked_terminal": return .blockedTerminal
        default:
            XCTFail("未知 probe 类型: \(raw)")
            return .none
        }
    }

    // MARK: - 2. 三档 LLM 解析（§4.3）

    func testSharedResolverCases() throws {
        let fixture = try loadFixture()
        XCTAssertFalse(fixture.resolver_cases.isEmpty)

        for item in fixture.resolver_cases {
            let source = try XCTUnwrap(RewriteLLMSource(rawValue: item.llm_source))
            let correction = LLMConfig(
                enabled: item.correction_enabled,
                baseURL: item.correction_base_url,
                model: item.correction_model
            )
            var rewrite = RewriteConfig()
            rewrite.llmSource = source
            rewrite.llm.baseURL = item.rewrite_base_url
            rewrite.llm.model = item.rewrite_model

            let result = RewriteLLMResolver.resolve(
                correction: correction,
                correctionKey: item.correction_key,
                rewrite: rewrite,
                rewriteKey: item.rewrite_key
            )

            if item.expected_ok {
                guard case .success(let resolved) = result else {
                    XCTFail("case \(item.id) 应成功，实际失败：\(result)")
                    continue
                }
                XCTAssertEqual(resolved.chatCompletionsURL.absoluteString, item.expected_url, "case \(item.id)")
                XCTAssertEqual(resolved.model, item.expected_model, "case \(item.id)")
                XCTAssertEqual(resolved.apiKey, item.expected_key, "case \(item.id)")
                XCTAssertEqual(resolved.source, source, "case \(item.id)")
            } else {
                guard case .failure(let issue) = result else {
                    XCTFail("case \(item.id) 应失败，实际成功")
                    continue
                }
                XCTAssertEqual(issue.code, item.expected_issue, "case \(item.id)")
            }
        }
    }

    // MARK: - 3. Prompt XML 组装与防逃逸（§6.1）

    func testSharedPromptAssemblyCases() throws {
        let fixture = try loadFixture()
        XCTAssertFalse(fixture.prompt_assembly_cases.isEmpty)

        for item in fixture.prompt_assembly_cases {
            let scene = try XCTUnwrap(AppSceneCategory(rawValue: item.scene))
            let actual = LLMRewriter.userMessage(
                selectedText: item.mode == "rewrite" ? item.selected_text : nil,
                instruction: item.instruction,
                glossary: item.glossary,
                scene: scene,
                isReadOnly: item.read_only ?? false,
                maxOutputTokens: item.max_output_tokens
            )
            XCTAssertEqual(actual, item.expected, "case \(item.id)")
        }
    }

    // MARK: - 4. 输出安全校验与熔断（§5.3）

    func testSharedOutputValidationCases() throws {
        let fixture = try loadFixture()
        XCTAssertFalse(fixture.output_validation_cases.isEmpty)

        for item in fixture.output_validation_cases {
            let result = LLMRewriter.validateOutput(
                item.raw_content,
                originalSelectedText: item.original_selected_text,
                finishReason: item.finish_reason,
                allowPartialOnLength: item.allow_partial_on_length ?? false
            )
            if item.expected_ok {
                guard case .success(let cleaned) = result else {
                    XCTFail("case \(item.id) 应通过校验，实际失败：\(result)")
                    continue
                }
                XCTAssertEqual(cleaned, item.expected_text, "case \(item.id)")
            } else {
                guard case .failure(let reason) = result else {
                    XCTFail("case \(item.id) 应被拒止，实际返回：\(result)")
                    continue
                }
                XCTAssertEqual(reason.rawValue, item.expected_failure, "case \(item.id)")
            }
        }
    }

    // MARK: - 5. 动态预算（§5.2）

    func testSharedBudgetCases() throws {
        let fixture = try loadFixture()
        XCTAssertFalse(fixture.budget_cases.isEmpty)

        for item in fixture.budget_cases {
            let mode = try XCTUnwrap(RewriteMode(rawValue: item.mode))
            let maxTokens = LLMRewriter.effectiveMaxTokens(
                configured: item.configured_max_tokens,
                selectionCharCount: item.selection_chars,
                mode: mode
            )
            let timeout = LLMRewriter.effectiveTimeout(
                configured: item.configured_timeout,
                selectionCharCount: item.selection_chars,
                mode: mode,
                allowThinking: item.allow_thinking
            )
            XCTAssertEqual(maxTokens, item.expected_max_tokens, "case \(item.id)")
            XCTAssertEqual(timeout, item.expected_timeout, accuracy: 0.0001, "case \(item.id)")
        }
    }

    // MARK: - 5.5 选区首尾空白/换行信封还原与 CRLF 归一（RW-D19）

    func testSharedEnvelopeRestoreCases() throws {
        let fixture = try loadFixture()
        XCTAssertFalse(fixture.envelope_restore_cases.isEmpty)

        for item in fixture.envelope_restore_cases {
            let actual = LLMRewriter.restoreSelectionEnvelope(item.rewritten, original: item.original)
            XCTAssertEqual(actual, item.expected, "case \(item.id)")
        }
    }

    // MARK: - 6. ConfigChangeScope 热更新域隔离（§4.5）

    func testConfigChangeScopeSeparatesRewriteFromHotkeyRestart() {
        let base = AppConfig()

        // 仅改写模型参数变化：只进 .rewrite，不重启全局热键 tap
        var llmOnly = base
        llmOnly.rewrite.llm.temperature = 0.7
        let llmScope = ConfigChangeScope.diff(from: base, to: llmOnly, llmAPIKeyChanged: false)
        XCTAssertTrue(llmScope.contains(.rewrite))
        XCTAssertFalse(llmScope.contains(.hotkey))
        XCTAssertFalse(llmScope.requiresHotkeyRestart)

        // 切换 rewrite.enabled 或 trigger：进入 .hotkey 与 .rewrite
        var toggled = base
        toggled.rewrite.enabled = true
        let toggleScope = ConfigChangeScope.diff(from: base, to: toggled, llmAPIKeyChanged: false)
        XCTAssertTrue(toggleScope.contains(.hotkey))
        XCTAssertTrue(toggleScope.contains(.rewrite))

        // custom 模式下独立密钥变化：进 .rewrite，不进 .llm 或 .hotkey
        var customConfig = base
        customConfig.rewrite.enabled = true
        customConfig.rewrite.llmSource = .custom
        let keyScope = ConfigChangeScope.diff(
            from: customConfig,
            to: customConfig,
            llmAPIKeyChanged: false,
            rewriteAPIKeyChanged: true
        )
        XCTAssertEqual(keyScope, [.rewrite])
        XCTAssertFalse(keyScope.requiresHotkeyRestart)

        // reuse_correction 模式下开启改写且主密钥变化：同步刷新 .rewrite
        var enabledReuse = base
        enabledReuse.rewrite.enabled = true
        let sharedKeyScope = ConfigChangeScope.diff(
            from: enabledReuse,
            to: enabledReuse,
            llmAPIKeyChanged: true,
            rewriteAPIKeyChanged: false
        )
        XCTAssertTrue(sharedKeyScope.contains(.rewrite))
        XCTAssertFalse(sharedKeyScope.contains(.hotkey))
    }

    // MARK: - 7. 未知枚举值 YAML 容错解码

    func testUnknownRewriteEnumsFallbackSafely() throws {
        let yaml = """
        rewrite:
          enabled: true
          trigger: magic_telepathy
          llm_source: quantum_cloud
          max_selection_chars: 12000
        """
        let decoded = try YAMLDecoder().decode(AppConfig.self, from: yaml)
        XCTAssertTrue(decoded.rewrite.enabled)
        XCTAssertEqual(decoded.rewrite.trigger, .sharedHotkey)
        XCTAssertEqual(decoded.rewrite.llmSource, .reuseCorrection)
        XCTAssertEqual(decoded.rewrite.maxSelectionChars, 12000)
    }
}
