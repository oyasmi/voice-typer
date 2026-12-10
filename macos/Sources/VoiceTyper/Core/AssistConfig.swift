import Foundation

/// 全局热键槽位（AS-6 / AS-D11）：同一时刻至多只有一个槽位处于活跃会话。
enum HotkeySlot: String, Equatable, Hashable, Sendable {
    case dictation
    case assist
}

/// 改写模式的触发方式（AS-D2）。
enum AssistTrigger: String, Codable, CaseIterable, Equatable, Sendable {
    /// 复用主听写热键：按下时仅做只读 L1 选区探测，有选区进改写，无选区进常规听写。
    case sharedHotkey = "shared_hotkey"
    /// 使用独立专属改写热键：L1 落空时走 L2 安全剪贴板兜底，并可选开启无选区直接生成。
    case dedicatedHotkey = "dedicated_hotkey"
}

/// 改写模式的 LLM 来源档位（AS-D5）。
enum AssistLLMSource: String, Codable, CaseIterable, Equatable, Sendable {
    /// 沿用日常校对的 Base URL、模型与主密钥槽（不要求 `llm.enabled == true`）。
    case reuseCorrection = "reuse_correction"
    /// 沿用日常校对的 Base URL 与主密钥槽，仅覆写改写模型名称。
    case sameProviderModel = "same_provider_model"
    /// 独立 Base URL、独立模型名与独立密钥槽 `rewrite_llm_api_key`。
    case custom
}

/// 改写与回复专属 LLM 参数配置（AS-2）。API Key 不落 YAML，独立存于 Keychain `assist_llm_api_key`。
struct AssistLLMConfig: Codable, Equatable, Sendable {
    var baseURL: String
    var model: String
    var temperature: Double
    var maxTokens: Int
    var timeout: Double
    /// 独立 SSE 流式预览开关，不与 `llm.stream` 耦合；新装默认开启（AS-D29）。
    var stream: Bool
    /// 是否允许推理模型开启思考（AS-D7）：false 发送 `thinking: disabled`，true 省略该字段。
    var allowThinking: Bool

    init(
        baseURL: String = "",
        model: String = "",
        temperature: Double = 0.3,
        maxTokens: Int = 2048,
        timeout: Double = 20.0,
        stream: Bool = true,
        allowThinking: Bool = false
    ) {
        self.baseURL = baseURL
        self.model = model
        self.temperature = temperature
        self.maxTokens = maxTokens
        self.timeout = timeout
        self.stream = stream
        self.allowThinking = allowThinking
    }

    init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        self.baseURL = decodeLossy(container, String.self, forKey: .baseURL, default: "", field: "assist.llm.base_url")
        self.model = decodeLossy(container, String.self, forKey: .model, default: "", field: "assist.llm.model")
        self.temperature = decodeLossy(container, Double.self, forKey: .temperature, default: 0.3, field: "assist.llm.temperature")
        self.maxTokens = decodeLossy(container, Int.self, forKey: .maxTokens, default: 2048, field: "assist.llm.max_tokens")
        self.timeout = decodeLossy(container, Double.self, forKey: .timeout, default: 20.0, field: "assist.llm.timeout")
        self.stream = decodeLossy(container, Bool.self, forKey: .stream, default: true, field: "assist.llm.stream")
        self.allowThinking = decodeLossy(container, Bool.self, forKey: .allowThinking, default: false, field: "assist.llm.allow_thinking")
    }

    enum CodingKeys: String, CodingKey {
        case baseURL = "base_url"
        case model
        case temperature
        case maxTokens = "max_tokens"
        case timeout
        case stream
        case allowThinking = "allow_thinking"
    }
}

/// 「选中文本 + 语音指令改写」模式配置段（AS-2 / AS-D1）。
struct AssistConfig: Codable, Equatable, Sendable {
    static let minSelectionChars = 500
    static let maxSelectionCharsLimit = 20_000
    static let defaultMaxSelectionChars = 8_000

    static let minTemperature = 0.0
    static let maxTemperature = 2.0
    static let defaultTemperature = 0.3

    static let minMaxTokens = 128
    static let maxMaxTokens = 16_384
    static let defaultMaxTokens = 2048

    static let minTimeout = 3.0
    static let maxTimeout = 120.0
    static let defaultTimeout = 20.0

    /// macOS 默认专属改写热键：`⌃⌥Space`（避开 Spotlight 与切换输入法，AS-D11）。
    static var defaultHotkey: HotkeyConfig {
        HotkeyConfig(modifiers: ["ctrl", "alt"], key: "space", mode: .hold)
    }

    var enabled: Bool
    var trigger: AssistTrigger
    var generateWithoutSelection: Bool
    var maxSelectionChars: Int
    var hotkey: HotkeyConfig
    var llmSource: AssistLLMSource
    var llm: AssistLLMConfig

    init(
        enabled: Bool = false,
        trigger: AssistTrigger = .sharedHotkey,
        generateWithoutSelection: Bool = false,
        maxSelectionChars: Int = AssistConfig.defaultMaxSelectionChars,
        hotkey: HotkeyConfig = AssistConfig.defaultHotkey,
        llmSource: AssistLLMSource = .reuseCorrection,
        llm: AssistLLMConfig = .init()
    ) {
        self.enabled = enabled
        self.trigger = trigger
        self.generateWithoutSelection = generateWithoutSelection
        self.maxSelectionChars = maxSelectionChars
        self.hotkey = hotkey
        self.llmSource = llmSource
        self.llm = llm
    }

    init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        self.enabled = decodeLossy(container, Bool.self, forKey: .enabled, default: false, field: "assist.enabled")

        let rawTrigger = decodeLossy(
            container, String.self, forKey: .trigger,
            default: AssistTrigger.sharedHotkey.rawValue, field: "assist.trigger"
        )
        if let parsedTrigger = AssistTrigger(rawValue: rawTrigger) {
            self.trigger = parsedTrigger
        } else {
            AppLog.app.warning("配置字段 assist.trigger 未知(\(rawTrigger, privacy: .public))，已回落 shared_hotkey")
            self.trigger = .sharedHotkey
        }

        self.generateWithoutSelection = decodeLossy(
            container, Bool.self, forKey: .generateWithoutSelection,
            default: false, field: "assist.generate_without_selection"
        )
        self.maxSelectionChars = decodeLossy(
            container, Int.self, forKey: .maxSelectionChars,
            default: Self.defaultMaxSelectionChars, field: "assist.max_selection_chars"
        )
        self.hotkey = decodeLossy(
            container, HotkeyConfig.self, forKey: .hotkey,
            default: Self.defaultHotkey, field: "assist.hotkey"
        )

        let rawSource = decodeLossy(
            container, String.self, forKey: .llmSource,
            default: AssistLLMSource.reuseCorrection.rawValue, field: "assist.llm_source"
        )
        if let parsedSource = AssistLLMSource(rawValue: rawSource) {
            self.llmSource = parsedSource
        } else {
            AppLog.app.warning("配置字段 assist.llm_source 未知(\(rawSource, privacy: .public))，已回落 reuse_correction")
            self.llmSource = .reuseCorrection
        }

        self.llm = decodeLossy(container, AssistLLMConfig.self, forKey: .llm, default: .init(), field: "assist.llm")
    }

    enum CodingKeys: String, CodingKey {
        case enabled
        case trigger
        case generateWithoutSelection = "generate_without_selection"
        case maxSelectionChars = "max_selection_chars"
        case hotkey
        case llmSource = "llm_source"
        case llm
    }
}

/// 旧 3.6.8 `rewrite:` 段反序列化结构，仅供向前迁移到 `AssistConfig`（AS-D28）。
struct LegacyRewriteLLMConfig: Decodable, Sendable {
    var baseURL: String
    var model: String
    var temperature: Double
    var maxTokens: Int
    var timeout: Double
    var stream: Bool
    var allowThinking: Bool

    init(
        baseURL: String = "",
        model: String = "",
        temperature: Double = 0.3,
        maxTokens: Int = 2048,
        timeout: Double = 20.0,
        stream: Bool = false,
        allowThinking: Bool = false
    ) {
        self.baseURL = baseURL
        self.model = model
        self.temperature = temperature
        self.maxTokens = maxTokens
        self.timeout = timeout
        self.stream = stream
        self.allowThinking = allowThinking
    }

    init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        self.baseURL = decodeLossy(container, String.self, forKey: .baseURL, default: "", field: "rewrite.llm.base_url")
        self.model = decodeLossy(container, String.self, forKey: .model, default: "", field: "rewrite.llm.model")
        self.temperature = decodeLossy(container, Double.self, forKey: .temperature, default: 0.3, field: "rewrite.llm.temperature")
        self.maxTokens = decodeLossy(container, Int.self, forKey: .maxTokens, default: 2048, field: "rewrite.llm.max_tokens")
        self.timeout = decodeLossy(container, Double.self, forKey: .timeout, default: 20.0, field: "rewrite.llm.timeout")
        // 旧配置缺省 stream 时保留旧默认值 false（AS-D29）。
        self.stream = decodeLossy(container, Bool.self, forKey: .stream, default: false, field: "rewrite.llm.stream")
        self.allowThinking = decodeLossy(container, Bool.self, forKey: .allowThinking, default: false, field: "rewrite.llm.allow_thinking")
    }

    enum CodingKeys: String, CodingKey {
        case baseURL = "base_url"
        case model
        case temperature
        case maxTokens = "max_tokens"
        case timeout
        case stream
        case allowThinking = "allow_thinking"
    }
}

struct LegacyRewriteConfig: Decodable, Sendable {
    var enabled: Bool
    var trigger: AssistTrigger
    var allowWithoutSelection: Bool
    var maxSelectionChars: Int
    var hotkey: HotkeyConfig
    var llmSource: AssistLLMSource
    var llm: LegacyRewriteLLMConfig

    init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        self.enabled = decodeLossy(container, Bool.self, forKey: .enabled, default: false, field: "rewrite.enabled")
        let rawTrigger = decodeLossy(
            container, String.self, forKey: .trigger,
            default: AssistTrigger.sharedHotkey.rawValue, field: "rewrite.trigger"
        )
        self.trigger = AssistTrigger(rawValue: rawTrigger) ?? .sharedHotkey
        let legacyAllow = decodeLossy(
            container, Bool.self, forKey: .allowWithoutSelection,
            default: false, field: "rewrite.allow_without_selection"
        )
        let newGen = container.contains(.generateWithoutSelection)
            ? decodeLossy(container, Bool.self, forKey: .generateWithoutSelection, default: legacyAllow, field: "rewrite.generate_without_selection")
            : legacyAllow
        self.allowWithoutSelection = newGen
        self.maxSelectionChars = decodeLossy(
            container, Int.self, forKey: .maxSelectionChars,
            default: AssistConfig.defaultMaxSelectionChars, field: "rewrite.max_selection_chars"
        )
        self.hotkey = decodeLossy(
            container, HotkeyConfig.self, forKey: .hotkey,
            default: AssistConfig.defaultHotkey, field: "rewrite.hotkey"
        )
        let rawSource = decodeLossy(
            container, String.self, forKey: .llmSource,
            default: AssistLLMSource.reuseCorrection.rawValue, field: "rewrite.llm_source"
        )
        self.llmSource = AssistLLMSource(rawValue: rawSource) ?? .reuseCorrection
        self.llm = decodeLossy(container, LegacyRewriteLLMConfig.self, forKey: .llm, default: .init(), field: "rewrite.llm")
    }

    func toAssistConfig() -> AssistConfig {
        AssistConfig(
            enabled: enabled,
            trigger: trigger,
            generateWithoutSelection: allowWithoutSelection,
            maxSelectionChars: maxSelectionChars,
            hotkey: hotkey,
            llmSource: llmSource,
            llm: AssistLLMConfig(
                baseURL: llm.baseURL,
                model: llm.model,
                temperature: llm.temperature,
                maxTokens: llm.maxTokens,
                timeout: llm.timeout,
                stream: llm.stream,
                allowThinking: llm.allowThinking
            )
        )
    }

    enum CodingKeys: String, CodingKey {
        case enabled
        case trigger
        case allowWithoutSelection = "allow_without_selection"
        case generateWithoutSelection = "generate_without_selection"
        case maxSelectionChars = "max_selection_chars"
        case hotkey
        case llmSource = "llm_source"
        case llm
    }
}

/// 经三档解析后的最终改写 LLM 配置（AS-2 / AS-D5）。
struct ResolvedLLMConfig: Equatable, Sendable {
    let chatCompletionsURL: URL
    let baseURL: String
    let apiKey: String
    let model: String
    let temperature: Double
    let maxTokens: Int
    let timeout: Double
    let stream: Bool
    let allowThinking: Bool
    let source: AssistLLMSource
}

/// 改写 LLM 配置不完整或无效的结构化原因。
enum AssistConfigIssue: Equatable, Error, Sendable {
    case missingBaseURL
    case invalidBaseURL(LLMEndpoint.LLMEndpointError)
    case missingModel
    case missingAPIKey

    var code: String {
        switch self {
        case .missingBaseURL: return "missing_base_url"
        case .invalidBaseURL: return "invalid_base_url"
        case .missingModel: return "missing_model"
        case .missingAPIKey: return "missing_api_key"
        }
    }
}

/// 三档改写 LLM 配置解析器（纯函数，双端共享夹具校验）。
/// 关键约定：绝不检查 `correction.enabled`，支持关闭日常校对仅单独开启改写（AS-D5）。
enum AssistLLMResolver {
    static func resolve(
        correction: LLMConfig,
        correctionKey: String,
        assist: AssistConfig,
        assistKey: String
    ) -> Result<ResolvedLLMConfig, AssistConfigIssue> {
        let rawBaseURL: String
        let rawModel: String
        let rawKey: String

        switch assist.llmSource {
        case .reuseCorrection:
            rawBaseURL = correction.baseURL
            rawModel = correction.model
            rawKey = correctionKey
        case .sameProviderModel:
            rawBaseURL = correction.baseURL
            rawModel = assist.llm.model
            rawKey = correctionKey
        case .custom:
            rawBaseURL = assist.llm.baseURL
            rawModel = assist.llm.model
            rawKey = assistKey
        }

        let trimmedBaseURL = rawBaseURL.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmedBaseURL.isEmpty else {
            return .failure(.missingBaseURL)
        }
        let resolvedURL: URL
        switch LLMEndpoint.resolve(trimmedBaseURL) {
        case .success(let url):
            resolvedURL = url
        case .failure(let error):
            return .failure(.invalidBaseURL(error))
        }

        let trimmedModel = rawModel.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmedModel.isEmpty else {
            return .failure(.missingModel)
        }

        let trimmedKey = rawKey.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmedKey.isEmpty else {
            return .failure(.missingAPIKey)
        }

        return .success(ResolvedLLMConfig(
            chatCompletionsURL: resolvedURL,
            baseURL: trimmedBaseURL,
            apiKey: trimmedKey,
            model: trimmedModel,
            temperature: assist.llm.temperature,
            maxTokens: assist.llm.maxTokens,
            timeout: assist.llm.timeout,
            stream: assist.llm.stream,
            allowThinking: assist.llm.allowThinking,
            source: assist.llmSource
        ))
    }
}

/// 选区探测的纯逻辑结果（供 `AssistTriggerRouter` 决策与跨平台共享夹具验证）。
enum SelectionProbeOutcome: Equatable, Sendable {
    case none
    case unavailable
    case whitespaceOnly
    case valid(charCount: Int)
    case oversized(charCount: Int)
    case secureField
    case blockedSensitiveClipboard
    case blockedTerminal
}

/// 热键触发后的路由决策（严格对应 `REWRITE_MODE_SPEC.md §3.2` 16 行真值表）。
enum AssistRouteDecision: Equatable, Sendable {
    case dictate
    case selection
    case generate
    case reject(RejectReason)

    enum RejectReason: String, Equatable, Sendable {
        case secureField = "secure_field"
        case noSelection = "no_selection"
        case selectionTooLong = "selection_too_long"
        case assistNotConfigured = "rewrite_not_configured"
        case sensitiveClipboard = "sensitive_clipboard"
        case terminalBlocked = "terminal_blocked"
    }
}

/// 触发状态路由纯函数（AS-1 / §3.2）。
enum AssistTriggerRouter {
    static func route(
        assistEnabled: Bool,
        trigger: AssistTrigger,
        slot: HotkeySlot,
        isSecureField: Bool,
        probe: SelectionProbeOutcome,
        generateWithoutSelection: Bool,
        llmConfigured: Bool
    ) -> AssistRouteDecision {
        // 规则 #1、#4、#9：安全输入/密码框优先拒止（INV-3）。
        if isSecureField || probe == .secureField {
            return .reject(.secureField)
        }

        // 规则 #2：改写总开关关闭时，主热键走常规听写（0 探测开销）。
        if !assistEnabled {
            return slot == .dictation ? .dictate : .reject(.noSelection)
        }

        // 规则 #3：独立热键模式下，主热键始终走常规听写（不做选区探测）。
        if slot == .dictation && trigger == .dedicatedHotkey {
            return .dictate
        }

        // 规则 #5–#8：共享热键模式下的主热键触发（仅 L1 只读结果）。
        if slot == .dictation {
            switch probe {
            case .valid:
                return llmConfigured ? .selection : .reject(.assistNotConfigured)
            case .oversized:
                // INV-5：严禁静默退回普通听写覆盖超长选区。
                return .reject(.selectionTooLong)
            case .secureField:
                return .reject(.secureField)
            case .none, .unavailable, .whitespaceOnly, .blockedSensitiveClipboard, .blockedTerminal:
                return .dictate
            }
        }

        // 规则 #10–#16：独立改写槽位 `.rewrite` 触发（L1→L2 结果）。
        switch probe {
        case .valid:
            return llmConfigured ? .selection : .reject(.assistNotConfigured)
        case .oversized:
            return .reject(.selectionTooLong)
        case .secureField:
            return .reject(.secureField)
        case .blockedSensitiveClipboard:
            // 规则 #13/#16：敏感剪贴板在任何情况下都不进入生成或改写（INV-3）。
            return .reject(.sensitiveClipboard)
        case .blockedTerminal:
            if generateWithoutSelection {
                return llmConfigured ? .generate : .reject(.assistNotConfigured)
            }
            return .reject(.terminalBlocked)
        case .none, .unavailable, .whitespaceOnly:
            if generateWithoutSelection {
                return llmConfigured ? .generate : .reject(.assistNotConfigured)
            }
            return .reject(.noSelection)
        }
    }
}
