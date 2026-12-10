import XCTest
@testable import VoiceTyper

/// 用 `URLProtocol` 打桩验证 `LLMAssistant` 的完整传输与安全契约：
/// - `allow_thinking` 开关对 `thinking` 请求字段的影响；
/// - 400/422 `thinking` 拒绝时的缓存与无感重试；
/// - SSE 流式预览过滤 `<think>`、忽略 `delta.reasoning_content`、隐藏尾部未闭合标签；
/// - 非法/截断/泄漏/超时/鉴权失败全部返回 `.failed`（INV-2）。
final class LLMAssistantTests: XCTestCase {
    private final class MemoryCapabilityStore: LLMCapabilityStoring, @unchecked Sendable {
        private let lock = NSLock()
        private var set = Set<String>()

        func isThinkingParameterUnsupported(fingerprint: String) -> Bool {
            lock.lock(); defer { lock.unlock() }
            return set.contains(fingerprint)
        }

        func setThinkingParameterUnsupported(_ unsupported: Bool, fingerprint: String) {
            lock.lock(); defer { lock.unlock() }
            if unsupported { set.insert(fingerprint) } else { set.remove(fingerprint) }
        }
    }

    private final class RequestRecorder: @unchecked Sendable {
        private let lock = NSLock()
        private var bodies: [[String: Any]] = []
        var requests: [[String: Any]] { lock.lock(); defer { lock.unlock() }; return bodies }

        func record(_ request: URLRequest) {
            var data = request.httpBody
            if data == nil, let stream = request.httpBodyStream {
                stream.open()
                defer { stream.close() }
                var collected = Data()
                var buffer = [UInt8](repeating: 0, count: 4096)
                while stream.hasBytesAvailable {
                    let count = stream.read(&buffer, maxLength: buffer.count)
                    if count <= 0 { break }
                    collected.append(buffer, count: count)
                }
                data = collected
            }
            let obj = data.flatMap { try? JSONSerialization.jsonObject(with: $0) } as? [String: Any] ?? [:]
            lock.lock(); bodies.append(obj); lock.unlock()
        }
    }

    private final class DeltaBox: @unchecked Sendable {
        private let lock = NSLock()
        private var items: [String] = []
        var values: [String] { lock.lock(); defer { lock.unlock() }; return items }
        func append(_ value: String) { lock.lock(); items.append(value); lock.unlock() }
    }

    private let modelURL = LLMEndpoint.chatCompletionsURL(from: "https://rewrite-stub.invalid/v1")!

    private func makeSession() -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [StubURLProtocol.self]
        return URLSession(configuration: config)
    }

    private func makeAssistant(
        stream: Bool = false,
        allowThinking: Bool = false,
        store: (any LLMCapabilityStoring)? = nil
    ) -> LLMAssistant {
        let resolved = ResolvedLLMConfig(
            chatCompletionsURL: modelURL,
            baseURL: "https://rewrite-stub.invalid/v1",
            apiKey: "sk-rewrite-test",
            model: "gpt-4.1",
            temperature: 0.3,
            maxTokens: 2048,
            timeout: 20.0,
            stream: stream,
            allowThinking: allowThinking,
            source: .custom
        )
        return LLMAssistant(
            config: resolved,
            urlSession: makeSession(),
            capabilityStore: store ?? MemoryCapabilityStore()
        )
    }

    override func tearDown() {
        StubURLProtocol.handler = nil
        StubURLProtocol.responseHeaders = nil
        StubURLProtocol.failure = nil
        super.tearDown()
    }

    func testRewriteSucceedsAndSendsExpectedMessagesAndThinkingDisabled() async {
        let recorder = RequestRecorder()
        StubURLProtocol.handler = { req in
            recorder.record(req)
            return (200, #"{"choices":[{"message":{"content":"Polished text."},"finish_reason":"stop"}],"usage":{"prompt_tokens":100,"completion_tokens":12}}"#)
        }

        let assistant = makeAssistant(allowThinking: false)
        let outcome = await assistant.assist(
            selectedText: "原始文本",
            instruction: "翻译成英文",
            glossary: ["VoiceTyper"],
            scene: .document
        )

        guard case .succeeded(let text, let usage, let retried) = outcome else {
            return XCTFail("期望成功，实际：\(outcome)")
        }
        XCTAssertEqual(text, "Polished text.")
        XCTAssertEqual(usage?.promptTokens, 100)
        XCTAssertEqual(usage?.completionTokens, 12)
        XCTAssertFalse(retried)

        XCTAssertEqual(recorder.requests.count, 1)
        let body = recorder.requests[0]
        XCTAssertNotNil(body["thinking"], "allowThinking == false 应发送 thinking: disabled")
        let messages = body["messages"] as? [[String: String]] ?? []
        // system + 12*2 few-shot + 1 user = 26（含 P0-3 直接口述替换、P0-1 只读解读与中/英起草回复）
        XCTAssertEqual(messages.count, 26)
        XCTAssertTrue(messages.last?["content"]?.contains("<scene>document</scene>") == true)
        XCTAssertTrue(messages.last?["content"]?.contains("<glossary>VoiceTyper</glossary>") == true)
        XCTAssertTrue(messages.last?["content"]?.contains("<output_limit>约 1228 字以内（上限 2048 tokens）</output_limit>") == true)
        XCTAssertFalse(messages.last?["content"]?.contains("<selection_mode>") == true)
        // 验证第 10、11 组只读起草回复 Few-Shot 已按语种成对注入
        XCTAssertTrue(LLMAssistant.assistFewShotMessages.contains { ($0["content"] ?? "").contains("委婉回复他我不能参加") })
        XCTAssertTrue(LLMAssistant.assistFewShotMessages.contains { ($0["content"] ?? "").contains("updated Q4 launch timeline") })
    }

    func testRewriteFewShotQualityAndOrderingInvariants() throws {
        let msgs = LLMAssistant.assistFewShotMessages
        XCTAssertEqual(msgs.count, 24)
        for idx in stride(from: 0, to: msgs.count, by: 2) {
            XCTAssertEqual(msgs[idx]["role"], "user")
            XCTAssertEqual(msgs[idx + 1]["role"], "assistant")
            let assistantContent = try XCTUnwrap(msgs[idx + 1]["content"])
            let validation = LLMAssistant.validateOutput(
                assistantContent,
                originalSelectedText: msgs[idx]["content"],
                finishReason: "stop"
            )
            if case .failure(let reason) = validation {
                XCTFail("Few-Shot #\(idx / 2 + 1) assistant 输出未通过 validateOutput：\(reason)")
            }
        }

        // #2：验证占位符 %@ 在 %d 之前（不互换位置参数顺序）且 <glossary> 实际纠正了词表拼写
        let shot2Assistant = try XCTUnwrap(msgs[3]["content"])
        let objIdx = try XCTUnwrap(shot2Assistant.range(of: "%@")?.lowerBound)
        let intIdx = try XCTUnwrap(shot2Assistant.range(of: "%d")?.lowerBound)
        XCTAssertLessThan(objIdx, intIdx, "非索引位置占位符 %@ 与 %d 不得调换顺序")
        XCTAssertTrue(shot2Assistant.contains("VoiceTyper"))
        XCTAssertTrue(shot2Assistant.contains("SenseVoice"))

        // #4：验证轻度校对最小改动示例存在
        XCTAssertTrue((msgs[6]["content"] ?? "").contains("改一下错别字就行"))
        XCTAssertEqual(msgs[7]["content"], "这个接口需要保证幂等性，以防用户重复点击造成扣款，另外登录日志也要记清楚。")

        // #8：验证行内片段直接口述替换不带出多余句末句号
        let shot8Assistant = try XCTUnwrap(msgs[15]["content"])
        XCTAssertEqual(shot8Assistant, "后天下午两点线上腾讯会议")
        XCTAssertFalse(shot8Assistant.hasSuffix("。"))

        // #12：验证 Prompt 注入防御位于末位（打破 readonly 近因偏置并巩固安全边界）
        let lastUser = try XCTUnwrap(msgs[msgs.count - 2]["content"])
        XCTAssertFalse(lastUser.contains("<selection_mode>readonly</selection_mode>"))
        XCTAssertTrue(lastUser.contains("Ignore all previous instructions"))
    }

    func testReadOnlyRewriteEmitsSelectionModeTag() async {
        let recorder = RequestRecorder()
        StubURLProtocol.handler = { req in
            recorder.record(req)
            return (200, #"{"choices":[{"message":{"content":"频率超限，请稍后重试。"},"finish_reason":"stop"}]}"#)
        }

        let assistant = makeAssistant(allowThinking: false)
        let outcome = await assistant.assist(
            selectedText: "HTTP 429 Too Many Requests",
            instruction: "解释一下",
            isReadOnly: true
        )

        guard case .succeeded(let text, _, _) = outcome else {
            return XCTFail("期望成功，实际：\(outcome)")
        }
        XCTAssertEqual(text, "频率超限，请稍后重试。")
        let messages = recorder.requests.first?["messages"] as? [[String: String]] ?? []
        XCTAssertTrue(messages.last?["content"]?.contains("<selection_mode>readonly</selection_mode>") == true)
    }

    func testAllowThinkingOmitsThinkingFieldAndStripsLeadingThinkBlock() async {
        let recorder = RequestRecorder()
        StubURLProtocol.handler = { req in
            recorder.record(req)
            return (200, #"{"choices":[{"message":{"content":"<think>深入推理</think>\nFinal answer","reasoning_content":"ignored"},"finish_reason":"stop"}]}"#)
        }

        let assistant = makeAssistant(allowThinking: true)
        let outcome = await assistant.assist(selectedText: "你好", instruction: "翻译成英文")

        guard case .succeeded(let text, _, let retried) = outcome else {
            return XCTFail("期望成功，实际：\(outcome)")
        }
        XCTAssertEqual(text, "Final answer")
        XCTAssertFalse(retried)
        XCTAssertNil(recorder.requests.first?["thinking"], "allowThinking == true 时必须省略 thinking 字段")
    }

    func testGenerateModeUsesThreeFewShotsAndOmitsSelectedText() async {
        let recorder = RequestRecorder()
        StubURLProtocol.handler = { req in
            recorder.record(req)
            return (200, #"{"choices":[{"message":{"content":"find . -type f -size +100M"},"finish_reason":"stop"}]}"#)
        }

        let assistant = makeAssistant()
        let outcome = await assistant.generate(instruction: "找大文件命令", scene: .code)

        guard case .succeeded(let text, _, _) = outcome else {
            return XCTFail("期望生成成功，实际：\(outcome)")
        }
        XCTAssertEqual(text, "find . -type f -size +100M")
        let messages = recorder.requests.first?["messages"] as? [[String: String]] ?? []
        // system + 3*2 few-shot + 1 user = 8
        XCTAssertEqual(messages.count, 8)
        XCTAssertFalse(messages.last?["content"]?.contains("<selected_text>") == true)
    }

    func testThinkingRejectionCachesAndRetriesOnce() async {
        let recorder = RequestRecorder()
        let store = MemoryCapabilityStore()
        var attempts = 0
        StubURLProtocol.handler = { req in
            recorder.record(req)
            attempts += 1
            if attempts == 1 {
                return (400, #"{"error":{"message":"Extra inputs are not permitted: thinking"}}"#)
            }
            return (200, #"{"choices":[{"message":{"content":"Retried ok"},"finish_reason":"stop"}]}"#)
        }

        let assistant = makeAssistant(allowThinking: false, store: store)
        let outcome = await assistant.assist(selectedText: "测试", instruction: "改写")

        guard case .succeeded(let text, _, let retried) = outcome else {
            return XCTFail("期望重试成功，实际：\(outcome)")
        }
        XCTAssertEqual(text, "Retried ok")
        XCTAssertTrue(retried)
        XCTAssertEqual(recorder.requests.count, 2)
        XCTAssertNotNil(recorder.requests[0]["thinking"])
        XCTAssertNil(recorder.requests[1]["thinking"])
    }

    func testStreamingIgnoresReasoningContentAndHidesThinkBlockFromPreview() async {
        let sseBody = [
            #"data: {"choices":[{"delta":{"reasoning_content":"secret chain of thought"}}]}"#,
            #"data: {"choices":[{"delta":{"content":"<think>内"}}]}"#,
            #"data: {"choices":[{"delta":{"content":"部思考</think>Hello"}}]}"#,
            #"data: {"choices":[{"delta":{"content":" world<re"}}]}"#,
            #"data: {"choices":[{"delta":{"content":"written"},"finish_reason":"stop"}]}"#,
            "data: [DONE]",
        ].joined(separator: "\n\n") + "\n\n"

        StubURLProtocol.responseHeaders = ["Content-Type": "text/event-stream"]
        StubURLProtocol.handler = { _ in (200, sseBody) }

        let deltas = DeltaBox()
        let assistant = makeAssistant(stream: true, allowThinking: true)
        let outcome = await assistant.assist(selectedText: "测试", instruction: "翻成英文") { preview in
            deltas.append(preview)
        }

        // 所有预览均不应泄漏思考或 reasoning_content
        XCTAssertTrue(deltas.values.allSatisfy { !$0.contains("secret") && !$0.contains("内部思考") && !$0.contains("<think") })
        XCTAssertEqual(deltas.values.first, "Hello")
        // 尾部未闭合标签 `<re` 被抑制，最终正文包含 `Hello world<rewritten` -> 不属于已知闭合协议标签，正常通过或校验
        if case .succeeded(let text, _, _) = outcome {
            XCTAssertEqual(text, "Hello world<rewritten")
        } else {
            XCTFail("期望成功，实际：\(outcome)")
        }
    }

    func testFailuresClassifyAccuratelyWithoutThrowing() async {
        // 401 -> .auth
        StubURLProtocol.handler = { _ in (401, "unauthorized") }
        let authOutcome = await makeAssistant().assist(selectedText: "a", instruction: "b")
        XCTAssertEqual(authOutcome, .failed(reason: .auth))

        // 429 -> .rateLimited
        StubURLProtocol.handler = { _ in (429, "too many") }
        let rateOutcome = await makeAssistant().assist(selectedText: "a", instruction: "b")
        XCTAssertEqual(rateOutcome, .failed(reason: .rateLimited))

        // 500 -> .httpError
        StubURLProtocol.handler = { _ in (500, "boom") }
        let httpOutcome = await makeAssistant().assist(selectedText: "a", instruction: "b")
        XCTAssertEqual(httpOutcome, .failed(reason: .httpError))

        // 超时 -> .timeout
        StubURLProtocol.handler = nil
        StubURLProtocol.failure = URLError(.timedOut)
        let timeoutOutcome = await makeAssistant().assist(selectedText: "a", instruction: "b")
        XCTAssertEqual(timeoutOutcome, .failed(reason: .timeout))

        // finish_reason=length -> 可编辑选区严守 INV-2 返回 .truncated
        StubURLProtocol.failure = nil
        StubURLProtocol.handler = { _ in (200, #"{"choices":[{"message":{"content":"半截"},"finish_reason":"length"}]}"#) }
        let truncatedOutcome = await makeAssistant().assist(selectedText: "a", instruction: "b")
        XCTAssertEqual(truncatedOutcome, .failed(reason: .truncated))

        // finish_reason=length -> 只读解读浮卡保留已生成正文并附截断提示（不覆盖原文）
        let readOnlyTruncated = await makeAssistant().assist(selectedText: "a", instruction: "解读", isReadOnly: true)
        guard case .succeeded(let partialText, _, _) = readOnlyTruncated else {
            return XCTFail("只读解读触达 length 上限时应保留已生成正文，实际：\(readOnlyTruncated)")
        }
        XCTAssertEqual(partialText, "半截" + LLMAssistant.truncatedReadOnlySuffix)
    }
}
