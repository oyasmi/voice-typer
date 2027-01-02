import Foundation

/// OpenAI 兼容聊天补全单次请求参数。
struct OpenAIChatRequest: Sendable {
    let chatCompletionsURL: URL
    let apiKey: String
    let model: String
    let messages: [[String: String]]
    let temperature: Double
    let maxTokens: Int
    let timeout: TimeInterval
    let stream: Bool
    /// `false` = 尝试发送 `thinking: {"type": "disabled"}`（支持 400/422 降级与能力缓存）；
    /// `true` = 直接省略 `thinking` 字段，允许推理模型开启思考。
    let allowThinking: Bool
    /// `true` 时忽略能力缓存重新探测 `thinking` 字段支持性（供设置页测试按钮使用）。
    let probeFresh: Bool

    init(
        chatCompletionsURL: URL,
        apiKey: String,
        model: String,
        messages: [[String: String]],
        temperature: Double,
        maxTokens: Int,
        timeout: TimeInterval,
        stream: Bool = false,
        allowThinking: Bool = false,
        probeFresh: Bool = false
    ) {
        self.chatCompletionsURL = chatCompletionsURL
        self.apiKey = apiKey
        self.model = model
        self.messages = messages
        self.temperature = temperature
        self.maxTokens = maxTokens
        self.timeout = timeout
        self.stream = stream
        self.allowThinking = allowThinking
        self.probeFresh = probeFresh
    }
}

/// OpenAI 兼容聊天补全原始响应（不含业务层清洗与熔断）。
struct OpenAIChatResponse: Sendable {
    let content: String
    let finishReason: String?
    let usage: LLMCorrector.TokenUsage?
    let retriedWithoutThinking: Bool
    let thinkingParameter: LLMCorrector.ThinkingParameterUsage
}

/// 共享的 OpenAI 兼容传输内核，供 `LLMCorrector` 与 `LLMAssistant` 共同委托：
/// - 统一请求构建与 Bearer 鉴权；
/// - `thinking: { "type": "disabled" }` 发送 / 省略、400/422 探测降级与 `LLMCapabilityStore` 缓存；
/// - SSE 流式读取、忽略 `delta.reasoning_content` / `delta.thinking` 与 `application/json` 透明降级；
/// - `TokenUsage` 解析与脱敏错误分类（响应正文绝不落日志）。
actor OpenAIChatClient {
    /// 区分缺少完成事件的正常 EOF 与达到长度上限。
    static let incompleteStream = "incomplete_stream"

    /// 禁止自动跟随 HTTP 重定向（防止本地代理 307/308 把正文转发至其他主机或降级协议）。
    private final class NoRedirectDelegate: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
        func urlSession(
            _ session: URLSession,
            task: URLSessionTask,
            willPerformHTTPRedirection response: HTTPURLResponse,
            newRequest request: URLRequest,
            completionHandler: @escaping @Sendable (URLRequest?) -> Void
        ) {
            completionHandler(nil)
        }
    }

    private let session: URLSession
    private let ownsSession: Bool
    private let capabilityStore: any LLMCapabilityStoring
    private let maxStreamingResponseBytes: Int
    private let maxStreamingWireBytes: Int
    private let redirectDelegate: NoRedirectDelegate?
    private static let warmUpInterval: TimeInterval = 30.0
    private static let warmUpTimeout: TimeInterval = 3.0
    private var lastWarmUpAt: CFAbsoluteTime = 0

    /// 无密钥、无正文的 HEAD / 预连接（30 秒节流，3 秒超时，失败静默忽略）。
    func warmUp(chatCompletionsURL: URL) {
        let now = CFAbsoluteTimeGetCurrent()
        guard lastWarmUpAt == 0 || (now - lastWarmUpAt) >= Self.warmUpInterval else { return }
        lastWarmUpAt = now
        guard let originURL = URL(string: "/", relativeTo: chatCompletionsURL)?.absoluteURL else { return }
        var req = URLRequest(url: originURL)
        req.httpMethod = "HEAD"
        req.timeoutInterval = Self.warmUpTimeout
        let request = req
        let session = self.session
        Task.detached(priority: .utility) {
            do {
                _ = try await session.data(for: request)
            } catch {
                // 预热失败仅放弃连接复用，不影响后续正式请求。
            }
        }
    }

    init(
        urlSession: URLSession? = nil,
        sessionTimeoutCeiling: TimeInterval = 125.0,
        maxStreamingResponseBytes: Int = 512 * 1024,
        maxStreamingWireBytes: Int? = nil,
        capabilityStore: any LLMCapabilityStoring = UserDefaultsLLMCapabilityStore.shared
    ) {
        self.capabilityStore = capabilityStore
        self.maxStreamingResponseBytes = maxStreamingResponseBytes
        // 默认将 SSE 线协议总字节上限与累计正文上限解耦：流式每 token JSON 帧开销远高于正文字节。
        // 若调用方未显式传入且仍使用较小正文上限（如单测构造），则保持 16 倍宽裕或至少等于传入上限。
        self.maxStreamingWireBytes = maxStreamingWireBytes ?? max(maxStreamingResponseBytes, 8 * 1024 * 1024)
        if let urlSession {
            self.session = urlSession
            self.ownsSession = false
            self.redirectDelegate = nil
        } else {
            let delegate = NoRedirectDelegate()
            let ceiling = max(125.0, sessionTimeoutCeiling)
            let sessionConfig = URLSessionConfiguration.ephemeral
            sessionConfig.timeoutIntervalForRequest = ceiling
            sessionConfig.timeoutIntervalForResource = ceiling
            self.session = URLSession(configuration: sessionConfig, delegate: delegate, delegateQueue: nil)
            self.ownsSession = true
            self.redirectDelegate = delegate
        }
    }

    deinit {
        if ownsSession {
            session.finishTasksAndInvalidate()
        }
    }

    /// 执行一次 OpenAI 兼容聊天补全请求，即使请求失败也返回实际使用过的 `thinkingParameter` 分类。
    func completeWithReport(
        _ request: OpenAIChatRequest,
        previewSanitizer: (@Sendable (String) -> String?)? = nil,
        onPreview: (@Sendable (String) -> Void)? = nil
    ) async -> (result: Result<OpenAIChatResponse, Error>, thinkingParameter: LLMCorrector.ThinkingParameterUsage) {
        if request.allowThinking || Self.usesMaxCompletionTokensProtocol(model: request.model) {
            do {
                let raw = try await sendOnce(
                    request,
                    includeThinking: false,
                    timeout: request.timeout,
                    previewSanitizer: previewSanitizer,
                    onPreview: onPreview
                )
                return (
                    .success(OpenAIChatResponse(
                        content: raw.content,
                        finishReason: raw.finishReason,
                        usage: raw.usage,
                        retriedWithoutThinking: false,
                        thinkingParameter: .omittedByCache
                    )),
                    .omittedByCache
                )
            } catch {
                return (.failure(error), .omittedByCache)
            }
        }

        let fingerprint = LLMCapabilityFingerprint.make(
            chatURL: request.chatCompletionsURL,
            model: request.model
        )
        let startedAt = Date()

        if !request.probeFresh, capabilityStore.isThinkingParameterUnsupported(fingerprint: fingerprint) {
            do {
                let raw = try await sendOnce(
                    request,
                    includeThinking: false,
                    timeout: request.timeout,
                    previewSanitizer: previewSanitizer,
                    onPreview: onPreview
                )
                return (
                    .success(OpenAIChatResponse(
                        content: raw.content,
                        finishReason: raw.finishReason,
                        usage: raw.usage,
                        retriedWithoutThinking: false,
                        thinkingParameter: .omittedByCache
                    )),
                    .omittedByCache
                )
            } catch {
                return (.failure(error), .omittedByCache)
            }
        }

        do {
            let raw = try await sendOnce(
                request,
                includeThinking: true,
                timeout: request.timeout,
                previewSanitizer: previewSanitizer,
                onPreview: onPreview
            )
            if request.probeFresh {
                capabilityStore.setThinkingParameterUnsupported(false, fingerprint: fingerprint)
            }
            return (
                .success(OpenAIChatResponse(
                    content: raw.content,
                    finishReason: raw.finishReason,
                    usage: raw.usage,
                    retriedWithoutThinking: false,
                    thinkingParameter: .sent
                )),
                .sent
            )
        } catch LLMCorrector.LLMError.thinkingParameterRejected {
            capabilityStore.setThinkingParameterUnsupported(true, fingerprint: fingerprint)
            let remaining = max(1, request.timeout - Date().timeIntervalSince(startedAt))
            do {
                let raw = try await sendOnce(
                    request,
                    includeThinking: false,
                    timeout: remaining,
                    previewSanitizer: previewSanitizer,
                    onPreview: onPreview
                )
                return (
                    .success(OpenAIChatResponse(
                        content: raw.content,
                        finishReason: raw.finishReason,
                        usage: raw.usage,
                        retriedWithoutThinking: true,
                        thinkingParameter: .rejectedThenOmitted
                    )),
                    .rejectedThenOmitted
                )
            } catch {
                return (.failure(error), .rejectedThenOmitted)
            }
        } catch {
            return (.failure(error), .sent)
        }
    }

    /// 执行一次 OpenAI 兼容聊天补全请求（抛出版本）。
    func complete(
        _ request: OpenAIChatRequest,
        previewSanitizer: (@Sendable (String) -> String?)? = nil,
        onPreview: (@Sendable (String) -> Void)? = nil
    ) async throws -> OpenAIChatResponse {
        let (result, _) = await completeWithReport(
            request,
            previewSanitizer: previewSanitizer,
            onPreview: onPreview
        )
        return try result.get()
    }

    static func sanitizedErrorSummary(_ error: Error) -> String {
        if let urlError = error as? URLError {
            return "URLError(\(urlError.code.rawValue))"
        }
        if let llmError = error as? LLMCorrector.LLMError {
            switch llmError {
            case .invalidResponse: return "invalidResponse"
            case .httpStatus(let code): return "httpStatus(\(code))"
            case .malformedResponse: return "malformedResponse"
            case .thinkingParameterRejected: return "thinkingParameterRejected"
            }
        }
        return String(describing: type(of: error))
    }

    private static let r1TokenPattern = try! NSRegularExpression(
        pattern: "(?:^|[-_/:.])r1(?:$|[-_/:.])",
        options: [.caseInsensitive]
    )

    /// 识别要求使用 `max_completion_tokens` 且限制 `temperature` / 禁止私有 `thinking` 字段的 OpenAI 推理模型族
    ///（`o1` / `o3` / `o4` / `gpt-5`，兼容 `provider/model` 前缀形式）。
    static func usesMaxCompletionTokensProtocol(model: String) -> Bool {
        let lowered = model.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !lowered.isEmpty else { return false }
        let base = lowered.split(separator: "/").last.map(String.init) ?? lowered
        let families = ["o1", "o3", "o4", "gpt-5"]
        return families.contains { family in
            base == family || base.hasPrefix("\(family)-") || base.hasPrefix("\(family).")
        }
    }

    /// 识别明显属于默认开启且通常不可关闭思考的推理模型，用于为校对请求预留更充裕的输出 token 预算。
    static func isLikelyAlwaysThinkingModel(model: String) -> Bool {
        if usesMaxCompletionTokensProtocol(model: model) { return true }
        let lowered = model.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !lowered.isEmpty else { return false }
        if lowered.contains("reasoner") || lowered.contains("thinking") || lowered.contains("qwq") {
            return true
        }
        let range = NSRange(lowered.startIndex..<lowered.endIndex, in: lowered)
        return r1TokenPattern.firstMatch(in: lowered, range: range) != nil
    }

    static func buildPayload(
        model: String,
        messages: [[String: String]],
        temperature: Double,
        maxTokens: Int,
        includeThinking: Bool,
        stream: Bool
    ) -> [String: Any] {
        let usesReasoningProtocol = usesMaxCompletionTokensProtocol(model: model)
        var payload: [String: Any] = [
            "model": model,
            "messages": messages,
        ]
        if usesReasoningProtocol {
            payload["max_completion_tokens"] = maxTokens
            if abs(temperature - 1.0) < 1e-9 {
                payload["temperature"] = temperature
            }
        } else {
            payload["temperature"] = temperature
            payload["max_tokens"] = maxTokens
            if includeThinking {
                payload["thinking"] = ["type": "disabled"]
            }
        }
        if stream {
            payload["stream"] = true
        }
        return payload
    }

    // MARK: - 内部传输细节

    private struct RawCompletion: Sendable {
        let content: String
        let finishReason: String?
        let usage: LLMCorrector.TokenUsage?
    }

    private func buildURLRequest(
        _ request: OpenAIChatRequest,
        includeThinking: Bool,
        timeout: TimeInterval
    ) throws -> URLRequest {
        let payload = Self.buildPayload(
            model: request.model,
            messages: request.messages,
            temperature: request.temperature,
            maxTokens: request.maxTokens,
            includeThinking: includeThinking,
            stream: request.stream
        )
        var urlRequest = URLRequest(url: request.chatCompletionsURL)
        urlRequest.httpMethod = "POST"
        urlRequest.setValue("application/json", forHTTPHeaderField: "Content-Type")
        if request.stream {
            urlRequest.setValue("text/event-stream, application/json", forHTTPHeaderField: "Accept")
        }
        let trimmedKey = request.apiKey.trimmingCharacters(in: .whitespacesAndNewlines)
        if !trimmedKey.isEmpty {
            urlRequest.setValue("Bearer \(trimmedKey)", forHTTPHeaderField: "Authorization")
        }
        urlRequest.httpBody = try JSONSerialization.data(withJSONObject: payload)
        urlRequest.timeoutInterval = timeout
        return urlRequest
    }

    private func sendOnce(
        _ request: OpenAIChatRequest,
        includeThinking: Bool,
        timeout: TimeInterval,
        previewSanitizer: (@Sendable (String) -> String?)?,
        onPreview: (@Sendable (String) -> Void)?
    ) async throws -> RawCompletion {
        if request.stream {
            return try await sendStreaming(
                request,
                includeThinking: includeThinking,
                timeout: timeout,
                previewSanitizer: previewSanitizer,
                onPreview: onPreview
            )
        }
        let urlRequest = try buildURLRequest(request, includeThinking: includeThinking, timeout: timeout)
        let session = self.session
        let maxBytes = self.maxStreamingResponseBytes
        let boundedTimeout = max(0.5, timeout)
        return try await withThrowingTaskGroup(of: RawCompletion.self) { group in
            group.addTask {
                let deadline = Date().addingTimeInterval(boundedTimeout)
                let (asyncBytes, response) = try await session.bytes(for: urlRequest)
                guard let http = response as? HTTPURLResponse else {
                    throw LLMCorrector.LLMError.invalidResponse
                }
                guard (200..<300).contains(http.statusCode) else {
                    if includeThinking, http.statusCode == 400 || http.statusCode == 422 {
                        var errorBytes = Data()
                        errorBytes.reserveCapacity(1024)
                        for try await byte in asyncBytes {
                            errorBytes.append(byte)
                            if errorBytes.count >= 4096 { break }
                        }
                        if Self.isThinkingRejectionBody(errorBytes) {
                            throw LLMCorrector.LLMError.thinkingParameterRejected
                        }
                    }
                    throw LLMCorrector.LLMError.httpStatus(http.statusCode)
                }
                var data = Data()
                var sinceCheck = 0
                for try await byte in asyncBytes {
                    data.append(byte)
                    if data.count > maxBytes {
                        throw LLMCorrector.LLMError.malformedResponse
                    }
                    sinceCheck += 1
                    if sinceCheck >= 256 {
                        sinceCheck = 0
                        try Task.checkCancellation()
                        if Date() > deadline { throw URLError(.timedOut) }
                    }
                }
                try Task.checkCancellation()
                return try Self.parseNonStreamingJSON(data)
            }
            group.addTask {
                let nanos = UInt64(boundedTimeout * 1_000_000_000)
                try await Task.sleep(nanoseconds: nanos)
                throw URLError(.timedOut)
            }
            defer { group.cancelAll() }
            guard let result = try await group.next() else {
                throw LLMCorrector.LLMError.malformedResponse
            }
            return result
        }
    }

    private func sendStreaming(
        _ request: OpenAIChatRequest,
        includeThinking: Bool,
        timeout: TimeInterval,
        previewSanitizer: (@Sendable (String) -> String?)?,
        onPreview: (@Sendable (String) -> Void)?
    ) async throws -> RawCompletion {
        let urlRequest = try buildURLRequest(request, includeThinking: includeThinking, timeout: timeout)
        let session = self.session
        let maxContentBytes = self.maxStreamingResponseBytes
        let maxWireBytes = self.maxStreamingWireBytes
        let boundedTimeout = max(0.5, timeout)
        // 使用结构化任务组强兜底总墙钟超时：即使服务端流式中途卡死不再吐字节，也能按时取消 URLSession 并抛出超时。
        return try await withThrowingTaskGroup(of: RawCompletion.self) { group in
            group.addTask {
                try await Self.runStreamingRequest(
                    session: session,
                    urlRequest: urlRequest,
                    includeThinking: includeThinking,
                    timeout: boundedTimeout,
                    maxContentBytes: maxContentBytes,
                    maxWireBytes: maxWireBytes,
                    previewSanitizer: previewSanitizer,
                    onPreview: onPreview
                )
            }
            group.addTask {
                let nanos = UInt64(boundedTimeout * 1_000_000_000)
                try await Task.sleep(nanoseconds: nanos)
                throw URLError(.timedOut)
            }
            defer { group.cancelAll() }
            guard let result = try await group.next() else {
                throw LLMCorrector.LLMError.malformedResponse
            }
            return result
        }
    }

    private static func runStreamingRequest(
        session: URLSession,
        urlRequest: URLRequest,
        includeThinking: Bool,
        timeout: TimeInterval,
        maxContentBytes: Int,
        maxWireBytes: Int,
        previewSanitizer: (@Sendable (String) -> String?)?,
        onPreview: (@Sendable (String) -> Void)?
    ) async throws -> RawCompletion {
        let maxLineBytes = min(maxWireBytes, 256 * 1024)
        let deadline = Date().addingTimeInterval(timeout)
        let (asyncBytes, response) = try await session.bytes(for: urlRequest)
        guard let http = response as? HTTPURLResponse else {
            throw LLMCorrector.LLMError.invalidResponse
        }
        guard (200..<300).contains(http.statusCode) else {
            if includeThinking, http.statusCode == 400 || http.statusCode == 422 {
                var errorBytes = Data()
                errorBytes.reserveCapacity(1024)
                for try await byte in asyncBytes {
                    errorBytes.append(byte)
                    if errorBytes.count >= 4096 { break }
                }
                if Self.isThinkingRejectionBody(errorBytes) {
                    throw LLMCorrector.LLMError.thinkingParameterRejected
                }
            }
            throw LLMCorrector.LLMError.httpStatus(http.statusCode)
        }

        let contentType = (http.value(forHTTPHeaderField: "Content-Type") ?? "").lowercased()
        if contentType.contains("application/json") {
            var body = Data()
            var sinceCheck = 0
            for try await byte in asyncBytes {
                body.append(byte)
                if body.count > maxContentBytes { throw LLMCorrector.LLMError.malformedResponse }
                sinceCheck += 1
                if sinceCheck >= 256 {
                    sinceCheck = 0
                    try Task.checkCancellation()
                    if Date() > deadline { throw URLError(.timedOut) }
                }
            }
            try Task.checkCancellation()
            return try Self.parseNonStreamingJSON(body)
        }

        var accumulated = ""
        var accumulatedBytes = 0
        var lastEmittedPreview = ""
        var finishReason: String?
        var tokenUsage: LLMCorrector.TokenUsage?
        var sawSSEDataEvent = false
        var sawValidSSEChunk = false
        var rawFallbackBytes = Data()
        var lineBytes: [UInt8] = []
        lineBytes.reserveCapacity(512)
        var totalBytesRead = 0
        var sinceCheck = 0

        func streamString(_ value: Any?) throws -> String? {
            guard let value, !(value is NSNull) else { return nil }
            guard let text = value as? String else { throw LLMCorrector.LLMError.malformedResponse }
            return text
        }

        func processSSELine(_ rawLine: String) throws -> Bool {
            let line = rawLine.hasSuffix("\r") ? String(rawLine.dropLast()) : rawLine
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if trimmed.isEmpty || trimmed.hasPrefix(":") {
                return false
            }
            guard trimmed.hasPrefix("data:") else {
                return false
            }
            sawSSEDataEvent = true
            let payloadText = trimmed.dropFirst(5).trimmingCharacters(in: .whitespaces)
            if payloadText.isEmpty { return false }
            if payloadText == "[DONE]" {
                return true
            }
            guard let jsonData = payloadText.data(using: .utf8),
                  let obj = try? JSONSerialization.jsonObject(with: jsonData) as? [String: Any],
                  obj["error"] == nil || obj["error"] is NSNull else {
                throw LLMCorrector.LLMError.malformedResponse
            }
            sawValidSSEChunk = true
            if let chunkUsage = Self.parseTokenUsage(obj) {
                tokenUsage = chunkUsage
            }
            guard let choices = obj["choices"] else { return false }
            guard let entries = choices as? [Any] else { throw LLMCorrector.LLMError.malformedResponse }
            guard let entry = entries.first else { return false }
            guard let first = entry as? [String: Any] else { throw LLMCorrector.LLMError.malformedResponse }
            if let reason = try streamString(first["finish_reason"]), !reason.isEmpty {
                guard reason == "stop" || reason == "length" else { throw LLMCorrector.LLMError.malformedResponse }
                if finishReason != "length" { finishReason = reason }
            }
            guard let rawDelta = first["delta"], !(rawDelta is NSNull) else { return false }
            guard let delta = rawDelta as? [String: Any] else { throw LLMCorrector.LLMError.malformedResponse }
            if let refusal = try streamString(delta["refusal"]), !refusal.isEmpty {
                throw LLMCorrector.LLMError.malformedResponse
            }
            // 允许空增量和统计帧，正文类型错误则整次响应不可提交。
            if let piece = try streamString(delta["content"]), !piece.isEmpty {
                accumulatedBytes += piece.utf8.count
                if accumulatedBytes > maxContentBytes {
                    throw LLMCorrector.LLMError.malformedResponse
                }
                accumulated += piece
                if let onPreview {
                    let candidate = previewSanitizer != nil ? previewSanitizer?(accumulated) : accumulated
                    if let preview = candidate, !preview.isEmpty, preview != lastEmittedPreview {
                        lastEmittedPreview = preview
                        onPreview(preview)
                    }
                }
            }
            return false
        }

        var done = false
        for try await byte in asyncBytes {
            totalBytesRead += 1
            if totalBytesRead > maxWireBytes {
                throw LLMCorrector.LLMError.malformedResponse
            }
            if !sawSSEDataEvent, rawFallbackBytes.count < maxContentBytes {
                rawFallbackBytes.append(byte)
            }
            if byte == 0x0A { // '\n'
                sinceCheck = 0
                try Task.checkCancellation()
                if Date() > deadline { throw URLError(.timedOut) }
                let line = String(decoding: lineBytes, as: UTF8.self)
                lineBytes.removeAll(keepingCapacity: true)
                if try processSSELine(line) {
                    done = true
                    break
                }
            } else {
                lineBytes.append(byte)
                if lineBytes.count > maxLineBytes {
                    throw LLMCorrector.LLMError.malformedResponse
                }
                sinceCheck += 1
                if sinceCheck >= 256 {
                    sinceCheck = 0
                    try Task.checkCancellation()
                    if Date() > deadline { throw URLError(.timedOut) }
                }
            }
        }
        if !done, !lineBytes.isEmpty {
            let line = String(decoding: lineBytes, as: UTF8.self)
            done = try processSSELine(line)
        }

        if !sawSSEDataEvent {
            if !rawFallbackBytes.isEmpty {
                return try Self.parseNonStreamingJSON(rawFallbackBytes)
            }
            throw LLMCorrector.LLMError.malformedResponse
        }
        guard sawValidSSEChunk else {
            throw LLMCorrector.LLMError.malformedResponse
        }
        if !done && finishReason == nil { finishReason = Self.incompleteStream }
        return RawCompletion(content: accumulated, finishReason: finishReason, usage: tokenUsage)
    }

    private static func isThinkingRejectionBody(_ data: Data) -> Bool {
        let lowered = String(decoding: data.prefix(4096), as: UTF8.self).lowercased()
        let keywords = [
            "thinking",
            "additional properties",
            "unrecognized",
            "unknown field",
            "extra_forbidden",
            "extra inputs are not permitted",
        ]
        return keywords.contains(where: { lowered.contains($0) })
    }

    private static func parseTokenUsage(_ json: [String: Any]) -> LLMCorrector.TokenUsage? {
        guard let usageObj = json["usage"] as? [String: Any] else { return nil }
        let prompt = (usageObj["prompt_tokens"] as? NSNumber)?.intValue
        let completion = (usageObj["completion_tokens"] as? NSNumber)?.intValue
        var cached: Int?
        if let details = usageObj["prompt_tokens_details"] as? [String: Any] {
            cached = (details["cached_tokens"] as? NSNumber)?.intValue
        }
        if prompt == nil && completion == nil && cached == nil { return nil }
        return LLMCorrector.TokenUsage(promptTokens: prompt, completionTokens: completion, cachedTokens: cached)
    }

    private static func parseNonStreamingJSON(_ data: Data) throws -> RawCompletion {
        let responseObject: Any
        do {
            responseObject = try JSONSerialization.jsonObject(with: data)
        } catch {
            throw LLMCorrector.LLMError.malformedResponse
        }
        guard let json = responseObject as? [String: Any],
              let choices = json["choices"] as? [[String: Any]],
              let first = choices.first,
              let message = first["message"] as? [String: Any] else {
            throw LLMCorrector.LLMError.malformedResponse
        }
        // 兼容网关可能将流式请求降级为普通 JSON。正文存在不能抵消拒答或异常结束。
        func present(_ value: Any?) -> Bool { value != nil && !(value is NSNull) }
        let finish = first["finish_reason"]
        guard !present(json["error"]), !present(message["tool_calls"]), !present(message["function_call"]),
              !present(message["refusal"]) || (message["refusal"] as? String) == "",
              !present(finish) || ["stop", "length", ""].contains(finish as? String ?? "-") else {
            throw LLMCorrector.LLMError.malformedResponse
        }
        let reason = finish as? String
        let sawReasoning = (message["reasoning_content"] as? String)?.isEmpty == false
            || (message["thinking"] as? String)?.isEmpty == false
        let content: String
        if let text = message["content"] as? String {
            content = text
        } else if reason == "length", sawReasoning, !present(message["content"]) || (message["content"] is NSNull) {
            // 推理模型将 max_tokens 全部耗尽在思考字段导致 content 为空/null 时，归类为截断而非格式损坏。
            content = ""
        } else {
            throw LLMCorrector.LLMError.malformedResponse
        }
        return RawCompletion(
            content: content,
            finishReason: reason?.isEmpty == false ? reason : Self.incompleteStream,
            usage: parseTokenUsage(json)
        )
    }
}
