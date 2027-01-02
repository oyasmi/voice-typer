import XCTest
import Yams
@testable import VoiceTyper

/// 覆盖 `dev-docs/specs/005-assist-mode/design.md` 路由真值表、三档模型解析、动态预算、XML 组装与防逃逸、输出安全熔断、
/// 首行 `<mode>` 终稿与流式解析、结果去向裁决表及本地模式兜底，全部由共享夹具 `assist_cases.json` 驱动。
final class AssistConfigTests: XCTestCase {
    // MARK: - 共享夹具模型

    private struct AssistFixture: Decodable {
        let version: Int
        let intent_tasks: [IntentTask]
        let commit_checks: [CommitCheck]
        let routing_cases: [RoutingCase]
        let resolver_cases: [ResolverCase]
        let prompt_assembly_cases: [PromptAssemblyCase]
        let output_validation_cases: [OutputValidationCase]
        let budget_cases: [BudgetCase]
        let envelope_restore_cases: [EnvelopeRestoreCase]
        let assist_mode_parse_cases: [AssistModeParseCase]
        let disposition_cases: [DispositionCase]
        let mode_fallback_cases: [ModeFallbackCase]
    }

    private struct RoutingCase: Decodable {
        let id: String
        let rewrite_enabled: Bool
        let slot: String
        let trigger: String
        let is_secure_field: Bool
        let probe: String
        let probe_char_count: Int?
        let generate_without_selection: Bool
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
        let expected_mode: String?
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

    private struct AssistModeParseCase: Decodable {
        let id: String
        let kind: String
        let input: String
        let expected_mode: String?
        let expected_body: String?
        let expected_stripped_unknown: Bool?
        let expected_decided: Bool?
        let expected_preview: String?
    }

    private struct DispositionCase: Decodable {
        let id: String
        let editability: String
        let mode: String?
        let fallback: String?
        let is_truncated: Bool
        let expected_destination: String
        let expected_title: String?
        let expected_keycap: String?
        let expected_enter_armed: Bool
        let expected_reason: String
        let expected_history_mode: String
    }

    private struct ModeFallbackCase: Decodable {
        let id: String
        let instruction: String
        let expected: String?
    }

    private func loadFixture() throws -> AssistFixture {
        let url = try XCTUnwrap(
            Bundle(for: type(of: self)).url(forResource: "assist_cases", withExtension: "json"),
            "缺少必需共享夹具 assist_cases.json"
        )
        let data = try Data(contentsOf: url)
        return try JSONDecoder().decode(AssistFixture.self, from: data)
    }

    // MARK: - 路由真值表（16 行）

    func testSharedRoutingCasesMatchSpecTruthTable() throws {
        let fixture = try loadFixture()
        XCTAssertGreaterThanOrEqual(fixture.routing_cases.count, 16)

        for item in fixture.routing_cases {
            let slot: HotkeySlot = (item.slot == "rewrite" || item.slot == "assist") ? .assist : .dictation
            let trigger = try XCTUnwrap(AssistTrigger(rawValue: item.trigger), "未知 trigger: \(item.trigger)")
            let probe = parseProbe(item.probe, count: item.probe_char_count ?? 10)
            let decision = AssistTriggerRouter.route(
                assistEnabled: item.rewrite_enabled,
                trigger: trigger,
                slot: slot,
                isSecureField: item.is_secure_field,
                probe: probe,
                generateWithoutSelection: item.generate_without_selection,
                llmConfigured: item.llm_configured
            )

            switch item.expected_decision {
            case "dictate":
                XCTAssertEqual(decision, .dictate, "case \(item.id)")
            case "rewrite":
                XCTAssertEqual(decision, .selection, "case \(item.id)")
            case "generate":
                XCTAssertEqual(decision, .generate, "case \(item.id)")
            case "reject":
                let reasonRaw = try XCTUnwrap(item.expected_reject_reason, "case \(item.id) 缺 expected_reject_reason")
                let reason = try XCTUnwrap(AssistRouteDecision.RejectReason(rawValue: reasonRaw), "未知 reject_reason: \(reasonRaw)")
                XCTAssertEqual(decision, .reject(reason), "case \(item.id)")
            default:
                XCTFail("未知 expected_decision: \(item.expected_decision)")
            }
        }
    }

    private func parseProbe(_ raw: String, count: Int) -> SelectionProbeOutcome {
        switch raw {
        case "conflict": return .conflict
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

    // MARK: - 三档 LLM 解析

    func testSharedResolverCases() throws {
        let fixture = try loadFixture()
        XCTAssertFalse(fixture.resolver_cases.isEmpty)

        for item in fixture.resolver_cases {
            let source = try XCTUnwrap(AssistLLMSource(rawValue: item.llm_source))
            let correction = LLMConfig(
                enabled: item.correction_enabled,
                baseURL: item.correction_base_url,
                model: item.correction_model
            )
            var assist = AssistConfig()
            assist.llmSource = source
            assist.llm.baseURL = item.rewrite_base_url
            assist.llm.model = item.rewrite_model

            let result = AssistLLMResolver.resolve(
                correction: correction,
                correctionKey: item.correction_key,
                assist: assist,
                assistKey: item.rewrite_key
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

    // MARK: - Prompt XML 组装与防逃逸

    func testSharedPromptAssemblyCases() throws {
        let fixture = try loadFixture()
        XCTAssertFalse(fixture.prompt_assembly_cases.isEmpty)

        for item in fixture.prompt_assembly_cases {
            let scene = try XCTUnwrap(AppSceneCategory(rawValue: item.scene))
            let actual = LLMAssistant.userMessage(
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

    // MARK: - 输出安全校验与熔断

    func testSharedOutputValidationCases() throws {
        let fixture = try loadFixture()
        XCTAssertFalse(fixture.output_validation_cases.isEmpty)

        for item in fixture.output_validation_cases {
            let result = LLMAssistant.validateOutput(
                item.raw_content,
                originalSelectedText: item.original_selected_text,
                finishReason: item.finish_reason,
                allowPartialOnLength: item.allow_partial_on_length ?? false,
                task: .selection
            )
            if item.expected_ok {
                guard case .success(let validated) = result else {
                    XCTFail("case \(item.id) 应通过校验，实际失败：\(result)")
                    continue
                }
                XCTAssertEqual(validated.text, item.expected_text, "case \(item.id)")
                if let expectedModeRaw = item.expected_mode {
                    XCTAssertEqual(validated.mode, AssistMode(rawValue: expectedModeRaw), "case \(item.id)")
                } else {
                    // 注意：部分未显式标注 expected_mode 的旧用例输入不含 <mode>，解析结果自然为 nil。
                    if !item.raw_content.contains("<mode>") {
                        XCTAssertNil(validated.mode, "case \(item.id)")
                    }
                }
            } else {
                guard case .failure(let reason) = result else {
                    XCTFail("case \(item.id) 应被拒止，实际返回：\(result)")
                    continue
                }
                XCTAssertEqual(reason.rawValue, item.expected_failure, "case \(item.id)")
            }
        }
    }

    // MARK: - 动态预算

    func testSharedBudgetCases() throws {
        let fixture = try loadFixture()
        XCTAssertFalse(fixture.budget_cases.isEmpty)

        for item in fixture.budget_cases {
            let mode: AssistTask = item.mode == "generate" ? .generate : .selection
            let maxTokens = LLMAssistant.effectiveMaxTokens(
                configured: item.configured_max_tokens,
                selectionCharCount: item.selection_chars,
                mode: mode
            )
            let timeout = LLMAssistant.effectiveTimeout(
                configured: item.configured_timeout,
                selectionCharCount: item.selection_chars,
                mode: mode,
                allowThinking: item.allow_thinking
            )
            XCTAssertEqual(maxTokens, item.expected_max_tokens, "case \(item.id)")
            XCTAssertEqual(timeout, item.expected_timeout, accuracy: 0.0001, "case \(item.id)")
        }
    }

    // MARK: - 选区首尾空白/换行信封还原与 CRLF 归一

    func testSharedEnvelopeRestoreCases() throws {
        let fixture = try loadFixture()
        XCTAssertFalse(fixture.envelope_restore_cases.isEmpty)

        for item in fixture.envelope_restore_cases {
            let actual = LLMAssistant.restoreSelectionEnvelope(item.rewritten, original: item.original)
            XCTAssertEqual(actual, item.expected, "case \(item.id)")
        }
    }

    // MARK: - 首行 <mode> 终稿与流式前缀解析

    func testSharedAssistModeParseCases() throws {
        let fixture = try loadFixture()
        XCTAssertGreaterThanOrEqual(fixture.assist_mode_parse_cases.count, 18)

        for item in fixture.assist_mode_parse_cases {
            let expectedMode = item.expected_mode.flatMap { AssistMode(rawValue: $0) }
            if item.kind == "final" {
                let parsed = AssistModeParser.parseHeader(item.input)
                XCTAssertEqual(parsed.mode, expectedMode, "case \(item.id)")
                XCTAssertEqual(parsed.body, item.expected_body, "case \(item.id)")
                XCTAssertEqual(parsed.strippedUnknownTag, item.expected_stripped_unknown, "case \(item.id)")
            } else if item.kind == "stream" {
                let inspected = AssistStreamParser.inspect(item.input)
                XCTAssertEqual(inspected.isModeDecided, item.expected_decided, "case \(item.id)")
                XCTAssertEqual(inspected.mode, expectedMode, "case \(item.id)")
                XCTAssertEqual(inspected.preview, item.expected_preview, "case \(item.id)")
            } else {
                XCTFail("未知 assist_mode_parse kind: \(item.kind)")
            }
        }
    }

    // MARK: - 结果去向与截断判定表

    func testSharedDispositionCases() throws {
        let fixture = try loadFixture()
        XCTAssertGreaterThanOrEqual(fixture.disposition_cases.count, 16)

        for item in fixture.disposition_cases {
            let editability: EditabilityConfidence
            switch item.editability {
            case "editable": editability = .editable
            case "read_only", "readonly": editability = .readOnly
            case "uncertain": editability = .uncertain
            default:
                XCTFail("未知 editability: \(item.editability)")
                continue
            }
            let mode = item.mode.flatMap { AssistMode(rawValue: $0) }
            let fallback = item.fallback.flatMap { AssistMode(rawValue: $0) }
            let plan = ResultDisposition.decide(
                editability: editability,
                mode: mode,
                fallback: fallback,
                isTruncated: item.is_truncated
            )

            let expectedDest = try XCTUnwrap(DictationMetrics.ResultDestination(rawValue: item.expected_destination))
            let expectedTitle = item.expected_title.flatMap { ResultCardTitleKind(rawValue: $0) }
            let expectedKeycap = item.expected_keycap.flatMap { ResultCardKeycapKind(rawValue: $0) }
            let expectedReason = try XCTUnwrap(DictationMetrics.AssistDispositionReason(rawValue: item.expected_reason))
            let expectedHistoryMode = try XCTUnwrap(AssistMode(rawValue: item.expected_history_mode))

            XCTAssertEqual(plan.destination, expectedDest, "case \(item.id)")
            XCTAssertEqual(plan.cardTitle, expectedTitle, "case \(item.id)")
            XCTAssertEqual(plan.cardKeycap, expectedKeycap, "case \(item.id)")
            XCTAssertEqual(plan.enterArmed, item.expected_enter_armed, "case \(item.id)")
            XCTAssertEqual(plan.decisionReason, expectedReason, "case \(item.id)")
            XCTAssertEqual(plan.effectiveModeForHistory, expectedHistoryMode, "case \(item.id)")
        }
    }

    // MARK: - 本地保守兜底模式推断

    func testSharedModeFallbackCases() throws {
        let fixture = try loadFixture()
        XCTAssertGreaterThanOrEqual(fixture.mode_fallback_cases.count, 18)

        for item in fixture.mode_fallback_cases {
            let expected = item.expected.flatMap { AssistMode(rawValue: $0) }
            let actual = AssistModeFallback.infer(item.instruction)
            XCTAssertEqual(actual, expected, "case \(item.id)")
        }
    }

    // MARK: - ConfigChangeScope 热更新域隔离

    func testConfigChangeScopeSeparatesRewriteFromHotkeyRestart() {
        let base = AppConfig()

        // 仅改写与回复模型参数变化：只进 .assist，不重启全局热键 tap
        var llmOnly = base
        llmOnly.assist.llm.temperature = 0.7
        let llmScope = ConfigChangeScope.diff(from: base, to: llmOnly, llmAPIKeyChanged: false)
        XCTAssertTrue(llmScope.contains(.assist))
        XCTAssertFalse(llmScope.contains(.hotkey))
        XCTAssertFalse(llmScope.requiresHotkeyRestart)

        // 切换 assist.enabled 或 trigger：进入 .hotkey 与 .assist
        var toggled = base
        toggled.assist.enabled = false
        let toggleScope = ConfigChangeScope.diff(from: base, to: toggled, llmAPIKeyChanged: false)
        XCTAssertTrue(toggleScope.contains(.hotkey))
        XCTAssertTrue(toggleScope.contains(.assist))

        // custom 模式下独立密钥变化：进 .assist，不进 .llm 或 .hotkey
        var customConfig = base
        customConfig.assist.enabled = true
        customConfig.assist.llmSource = .custom
        let keyScope = ConfigChangeScope.diff(
            from: customConfig,
            to: customConfig,
            llmAPIKeyChanged: false,
            assistAPIKeyChanged: true
        )
        XCTAssertEqual(keyScope, [.assist])
        XCTAssertFalse(keyScope.requiresHotkeyRestart)

        // reuse_correction 模式下开启改写与回复且主密钥变化：同步刷新 .assist
        var enabledReuse = base
        enabledReuse.assist.enabled = true
        let sharedKeyScope = ConfigChangeScope.diff(
            from: enabledReuse,
            to: enabledReuse,
            llmAPIKeyChanged: true,
            assistAPIKeyChanged: false
        )
        XCTAssertTrue(sharedKeyScope.contains(.assist))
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
        XCTAssertTrue(decoded.assist.enabled)
        XCTAssertEqual(decoded.assist.trigger, .sharedHotkey)
        XCTAssertEqual(decoded.assist.llmSource, .reuseCorrection)
        XCTAssertEqual(decoded.assist.maxSelectionChars, 12000)
    }

    private struct IntentTask: Decodable {
        let group: Int
        let split, selection, dictate, rewrite, reply: String
    }

    func testSharedIntentTasksAndCommitFaults() throws {
        let tasks = try loadFixture().intent_tasks
        XCTAssertEqual(tasks.count, 40)
        XCTAssertEqual(Set(tasks.map(\.group)).count, 40)
        XCTAssertEqual(tasks.filter { $0.split == "holdout" }.count, 14)
        var protectedDev = 0, protectedHoldout = 0
        for row in tasks {
            let inputs: [(String, AssistMode?)] = [(row.dictate, nil), (row.rewrite, .rewrite), (row.reply, .reply)]
            for (instruction, tag) in inputs {
                XCTAssertFalse(instruction.isEmpty)
                let route = AssistTriggerRouter.route(
                    assistEnabled: true, trigger: .sharedHotkey, slot: .dictation, isSecureField: false,
                    probe: tag == nil ? .none : .valid(charCount: row.selection.count),
                    generateWithoutSelection: false, llmConfigured: true
                )
                XCTAssertEqual(route, tag == nil ? .dictate : .selection)
                guard let tag else { continue }
                for confidence in [EditabilityConfidence.editable, .readOnly, .uncertain] {
                    func commit(_ mode: AssistMode?, truncated: Bool = false) -> DictationMetrics.ResultDestination {
                        ResultDisposition.decideForCommit(
                            editability: confidence, mode: mode, instruction: instruction, isTruncated: truncated
                        ).destination
                    }
                    let canReplace = confidence == .editable && tag == .rewrite
                    XCTAssertEqual(commit(tag), canReplace ? .replaceInPlace : .resultCard)
                    XCTAssertEqual(commit(nil), .resultCard)
                    XCTAssertEqual(commit(tag, truncated: true), .resultCard)
                    if confidence == .editable, tag == .reply, commit(.rewrite) == .resultCard {
                        if row.split == "holdout" { protectedHoldout += 1 } else { protectedDev += 1 }
                    }
                }
            }
        }
        XCTAssertGreaterThanOrEqual(protectedDev, 18)
        XCTAssertGreaterThanOrEqual(protectedHoldout, 6)
    }

    func testReplyGuardRespectsReversalsAndQuotedCommands() {
        for request in ["请帮我回复他，周五可以", "请解释一下这段代码", "翻译，不对，替我回她说改天"] {
            XCTAssertTrue(ResultDisposition.isExplicitReply(request))
        }
        for instruction in ["把帮我回她说改天改得委婉", "不要回复他", "帮我回复他，不对，翻译成中文", "改成「回复他」"] {
            XCTAssertFalse(ResultDisposition.isExplicitReply(instruction))
        }
    }

    private struct CommitCheck: Decodable {
        let instruction: String
        let original: String?
        let output: String?
        let expected: String
    }

    func testCommitChecks() throws {
        for row in try loadFixture().commit_checks {
            let plan = ResultDisposition.decideForCommit(
                editability: .editable, mode: .rewrite, instruction: row.instruction, isTruncated: false,
                original: row.original, output: row.output
            )
            XCTAssertEqual(plan.destination.rawValue, row.expected, row.instruction)
        }
    }

    /// 固定模型误标，逐题检查漏拦和误降级，不能用其他题的改善抵消回退。
    func testOralVariantsUnderForcedRewrite() throws {
        for task in try loadFixture().intent_tasks {
            for (text, rewrite) in [(task.reply, false), (task.rewrite, true)] {
                var variants = [text, text.filter { !"，。？！、,.!?：:；;".contains($0) }]
                if text.unicodeScalars.first?.isASCII == false {
                    variants += ["那个，" + text, text.trimmingCharacters(in: CharacterSet(charactersIn: "。.!！?？")) + "吧"]
                }
                for instruction in variants {
                    let plan = ResultDisposition.decideForCommit(
                        editability: .editable, mode: .rewrite, instruction: instruction, isTruncated: false)
                    XCTAssertEqual(plan.destination, rewrite ? .replaceInPlace : .resultCard, instruction)
                }
            }
        }
    }
}
