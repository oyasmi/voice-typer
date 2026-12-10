using System.Collections.Generic;
using VoiceTyper.Support;

namespace VoiceTyper.Llm;

/// <summary>
/// 常用 OpenAI 兼容服务商快速预设（与 macOS <c>LLMProviderPreset</c> 对齐）。
/// 仅预填服务地址与推荐模型名，不触碰 API Key，也不发起网络请求。
/// </summary>
internal sealed record LlmProviderPreset(
    string Id,
    string BaseUrl,
    string RecommendedModel)
{
    public string DisplayName => Id switch
    {
        "openai" => "OpenAI",
        "deepseek" => "DeepSeek",
        "dashscope" => L10n.T("通义千问（DashScope）"),
        "siliconflow" => L10n.T("硅基流动（SiliconFlow）"),
        "ollama" => L10n.T("Ollama（本机）"),
        _ => Id,
    };

    public static IReadOnlyList<LlmProviderPreset> All { get; } = new[]
    {
        new LlmProviderPreset("openai", "https://api.openai.com/v1", "gpt-4o-mini"),
        new LlmProviderPreset("deepseek", "https://api.deepseek.com/v1", "deepseek-chat"),
        new LlmProviderPreset("dashscope", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus"),
        new LlmProviderPreset("siliconflow", "https://api.siliconflow.cn/v1", "Qwen/Qwen2.5-7B-Instruct"),
        new LlmProviderPreset("ollama", "http://127.0.0.1:11434/v1", "qwen2.5:7b"),
    };
}
