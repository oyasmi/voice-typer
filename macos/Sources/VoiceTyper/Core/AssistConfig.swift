import Foundation

/// 全局热键槽位：同一时刻至多只有一个槽位处于活跃会话。
enum HotkeySlot: String, Equatable, Hashable, Sendable {
    case dictation
    case assist
}

/// 改写与回复模式的触发方式。
enum AssistTrigger: String, Codable, CaseIterable, Equatable, Sendable {
    /// 复用主听写热键：按下时仅做只读 L1 选区探测，有选区进改写与回复，无选区进常规听写。
    case sharedHotkey = "shared_hotkey"
    /// 使用独立专属热键：L1 落空时走 L2 安全剪贴板兜底，并可选开启无选区直接生成。
    case dedicatedHotkey = "dedicated_hotkey"
}

/// 改写与回复模式的 LLM 来源档位。
enum AssistLLMSource: String, Codable, CaseIterable, Equatable, Sendable {
    /// 沿用日常校对的 Base URL、模型与主密钥槽（不要求 `llm.enabled == true`）。
    case reuseCorrection = "reuse_correction"
    /// 沿用日常校对的 Base URL 与主密钥槽，仅覆写改写与回复模型名称。
    case sameProviderModel = "same_provider_model"
    /// 独立 Base URL、独立模型名与独立密钥槽 `assist_llm_api_key`。
    case custom
}

/// 改写与回复专属 LLM 参数配置。API Key 不落 YAML，独立存于 Keychain `assist_llm_api_key`。
struct AssistLLMConfig: Codable, Equatable, Sendable {
    var baseURL: String
    var model: String
    var temperature: Double
    var maxTokens: Int
    var timeout: Double
    /// 独立 SSE 流式预览开关，不与 `llm.stream` 耦合；新装默认开启。
    var stream: Bool
    /// 是否允许推理模型开启思考：false 发送 `thinking: disabled`，true 省略该字段。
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

/// 改写与回复模式配置段。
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

    /// macOS 默认专属热键：`⌃⌥Space`（避开 Spotlight 与切换输入法）。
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
        enabled: Bool = true,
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
        self.enabled = decodeLossy(container, Bool.self, forKey: .enabled, default: true, field: "assist.enabled")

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

/// 旧 3.6.8 `rewrite:` 段反序列化结构，仅供向前迁移到 `AssistConfig`。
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
        // 旧配置缺省 stream 时保留旧默认值 false。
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

/// 经三档解析后的最终改写与回复 LLM 配置。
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

/// 三档改写与回复 LLM 配置解析器（纯函数，双端共享夹具校验）。
/// 关键约定：绝不检查 `correction.enabled`，支持关闭日常校对仅单独开启改写与回复。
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
        if trimmedKey.isEmpty, !LLMEndpoint.allowsEmptyAPIKey(for: trimmedBaseURL) {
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
    case conflict
    case whitespaceOnly
    case valid(charCount: Int)
    case oversized(charCount: Int)
    case secureField
    case blockedSensitiveClipboard
    case blockedTerminal
}

/// 热键触发后的路由决策（16 行真值表）。
enum AssistRouteDecision: Equatable, Sendable {
    case dictate
    case selection
    case generate
    case reject(RejectReason)

    enum RejectReason: String, Equatable, Sendable {
        case secureField = "secure_field"
        case conflict = "selection_conflict"
        case noSelection = "no_selection"
        case selectionTooLong = "selection_too_long"
        case assistNotConfigured = "rewrite_not_configured"
        case sensitiveClipboard = "sensitive_clipboard"
        case terminalBlocked = "terminal_blocked"
    }
}

/// 触发状态路由纯函数。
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
        // 规则 #1、#4、#9：安全输入/密码框优先拒止。
        if isSecureField || probe == .secureField {
            return .reject(.secureField)
        }

        // 规则 #2：改写与回复总开关关闭时，主热键走常规听写（0 探测开销）。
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
                // 严禁静默退回普通听写覆盖超长选区。
                return .reject(.selectionTooLong)
            case .conflict: return .reject(.conflict)
            case .secureField:
                return .reject(.secureField)
            case .none, .unavailable, .whitespaceOnly, .blockedSensitiveClipboard, .blockedTerminal:
                return .dictate
            }
        }

        // 规则 #10–#16：独立槽位 `.assist` 触发（L1→L2 结果）。
        switch probe {
        case .valid:
            return llmConfigured ? .selection : .reject(.assistNotConfigured)
        case .oversized:
            return .reject(.selectionTooLong)
        case .secureField:
            return .reject(.secureField)
        case .conflict: return .reject(.conflict)
        case .blockedSensitiveClipboard:
            // 规则 #13/#16：敏感剪贴板在任何情况下都不进入生成或改写与回复。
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

/// 用户意图驱动的使用模式，对应模型首行 `<mode>` 标签。
enum AssistMode: String, Equatable, Sendable {
    case rewrite
    case reply

    var metricsTag: DictationMetrics.AssistModeTag {
        switch self {
        case .rewrite: return .rewrite
        case .reply: return .reply
        }
    }
}

/// 结果卡片标题语义变体。
enum ResultCardTitleKind: String, Equatable, Sendable {
    case resultCopied = "result_copied"
    case resultIncomplete = "result_incomplete"
    case rewriteCopied = "rewrite_copied"
    case replyCopied = "reply_copied"
    case rewriteIncomplete = "rewrite_incomplete"
    case replyIncomplete = "reply_incomplete"
}

/// 结果卡片底栏键帽变体。
enum ResultCardKeycapKind: String, Equatable, Sendable {
    /// `[Enter / Esc] 关闭`（`enterArmed = true`）。
    case enterOrEscClose = "enter_or_esc"
    /// `[⌘V] 粘贴 · [Esc] 关闭`（`enterArmed = false`）。
    case pasteAndEscClose = "paste_and_esc"
    /// 无法确认可编辑性时保留独立分类，显示「⌘V 粘贴」与「Esc 关闭」。
    case replaceAndEscClose = "replace_and_esc"
}

/// 结果去向与展示方案，提交前须经过 decideForCommit 保护。
struct DispositionPlan: Equatable, Sendable {
    let destination: DictationMetrics.ResultDestination
    let cardTitle: ResultCardTitleKind?
    let cardKeycap: ResultCardKeycapKind?
    let enterArmed: Bool
    let decisionReason: DictationMetrics.AssistDispositionReason
    let effectiveModeForHistory: AssistMode
}

/// 本地保守模式兜底：仅在模型缺失 `<mode>` 标签时调用，
/// 只返回 `.reply` 或 `nil`（宁可漏判，不可误判）。
enum AssistModeFallback {
    private static let chineseRewriteVerbs = [
        "改成", "改为", "改写", "翻译", "翻成", "润色", "缩写", "精简",
        "扩写", "续写", "重构", "整理成", "转成", "加注释", "改错别字", "修正标点",
    ]

    private static let englishRewriteVerbPattern = try! NSRegularExpression(
        pattern: "\\b(translate|rewrite|polish|rephrase)\\b",
        options: [.caseInsensitive]
    )

    private static let chineseQuestionPrefixes = [
        "什么", "为什么", "怎么", "是不是", "有没有", "能不能", "对不对",
    ]

    private static let englishQuestionPrefixes = [
        "what is ", "what does ", "why ",
    ]

    private static let chineseReplyPhrases = [
        "什么意思", "解释", "讲讲", "帮我回", "回复他", "回复她", "回他", "回她", "回一下",
    ]

    private static let englishReplyPhrases = [
        "explain ", "reply to ",
    ]

    private static let trailingPunctuation: Set<Character> = [
        "。", ".", "！", "!", "，", ",", "、", "；", ";", "？", "?",
    ]

    static func infer(_ instruction: String) -> AssistMode? {
        let trimmed = instruction.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }

        // 1. 明确改写动词优先让位
        for verb in chineseRewriteVerbs where trimmed.contains(verb) {
            return nil
        }
        let fullRange = NSRange(trimmed.startIndex..<trimmed.endIndex, in: trimmed)
        if englishRewriteVerbPattern.firstMatch(in: trimmed, range: fullRange) != nil {
            return nil
        }

        // 2a. 末尾问号，或去末尾标点后以「吗 / 呢」结尾
        if trimmed.hasSuffix("？") || trimmed.hasSuffix("?") {
            return .reply
        }
        var stripped = trimmed
        while let last = stripped.last, trailingPunctuation.contains(last) {
            stripped.removeLast()
        }
        if stripped.hasSuffix("吗") || stripped.hasSuffix("呢") {
            return .reply
        }

        // 2b. 高精度疑问前缀
        for prefix in chineseQuestionPrefixes where trimmed.hasPrefix(prefix) {
            return .reply
        }
        let lowered = trimmed.lowercased()
        for prefix in englishQuestionPrefixes where lowered.hasPrefix(prefix) {
            return .reply
        }

        // 2c. 高精度问答 / 起草回复短语
        for phrase in chineseReplyPhrases where trimmed.contains(phrase) {
            return .reply
        }
        for phrase in englishReplyPhrases where lowered.contains(phrase) {
            return .reply
        }

        return nil
    }
}

/// 结果去向判定纯函数：
/// 可编辑性是硬上限；模式只能从原地替换降级为结果卡片，永不反向升级。
enum ResultDisposition {
    private static let quotes = try! NSRegularExpression(pattern: #"「[^」]*」|『[^』]*』|“[^”]*”|‘[^’]*’|"[^"]*""#)
    private static let preface = try! NSRegularExpression(pattern: #"^(?:(?:嗯|呃|那个|麻烦|请问|请|帮我|替我|给我)[，, ]*)+"#)
    private static let correction = try! NSRegularExpression(pattern: #"(?:[，,。 ](?:不对|算了)[，,。 ]*(?:还是)?|不对)(?=(?:请|麻烦|帮我|替我|用|回|答复|翻译|改|翻成|润色|解释|总结|不要|只|直接))"#)
    private static let noEditPreface = try! NSRegularExpression(pattern: #"^(?:先)?(?:别|不要|不用|无需)(?:改写|改动|修改|改|替换|翻译|润色)(?:原文|这段话|这句话)?[，,。 ]*(?:只要|只需|只)?"#)
    private static let replacePlaceholder = try! NSRegularExpression(pattern: #"(?:占位符(?:改成|改为|换成|替换成|替换为)|(?:替换|删除|去掉)(?:所有)?占位符|\b(?:replace|remove|change) (?:the |all )?placeholders?\b)"#)
    private static let keepPlaceholder = try! NSRegularExpression(pattern: #"保留|不要|别|不改|勿|不动|原样|不变|\b(?:keep|preserve|not|never|unchanged|don['’]t)\b"#)
    private static let replyRequest = try! NSRegularExpression(pattern: #"^(?:(?:用(?:中|英)文)?(?:委婉(?:地)?|礼貌(?:地)?)?(?:(?:回(?:复)?|答复)(?:他|她|对方|客户|老板|领导|同事|老师|同学|朋友|(?:老|小)[\u4e00-\u9fff]{1,2}|[\u4e00-\u9fff]{1,3}(?:总|哥|姐|老师|经理|工|兄)).*|回(?:复)?(?:一下|一句.+)|(?:拒绝|婉拒)(?:他|她|对方|这次邀请|客户|老板|领导|同事|老师|同学|朋友|(?:老|小)[\u4e00-\u9fff]{1,2}|[\u4e00-\u9fff]{1,3}(?:总|哥|姐|老师|经理|工|兄)))|(?:please )?(?:reply to (?:him|her|this)|draft a reply(?: .*)?))$"#)
    private static let directQuestion = try! NSRegularExpression(pattern: #"^(?:(?:解释|说明)(?:一下|下|这| ).*|总结一下(?:这(?:段|句)(?:话|代码)?|我该做什么)?|(?:这|那|他|她|这里|这个|这段|这句|这句话|这段话|这个函数|这段代码|这段报错|这句话到底)?(?:是)?(?:什么意思|干嘛的)|(?:有没有|有什么)语病吗?|(?:这里|这个|这段|这句|它|他|她).*(?:为什么.+|有什么.+|是什么|吗|多少人|哪天)|(?:please )?(?:explain |what does |what is |why ).+)$"#)
    private static let adviceOrFacts = try! NSRegularExpression(pattern: #"^(?:(?:我|我们)?(?:应该|该|要)?(?:怎么|如何)(?:称呼|回复|理解|回答|处理|判断|使用).*|(?:你觉得|你认为|你建议).+(?:合适|更好|可行|怎么样|吗)|(?:一共|总共|总计)(?:有|是|需要)?(?:多少|几).{1,8}|(?:有|包含|包括)哪些.{1,16})$"#)
    private static let editRequest = try! NSRegularExpression(pattern: #"改成|改为|改写|替换|翻译|翻成|润色|缩写|精简|扩写|续写|重构|整理成|转成|加注释|改错别字|修正标点|改得|改一下|总结成|\b(?:translate|rewrite|polish|rephrase|refactor|proofread|shorten|expand)\b"#)
    private static let preserveTokens = try! NSRegularExpression(pattern: #"翻译|翻成|润色|校对|translate|proofread|polish"#)
    private static let positionalPlaceholder = try! NSRegularExpression(pattern: #"%(?!\d+\$)[-+ #0]*(?:\d+)?(?:\.\d+)?(?:ll|hh|l|h|z|t)?[@dDuUxXoOfeEgGcCsSp]"#)
    private static let namedOrIndexedPlaceholder = try! NSRegularExpression(pattern: #"%\d+\$[-+ #0]*(?:\d+)?(?:\.\d+)?(?:ll|hh|l|h|z|t)?[@dDuUxXoOfeEgGcCsSp]|\$?\{[a-zA-Z0-9_]+(?::[^}\r\n]+)?\}"#)

    /// 仅对判断副本消除引文和口头停顿，不修改送给模型的原始指令。
    static func isExplicitReply(_ instruction: String) -> Bool {
        var request = instruction.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard request.utf16.count <= 512 else { return false }
        func range() -> NSRange { NSRange(request.startIndex..., in: request) }
        request = quotes.stringByReplacingMatches(in: request, range: range(), withTemplate: "…")
        if let match = correction.matches(in: request, range: range()).last,
           let span = Range(match.range, in: request) {
            request = String(request[span.upperBound...])
        }
        let trimmedBeforePunct = request.trimmingCharacters(in: .whitespacesAndNewlines)
        let hasExplicitQuestionMark = trimmedBeforePunct.hasSuffix("?") || trimmedBeforePunct.hasSuffix("？")
        while let last = request.last, "。.!！?？呢吧".contains(last) { request.removeLast() }
        request = preface.stringByReplacingMatches(in: request, range: range(), withTemplate: "")
        if noEditPreface.firstMatch(in: request, range: range()) != nil {
            request = noEditPreface.stringByReplacingMatches(in: request, range: range(), withTemplate: "")
            request = preface.stringByReplacingMatches(in: request, range: range(), withTemplate: "")
        }
        if replyRequest.firstMatch(in: request, range: range()) != nil { return true }
        if editRequest.firstMatch(in: request, range: range()) != nil { return false }
        if hasExplicitQuestionMark, !request.isEmpty, request != "…" { return true }
        return directQuestion.firstMatch(in: request, range: range()) != nil
            || adviceOrFacts.firstMatch(in: request, range: range()) != nil
    }

    private static func lostPlaceholders(_ instruction: String, _ original: String?, _ output: String?) -> Bool {
        guard let original, let output else { return false }
        let command = instruction.lowercased()
        let span = NSRange(command.startIndex..., in: command)
        guard preserveTokens.firstMatch(in: command, range: span) != nil else { return false }
        let unquoted = quotes.stringByReplacingMatches(in: command, range: span, withTemplate: "…")
        let visible = NSRange(unquoted.startIndex..., in: unquoted)
        if replacePlaceholder.firstMatch(in: unquoted, range: visible) != nil,
           keepPlaceholder.firstMatch(in: unquoted, range: visible) == nil { return false }
        func tokens(_ regex: NSRegularExpression, in text: String) -> [String] {
            regex.matches(in: text, range: NSRange(text.startIndex..., in: text)).compactMap {
                Range($0.range, in: text).map { String(text[$0]) }
            }
        }
        let expectedPositional = tokens(positionalPlaceholder, in: original)
        if !expectedPositional.isEmpty, expectedPositional != tokens(positionalPlaceholder, in: output) {
            return true
        }
        let expectedNamed = tokens(namedOrIndexedPlaceholder, in: original)
        if !expectedNamed.isEmpty, expectedNamed.sorted() != tokens(namedOrIndexedPlaceholder, in: output).sorted() {
            return true
        }
        return false
    }

    /// 只允许明确改写自动提交，独立的回复短句不能因模型误标而覆盖原文。
    static func decideForCommit(
        editability: EditabilityConfidence, mode: AssistMode?, instruction: String, isTruncated: Bool,
        original: String? = nil, output: String? = nil
    ) -> DispositionPlan {
        let fallback = mode == nil ? AssistModeFallback.infer(instruction) : nil
        let plan = decide(editability: editability, mode: mode, fallback: fallback, isTruncated: isTruncated)
        if mode == .reply || fallback == .reply { return plan }
        if mode == .rewrite && !isExplicitReply(instruction) && !lostPlaceholders(instruction, original, output) { return plan }
        return DispositionPlan(
            destination: .resultCard, cardTitle: isTruncated ? .resultIncomplete : .resultCopied,
            cardKeycap: .pasteAndEscClose, enterArmed: false,
            decisionReason: .fallback, effectiveModeForHistory: plan.effectiveModeForHistory
        )
    }

    static func decide(
        editability: EditabilityConfidence,
        mode: AssistMode?,
        fallback: AssistMode?,
        isTruncated: Bool = false
    ) -> DispositionPlan {
        switch editability {
        case .editable:
            if mode == .rewrite {
                return isTruncated
                    ? DispositionPlan(destination: .resultCard, cardTitle: .rewriteIncomplete, cardKeycap: .pasteAndEscClose, enterArmed: false, decisionReason: .mode, effectiveModeForHistory: .rewrite)
                    : DispositionPlan(destination: .replaceInPlace, cardTitle: nil, cardKeycap: nil, enterArmed: false, decisionReason: .mode, effectiveModeForHistory: .rewrite)
            }
            if mode == .reply {
                return DispositionPlan(
                    destination: .resultCard,
                    cardTitle: isTruncated ? .replyIncomplete : .replyCopied,
                    cardKeycap: .enterOrEscClose,
                    enterArmed: true,
                    decisionReason: .mode,
                    effectiveModeForHistory: .reply
                )
            }
            if fallback == .reply {
                return DispositionPlan(
                    destination: .resultCard,
                    cardTitle: isTruncated ? .replyIncomplete : .replyCopied,
                    cardKeycap: .enterOrEscClose,
                    enterArmed: true,
                    decisionReason: .fallback,
                    effectiveModeForHistory: .reply
                )
            }
            return isTruncated
                ? DispositionPlan(destination: .resultCard, cardTitle: .rewriteIncomplete, cardKeycap: .pasteAndEscClose, enterArmed: false, decisionReason: .editability, effectiveModeForHistory: .rewrite)
                : DispositionPlan(destination: .replaceInPlace, cardTitle: nil, cardKeycap: nil, enterArmed: false, decisionReason: .editability, effectiveModeForHistory: .rewrite)

        case .readOnly:
            if mode == .rewrite {
                return DispositionPlan(
                    destination: .resultCard,
                    cardTitle: isTruncated ? .rewriteIncomplete : .rewriteCopied,
                    cardKeycap: .pasteAndEscClose,
                    enterArmed: false,
                    decisionReason: .editability,
                    effectiveModeForHistory: .rewrite
                )
            }
            return DispositionPlan(
                destination: .resultCard,
                cardTitle: isTruncated ? .replyIncomplete : .replyCopied,
                cardKeycap: .enterOrEscClose,
                enterArmed: true,
                decisionReason: .editability,
                effectiveModeForHistory: .reply
            )

        case .uncertain:
            if mode == .rewrite {
                return DispositionPlan(
                    destination: .resultCard,
                    cardTitle: isTruncated ? .rewriteIncomplete : .rewriteCopied,
                    cardKeycap: .replaceAndEscClose,
                    enterArmed: false,
                    decisionReason: .editability,
                    effectiveModeForHistory: .rewrite
                )
            }
            return DispositionPlan(
                destination: .resultCard,
                cardTitle: isTruncated ? .replyIncomplete : .replyCopied,
                cardKeycap: .enterOrEscClose,
                enterArmed: true,
                decisionReason: .editability,
                effectiveModeForHistory: .reply
            )
        }
    }
}
