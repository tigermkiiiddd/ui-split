using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 通用 OpenAI 兼容文本/视觉 Provider(adapter="openai_chat")。POST {baseUrl}/chat/completions。
/// describe 走单图+文;optimize*/润色附图走多图+文(content 数组,多个 image_url 用 data:base64,
/// 须选 capabilities.vision=true 的模型);storyboard/generate 纯文本。模型 id 来自 providers.json。
/// 火山方舟等 OpenAI 兼容端点的文本模型都走这个 adapter。
/// ui-split 装配：HttpMessageHandler 按 provider.Proxy 现取（HttpProxyHandlerFactory 单源）。
/// </summary>
public sealed class OpenAiChatProvider : ITextProvider
{
    readonly ConcurrentDictionary<string, HttpClient> _byProxy = new(StringComparer.Ordinal);

    public string Adapter => "openai_chat";

    HttpClient HttpFor(string? proxy)
        => _byProxy.GetOrAdd(proxy ?? "", p =>
        {
            var handler = HttpProxyHandlerFactory.CreateHandler(string.IsNullOrEmpty(p) ? null : p);
            return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        });

    public async Task<string> ChatAsync(
        TextChatRequest request, Provider provider, ProviderModel model, ProviderSecret secret, CancellationToken ct = default)
    {
        var http = HttpFor(provider.Proxy);
        var baseUrl = provider.BaseUrl.TrimEnd('/');

        // 多图合并发送:Image(单图,describe 兼容)+ Images(多图,润色附图)统一成一串 image_url。
        // OpenAI 兼容多模态格式:user content = [ {type:text}, {type:image_url}, ... ]。
        var allImages = new List<(byte[] bytes, string ext)>();
        if (request.Image is { Length: > 0 })
            allImages.Add((request.Image, request.ImageExt));
        if (request.Images is { Count: > 0 })
        {
            foreach (var img in request.Images)
                if (img.Bytes is { Length: > 0 })
                    allImages.Add((img.Bytes, img.Ext));
        }

        object userContent;
        if (allImages.Count > 0)
        {
            var parts = new List<object>(allImages.Count + 1)
            {
                new { type = "text", text = request.UserText },
            };
            foreach (var (bytes, ext) in allImages)
            {
                var mime = ext is "jpg" or "jpeg" ? "image/jpeg" : "image/" + ext;
                parts.Add(new { type = "image_url", image_url = new { url = $"data:{mime};base64,{Convert.ToBase64String(bytes)}" } });
            }
            userContent = parts;
        }
        else
        {
            userContent = request.UserText;
        }

        // max_tokens / reasoning_effort 仅在模型 capabilities 申明时带上。
        var body = new Dictionary<string, object?>
        {
            ["model"] = request.Model,
            ["messages"] = new object[]
            {
                new { role = "system", content = request.SystemPrompt },
                new { role = "user", content = userContent },
            },
        };
        if (model.Capabilities.MaxOutputTokens > 0)
            body["max_tokens"] = model.Capabilities.MaxOutputTokens;
        var effort = model.Capabilities.ReasoningEffort?.Trim();
        if (!string.IsNullOrEmpty(effort))
            body["reasoning_effort"] = effort;

        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret.ApiKey);
        if (provider.ExtraHeaders != null)
            foreach (var (name, value) in provider.ExtraHeaders)
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrEmpty(value))
                    req.Headers.TryAddWithoutValidation(name, value);
        req.Content = new StringContent(
            JsonSerializer.Serialize(body, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }),
            Encoding.UTF8, "application/json");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        PipeLog.Info("OpenAiChat", $"请求开始 POST {req.RequestUri!.AbsolutePath} model={request.Model} action={request.Action} reasoning_effort={effort ?? "-"}");
        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            PipeLog.Error("OpenAiChat", $"请求失败 HTTP {(int)resp.StatusCode} {sw.ElapsedMilliseconds}ms: {PipeLog.Trunc(text, 500)}");
            throw new InvalidOperationException($"文本模型 HTTP {(int)resp.StatusCode}: {text}");
        }
        PipeLog.Info("OpenAiChat", $"请求结束 HTTP {(int)resp.StatusCode} {sw.ElapsedMilliseconds}ms");

        using var doc = JsonDocument.Parse(text);
        var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content");
        // 多数模型 content 是 string;少数返回 parts 数组,拼接 text 段兼容。
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString() ?? "";
        if (content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var t))
                    sb.Append(t.GetString());
            }
            return sb.ToString();
        }
        throw new InvalidOperationException("文本模型响应 content 形状未知");
    }
}
