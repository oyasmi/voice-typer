using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using VoiceTyper.Support;

namespace VoiceTyper.Llm;

/// <summary>OpenAI 兼容聊天补全单次请求参数。</summary>
internal sealed class OpenAiChatRequest
{
    public required Uri ChatCompletionsUrl { get; init; }
    public required string ApiKey { get; init; }
    public required string Model { get; init; }
    public required IReadOnlyList<(string Role, string Content)> Messages { get; init; }
    public required double Temperature { get; init; }
    public required int MaxTokens { get; init; }
    public required double TimeoutSeconds { get; init; }
    public bool Stream { get; init; }
    /// <summary>false = 发送 thinking:disabled（支持 400/422 降级缓存）；true = 省略 thinking 字段。</summary>
    public bool AllowThinking { get; init; }
    /// <summary>true 时忽略能力缓存重新探测 thinking 字段支持性。</summary>
    public bool ProbeFresh { get; init; }
}

/// <summary>OpenAI 兼容聊天补全原始响应（不含业务层清洗与熔断）。</summary>
internal sealed record OpenAiChatResponse(
    string Content,
    string? FinishReason,
    LlmCorrector.TokenUsage? Usage,
    bool RetriedWithoutThinking,
    LlmCorrector.ThinkingParameterUsage ThinkingParameter);

/// <summary>
/// 共享的 OpenAI 兼容传输内核，供 <see cref="LlmCorrector"/> 与 <see cref="LlmAssistant"/> 共同委托：
/// 统一请求构建与 Bearer 鉴权、<c>thinking</c> 发送/省略与 400/422 能力缓存重试、
/// SSE 流式读取（忽略 <c>delta.reasoning_content</c>）与 <c>application/json</c> 透明降级、<c>TokenUsage</c> 解析与脱敏错误分类。
/// </summary>
internal sealed class OpenAiChatClient : IDisposable
{
    // 仅供本地输出校验使用，区分正常 EOF 缺少完成事件与达到长度上限。
    internal const string IncompleteStream = "incomplete_stream";

    private static string? ReadStreamString(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw InvalidStream();
        return value.GetString();
    }

    private static LlmException InvalidStream() =>
        new(LlmErrorKind.MalformedResponse, L10n.T("LLM 响应格式无法解析"));

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly ILlmCapabilityStore _capabilityStore;
    private readonly int _maxStreamingResponseChars;
    private readonly int _maxStreamingWireBytes;

    private sealed class ThinkingParameterRejectedException : Exception { }

    public OpenAiChatClient(
        HttpClient? httpClient = null,
        ILlmCapabilityStore? capabilityStore = null,
        int maxStreamingResponseChars = 512 * 1024,
        int? maxStreamingWireBytes = null)
    {
        _capabilityStore = capabilityStore ?? new InMemoryLlmCapabilityStore();
        _maxStreamingResponseChars = maxStreamingResponseChars;
        // 分离 SSE 线协议总字节上限与累计正文上限：每 token 的 JSON 封装开销远大于正文字符。
        _maxStreamingWireBytes = maxStreamingWireBytes ?? Math.Max(maxStreamingResponseChars, 8 * 1024 * 1024);
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            // 禁止自动跟随 HTTP 重定向，避免本地代理 307/308 把正文转发至外部主机或降级协议。
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            };
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttpClient = true;
        }
    }

    public HttpClient HttpClient => _http;

    private static readonly TimeSpan WarmUpInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WarmUpTimeout = TimeSpan.FromSeconds(3);
    private long _lastWarmUpTimestamp;

    /// <summary>无密钥、无正文的 HEAD / 预连接（30 秒节流，3 秒超时，失败静默忽略）。</summary>
    public void WarmUp(Uri chatCompletionsUrl)
    {
        var now = Stopwatch.GetTimestamp();
        var prev = Volatile.Read(ref _lastWarmUpTimestamp);
        if (prev != 0 && Stopwatch.GetElapsedTime(prev, now) < WarmUpInterval) return;
        if (Interlocked.CompareExchange(ref _lastWarmUpTimestamp, now, prev) != prev) return;
        _ = Task.Run(() => WarmUpAsync(chatCompletionsUrl));
    }

    private async Task WarmUpAsync(Uri chatCompletionsUrl)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, new Uri(chatCompletionsUrl, "/"));
            using var cts = new CancellationTokenSource(WarmUpTimeout);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Debug("llm", $"连接预热未成功（忽略）: {ex.GetType().Name}");
        }
    }

    private static readonly Regex R1TokenPattern = new(
        @"(?:^|[-_/:.])r1(?:$|[-_/:.])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 识别要求使用 <c>max_completion_tokens</c> 且限制 <c>temperature</c> / 禁止私有 <c>thinking</c> 字段的 OpenAI 推理模型族
    /// （<c>o1</c> / <c>o3</c> / <c>o4</c> / <c>gpt-5</c>，兼容 <c>provider/model</c> 前缀形式）。
    /// </summary>
    public static bool UsesMaxCompletionTokensProtocol(string? model)
    {
        var lowered = (model ?? "").Trim().ToLowerInvariant();
        if (lowered.Length == 0) return false;
        int slash = lowered.LastIndexOf('/');
        var baseName = slash >= 0 ? lowered[(slash + 1)..] : lowered;
        foreach (var family in new[] { "o1", "o3", "o4", "gpt-5" })
        {
            if (baseName == family
                || baseName.StartsWith(family + "-", StringComparison.Ordinal)
                || baseName.StartsWith(family + ".", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>识别明显属于默认开启且通常不可关闭思考的推理模型，用于为校对请求预留更充裕的输出 token 预算。</summary>
    public static bool IsLikelyAlwaysThinkingModel(string? model)
    {
        if (UsesMaxCompletionTokensProtocol(model)) return true;
        var lowered = (model ?? "").Trim().ToLowerInvariant();
        if (lowered.Length == 0) return false;
        if (lowered.Contains("reasoner", StringComparison.Ordinal)
            || lowered.Contains("thinking", StringComparison.Ordinal)
            || lowered.Contains("qwq", StringComparison.Ordinal))
        {
            return true;
        }
        return R1TokenPattern.IsMatch(lowered);
    }

    public static Dictionary<string, object> BuildPayload(
        string model,
        IReadOnlyList<(string Role, string Content)> messages,
        double temperature,
        int maxTokens,
        bool includeThinking,
        bool stream)
    {
        var serializedMessages = new List<object>(messages.Count);
        foreach (var (role, content) in messages)
        {
            serializedMessages.Add(new { role, content });
        }

        bool usesReasoningProtocol = UsesMaxCompletionTokensProtocol(model);
        var payload = new Dictionary<string, object>
        {
            ["model"] = model,
            ["messages"] = serializedMessages,
        };
        if (usesReasoningProtocol)
        {
            payload["max_completion_tokens"] = maxTokens;
            if (Math.Abs(temperature - 1.0) < 1e-9)
            {
                payload["temperature"] = temperature;
            }
        }
        else
        {
            payload["temperature"] = temperature;
            payload["max_tokens"] = maxTokens;
            if (includeThinking)
            {
                payload["thinking"] = new Dictionary<string, string> { ["type"] = "disabled" };
            }
        }
        if (stream)
        {
            payload["stream"] = true;
        }
        return payload;
    }

    public async Task<OpenAiChatResponse> CompleteAsync(
        OpenAiChatRequest request,
        Func<string, string?>? previewSanitizer = null,
        Action<string>? onPreview = null,
        Action<LlmCorrector.ThinkingParameterUsage>? reportThinkingUsage = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (request.AllowThinking || UsesMaxCompletionTokensProtocol(request.Model))
        {
            reportThinkingUsage?.Invoke(LlmCorrector.ThinkingParameterUsage.OmittedByCache);
            var raw = await SendOnceAsync(
                request, includeThinking: false, request.TimeoutSeconds,
                previewSanitizer, onPreview, cancellationToken).ConfigureAwait(false);
            return new OpenAiChatResponse(
                raw.Content, raw.FinishReason, raw.Usage,
                RetriedWithoutThinking: false,
                ThinkingParameter: LlmCorrector.ThinkingParameterUsage.OmittedByCache);
        }

        var fingerprint = LlmCapabilityFingerprint.Make(request.ChatCompletionsUrl, request.Model);
        var startedAt = Stopwatch.GetTimestamp();

        if (!request.ProbeFresh && _capabilityStore.IsThinkingParameterUnsupported(fingerprint))
        {
            reportThinkingUsage?.Invoke(LlmCorrector.ThinkingParameterUsage.OmittedByCache);
            var raw = await SendOnceAsync(
                request, includeThinking: false, request.TimeoutSeconds,
                previewSanitizer, onPreview, cancellationToken).ConfigureAwait(false);
            return new OpenAiChatResponse(
                raw.Content, raw.FinishReason, raw.Usage,
                RetriedWithoutThinking: false,
                ThinkingParameter: LlmCorrector.ThinkingParameterUsage.OmittedByCache);
        }

        reportThinkingUsage?.Invoke(LlmCorrector.ThinkingParameterUsage.Sent);
        try
        {
            var raw = await SendOnceAsync(
                request, includeThinking: true, request.TimeoutSeconds,
                previewSanitizer, onPreview, cancellationToken).ConfigureAwait(false);
            if (request.ProbeFresh)
            {
                _capabilityStore.SetThinkingParameterUnsupported(false, fingerprint);
            }
            return new OpenAiChatResponse(
                raw.Content, raw.FinishReason, raw.Usage,
                RetriedWithoutThinking: false,
                ThinkingParameter: LlmCorrector.ThinkingParameterUsage.Sent);
        }
        catch (ThinkingParameterRejectedException)
        {
            _capabilityStore.SetThinkingParameterUnsupported(true, fingerprint);
            reportThinkingUsage?.Invoke(LlmCorrector.ThinkingParameterUsage.RejectedThenOmitted);
            var remaining = Math.Max(1.0, request.TimeoutSeconds - Stopwatch.GetElapsedTime(startedAt).TotalSeconds);
            var raw = await SendOnceAsync(
                request, includeThinking: false, remaining,
                previewSanitizer, onPreview, cancellationToken).ConfigureAwait(false);
            return new OpenAiChatResponse(
                raw.Content, raw.FinishReason, raw.Usage,
                RetriedWithoutThinking: true,
                ThinkingParameter: LlmCorrector.ThinkingParameterUsage.RejectedThenOmitted);
        }
    }

    private readonly record struct RawCompletion(
        string Content,
        string? FinishReason,
        LlmCorrector.TokenUsage? Usage);

    private async Task<RawCompletion> SendOnceAsync(
        OpenAiChatRequest request,
        bool includeThinking,
        double timeoutSeconds,
        Func<string, string?>? previewSanitizer,
        Action<string>? onPreview,
        CancellationToken cancellationToken)
    {
        if (request.Stream)
        {
            return await SendStreamingAsync(
                request, includeThinking, timeoutSeconds, previewSanitizer, onPreview, cancellationToken).ConfigureAwait(false);
        }
        return await SendNonStreamingAsync(
            request, includeThinking, timeoutSeconds, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RawCompletion> SendNonStreamingAsync(
        OpenAiChatRequest request,
        bool includeThinking,
        double timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var payload = BuildPayload(
            request.Model, request.Messages, request.Temperature, request.MaxTokens,
            includeThinking, stream: false);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, request.ChatCompletionsUrl);
        httpRequest.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var trimmedKey = (request.ApiKey ?? "").Trim();
        if (trimmedKey.Length > 0)
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmedKey);
        }

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(httpRequest, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new LlmException(LlmErrorKind.Timeout, L10n.T("LLM 请求超时"));
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException(LlmErrorKind.RequestFailed, L10n.F("LLM 服务连接失败: {0}", ex.Message));
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                if (includeThinking && code is 400 or 422)
                {
                    string errBody = "";
                    try { errBody = await ReadBoundedUtf8Async(response.Content, 4096, throwOnOverflow: false, linkedCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (OperationCanceledException) { throw new LlmException(LlmErrorKind.Timeout, L10n.T("LLM 请求超时")); }
                    catch { /* 忽略错误正文读取失败，退回 HTTP 状态码异常 */ }
                    if (IsThinkingRejectionBody(errBody))
                    {
                        throw new ThinkingParameterRejectedException();
                    }
                }
                throw new LlmException(LlmErrorKind.HttpStatus, L10n.F("LLM API 错误 ({0})", code), statusCode: code);
            }

            string body;
            try
            {
                body = await ReadBoundedUtf8Async(response.Content, _maxStreamingResponseChars, throwOnOverflow: true, linkedCts.Token).ConfigureAwait(false);
            }
            catch (LlmException) { throw; }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw new LlmException(LlmErrorKind.Timeout, L10n.T("LLM 请求超时"));
            }
            catch (HttpRequestException ex)
            {
                throw new LlmException(LlmErrorKind.RequestFailed, L10n.F("LLM 服务连接失败: {0}", ex.Message));
            }
            catch (IOException ex)
            {
                throw new LlmException(LlmErrorKind.RequestFailed, L10n.F("LLM 服务连接失败: {0}", ex.Message));
            }
            return ParseNonStreamingJson(body);
        }
    }

    private async Task<RawCompletion> SendStreamingAsync(
        OpenAiChatRequest request,
        bool includeThinking,
        double timeoutSeconds,
        Func<string, string?>? previewSanitizer,
        Action<string>? onPreview,
        CancellationToken cancellationToken)
    {
        var payload = BuildPayload(
            request.Model, request.Messages, request.Temperature, request.MaxTokens,
            includeThinking, stream: true);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, request.ChatCompletionsUrl);
        httpRequest.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var trimmedStreamKey = (request.ApiKey ?? "").Trim();
        if (trimmedStreamKey.Length > 0)
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmedStreamKey);
        }
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new LlmException(LlmErrorKind.Timeout, L10n.T("LLM 请求超时"));
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException(LlmErrorKind.RequestFailed, L10n.F("LLM 服务连接失败: {0}", ex.Message));
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                if (includeThinking && code is 400 or 422)
                {
                    string errBody = "";
                    try { errBody = await ReadBoundedUtf8Async(response.Content, 4096, throwOnOverflow: false, linkedCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (OperationCanceledException) { throw new LlmException(LlmErrorKind.Timeout, L10n.T("LLM 请求超时")); }
                    catch { /* 忽略错误正文读取失败，退回 HTTP 状态码异常 */ }
                    if (IsThinkingRejectionBody(errBody))
                    {
                        throw new ThinkingParameterRejectedException();
                    }
                }
                throw new LlmException(LlmErrorKind.HttpStatus, L10n.F("LLM API 错误 ({0})", code), statusCode: code);
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            if (mediaType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
            {
                string jsonBody;
                try { jsonBody = await ReadBoundedUtf8Async(response.Content, _maxStreamingResponseChars, throwOnOverflow: true, linkedCts.Token).ConfigureAwait(false); }
                catch (LlmException) { throw; }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (OperationCanceledException) { throw new LlmException(LlmErrorKind.Timeout, L10n.T("LLM 请求超时")); }
                catch (HttpRequestException ex) { throw new LlmException(LlmErrorKind.RequestFailed, L10n.F("LLM 服务连接失败: {0}", ex.Message)); }
                catch (IOException ex) { throw new LlmException(LlmErrorKind.RequestFailed, L10n.F("LLM 服务连接失败: {0}", ex.Message)); }
                return ParseNonStreamingJson(jsonBody);
            }

            var accumulated = new StringBuilder();
            var rawFallback = new MemoryStream();
            var lineBytes = new List<byte>(512);
            int maxLineBytes = Math.Min(_maxStreamingWireBytes, 256 * 1024);
            string lastEmittedPreview = "";
            string? finishReason = null;
            LlmCorrector.TokenUsage? tokenUsage = null;
            bool sawSseDataEvent = false;
            bool sawValidSseChunk = false;
            bool done = false;
            int totalBytesRead = 0;

            bool ProcessSseLine(string rawLine)
            {
                var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] == ':') return false;
                if (!trimmed.StartsWith("data:", StringComparison.Ordinal)) return false;

                sawSseDataEvent = true;
                var dataText = trimmed[5..].Trim();
                if (dataText.Length == 0) return false;
                if (dataText == "[DONE]") return true;

                JsonDocument? chunkDoc = null;
                try { chunkDoc = JsonDocument.Parse(dataText); }
                catch (JsonException) { throw InvalidStream(); }

                using (chunkDoc)
                {
                    if (chunkDoc.RootElement.ValueKind != JsonValueKind.Object
                        || (chunkDoc.RootElement.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null))
                        throw InvalidStream();
                    sawValidSseChunk = true;
                    if (ParseTokenUsage(chunkDoc.RootElement) is { } chunkUsage)
                    {
                        tokenUsage = chunkUsage;
                    }
                    if (!chunkDoc.RootElement.TryGetProperty("choices", out var choices)) return false;
                    if (choices.ValueKind != JsonValueKind.Array) throw InvalidStream();
                    if (choices.GetArrayLength() == 0) return false;
                    var first = choices[0];
                    if (first.ValueKind != JsonValueKind.Object) throw InvalidStream();
                    if (ReadStreamString(first, "finish_reason") is { Length: > 0 } reason)
                    {
                        if (reason is not ("stop" or "length")) throw InvalidStream();
                        if (finishReason != "length") finishReason = reason;
                    }
                    if (!first.TryGetProperty("delta", out var delta) || delta.ValueKind == JsonValueKind.Null) return false;
                    if (delta.ValueKind != JsonValueKind.Object || ReadStreamString(delta, "refusal") is { Length: > 0 })
                        throw InvalidStream();
                    // 允许空增量和统计帧，正文类型错误则整次响应不可提交。
                    if (ReadStreamString(delta, "content") is not { Length: > 0 } piece) return false;
                    if (accumulated.Length + piece.Length > _maxStreamingResponseChars)
                    {
                        throw InvalidStream();
                    }
                    accumulated.Append(piece);
                    if (onPreview is not null)
                    {
                        var current = accumulated.ToString();
                        var candidate = previewSanitizer is null ? current : previewSanitizer(current);
                        if (candidate is { Length: > 0 } preview && preview != lastEmittedPreview)
                        {
                            lastEmittedPreview = preview;
                            onPreview(preview);
                        }
                    }
                }
                return false;
            }

            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false);
                var readBuf = new byte[4096];
                while (!done)
                {
                    int n = await stream.ReadAsync(readBuf, linkedCts.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    totalBytesRead += n;
                    if (totalBytesRead > _maxStreamingWireBytes)
                    {
                        throw new LlmException(LlmErrorKind.MalformedResponse, L10n.T("LLM 响应格式无法解析"));
                    }
                    if (!sawSseDataEvent && rawFallback.Length < _maxStreamingResponseChars)
                    {
                        int remain = (int)Math.Min(n, _maxStreamingResponseChars - rawFallback.Length);
                        if (remain > 0) rawFallback.Write(readBuf, 0, remain);
                    }
                    for (int i = 0; i < n; i++)
                    {
                        byte b = readBuf[i];
                        if (b == (byte)'\n')
                        {
                            var line = Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(lineBytes));
                            lineBytes.Clear();
                            if (ProcessSseLine(line))
                            {
                                done = true;
                                break;
                            }
                        }
                        else
                        {
                            lineBytes.Add(b);
                            if (lineBytes.Count > maxLineBytes)
                            {
                                throw new LlmException(LlmErrorKind.MalformedResponse, L10n.T("LLM 响应格式无法解析"));
                            }
                        }
                    }
                }
                if (!done && lineBytes.Count > 0)
                {
                    var line = Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(lineBytes));
                    done = ProcessSseLine(line);
                }
            }
            catch (LlmException) { throw; }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { throw new LlmException(LlmErrorKind.Timeout, L10n.T("LLM 请求超时")); }
            catch (HttpRequestException ex) { throw new LlmException(LlmErrorKind.RequestFailed, L10n.F("LLM 服务连接失败: {0}", ex.Message)); }
            catch (IOException ex) { throw new LlmException(LlmErrorKind.RequestFailed, L10n.F("LLM 服务连接失败: {0}", ex.Message)); }

            if (!sawSseDataEvent)
            {
                var fallbackBody = Encoding.UTF8.GetString(rawFallback.GetBuffer(), 0, (int)rawFallback.Length).Trim();
                if (fallbackBody.Length > 0) return ParseNonStreamingJson(fallbackBody);
                throw new LlmException(LlmErrorKind.MalformedResponse, L10n.T("LLM 响应格式无法解析"));
            }
            if (!sawValidSseChunk)
            {
                throw new LlmException(LlmErrorKind.MalformedResponse, L10n.T("LLM 响应格式无法解析"));
            }
            if (!done && finishReason is null) finishReason = IncompleteStream;
            return new RawCompletion(accumulated.ToString(), finishReason, tokenUsage);
        }
    }

    private static async Task<string> ReadBoundedUtf8Async(
        HttpContent content, int maxBytes, bool throwOnOverflow, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var ms = new MemoryStream(Math.Min(maxBytes, 4096));
        var buf = new byte[4096];
        int total = 0;
        while (true)
        {
            int toRead = throwOnOverflow ? buf.Length : Math.Min(buf.Length, maxBytes - total);
            if (toRead <= 0) break;
            int n = await stream.ReadAsync(buf.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
            if (total > maxBytes)
            {
                if (throwOnOverflow)
                {
                    throw new LlmException(LlmErrorKind.MalformedResponse, L10n.T("LLM 响应格式无法解析"));
                }
                int keep = n - (total - maxBytes);
                if (keep > 0) ms.Write(buf, 0, keep);
                break;
            }
            ms.Write(buf, 0, n);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static readonly string[] ThinkingRejectionKeywords =
    {
        "thinking",
        "additional properties",
        "unrecognized",
        "unknown field",
        "extra_forbidden",
        "extra inputs are not permitted",
    };

    private static bool IsThinkingRejectionBody(string body)
    {
        var sample = body.AsSpan(0, Math.Min(body.Length, 4096));
        foreach (var keyword in ThinkingRejectionKeywords)
        {
            if (sample.Contains(keyword.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static LlmCorrector.TokenUsage? ParseTokenUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usageEl) || usageEl.ValueKind != JsonValueKind.Object)
            return null;
        int? prompt = TryGetInt(usageEl, "prompt_tokens");
        int? completion = TryGetInt(usageEl, "completion_tokens");
        int? cached = null;
        if (usageEl.TryGetProperty("prompt_tokens_details", out var detailsEl)
            && detailsEl.ValueKind == JsonValueKind.Object)
        {
            cached = TryGetInt(detailsEl, "cached_tokens");
        }
        return prompt is null && completion is null && cached is null
            ? null
            : new LlmCorrector.TokenUsage(prompt, completion, cached);
    }

    private static int? TryGetInt(JsonElement obj, string property)
    {
        if (obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val))
            return val;
        return null;
    }

    private static RawCompletion ParseNonStreamingJson(string body)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new LlmException(LlmErrorKind.MalformedResponse, L10n.T("LLM 响应格式无法解析"));
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                throw new LlmException(LlmErrorKind.MalformedResponse, L10n.T("LLM 响应格式无法解析"));
            }
            var first = choices[0];
            if (first.ValueKind != JsonValueKind.Object
                || !first.TryGetProperty("message", out var messageEl) || messageEl.ValueKind != JsonValueKind.Object)
            {
                throw new LlmException(LlmErrorKind.MalformedResponse, L10n.T("LLM 响应格式无法解析"));
            }

            var tokenUsage = ParseTokenUsage(doc.RootElement);
            // 流式请求也可能降级为普通 JSON。先排除拒答和异常结束，再接受正文。
            static bool Present(JsonElement obj, string key) =>
                obj.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null;
            var finishReason = ReadStreamString(first, "finish_reason");
            if (Present(doc.RootElement, "error") || Present(messageEl, "tool_calls")
                || Present(messageEl, "function_call") || ReadStreamString(messageEl, "refusal") is { Length: > 0 }
                || finishReason is not (null or "" or "stop" or "length"))
                throw InvalidStream();
            bool sawReasoning = ReadStreamString(messageEl, "reasoning_content") is { Length: > 0 }
                || ReadStreamString(messageEl, "thinking") is { Length: > 0 };
            string content;
            if (messageEl.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String
                && contentEl.GetString() is { } text)
            {
                content = text;
            }
            else if (finishReason == "length" && sawReasoning
                && (!messageEl.TryGetProperty("content", out var emptyEl) || emptyEl.ValueKind == JsonValueKind.Null))
            {
                // 推理模型将 max_tokens 耗尽在思考字段导致 content 为空/null 时，归类为截断而非格式损坏。
                content = "";
            }
            else
            {
                throw new LlmException(LlmErrorKind.MalformedResponse, L10n.T("LLM 响应格式无法解析"));
            }
            if (string.IsNullOrEmpty(finishReason)) finishReason = IncompleteStream;
            return new RawCompletion(content, finishReason, tokenUsage);
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _http.Dispose();
    }
}
