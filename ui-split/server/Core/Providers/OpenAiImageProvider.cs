using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// OpenAI Images API Provider（兼容第三方中转 baseUrl，含米醋 micuapi.ai）。
/// - 文生图: POST {baseUrl}/images/generations（JSON）
/// - 带参考图 / 图片编辑: POST {baseUrl}/images/edits（multipart，image[] 多文件）
/// gpt-image-2 / gpt-image-2-pro：传 quality；禁止 input_fidelity；size 用官方/米醋推荐 WxH。
/// 响应 data[].b64_json 或 data[].url。
/// 同步接口无任务 id 可查，失败 = 请求已死。HTTP 业务错误(4xx/5xx)原文抛出让任务落失败；
/// 传输层瞬断(连接被远端掐断/ResponseEnded)做有限次自动重试——中转线路对长耗时生图请求
/// 易在响应阶段断流,瞬断重试直接救回,不必让用户手动「重新生成」(费用/耗时由重试上限约束)。
/// </summary>
public sealed class OpenAiImageProvider : IImageProvider
{
    // 无客户端超时:生成耗时由厂商服务器决定,失败只认服务器返回的错误(不做本地掐断)。
    // 米醋等 CDN 会拦空 UA（CF 1010）；统一带浏览器型 UA，兼容 OpenAI 官方与中转。
    readonly HttpClient _http;
    static readonly Regex WxH = new(@"^\d+x\d+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>生产构造:用内置 HttpClient(无客户端超时——厂商没说失败就等,以服务器返回为准)。</summary>
    public OpenAiImageProvider() : this(HttpProxyHandlerFactory.CreateHandler()) { }

    /// <summary>测试构造:注入 HttpMessageHandler(stub HTTP,与 RunningHubImageProvider 同口径)。</summary>
    internal OpenAiImageProvider(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:149.0) Gecko/20100101 Firefox/149.0");
    }

    public string Adapter => "openai_image";

    public async Task<ImageGenerateResult> GenerateAsync(
        ImageGenerateRequest request, Provider provider, ProviderModel model, ProviderSecret secret, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Model))
            throw new InvalidOperationException(
                "图片模型 id 为空：请在生成面板选择模型（米醋须选 gpt-image-2-pro，且 Key 为 Image2 分组）。");

        var baseUrl = provider.BaseUrl.TrimEnd('/');
        var hasRefs = request.Refs.Length > 0;
        // **显式像素尺寸优先**（2026-11-26 修正）：调用方给了 Width/Height 就拼成 "WxH" 直传，
        // 不落回 aspect 档位表。之前这里只读 Aspect/Size，把「切片重绘请求 960×912」
        // 一律变成 2048×2048——模型按大表重画、切回时再缩回去，白丢精度、白花钱。
        var explicitSize = request.Width is > 0 && request.Height is > 0
            ? $"{request.Width}x{request.Height}"
            : null;
        // 空档位默认 2k（pro 不该落到 ~1K）；显式 1k/2k/4k 或 WxH 照传。
        var size = explicitSize ?? ResolveSize(request.Aspect, string.IsNullOrWhiteSpace(request.Size) ? "2k" : request.Size);
        // 米醋官方:带参考图的 4K 已禁用——降级 2K 出图(真 4K 走两步法:先 2K 综合图,再无参考升 4K)。
        var is4k = size is "3840x2160" or "2160x3840";
        if (hasRefs && is4k)
        {
            size = ResolveSize(request.Aspect, "2k");
            is4k = false;
            PipeLog.Warn("OpenAI", "带参考图的 4K 已被米醋禁用，本单降级 2K（真 4K：先出 2K 综合图，再无参考升 4K）");
        }
        // 米醋官方:4K 体积过大走默认节点会被 Cloudflare 拦(CF 524),须走 slb 接入点。
        if (is4k)
        {
            if (!string.IsNullOrWhiteSpace(provider.SlbBaseUrl))
            {
                baseUrl = provider.SlbBaseUrl.TrimEnd('/');
                PipeLog.Info("OpenAI", "4K 请求改走 slb 接入点");
            }
            else
            {
                PipeLog.Warn("OpenAI", "4K 请求但 provider 未配 slbBaseUrl，走默认节点可能被 CF 524 拦截");
            }
        }
        var quality = ResolveQuality(request.Model, request.Extra);
        // gpt-image-2 系列官方按单张返回；2K/Pro 通道也常强制 n=1
        var n = IsGptImage2(request.Model) ? 1 : Math.Max(1, request.Count);

        if (!hasRefs)
        {
            object body = IsGptImage2(request.Model)
                ? new { model = request.Model, prompt = request.Prompt, n, size, quality }
                : new { model = request.Model, prompt = request.Prompt, n, size };
            return await SendAndParseAsync(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/images/generations");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret.ApiKey);
                req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                return req;
            }, request.Model, ct);
        }
        else
        {
            // 带参考图走 /images/edits：用 multipart 同时传文字+图片。
            // 不用 .NET MultipartFormDataContent（会写成 name=model 无引号，米醋读不到 model）。
            // 手写打包：name="model" 带引号；字段只要 model/prompt/size/response_format + image。
            // 不要再往 URL query 塞 model：米醋会拼成「gpt-image-2-pro,gpt-image-2-pro」反而找不到渠道。
            return await SendAndParseAsync(() =>
            {
                var boundary = "----SpritePipe" + Guid.NewGuid().ToString("N");
                var body = BuildEditsMultipart(boundary, request.Model, request.Prompt, size, request.Refs);
                var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/images/edits");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret.ApiKey);
                req.Content = new ByteArrayContent(body);
                req.Content.Headers.TryAddWithoutValidation(
                    "Content-Type", "multipart/form-data; boundary=" + boundary);
                return req;
            }, request.Model, ct);
        }
    }

    /// <summary>
    /// 手写 edits multipart。文本 part 无 Content-Type；Disposition 一律 name="…" 带引号。
    /// 单参考 → image；多参考 → 重复 image[]（米醋唯一吃多图参考的字段）。
    /// </summary>
    internal static byte[] BuildEditsMultipart(
        string boundary, string model, string prompt, string size, byte[][] refs)
    {
        using var ms = new System.IO.MemoryStream();
        void Write(string s) => ms.Write(Encoding.UTF8.GetBytes(s));
        void WritePart(string name, string value)
        {
            Write("--" + boundary + "\r\n");
            Write("Content-Disposition: form-data; name=\"" + name + "\"\r\n\r\n");
            Write(value ?? "");
            Write("\r\n");
        }
        WritePart("model", model);
        WritePart("prompt", prompt ?? "");
        WritePart("size", size);
        WritePart("response_format", "b64_json");
        var imageField = refs.Length == 1 ? "image" : "image[]";
        for (var i = 0; i < refs.Length; i++)
        {
            Write("--" + boundary + "\r\n");
            Write("Content-Disposition: form-data; name=\"" + imageField
                + "\"; filename=\"ref" + i + ".png\"\r\n");
            Write("Content-Type: image/png\r\n\r\n");
            ms.Write(refs[i], 0, refs[i].Length);
            Write("\r\n");
        }
        Write("--" + boundary + "--\r\n");
        return ms.ToArray();
    }
    const int TransportMaxAttempts = 3;
    static readonly TimeSpan TransportRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>发送 + 解析。HttpRequestMessage 一次性,由调用方工厂现建。
    /// HTTP 业务错误(4xx/5xx)原文抛出落任务失败——同步接口无任务 id,重试=重新生成。
    /// 传输层异常(连接中断/远端提前关流 ResponseEnded)做有限次自动重试——米醋等中转线路对
    /// 长耗时生图请求易在响应阶段掐断连接,瞬断重试能直接救回,不必让用户手动「重新生成」。</summary>
    async Task<ImageGenerateResult> SendAndParseAsync(Func<HttpRequestMessage> reqFactory, string modelId, CancellationToken ct)
    {
        Exception? lastTransport = null;
        for (var attempt = 1; attempt <= TransportMaxAttempts; attempt++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // HttpRequestMessage 一次性消费,每次重试由工厂现建。
            using var req = reqFactory();
            PipeLog.Info("OpenAI", $"请求开始 POST {req.RequestUri!.AbsolutePath} model={modelId}"
                + (attempt > 1 ? $" attempt={attempt}/{TransportMaxAttempts}" : ""));
            try
            {
                using var resp = await _http.SendAsync(req, ct);
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    PipeLog.Error("OpenAI", $"请求失败 HTTP {(int)resp.StatusCode} {sw.ElapsedMilliseconds}ms: {PipeLog.Trunc(text, 500)}");
                    throw new InvalidOperationException(FormatProviderError((int)resp.StatusCode, text, modelId));
                }
                PipeLog.Info("OpenAI", $"请求结束 HTTP {(int)resp.StatusCode} {sw.ElapsedMilliseconds}ms"
                    + (attempt > 1 ? $" attempt={attempt}/{TransportMaxAttempts}" : ""));
                return await ParseImages(text);
            }
            catch (HttpRequestException ex) when (!ct.IsCancellationRequested && attempt < TransportMaxAttempts)
            {
                // 传输层瞬断(ResponseEnded / 连接重置 / TLS 中断等):换连接重试,不带原请求体污染。
                lastTransport = ex;
                PipeLog.Error("OpenAI",
                    $"请求传输异常 {sw.ElapsedMilliseconds}ms attempt={attempt}/{TransportMaxAttempts}: {ex.InnerException?.Message ?? ex.Message}，将重试");
                await Task.Delay(TransportRetryDelay, ct);
            }
        }
        // 末次仍传输失败:不编叙事、不包新异常,把原始 HttpRequestException(含 ResponseEnded 堆栈)原样抛出——
        // 归因会错(真要是服务端 5xx 误判成"线路瞬断"会让用户傻重试),真错误给用户看。
        PipeLog.Error("OpenAI", $"连续 {TransportMaxAttempts} 次传输失败,放弃重试,抛出原始异常");
        throw lastTransport!;
    }

    /// <summary>解析 OpenAI Images 响应 data[](b64_json 或 url 下载)。</summary>
    async Task<ImageGenerateResult> ParseImages(string text)
    {
        using var doc = JsonDocument.Parse(text);
        var data = doc.RootElement.GetProperty("data");
        var images = new byte[data.GetArrayLength()][];
        var i = 0;
        foreach (var item in data.EnumerateArray())
        {
            if (item.TryGetProperty("b64_json", out var b64))
                images[i++] = Convert.FromBase64String(b64.GetString()!);
            else if (item.TryGetProperty("url", out var url))
            {
                var urlVal = url.GetString()!;
                images[i++] = await _http.GetByteArrayAsync(urlVal);
            }
            else throw new InvalidOperationException("OpenAI 响应无 b64_json 或 url");
        }
        return new ImageGenerateResult { Images = images, RawProviderResponse = text };
    }

    /// <summary>把米醋/中转常见英文错误翻成可操作的中文提示。</summary>
    internal static string FormatProviderError(int status, string body, string modelId)
    {
        var msg = body;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m))
                    msg = m.GetString() ?? body;
                else if (err.ValueKind == JsonValueKind.String)
                    msg = err.GetString() ?? body;
            }
        }
        catch { /* 非 JSON 原文回传 */ }

        if (msg.Contains("No available channel", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("model_not_found", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("无可用渠道", StringComparison.Ordinal))
        {
            return $"米醋通道未配置模型「{modelId}」：当前 Key 所属分组看不到该模型。"
                + "请到 micuapi 控制台换用 Image2 分组（vip_2_image）token，并确认模型为 gpt-image-2-pro。"
                + $" 原文: {msg}";
        }
        // 客户端已传 model 但仍报空：几乎总是 multipart 字段名未加引号 / Content-Type 被误解析。
        if (msg.Contains("未指定模型", StringComparison.Ordinal)
            || msg.Contains("模型名称不能为空", StringComparison.Ordinal))
        {
            return $"米醋读不到模型字段（本地已选「{modelId}」）。"
                + "若反复出现，请重启 sprite-pipeline-server 后再试。"
                + $" 原文: {msg}";
        }
        if (status == 403 && (msg.Contains("1010") || msg.Contains("blocked", StringComparison.OrdinalIgnoreCase)))
            return $"米醋/CDN 拒绝请求（HTTP 403）：外接调用需带合法 User-Agent。原文: {msg}";

        return $"OpenAI/中转 HTTP {status}: {msg}";
    }

    /// <summary>
    /// gpt-image-2 size：显式 WxH 优先；1k/2k/4k 按比例映射（米醋官方档位表）。
    /// 2K 对齐米醋推荐：2048x2048 / 2048x1152 / 1152x2048。
    /// 4K 官方只有 3840x2160 与 2160x3840（pro + slb）；其它比例选 4k 回落 2K 对应尺寸。
    /// </summary>
    internal static string ResolveSize(string? aspect, string? sizeHint)
    {
        var hint = (sizeHint ?? "").Trim();
        if (WxH.IsMatch(hint)) return hint.ToLowerInvariant();

        var tier = hint.ToLowerInvariant() switch
        {
            "1k" => "1k",
            "4k" => "4k",
            _ => "2k",
        };

        var a = (aspect ?? "1:1").Trim();
        return (tier, a) switch
        {
            ("1k", "1:1") => "1024x1024",
            ("1k", "16:9") or ("1k", "3:2") or ("1k", "4:3") => "1536x1024",
            ("1k", "9:16") or ("1k", "2:3") or ("1k", "3:4") => "1024x1536",
            ("1k", _) => "1024x1024",

            ("4k", "16:9") => "3840x2160",
            ("4k", "9:16") => "2160x3840",
            ("4k", "1:1") => "2048x2048",
            ("4k", "4:3") or ("4k", "3:2") => "2048x1152",
            ("4k", "3:4") or ("4k", "2:3") => "1152x2048",
            ("4k", _) => "3840x2160",

            ("2k", "1:1") => "2048x2048",
            ("2k", "16:9") or ("2k", "3:2") or ("2k", "4:3") => "2048x1152",
            ("2k", "9:16") or ("2k", "2:3") or ("2k", "3:4") => "1152x2048",
            ("2k", _) => "2048x2048",

            _ => "2048x2048",
        };
    }

    internal static string ResolveQuality(string model, System.Collections.Generic.Dictionary<string, string>? extra)
    {
        if (extra != null && extra.TryGetValue("quality", out var q) && !string.IsNullOrWhiteSpace(q))
        {
            var v = q.Trim().ToLowerInvariant();
            if (v is "low" or "medium" or "high" or "auto") return v;
        }
        return model.Contains("pro", StringComparison.OrdinalIgnoreCase) ? "high" : "auto";
    }

    internal static bool IsGptImage2(string model) =>
        model.StartsWith("gpt-image-2", StringComparison.OrdinalIgnoreCase);
}
