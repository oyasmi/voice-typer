using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using VoiceTyper.Llm;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>
/// 用 <see cref="HttpMessageHandler"/> 打桩验证：正常 / <c>finish_reason=length</c> / 5xx /
/// 响应格式错误，均不应把异常抛给调用方——<see cref="LlmCorrector.CorrectAsync"/> 的契约是
/// 任何失败都回落到原文（<c>DidFallBack==true</c>），不丢已识别出的文本。
/// </summary>
public class LlmCorrectorTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = _responder(request);
            return Task.FromResult(response);
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _exception;
        public ThrowingHandler(Exception exception) => _exception = exception;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(_exception);
    }

    private static LlmCorrector MakeCorrector(Func<HttpRequestMessage, HttpResponseMessage> responder, double timeout = 5, bool stream = false) =>
        MakeCorrectorWithHandler(new StubHandler(responder), timeout, stream);

    private static LlmCorrector MakeCorrectorWithHandler(HttpMessageHandler handler, double timeout = 5, bool stream = false)
    {
        var client = new HttpClient(handler);
        return new LlmCorrector(new LlmCorrector.Config
        {
            ChatCompletionsUrl = new Uri("https://example.invalid/v1/chat/completions"),
            ApiKey = "test-key",
            Model = "test-model",
            Temperature = 0,
            MaxTokens = 800,
            Timeout = timeout,
            Stream = stream,
        }, client);
    }

    [Fact]
    public async Task Correct_ReturnsCorrectedText_OnSuccess()
    {
        var corrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"choices":[{"message":{"content":"修正后的文本"},"finish_reason":"stop"}]}"""),
        });

        var result = await corrector.CorrectAsync("原始文本");
        Assert.False(result.DidFallBack);
        Assert.Equal("修正后的文本", result.Text);
    }

    [Fact]
    public async Task Correct_FallsBackToOriginalText_WhenFinishReasonIsLength()
    {
        var corrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"choices":[{"message":{"content":"被截断的文本"},"finish_reason":"length"}]}"""),
        });

        var result = await corrector.CorrectAsync("原始文本");
        Assert.True(result.DidFallBack);
        Assert.Equal("原始文本", result.Text);
    }

    [Fact]
    public async Task Correct_FallsBackToOriginalText_On5xxError()
    {
        var corrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("internal error"),
        });

        var result = await corrector.CorrectAsync("原始文本");
        Assert.True(result.DidFallBack);
        Assert.Equal("原始文本", result.Text);
    }

    [Fact]
    public async Task Correct_StripsEchoedAsrTextTags()
    {
        var corrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"content\":\"<asr_text>\\n修正后的文本\\n</asr_text>\"},\"finish_reason\":\"stop\"}]}"),
        });

        var result = await corrector.CorrectAsync("原始文本");
        Assert.False(result.DidFallBack);
        Assert.Equal("修正后的文本", result.Text);
    }

    [Fact]
    public async Task Correct_FallsBackToOriginalText_OnTimeout()
    {
        var corrector = MakeCorrectorWithHandler(new ThrowingHandler(new TaskCanceledException("simulated timeout")), timeout: 1);

        var result = await corrector.CorrectAsync("原始文本");
        Assert.True(result.DidFallBack);
        Assert.Equal("原始文本", result.Text);
    }

    /// <summary>判空必须放在剥标签之后。<c>&lt;asr_text&gt;\n&lt;/asr_text&gt;</c>
    /// 剥离前非空、剥离后为空，若判空放在剥标签前会漏判，把整段听写文本丢掉。</summary>
    [Fact]
    public async Task Correct_ReturnsOriginalText_WhenResponseIsTagsOnly()
    {
        var corrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"content\":\"<asr_text>\\n</asr_text>\"},\"finish_reason\":\"stop\"}]}"),
        });

        var result = await corrector.CorrectAsync("原始文本");
        Assert.True(result.DidFallBack);
        Assert.Equal("原始文本", result.Text);
    }

    /// <summary>纠错成功但文本与原文完全一致（模型认为无需修改）：仍是 Corrected，不是 FellBack——
    /// 调用方据此决定是否弹"未成功"提示，两者语义不能混。对齐 macOS <c>CorrectionOutcome</c>。</summary>
    [Fact]
    public async Task Correct_ReportsCorrected_WhenModelReturnsUnchangedText()
    {
        var corrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"choices":[{"message":{"content":"原始文本"},"finish_reason":"stop"}]}"""),
        });

        var result = await corrector.CorrectAsync("原始文本");
        Assert.False(result.DidFallBack);
        Assert.Equal("原始文本", result.Text);
    }

    /// <summary>非 2xx 响应体可能回显了送去的识别文本，异常消息绝不能包含它，只暴露状态码。</summary>
    [Fact]
    public async Task Test_ThrowsWithoutResponseBody_On5xxError()
    {
        const string sensitiveBody = "呃这是用户的听写内容，不应该出现在异常消息里";
        var corrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(sensitiveBody),
        });

        var ex = await Assert.ThrowsAsync<LlmException>(() => corrector.TestAsync("原始文本"));
        Assert.DoesNotContain(sensitiveBody, ex.Message);
        Assert.Contains("500", ex.Message);
    }

    /// <summary>"测试纠错"必须能看到真实失败原因，而不是像 <see cref="LlmCorrector.CorrectAsync"/>
    /// 那样把任何失败都吞成原文回落。</summary>
    [Fact]
    public async Task Test_Throws_OnMalformedJson()
    {
        var corrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("not json"),
        });

        await Assert.ThrowsAsync<LlmException>(() => corrector.TestAsync("原始文本"));
    }

    /// <summary>TestAsync 遇到语义回落（finish_reason=length）仍返回文本、不抛错——契约不变，
    /// 只有真实失败（网络/鉴权/解析）才抛。对齐 macOS <c>testTestReturnsOriginalTextOnSemanticFallback</c>。</summary>
    [Fact]
    public async Task Test_ReturnsOriginalText_OnSemanticFallback()
    {
        var corrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"choices":[{"message":{"content":"截断"},"finish_reason":"length"}]}"""),
        });

        var result = await corrector.TestAsync("原始长文本");
        Assert.Equal("原始长文本", result);
    }

    /// <summary>会话取消后，CorrectAsync 应抛 OperationCanceledException 向上传播，
    /// 而不是回落原文——调用方据此静默丢弃迟到结果，不让取消的会话仍上屏。</summary>
    [Fact]
    public async Task Correct_PropagatesCancellation_InsteadOfFallingBack()
    {
        var corrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"choices":[{"message":{"content":"不该被用到"},"finish_reason":"stop"}]}"""),
        });

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => corrector.CorrectAsync("原始文本", cts.Token));
    }

    /// <summary>预连接只发一个不带密钥、不带文本的 HEAD /；30 秒内重复调用不再发。</summary>
    [Fact]
    public async Task WarmUp_SendsKeylessHeadOnce_AndThrottlesRepeats()
    {
        var requests = new System.Collections.Concurrent.ConcurrentQueue<HttpRequestMessage>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var corrector = MakeCorrector(request =>
        {
            requests.Enqueue(request);
            first.TrySetResult();
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        corrector.WarmUp();
        corrector.WarmUp();
        await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50); // 给"不该出现的第二个请求"留出到达的时间

        var request = Assert.Single(requests);
        Assert.Equal(HttpMethod.Head, request.Method);
        Assert.Equal("https://example.invalid/", request.RequestUri!.ToString());
        Assert.Null(request.Headers.Authorization);
        Assert.Null(request.Content);
    }

    /// <summary>预热失败（连不上、超时）只是少了一次优化，不得抛出，也不影响之后的纠错。</summary>
    [Fact]
    public async Task WarmUp_FailureIsSwallowed()
    {
        var corrector = MakeCorrectorWithHandler(new ThrowingHandler(new HttpRequestException("boom")));
        corrector.WarmUp();
        await Task.Delay(50);

        var result = await corrector.CorrectAsync("原始文本");
        Assert.True(result.DidFallBack);
        Assert.Equal("原始文本", result.Text);
    }

    [Fact]
    public void EffectiveTimeout_ScalesForLongText_AndRespectsUserOverride()
    {
        Assert.Equal(5.0, LlmCorrector.EffectiveTimeout("短句", 5.0), precision: 6);
        Assert.Equal(14.0, LlmCorrector.EffectiveTimeout(new string('字', 200), 5.0), precision: 6);
        Assert.Equal(25.0, LlmCorrector.EffectiveTimeout(new string('字', 1000), 5.0), precision: 6);
        Assert.Equal(40.0, LlmCorrector.EffectiveTimeout(new string('字', 1000), 40.0), precision: 6);
    }

    [Fact]
    public async Task Correct_StripsThinkBlock_AndFallsBackOnUnclosedThink()
    {
        var stripCorrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"choices":[{"message":{"content":"<think>先分析一下</think>\n修正后的文本"},"finish_reason":"stop"}]}"""),
        });
        var stripped = await stripCorrector.CorrectAsync("原始文本");
        Assert.False(stripped.DidFallBack);
        Assert.Equal("修正后的文本", stripped.Text);

        var leakedCorrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"choices":[{"message":{"content":"<think>未闭合的思考内容"},"finish_reason":"stop"}]}"""),
        });
        var leaked = await leakedCorrector.CorrectAsync("原始文本");
        Assert.True(leaked.DidFallBack);
        Assert.Equal("原始文本", leaked.Text);
    }

    [Fact]
    public async Task Correct_LengthRatioCircuitBreaker_ProtectsAgainstRunawayAnswerOrTruncation()
    {
        const string input = "今天天气怎么样请问需要带伞吗";
        var chattyCorrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"content\":\"" + new string('答', 120) + "\"},\"finish_reason\":\"stop\"}]}"),
        });
        var chatty = await chattyCorrector.CorrectAsync(input);
        Assert.True(chatty.DidFallBack);
        Assert.Equal(input, chatty.Text);

        var truncatedCorrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"choices":[{"message":{"content":"嗯"},"finish_reason":"stop"}]}"""),
        });
        var truncated = await truncatedCorrector.CorrectAsync(input);
        Assert.True(truncated.DidFallBack);
        Assert.Equal(input, truncated.Text);
    }

    [Fact]
    public void UserMessage_SanitizesAngleBracketsAndNewlinesInGlossary()
    {
        var msg = LlmCorrector.UserMessage("测试", new[] { "Vector<float>\nHack", "VoiceTyper" });
        Assert.Contains("<glossary>Vector＜float＞ Hack、VoiceTyper</glossary>", msg);
        Assert.DoesNotContain("Vector<float>", msg);
    }

    [Fact]
    public void SceneCategory_MapsProcessNamesAndOnlyInjectsTagForNonGeneral()
    {
        Assert.Equal(AppSceneCategory.Code, AppSceneCategoryClassifier.FromProcessName("Code.exe"));
        Assert.Equal(AppSceneCategory.Code, AppSceneCategoryClassifier.FromProcessName("WindowsTerminal"));
        Assert.Equal(AppSceneCategory.Chat, AppSceneCategoryClassifier.FromProcessName("WeChat"));
        Assert.Equal(AppSceneCategory.Document, AppSceneCategoryClassifier.FromProcessName("WINWORD.EXE"));
        Assert.Equal(AppSceneCategory.General, AppSceneCategoryClassifier.FromProcessName("msedge"));
        Assert.Equal("<asr_text>\n原文\n</asr_text>", LlmCorrector.UserMessage("原文", null, null, AppSceneCategory.General));
        Assert.Equal("<scene>code</scene>\n<asr_text>\n原文\n</asr_text>", LlmCorrector.UserMessage("原文", null, null, AppSceneCategory.Code));
    }

    [Fact]
    public void SanitizedStreamingPreview_HidesThinkAndPartialTagsWithoutHurtingAngleBrackets()
    {
        Assert.Null(LlmCorrector.SanitizedStreamingPreview("<th"));
        Assert.Null(LlmCorrector.SanitizedStreamingPreview("<think>思考中"));
        Assert.Equal("你好世界", LlmCorrector.SanitizedStreamingPreview("<think>思考</think>\n你好世界"));
        Assert.Equal("你好", LlmCorrector.SanitizedStreamingPreview("<asr_text>\n你好</asr_t"));
        Assert.Equal("a < b", LlmCorrector.SanitizedStreamingPreview("a < b"));
    }

    [Fact]
    public async Task StreamingUnexpectedEofKeepsOriginal()
    {
        var corrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""data: {"choices":[{"delta":{"content":"半截"}}]}""", System.Text.Encoding.UTF8, "text/event-stream"),
        }, stream: true);
        var report = await corrector.CorrectWithReportAsync("原始完整句子");
        Assert.True(report.Outcome.DidFallBack);
        Assert.Equal("原始完整句子", report.Outcome.Text);
    }

    [Fact]
    public async Task StreamingSse_EmitsFilteredDeltasAndFallsBackToJsonWhenGatewayIgnoresStream()
    {
        var sse = string.Join("\n",
            ": ping",
            """data: {"choices":[{"delta":{"content":"<think>思"}}]}""",
            """data: {"choices":[{"delta":{"content":"考</think>修正"}}]}""",
            """data: {"choices":[{"delta":{"content":"结果"},"finish_reason":"stop"}]}""",
            "data: [DONE]",
            "");

        var corrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, System.Text.Encoding.UTF8, "text/event-stream"),
        }, stream: true);

        var deltas = new System.Collections.Generic.List<string>();
        var report = await corrector.CorrectWithReportAsync(
            "原文", Array.Empty<string>(), null, AppSceneCategory.Chat, delta => deltas.Add(delta));

        Assert.False(report.Outcome.DidFallBack);
        Assert.Equal("修正结果", report.Outcome.Text);
        Assert.Equal(new[] { "修正", "修正结果" }, deltas);

        // 网关忽略 stream:true 返回 application/json 时透明降级。
        var jsonFallback = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"content":"普通回复"},"finish_reason":"stop"}]}""",
                System.Text.Encoding.UTF8, "application/json"),
        }, stream: true);
        var fallbackReport = await jsonFallback.CorrectWithReportAsync("原文");
        Assert.False(fallbackReport.Outcome.DidFallBack);
        Assert.Equal("普通回复", fallbackReport.Outcome.Text);
    }

    [Fact]
    public async Task Timeout_UnderEnglishLocalization_ClassifiesAsTimeoutNotNetwork()
    {
        using (VoiceTyper.Support.L10n.UseLanguageForTest(VoiceTyper.Support.AppLanguage.En))
        {
            var corrector = MakeCorrector(_ => throw new TaskCanceledException("simulated timeout"));
            var report = await corrector.CorrectWithReportAsync("hello world");
            Assert.True(report.Outcome.DidFallBack);
            Assert.Equal("timeout", report.FallbackReason);

            var assistTimeoutEx = new LlmException(LlmErrorKind.Timeout, VoiceTyper.Support.L10n.T("LLM 请求超时"));
            Assert.Equal(AssistFailureReason.Timeout, LlmAssistant.ClassifyFailure(assistTimeoutEx));
        }
    }

    [Fact]
    public async Task StreamingSse_RejectsOversizedSingleLineAndJsonFallback()
    {
        var hugeLine = "data: " + new string('a', 600 * 1024);
        var sseCorrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(hugeLine, System.Text.Encoding.UTF8, "text/event-stream"),
        }, stream: true);
        var sseReport = await sseCorrector.CorrectWithReportAsync("原文");
        Assert.True(sseReport.Outcome.DidFallBack);

        var hugeJson = "{\"choices\":[{\"message\":{\"content\":\"" + new string('b', 600 * 1024) + "\"},\"finish_reason\":\"stop\"}]}";
        var jsonCorrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(hugeJson, System.Text.Encoding.UTF8, "application/json"),
        }, stream: true);
        var jsonReport = await jsonCorrector.CorrectWithReportAsync("原文");
        Assert.True(jsonReport.Outcome.DidFallBack);
    }

    [Fact]
    public async Task Correct_StripsUppercaseAsrTextTags_AndRejectsUnclosedLeak()
    {
        var strippedCorrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"content\":\"<ASR_TEXT>\\n修正后的文本\\n</asr_text>\"},\"finish_reason\":\"stop\"}]}"),
        });
        var stripped = await strippedCorrector.CorrectAsync("原始文本");
        Assert.False(stripped.DidFallBack);
        Assert.Equal("修正后的文本", stripped.Text);

        var leakedCorrector = MakeCorrector(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"content\":\"<ASR_TEXT>未闭合标签内容\"},\"finish_reason\":\"stop\"}]}"),
        });
        var leaked = await leakedCorrector.CorrectAsync("原始文本");
        Assert.True(leaked.DidFallBack);
        Assert.Equal("原始文本", leaked.Text);
    }

    [Fact]
    public async Task ReasoningModelProtocol_BudgetAndAttributedThinkStripping_AndEmptyAuthHeader()
    {
        Assert.True(OpenAiChatClient.UsesMaxCompletionTokensProtocol("o1-mini"));
        Assert.True(OpenAiChatClient.UsesMaxCompletionTokensProtocol("openai/o3-mini"));
        Assert.True(OpenAiChatClient.UsesMaxCompletionTokensProtocol("o4-mini"));
        Assert.True(OpenAiChatClient.UsesMaxCompletionTokensProtocol("gpt-5"));
        Assert.True(OpenAiChatClient.UsesMaxCompletionTokensProtocol("gpt-5.1"));
        Assert.False(OpenAiChatClient.UsesMaxCompletionTokensProtocol("gpt-4o-mini"));
        Assert.False(OpenAiChatClient.UsesMaxCompletionTokensProtocol("deepseek-reasoner"));

        var reasoningPayload = OpenAiChatClient.BuildPayload(
            "o3-mini", new[] { ("user", "hi") }, temperature: 0.2, maxTokens: 1200, includeThinking: true, stream: false);
        Assert.Equal(1200, reasoningPayload["max_completion_tokens"]);
        Assert.False(reasoningPayload.ContainsKey("max_tokens"));
        Assert.False(reasoningPayload.ContainsKey("temperature"));
        Assert.False(reasoningPayload.ContainsKey("thinking"));

        var tempOnePayload = OpenAiChatClient.BuildPayload(
            "gpt-5", new[] { ("user", "hi") }, temperature: 1.0, maxTokens: 1200, includeThinking: true, stream: false);
        Assert.Equal(1.0, tempOnePayload["temperature"]);

        Assert.True(LlmCorrector.EffectiveMaxTokens("短句测试", 800, "deepseek-reasoner") >= 1824);
        Assert.True(LlmCorrector.EffectiveMaxTokens("短句测试", 800, "deepseek-r1") >= 1824);
        Assert.Equal(800, LlmCorrector.EffectiveMaxTokens("短句测试", 800, "gpt-4o-mini"));

        // 空 API Key（本机 Ollama）不发 Authorization 头，且带属性 <think ...> 正常剥离
        System.Net.Http.Headers.AuthenticationHeaderValue? seenAuth = null;
        var handler = new StubHandler(req =>
        {
            seenAuth = req.Headers.Authorization;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"<think lang=\\\"zh\\\">推理</think>\\n修正后正文\"},\"finish_reason\":\"stop\"}]}"),
            };
        });
        using var http = new HttpClient(handler);
        using var corrector = new LlmCorrector(new LlmCorrector.Config
        {
            ChatCompletionsUrl = new Uri("http://127.0.0.1:11434/v1/chat/completions"),
            ApiKey = "  ",
            Model = "deepseek-r1",
            Temperature = 0.0,
            MaxTokens = 800,
            Timeout = 5.0,
        }, http);
        var outcome = await corrector.CorrectAsync("原始正文");
        Assert.Null(seenAuth);
        Assert.False(outcome.DidFallBack);
        Assert.Equal("修正后正文", outcome.Text);
    }
}
