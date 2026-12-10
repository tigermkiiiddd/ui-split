using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// OpenAI 兼容 chat/completions（带 tools）。多轮 system/user/assistant/tool；
/// user content 可为 string 或 text+image_url 数组（HTTPS URL）。
/// 测试可注入 HttpMessageHandler。
/// </summary>
public sealed class OpenAiToolChatClient
{
    static readonly JsonSerializerOptions SerializeOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    readonly HttpClient _http;
    readonly HttpMessageHandler _handler;

    /// <summary>传输层异常（连接重置/TLS 中断/非用户取消的超时）自动重试次数（含首次）。</summary>
    const int MaxAttempts = 3;
    static readonly TimeSpan[] RetryDelays = { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5) };

    public OpenAiToolChatClient() : this(HttpProxyHandlerFactory.CreateHandler()) { }

    public OpenAiToolChatClient(HttpMessageHandler handler)
    {
        _handler = handler;
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>provider 级自定义头（providers.json extraHeaders，非秘密）逐条透传；头名不合法时不至于炸请求。</summary>
    static void ApplyExtraHeaders(HttpRequestMessage req, IReadOnlyDictionary<string, string>? extraHeaders)
    {
        if (extraHeaders == null) return;
        foreach (var (name, value) in extraHeaders)
        {
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrEmpty(value))
                req.Headers.TryAddWithoutValidation(name, value);
        }
    }

    public async Task<ToolChatResult> ChatAsync(
        ToolChatRequest request,
        string baseUrl,
        string apiKey,
        CancellationToken ct = default,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (string.IsNullOrWhiteSpace(baseUrl)) throw new ArgumentException("baseUrl 为空", nameof(baseUrl));
        if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("apiKey 为空", nameof(apiKey));

        var url = baseUrl.TrimEnd('/') + "/chat/completions";
        var body = BuildBody(request);
        var requestId = Guid.NewGuid().ToString("N");

        for (var attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            ApplyExtraHeaders(req, extraHeaders);
            req.Content = new StringContent(
                JsonSerializer.Serialize(body, SerializeOpts),
                Encoding.UTF8,
                "application/json");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var trace = new ToolChatRequestTrace(requestId, attempt, MaxAttempts, req, _handler, apiKey, ct);
            PipeLog.Info("ToolChat", $"requestId={requestId} attempt={attempt}/{MaxAttempts} 请求开始 POST /chat/completions model={trace.Safe(request.Model)} msgs={request.Messages?.Count ?? 0} tools={(request.Tools != null ? "yes" : "no")}");
            try
            {
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                trace.Response(resp);
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    PipeLog.Error("ToolChat", $"requestId={requestId} 请求失败 HTTP {(int)resp.StatusCode} {sw.ElapsedMilliseconds}ms: {PipeLog.Trunc(trace.Safe(text), 500)}");
                    trace.Dump("toolchat-http-error", text);
                    throw new InvalidOperationException($"ToolChat HTTP {(int)resp.StatusCode}: {trace.Safe(text)}");
                }
                PipeLog.Info("ToolChat", $"requestId={requestId} 请求结束 HTTP {(int)resp.StatusCode} {sw.ElapsedMilliseconds}ms raw={trace.Dump("toolchat", text) ?? "未留存"}");

                trace.Phase("parse_response");
                var result = ParseResponse(text);
                trace.Complete("body_complete");
                return result;
            }
            catch (Exception ex)
            {
                var retry = attempt < MaxAttempts && IsTransientTransport(ex, ct);
                var delay = retry ? RetryDelays[attempt - 1] : TimeSpan.Zero;
                trace.Failure(ex, retry, delay.TotalSeconds);
                if (!retry) throw;
                trace.Phase("retry_wait");
                await Task.Delay(delay, ct);
            }
        }
    }

    /// <summary>
    /// 流式请求（stream=true）。tool 调用会在流末尾聚合成完整 ToolCallDto；
    /// content / reasoning_content 的增量通过 onDelta 实时回调给调用方。
    /// </summary>
    public async Task<ToolChatResult> ChatStreamingAsync(
        ToolChatRequest request,
        string baseUrl,
        string apiKey,
        Action<ToolChatStreamDelta>? onDelta = null,
        CancellationToken ct = default,
        Action<int>? onAttemptBegin = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (string.IsNullOrWhiteSpace(baseUrl)) throw new ArgumentException("baseUrl 为空", nameof(baseUrl));
        if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("apiKey 为空", nameof(apiKey));

        var url = baseUrl.TrimEnd('/') + "/chat/completions";
        var body = BuildBody(request);
        body["stream"] = true;
        // 让 provider 在流末尾吐 usage chunk（空 choices + usage），用于上下文占用/缓存命中统计；
        // 不支持的 provider 会忽略该字段，解析侧全程可空不报错。
        body["stream_options"] = new Dictionary<string, object?> { ["include_usage"] = true };
        var requestId = Guid.NewGuid().ToString("N");

        for (var attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            ApplyExtraHeaders(req, extraHeaders);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            req.Content = new StringContent(
                JsonSerializer.Serialize(body, SerializeOpts),
                Encoding.UTF8,
                "application/json");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            // 通知调用方第 attempt 次尝试开始（断流自动重发场景：上一尝试可能已漏出过增量，
            // 接收方须作废重置，否则两段生成会拼成乱码）
            onAttemptBegin?.Invoke(attempt);
            using var trace = new ToolChatRequestTrace(requestId, attempt, MaxAttempts, req, _handler, apiKey, ct);
            PipeLog.Info("ToolChat", $"requestId={requestId} attempt={attempt}/{MaxAttempts} 流式请求开始 POST /chat/completions model={trace.Safe(request.Model)} msgs={request.Messages?.Count ?? 0} tools={(request.Tools != null ? "yes" : "no")}");
            // 原始流逐行保真累积：解析器只认字段不算凭证，排障以上游原文为准（每轮尝试独立一份）
            var raw = new StringBuilder();
            try
            {
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                trace.Response(resp);
                if (!resp.IsSuccessStatusCode)
                {
                    var text = await resp.Content.ReadAsStringAsync(ct);
                    PipeLog.Error("ToolChat", $"requestId={requestId} 流式请求失败 HTTP {(int)resp.StatusCode} {sw.ElapsedMilliseconds}ms: {PipeLog.Trunc(trace.Safe(text), 500)}");
                    trace.Dump("toolchat-http-error", text);
                    throw new InvalidOperationException($"ToolChat HTTP {(int)resp.StatusCode}: {trace.Safe(text)}");
                }
                PipeLog.Info("ToolChat", $"requestId={requestId} 流式响应开始 HTTP {(int)resp.StatusCode} {sw.ElapsedMilliseconds}ms");

                var content = new StringBuilder();
                var reasoning = new StringBuilder();
                var toolAcc = new Dictionary<int, ToolCallAccumulator>();
                string? finishReason = null;
                ToolChatUsage? usage = null;
                var sawDone = false;

                trace.Phase("stream_read");
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                // 读循环必须全程挂 ct（禁止 EndOfStream 门闸）：EndOfStream 在字符缓冲耗尽时
                // 走同步阻塞 socket 读且不观察取消令牌——上游沉默（推理模型长思考）期间点停止，
                // 取消要等下一个字节到达才生效。ReadLineAsync(ct) 把取消注册进挂起读取，
                // 沉默期也毫秒级打断。
                while (true)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line == null) break; // EOF
                    trace.Line(line);
                    raw.Append(line).Append('\n');
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (line.StartsWith(":", StringComparison.Ordinal)) continue;
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    var data = line["data:".Length..].Trim();
                    if (data == "[DONE]") { sawDone = true; break; }

                    ToolChatStreamDelta chunkDelta;
                    try
                    {
                        chunkDelta = ParseStreamChunk(data);
                    }
                    catch (Exception ex)
                    {
                        PipeLog.Warn("ToolChat", $"requestId={requestId} 流式 chunk 解析失败: {trace.Safe(ex.Message)} data={PipeLog.Trunc(trace.Safe(data), 200)}");
                        continue;
                    }

                    if (!string.IsNullOrEmpty(chunkDelta.Error))
                    {
                        // 200 流内的网关错误：如实失败（带网关原话），不当空答复重试、不吞成空内容
                        PipeLog.Error("ToolChat", $"requestId={requestId} 网关流内错误: {trace.Safe(chunkDelta.Error)}");
                        throw new InvalidOperationException($"ToolChat stream error: {chunkDelta.Error}");
                    }
                    if (!string.IsNullOrEmpty(chunkDelta.ContentDelta))
                        content.Append(chunkDelta.ContentDelta);
                    if (!string.IsNullOrEmpty(chunkDelta.ReasoningDelta))
                        reasoning.Append(chunkDelta.ReasoningDelta);
                    if (chunkDelta.ToolCallDeltas.Count > 0)
                    {
                        foreach (var callDelta in chunkDelta.ToolCallDeltas)
                            AccumulateToolCall(toolAcc, callDelta);
                    }
                    if (!string.IsNullOrEmpty(chunkDelta.FinishReason))
                        finishReason = chunkDelta.FinishReason;
                    if (chunkDelta.Usage != null)
                        usage = chunkDelta.Usage;

                    trace.Phase("delta_callback");
                    onDelta?.Invoke(new ToolChatStreamDelta
                    {
                        ContentDelta = chunkDelta.ContentDelta,
                        ReasoningDelta = chunkDelta.ReasoningDelta,
                    });
                    trace.Phase("stream_read");
                }

                trace.Complete(ct.IsCancellationRequested ? "caller_canceled" : sawDone ? "done" :
                    !string.IsNullOrEmpty(finishReason) ? "finish_reason" : "eof_without_finish");
                // 取消要么在挂起读取中被 ct 直接打断（OCE 自 ReadLineAsync 浮出），要么落在
                // 两行之间的竞态由这里兜底——都必须以 OCE 浮出，禁止把取消伪装成 finish=stop
                // 的正常返回：那会被上层当成完整答复或「空答复」重发，已流出的半截思考/正文
                // 就地丢弃，取消修补通道（中断保留）永远轮不到。
                ct.ThrowIfCancellationRequested();
                var toolCalls = BuildToolCalls(toolAcc);
                if (string.IsNullOrEmpty(finishReason))
                    finishReason = toolCalls.Count > 0 ? "tool_calls" : "stop";

                PipeLog.Info("ToolChat", $"requestId={requestId} 流式响应结束 content={content.Length} reasoning={reasoning.Length} tools={toolCalls.Count} finish={finishReason} raw={trace.Dump("toolchat-stream", raw.ToString()) ?? "未留存"}");
                return new ToolChatResult
                {
                    Content = content.Length > 0 ? content.ToString() : null,
                    ReasoningContent = reasoning.Length > 0 ? reasoning.ToString() : null,
                    ToolCalls = toolCalls,
                    FinishReason = finishReason,
                    Usage = usage,
                    Raw = raw.ToString(),
                };
            }
            catch (Exception ex)
            {
                // 最后一次失败也留存；尚未收到流数据时不伪造“半截”文件。
                var partial = raw.Length > 0 ? trace.Dump("toolchat-stream-failure", raw.ToString()) : null;
                var retry = attempt < MaxAttempts && IsTransientTransport(ex, ct);
                var delay = retry ? RetryDelays[attempt - 1] : TimeSpan.Zero;
                trace.Failure(ex, retry, delay.TotalSeconds, partial);
                if (!retry) throw;
                trace.Phase("retry_wait");
                await Task.Delay(delay, ct);
            }
        }
    }

    /// <summary>仅传输层断连/超时判为可重试；HTTP 错误响应与用户取消不重试。</summary>
    static bool IsTransientTransport(Exception ex, CancellationToken ct)
    {
        if (ex is HttpRequestException or System.IO.IOException) return true;
        return ex is OperationCanceledException && !ct.IsCancellationRequested;
    }

    static Dictionary<string, object?> BuildBody(ToolChatRequest request)
    {
        var messages = new List<object>();
        foreach (var m in request.Messages ?? new List<ToolChatMessage>())
        {
            var msg = new Dictionary<string, object?>
            {
                ["role"] = m.Role,
            };
            if (m.Content != null)
                msg["content"] = m.Content;
            else if (string.Equals(m.Role, "assistant", StringComparison.Ordinal)
                     && m.ToolCalls is { Count: > 0 })
                msg["content"] = null;

            if (!string.IsNullOrEmpty(m.ReasoningContent))
                msg["reasoning_content"] = m.ReasoningContent;

            if (!string.IsNullOrEmpty(m.Name))
                msg["name"] = m.Name;
            if (!string.IsNullOrEmpty(m.ToolCallId))
                msg["tool_call_id"] = m.ToolCallId;
            if (m.ToolCalls is { Count: > 0 })
            {
                var calls = new List<object>();
                foreach (var tc in m.ToolCalls)
                {
                    calls.Add(new Dictionary<string, object?>
                    {
                        ["id"] = tc.Id,
                        ["type"] = "function",
                        ["function"] = new Dictionary<string, object?>
                        {
                            ["name"] = tc.Name,
                            ["arguments"] = tc.Arguments ?? "{}",
                        },
                    });
                }
                msg["tool_calls"] = calls;
            }
            messages.Add(msg);
        }

        var body = new Dictionary<string, object?>
        {
            ["model"] = request.Model,
            ["messages"] = messages,
        };
        if (request.Tools != null)
            body["tools"] = request.Tools;
        if (request.ToolChoice != null)
            body["tool_choice"] = request.ToolChoice;
        if (request.MaxTokens is int mt && mt > 0)
            body["max_tokens"] = mt;
        if (!string.IsNullOrWhiteSpace(request.ReasoningEffort))
            body["reasoning_effort"] = request.ReasoningEffort.Trim();
        return body;
    }

    internal static ToolChatResult ParseResponse(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var choice = root.GetProperty("choices")[0];
        var message = choice.GetProperty("message");
        var finish = choice.TryGetProperty("finish_reason", out var fr) ? fr.GetString() : null;

        string? content = null;
        if (message.TryGetProperty("content", out var contentEl))
        {
            if (contentEl.ValueKind == JsonValueKind.String)
                content = contentEl.GetString();
            else if (contentEl.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var part in contentEl.EnumerateArray())
                {
                    if (part.TryGetProperty("text", out var t))
                        sb.Append(t.GetString());
                }
                content = sb.ToString();
            }
        }

        string? reasoningContent = null;
        if (message.TryGetProperty("reasoning_content", out var reasoningEl) && reasoningEl.ValueKind == JsonValueKind.String)
            reasoningContent = reasoningEl.GetString();

        var toolCalls = new List<ToolCallDto>();
        if (message.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in tcs.EnumerateArray())
            {
                var id = tc.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var name = "";
                var args = "{}";
                if (tc.TryGetProperty("function", out var fn))
                {
                    name = fn.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    args = fn.TryGetProperty("arguments", out var a)
                        ? (a.ValueKind == JsonValueKind.String ? a.GetString() ?? "{}" : a.GetRawText())
                        : "{}";
                }
                toolCalls.Add(new ToolCallDto { Id = id, Name = name, Arguments = args });
            }
        }

        return new ToolChatResult
        {
            Content = content,
            ReasoningContent = reasoningContent,
            ToolCalls = toolCalls,
            FinishReason = finish,
            Usage = root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object
                ? ParseUsage(usageEl)
                : null,
            Raw = raw,
        };
    }

    /// <summary>
    /// usage 解析：标准 prompt_tokens/completion_tokens；缓存命中兼容两系——
    /// OpenAI 系 prompt_tokens_details.cached_tokens、DeepSeek 系 prompt_cache_hit_tokens。
    /// 任何一档不给就是 null，绝不报错；三档全无返回 null。
    /// </summary>
    internal static ToolChatUsage? ParseUsage(JsonElement usage)
    {
        var prompt = TryInt64(usage, "prompt_tokens");
        var completion = TryInt64(usage, "completion_tokens");
        long? cached = null;
        if (usage.TryGetProperty("prompt_tokens_details", out var det) && det.ValueKind == JsonValueKind.Object)
            cached = TryInt64(det, "cached_tokens");
        cached ??= TryInt64(usage, "prompt_cache_hit_tokens");
        long? reasoning = null;
        if (usage.TryGetProperty("completion_tokens_details", out var cdet) && cdet.ValueKind == JsonValueKind.Object)
            reasoning = TryInt64(cdet, "reasoning_tokens");
        if (prompt == null && completion == null && cached == null && reasoning == null) return null;
        return new ToolChatUsage
        {
            PromptTokens = prompt,
            CompletionTokens = completion,
            CachedTokens = cached,
            ReasoningTokens = reasoning,
        };
    }

    static long? TryInt64(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number) return null;
        return v.TryGetInt64(out var n) ? n : null;
    }

    static ToolChatStreamDelta ParseStreamChunk(string data)
    {
        using var doc = JsonDocument.Parse(data);
        var root = doc.RootElement;
        var result = new ToolChatStreamDelta();
        // 网关错误事件（HTTP 200 + 流内 {"error":{...}}，llama-server mtmd/加载失败等）：带出给调用方中止
        if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
            result.Error = errEl.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String
                ? msgEl.GetString()
                : errEl.GetRawText();
        // usage 在流末尾的空 choices chunk 里（stream_options.include_usage）：先于 choices 早退解析
        if (root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            result.Usage = ParseUsage(usageEl);
        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            return result;
        var choice = choices[0];
        if (!choice.TryGetProperty("delta", out var delta))
            return result;
        if (delta.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
            result.ContentDelta = contentEl.GetString();
        if (delta.TryGetProperty("reasoning_content", out var reasoningEl) && reasoningEl.ValueKind == JsonValueKind.String)
            result.ReasoningDelta = reasoningEl.GetString();
        if (choice.TryGetProperty("finish_reason", out var finishEl) && finishEl.ValueKind != JsonValueKind.Null)
            result.FinishReason = finishEl.GetString();

        if (delta.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
        {
            // 并行工具调用可能挤在同一个 chunk 里（一组 delta 各带自己的 index/id/name）；
            // 只取第一条会把后续调用的名字丢掉——存成无名 call 后，严格上游回放时整请求拒收
            foreach (var tc in tcs.EnumerateArray())
            {
                if (!tc.TryGetProperty("index", out var idxEl) || idxEl.ValueKind != JsonValueKind.Number)
                    continue;
                var idx = idxEl.GetInt32();
                var callDelta = new ToolCallDelta { Index = idx };
                if (tc.TryGetProperty("id", out var idEl))
                    callDelta.Id = idEl.GetString();
                if (tc.TryGetProperty("type", out var typeEl))
                    callDelta.Type = typeEl.GetString();
                if (tc.TryGetProperty("function", out var fn))
                {
                    if (fn.TryGetProperty("name", out var nameEl))
                        callDelta.FunctionNameDelta = nameEl.GetString();
                    if (fn.TryGetProperty("arguments", out var argsEl))
                        callDelta.FunctionArgumentsDelta = argsEl.GetString();
                }
                result.ToolCallDeltas.Add(callDelta);
            }
        }
        return result;
    }

    static void AccumulateToolCall(Dictionary<int, ToolCallAccumulator> acc, ToolCallDelta delta)
    {
        if (!acc.TryGetValue(delta.Index, out var a))
        {
            a = new ToolCallAccumulator();
            acc[delta.Index] = a;
        }
        if (!string.IsNullOrEmpty(delta.Id)) a.Id = delta.Id;
        if (!string.IsNullOrEmpty(delta.Type)) a.Type = delta.Type;
        if (!string.IsNullOrEmpty(delta.FunctionNameDelta)) a.Name = delta.FunctionNameDelta;
        if (!string.IsNullOrEmpty(delta.FunctionArgumentsDelta)) a.Arguments.Append(delta.FunctionArgumentsDelta);
    }

    static List<ToolCallDto> BuildToolCalls(Dictionary<int, ToolCallAccumulator> acc)
    {
        var list = new List<ToolCallDto>();
        foreach (var kv in acc)
        {
            var a = kv.Value;
            if (string.IsNullOrEmpty(a.Name) && string.IsNullOrEmpty(a.Arguments.ToString()))
                continue;
            list.Add(new ToolCallDto
            {
                Id = a.Id ?? $"call_{kv.Key}",
                Name = a.Name ?? "",
                Arguments = a.Arguments.Length > 0 ? a.Arguments.ToString() : "{}",
            });
        }
        return list;
    }

    sealed class ToolCallAccumulator
    {
        public string? Id;
        public string? Type;
        public string? Name;
        public StringBuilder Arguments = new();
    }
}

public sealed class ToolChatStreamDelta
{
    /// <summary>本轮 content 增量。</summary>
    public string? ContentDelta { get; set; }
    /// <summary>本轮 reasoning_content 增量。</summary>
    public string? ReasoningDelta { get; set; }
    /// <summary>网关在 200 流内回的错误事件（如 llama 的 {"error":{...}}）；非空时调用方必须中止按失败处理，
    /// 不得当成无内容的空答复（历史回归：mtmd 解码失败被吞成「空答复」重试 2 次还报错原因）。</summary>
    public string? Error { get; set; }
    /// <summary>流式 tool_call 增量（内部聚合用，不直接给消费方）；一条 chunk 可携带多条（并行调用）。</summary>
    internal List<ToolCallDelta> ToolCallDeltas { get; } = new();
    /// <summary>chunk 携带的 finish_reason（内部聚合用）。</summary>
    internal string? FinishReason { get; set; }
    /// <summary>流末尾 usage chunk（空 choices）携带的用量/缓存命中（内部统计用）。</summary>
    internal ToolChatUsage? Usage { get; set; }
}

sealed class ToolCallDelta
{
    public int Index { get; set; }
    public string? Id { get; set; }
    public string? Type { get; set; }
    public string? FunctionNameDelta { get; set; }
    public string? FunctionArgumentsDelta { get; set; }
}

public sealed class ToolChatRequest
{
    public string Model { get; set; } = "";
    public List<ToolChatMessage> Messages { get; set; } = new();
    /// <summary>OpenAI tools 数组（type=function）。</summary>
    public object? Tools { get; set; }
    /// <summary>"auto" / "none" / 指定函数等。</summary>
    public object? ToolChoice { get; set; }
    public int? MaxTokens { get; set; }
    /// <summary>OpenAI 兼容 reasoning_effort（low/medium/high）；空则不传。</summary>
    public string? ReasoningEffort { get; set; }
}

public sealed class ToolChatMessage
{
    public string Role { get; set; } = "";
    /// <summary>string，或 text/image_url 内容块数组。</summary>
    public object? Content { get; set; }
    /// <summary>assistant 的 reasoning_content；用于保真回放及中断后补齐思考边界。</summary>
    public string? ReasoningContent { get; set; }
    public string? Name { get; set; }
    public string? ToolCallId { get; set; }
    public List<ToolCallDto>? ToolCalls { get; set; }

    public static ToolChatMessage System(string text) => new() { Role = "system", Content = text };
    public static ToolChatMessage User(string text) => new() { Role = "user", Content = text };
    public static ToolChatMessage UserMultimodal(IReadOnlyList<object> parts) => new() { Role = "user", Content = parts };
    public static ToolChatMessage Assistant(string? content, IReadOnlyList<ToolCallDto>? toolCalls = null) => new()
    {
        Role = "assistant",
        Content = content,
        ToolCalls = toolCalls != null ? new List<ToolCallDto>(toolCalls) : null,
    };
    public static ToolChatMessage Tool(string toolCallId, string content) => new()
    {
        Role = "tool",
        ToolCallId = toolCallId,
        Content = content,
    };
}

public sealed class ToolCallDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "{}";
}

public sealed class ToolChatResult
{
    public string? Content { get; set; }
    /// <summary>模型思考过程（如 OpenAI reasoning_content）。</summary>
    public string? ReasoningContent { get; set; }
    public List<ToolCallDto> ToolCalls { get; set; } = new();
    public string? FinishReason { get; set; }
    /// <summary>本次请求用量（provider 给了才有）：prompt/completion tokens + 缓存命中。</summary>
    public ToolChatUsage? Usage { get; set; }
    /// <summary>上游原始返回（非流式=完整响应 body；流式=逐行 SSE 原文）。解析器漏字段/上游截断时以 Raw 为准排障。</summary>
    public string Raw { get; set; } = "";
}

/// <summary>chat/completions usage：三档全可空——provider 不给就是 null，消费方不报错。</summary>
public sealed class ToolChatUsage
{
    /// <summary>输入 token 数。</summary>
    public long? PromptTokens { get; set; }
    /// <summary>输出 token 数。</summary>
    public long? CompletionTokens { get; set; }
    /// <summary>前缀缓存命中 token 数（OpenAI 系 prompt_tokens_details.cached_tokens / DeepSeek 系 prompt_cache_hit_tokens）。</summary>
    public long? CachedTokens { get; set; }
    /// <summary>推理 token 数（completion_tokens_details.reasoning_tokens）。与实收 reasoning 字符数对照：差距悬殊即上游在摘要/截断思考。</summary>
    public long? ReasoningTokens { get; set; }
}
