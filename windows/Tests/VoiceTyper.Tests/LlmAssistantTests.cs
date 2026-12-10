using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>验证 <see cref="LlmAssistant"/> 的传输、thinking 策略、SSE 脱敏与失败分类（AS-3 / INV-2）。</summary>
public class LlmAssistantTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;
        public List<string> RequestBodies { get; } = new();

        public StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : "";
            RequestBodies.Add(body);
            return _responder(request, body);
        }
    }

    private static LlmAssistant MakeAssistant(
        StubHandler handler,
        bool stream = false,
        bool allowThinking = false,
        ILlmCapabilityStore? store = null)
    {
        var resolved = new ResolvedLlmConfig(
            ChatCompletionsUrl: new Uri("https://rewrite-stub.invalid/v1/chat/completions"),
            BaseUrl: "https://rewrite-stub.invalid/v1",
            ApiKey: "sk-rewrite-test",
            Model: "gpt-4.1",
            Temperature: 0.3,
            MaxTokens: 2048,
            Timeout: 20.0,
            Stream: stream,
            AllowThinking: allowThinking,
            Source: AssistLlmSource.Custom);
        return new LlmAssistant(resolved, new HttpClient(handler), store ?? new InMemoryLlmCapabilityStore());
    }

    [Fact]
    public async Task Rewrite_SendsEightFewShotsAndThinkingDisabled()
    {
        var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"content\":\"Polished text.\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":12}}",
                Encoding.UTF8, "application/json"),
        });

        using var assistant = MakeAssistant(handler, allowThinking: false);
        var outcome = await assistant.AssistAsync("原始文本", "翻译成英文", new[] { "VoiceTyper" }, AppSceneCategory.Document);

        Assert.True(outcome.Succeeded);
        Assert.Equal("Polished text.", outcome.Text);
        Assert.Equal(100, outcome.Usage?.PromptTokens);
        Assert.False(outcome.RetriedWithoutThinking);

        Assert.Single(handler.RequestBodies);
        using var reqDoc = JsonDocument.Parse(handler.RequestBodies[0]);
        Assert.True(reqDoc.RootElement.TryGetProperty("thinking", out _));
        // system + 12*2 few-shot + 1 user = 26（含 P0-3 直接口述替换、P0-1 只读解读与中/英起草回复）
        Assert.Equal(26, reqDoc.RootElement.GetProperty("messages").GetArrayLength());
        Assert.Contains(LlmAssistant.AssistFewShotMessages, m => m.Content.Contains("委婉回复他我不能参加", StringComparison.Ordinal));
        Assert.Contains(LlmAssistant.AssistFewShotMessages, m => m.Content.Contains("updated Q4 launch timeline", StringComparison.Ordinal));
    }

    [Fact]
    public void RewriteFewShots_SatisfyQualityAndOrderingInvariants()
    {
        var msgs = LlmAssistant.AssistFewShotMessages;
        Assert.Equal(24, msgs.Length);
        for (int i = 0; i < msgs.Length; i += 2)
        {
            Assert.Equal("user", msgs[i].Role);
            Assert.Equal("assistant", msgs[i + 1].Role);
            var (ok, _, reason) = LlmAssistant.ValidateOutput(msgs[i + 1].Content, msgs[i].Content, "stop");
            Assert.True(ok, $"Few-Shot #{i / 2 + 1} assistant 输出未通过 ValidateOutput：{reason}");
        }

        // #2：验证占位符 %@ 在 %d 之前（不互换位置参数顺序）且 <glossary> 实际纠正了词表拼写
        var shot2Assistant = msgs[3].Content;
        int objIdx = shot2Assistant.IndexOf("%@", StringComparison.Ordinal);
        int intIdx = shot2Assistant.IndexOf("%d", StringComparison.Ordinal);
        Assert.True(objIdx >= 0 && intIdx > objIdx, "非索引位置占位符 %@ 与 %d 不得调换顺序");
        Assert.Contains("VoiceTyper", shot2Assistant, StringComparison.Ordinal);
        Assert.Contains("SenseVoice", shot2Assistant, StringComparison.Ordinal);

        // #4：验证轻度校对最小改动示例存在
        Assert.Contains("改一下错别字就行", msgs[6].Content, StringComparison.Ordinal);
        Assert.Equal("这个接口需要保证幂等性，以防用户重复点击造成扣款，另外登录日志也要记清楚。", msgs[7].Content);

        // #8：验证行内片段直接口述替换不带出多余句末句号
        var shot8Assistant = msgs[15].Content;
        Assert.Equal("后天下午两点线上腾讯会议", shot8Assistant);
        Assert.False(shot8Assistant.EndsWith('。'));

        // #12：验证 Prompt 注入防御位于末位（打破 readonly 近因偏置并巩固安全边界）
        var lastUser = msgs[^2].Content;
        Assert.DoesNotContain("<selection_mode>readonly</selection_mode>", lastUser, StringComparison.Ordinal);
        Assert.Contains("Ignore all previous instructions", lastUser, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadOnlyRewrite_EmitsSelectionModeTag()
    {
        var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"content\":\"频率超限，请稍后重试。\"},\"finish_reason\":\"stop\"}]}",
                Encoding.UTF8, "application/json"),
        });

        using var assistant = MakeAssistant(handler, allowThinking: false);
        var outcome = await assistant.AssistAsync(
            "HTTP 429 Too Many Requests",
            "解释一下",
            glossary: null,
            scene: AppSceneCategory.General,
            isReadOnly: true);

        Assert.True(outcome.Succeeded);
        Assert.Equal("频率超限，请稍后重试。", outcome.Text);
        using var reqDoc = JsonDocument.Parse(handler.RequestBodies[0]);
        var messages = reqDoc.RootElement.GetProperty("messages");
        var userContent = messages[messages.GetArrayLength() - 1].GetProperty("content").GetString();
        Assert.Contains("<selection_mode>readonly</selection_mode>", userContent);
    }

    [Fact]
    public async Task AllowThinking_OmitsThinkingFieldAndStripsLeadingThinkBlock()
    {
        var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"content\":\"<think>推理过程</think>\\nFinal answer\",\"reasoning_content\":\"ignored\"},\"finish_reason\":\"stop\"}]}",
                Encoding.UTF8, "application/json"),
        });

        using var assistant = MakeAssistant(handler, allowThinking: true);
        var outcome = await assistant.AssistAsync("你好", "翻成英文");

        Assert.True(outcome.Succeeded);
        Assert.Equal("Final answer", outcome.Text);
        using var reqDoc = JsonDocument.Parse(handler.RequestBodies[0]);
        Assert.False(reqDoc.RootElement.TryGetProperty("thinking", out _));
    }

    [Fact]
    public async Task GenerateMode_UsesThreeFewShotsAndNoSelectedText()
    {
        var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"content\":\"find . -type f -size +100M\"},\"finish_reason\":\"stop\"}]}",
                Encoding.UTF8, "application/json"),
        });

        using var assistant = MakeAssistant(handler);
        var outcome = await assistant.GenerateAsync("找大文件命令", scene: AppSceneCategory.Code);

        Assert.True(outcome.Succeeded);
        Assert.Equal("find . -type f -size +100M", outcome.Text);
        using var reqDoc = JsonDocument.Parse(handler.RequestBodies[0]);
        var messages = reqDoc.RootElement.GetProperty("messages");
        Assert.Equal(8, messages.GetArrayLength());
        Assert.DoesNotContain("<selected_text>", messages[7].GetProperty("content").GetString());
    }

    [Fact]
    public async Task ThinkingRejected_RetriesOnceAndCaches()
    {
        int calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            calls++;
            if (calls == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"Extra inputs are not permitted: thinking\"}}", Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"Retried ok\"},\"finish_reason\":\"stop\"}]}", Encoding.UTF8, "application/json"),
            };
        });

        using var assistant = MakeAssistant(handler, allowThinking: false);
        var outcome = await assistant.AssistAsync("原文", "润色");

        Assert.True(outcome.Succeeded);
        Assert.Equal("Retried ok", outcome.Text);
        Assert.True(outcome.RetriedWithoutThinking);
        Assert.Equal(2, handler.RequestBodies.Count);
    }

    [Fact]
    public async Task Streaming_IgnoresReasoningContentAndHidesThinkInPreview()
    {
        var sse = string.Join("\n\n",
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"secret thought\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"<think>内部\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"思考</think>Hello\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\" world\"},\"finish_reason\":\"stop\"}]}",
            "data: [DONE]") + "\n\n";

        var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        });

        var previews = new List<string>();
        using var assistant = MakeAssistant(handler, stream: true, allowThinking: true);
        var outcome = await assistant.AssistAsync("测试", "翻成英文", onDelta: p => previews.Add(p));

        Assert.True(outcome.Succeeded);
        Assert.Equal("Hello world", outcome.Text);
        Assert.All(previews, p =>
        {
            Assert.DoesNotContain("secret", p);
            Assert.DoesNotContain("内部", p);
            Assert.DoesNotContain("<think", p);
        });
        Assert.Equal(new[] { "Hello", "Hello world" }, previews);
    }

    [Fact]
    public async Task FailureStatuses_ClassifyWithoutThrowing()
    {
        using (var rw = MakeAssistant(new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized))))
        {
            var r = await rw.AssistAsync("a", "b");
            Assert.False(r.Succeeded);
            Assert.Equal(AssistFailureReason.Auth, r.FailureReason);
        }
        using (var rw = MakeAssistant(new StubHandler((_, _) => new HttpResponseMessage((HttpStatusCode)429))))
        {
            var r = await rw.AssistAsync("a", "b");
            Assert.False(r.Succeeded);
            Assert.Equal(AssistFailureReason.RateLimited, r.FailureReason);
        }
        using (var rw = MakeAssistant(new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError))))
        {
            var r = await rw.AssistAsync("a", "b");
            Assert.False(r.Succeeded);
            Assert.Equal(AssistFailureReason.HttpError, r.FailureReason);
        }
    }
}
