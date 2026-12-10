using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// fal.ai 任务式图片生成（队列协议）。端点即模型 id（如 openai/gpt-image-2.5/sunburst/edit）:
/// POST {baseUrl}/{model} 入队拿 request_id → GET {baseUrl}/{model}/requests/{id}/status 轮询
/// （IN_QUEUE/IN_PROGRESS/COMPLETED）→ COMPLETED 后 GET {baseUrl}/{model}/requests/{id} 取 {images:[{url}]}。
/// 执行失败的任务状态同为 COMPLETED、结果端点回错误体——按终态 Fail 原文透出。
/// 参考图 image_urls 直接 base64 data URI（fal 官方口径 ≤10MB/张,超限先缩图）;鉴权头 Authorization: Key。
/// 轮询 URL 由 model.Id + request_id 重建,不依赖提交响应里的 status_url——重启续跑(resume)天然成立。
/// </summary>
public sealed class FalImageTaskProvider : IImageTaskProvider
{
    readonly HttpClient _http;
    readonly IReferenceImagePreprocessor? _imagePreprocessor;

    public FalImageTaskProvider(IReferenceImagePreprocessor imagePreprocessor)
        : this(HttpProxyHandlerFactory.CreateHandler(), imagePreprocessor) { }

    internal FalImageTaskProvider(HttpMessageHandler handler, IReferenceImagePreprocessor? imagePreprocessor = null)
    {
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _imagePreprocessor = imagePreprocessor;
    }

    public string Adapter => "fal_image_task";

    public async Task<string> SubmitAsync(
        ImageTaskRequest request, Provider provider, ProviderModel model, ProviderSecret secret, CancellationToken ct = default)
    {
        // 纯文生图端点按 capabilities.TextToImage 声明判定(fal 的 gpt-image-2 t2i 端点 id 无 "text-to-image" 后缀)。
        var t2iOnly = model.Capabilities.TextToImage;
        if (request.Refs.Length == 0 && !t2iOnly)
            throw new InvalidOperationException("fal 编辑端点需要至少 1 张参考图");
        if (request.Refs.Length > 0 && t2iOnly)
            throw new InvalidOperationException("fal 文生图端点不接受参考图");
        if (request.Refs.Length > model.Capabilities.MaxRefs)
            throw new InvalidOperationException($"参考图 {request.Refs.Length} 张超过上限 {model.Capabilities.MaxRefs}");
        var transport = model.Capabilities.ReferenceImageTransport;
        var maxBytesPerRef = transport?.MaxBytesPerRef > 0 ? transport.MaxBytesPerRef : 10_000_000L;

        // mask 只有编辑端点承载(t2i 无 mask_url);同步通道/未声明模型到不了这里,双保险显式报错。
        if (request.Mask != null && t2iOnly)
            throw new InvalidOperationException("fal 文生图端点不支持 mask（mask 只用于编辑端点）");
        // 参考图先按传输上限预处理（超限等比缩小）——蒙版要对齐的是这张真正发出去的第一张图，所以必须先于 mask 转换。
        var preparedRefs = new List<byte[]>(request.Refs.Length);
        foreach (var raw in request.Refs)
        {
            var bytes = raw;
            if (_imagePreprocessor != null && bytes.Length > maxBytesPerRef)
                bytes = await _imagePreprocessor.ResizeToFitAsync(bytes, maxBytesPerRef, ct);
            preparedRefs.Add(bytes);
        }

        byte[]? falMask = null;
        if (request.Mask != null)
        {
            // 管线蒙版本就是「透明 = 编辑区」（编辑器黑笔把 alpha 削到 0），与 gpt-image 系同向；
            // 转换器只做 RGB 归白、alpha 原样通过。蒙版与第一张已准备图尺寸对齐（转换器只放行传输层等比缩小），超限直接报错，不做缩图掩盖。
            if (request.Mask.LongLength > maxBytesPerRef)
                throw new InvalidOperationException($"mask {request.Mask.LongLength / 1024.0 / 1024.0:F1}MB 超过单图上限 {maxBytesPerRef / 1024.0 / 1024.0:F0}MB");
            falMask = Media.InpaintMaskConverter.ToTransparentEditsPng(request.Mask, preparedRefs[0]);
        }

        var (w, h) = MapSize(request.Width, request.Height, request.Aspect, request.Size);
        var body = new Dictionary<string, object?>
        {
            ["prompt"] = request.Prompt ?? "",
            ["image_size"] = new Dictionary<string, int> { ["width"] = w, ["height"] = h },
        };
        if (preparedRefs.Count > 0)
        {
            var urls = new List<string>(preparedRefs.Count);
            foreach (var bytes in preparedRefs)
                urls.Add("data:" + GuessMime(bytes) + ";base64," + Convert.ToBase64String(bytes));
            body["image_urls"] = urls;
        }
        // quality 枚举 low/medium/high/xhigh/max(fal 默认 high);空=不传走厂商默认。
        if (!string.IsNullOrWhiteSpace(request.Quality))
            body["quality"] = request.Quality!.Trim().ToLowerInvariant();
        // output_format jpeg/png/webp(fal 默认 png);空=不传。
        if (!string.IsNullOrWhiteSpace(request.OutputFormat))
            body["output_format"] = NormalizeOutputFormat(request.OutputFormat);
        // 底色模式(auto/opaque/transparent):transparent 只支持 png/webp 输出,显式 jpeg 预先拦截(比厂商 400 可读)。
        if (!string.IsNullOrWhiteSpace(request.BackgroundMode))
        {
            var bg = request.BackgroundMode!.Trim().ToLowerInvariant();
            if (bg == "transparent"
                && body.TryGetValue("output_format", out var fmt) && string.Equals(fmt?.ToString(), "jpeg", StringComparison.Ordinal))
                throw new InvalidOperationException("transparent 底色只支持 png/webp 输出——请把输出格式改为 png/webp");
            body["background"] = bg;
        }
        // 张数(fal num_images 1..max):提交服务已按 capabilities.MaxCandidates 门控,这里透传。
        if (request.NumImages is > 1)
            body["num_images"] = request.NumImages.Value;
        // 重绘 mask:管线与厂商同是「透明=编辑区」，转换器只归白 RGB，data URI 同参考图口径。
        if (falMask != null)
            body["mask_url"] = "data:image/png;base64," + Convert.ToBase64String(falMask);

        var url = BuildEndpointUrl(provider.BaseUrl, request.Model);
        var json = JsonSerializer.Serialize(body);
        PipeLog.Info("Fal", $"提交开始 POST {request.Model} size={w}x{h} refs={request.Refs.Length} bodyBytes={Encoding.UTF8.GetByteCount(json)}");
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("Authorization", "Key " + secret.ApiKey);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            PipeLog.Error("Fal", $"提交失败 HTTP {(int)resp.StatusCode}: {PipeLog.Trunc(text, 500)}");
            throw new InvalidOperationException($"fal 提交失败 HTTP {(int)resp.StatusCode}: {ExtractError(text)}");
        }
        try
        {
            var requestId = ParseSubmitResponse(text);
            PipeLog.Info("Fal", $"提交完成 model={request.Model} request_id={requestId}");
            return requestId;
        }
        catch (Exception)
        {
            PipeLog.Error("Fal", $"提交响应异常: {PipeLog.Trunc(text, 500)}");
            throw;
        }
    }

    public async Task<ImageTaskPollResult> PollAsync(
        string providerTaskId, Provider provider, ProviderModel model, ProviderSecret secret, CancellationToken ct = default)
    {
        var baseEndpoint = BuildEndpointUrl(provider.BaseUrl, model.Id);
        var (statusCode, statusText) = await SendGetAsync(
            baseEndpoint + "/requests/" + Uri.EscapeDataString(providerTaskId) + "/status", secret, ct);
        if (statusCode != 200)
        {
            PipeLog.Error("Fal", $"轮询失败 {providerTaskId} HTTP {statusCode}: {PipeLog.Trunc(statusText, 500)}");
            throw new InvalidOperationException($"fal 轮询失败 HTTP {statusCode}: {ExtractError(statusText)}");
        }
        var status = ParseStatus(statusText);
        switch (status)
        {
            case "IN_QUEUE":
                return ImageTaskPollResult.PendingLike(VideoPollStatus.Pending);
            case "IN_PROGRESS":
                return ImageTaskPollResult.PendingLike(VideoPollStatus.Running);
            case "COMPLETED":
            {
                // 队列完成 ≠ 拿到图:再取一次结果端点;执行失败在这里以非 2xx + 错误体浮出。
                var (resultCode, resultText) = await SendGetAsync(
                    baseEndpoint + "/requests/" + Uri.EscapeDataString(providerTaskId), secret, ct);
                if (resultCode != 200)
                {
                    PipeLog.Error("Fal", $"任务 {providerTaskId} 执行失败 HTTP {resultCode}: {PipeLog.Trunc(resultText, 500)}");
                    return ImageTaskPollResult.Fail($"fal 任务执行失败 HTTP {resultCode}: {ExtractError(resultText)}");
                }
                // num_images>1 时 images[] 多产物:整组下载,顺序即 variant 顺序(与 Midjourney grid 同通道)。
                var imageUrls = ParseImageUrls(resultText);
                if (imageUrls.Count == 0)
                    return ImageTaskPollResult.Fail("fal 完成但 images 为空: " + PipeLog.Trunc(resultText, 300));
                var ext = GuessExtFromUrl(imageUrls[0]);
                PipeLog.Info("Fal", $"任务 {providerTaskId} 完成,产物 {imageUrls.Count} 张 {ext}");
                return ImageTaskPollResult.OkMany((dlCt, progress) => DownloadAllAsync(imageUrls, dlCt, progress), ext);
            }
            default:
                return ImageTaskPollResult.Fail($"fal 任务未知状态 '{status}'");
        }
    }

    /// <summary>按序下载整组产物(逐张过 ProductDownloader,复用其重定向/进度口径)。</summary>
    async Task<byte[][]> DownloadAllAsync(IReadOnlyList<string> urls, CancellationToken ct, Action<long, long?>? progress)
    {
        var images = new List<byte[]>(urls.Count);
        foreach (var url in urls)
            images.Add(await ProductDownloader.DownloadAsync(_http, url, ct, progress));
        return images.ToArray();
    }

    async Task<(int Code, string Text)> SendGetAsync(string url, ProviderSecret secret, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Authorization", "Key " + secret.ApiKey);
        using var resp = await _http.SendAsync(req, ct);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
    }

    /// <summary>错误体提炼:fal 标准错误 {detail}/{title}(detail 可能是字符串或校验数组),认不出就原文返回。</summary>
    internal static string ExtractError(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("detail", out var d))
                return d.ValueKind == JsonValueKind.String ? (d.GetString() ?? text) : d.ToString();
            if (root.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String)
                return t.GetString() ?? text;
        }
        catch (JsonException) { }
        return text;
    }

    /// <summary>解析提交响应的 request_id。</summary>
    internal static string ParseSubmitResponse(string respText)
    {
        using var doc = JsonDocument.Parse(respText);
        if (!doc.RootElement.TryGetProperty("request_id", out var idEl)
            || idEl.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(idEl.GetString()))
            throw new InvalidOperationException("fal 提交响应无 request_id: " + respText);
        return idEl.GetString()!;
    }

    /// <summary>解析轮询响应的 status(IN_QUEUE/IN_PROGRESS/COMPLETED)。</summary>
    internal static string ParseStatus(string text)
    {
        using var doc = JsonDocument.Parse(text);
        if (!doc.RootElement.TryGetProperty("status", out var s)
            || s.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(s.GetString()))
            throw new InvalidOperationException("fal 轮询响应无 status: " + PipeLog.Trunc(text, 300));
        return s.GetString()!;
    }

    /// <summary>取结果响应里全部产物图 url(按序);无图返回空表。</summary>
    internal static List<string> ParseImageUrls(string text)
    {
        var urls = new List<string>();
        using var doc = JsonDocument.Parse(text);
        if (!doc.RootElement.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
            return urls;
        foreach (var img in images.EnumerateArray())
        {
            if (img.ValueKind == JsonValueKind.Object
                && img.TryGetProperty("url", out var u)
                && u.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(u.GetString()))
                urls.Add(u.GetString()!);
        }
        return urls;
    }

    static string BuildEndpointUrl(string baseUrl, string modelId) =>
        baseUrl.TrimEnd('/') + "/" + modelId.Trim().Trim('/');

    /// <summary>
    /// 尺寸:image_size 对象 {width,height}(schema 同时收枚举,对象形可控且与档位系统对齐)。
    /// 16 对齐,area 档(1K/2K/4K),钳总像素 655,360–8,294,400 与长边 3840(fal schema 口径)。
    /// 优先显式 W/H;否则按 Size 档位 + Aspect 比例映射。换算走 ImageSizeMapper 统一基建。
    /// </summary>
    internal static (int W, int H) MapSize(int? width, int? height, string? aspect, string? sizeTier)
    {
        var tier = string.IsNullOrWhiteSpace(sizeTier) ? null : sizeTier.Trim().ToUpperInvariant();
        return ImageSizeMapper.Map(width, height, aspect, tier, Policy);
    }

    static readonly IReadOnlyDictionary<string, double> TierAreas = new Dictionary<string, double>
    {
        ["1K"] = 1024.0 * 1024,
        ["2K"] = 2048.0 * 2048,
        ["4K"] = 3840.0 * 2160,
    };

    static readonly ImageSizeMapper.Policy Policy = new(
        Multiple: 16, TierAreas: TierAreas, TierLongEdges: null,
        MinArea: 655_360, MaxArea: 8_294_400, MinEdge: null, MaxEdge: 3840,
        Fallback: (1024, 1024));

    static string NormalizeOutputFormat(string? fmt)
    {
        var f = (fmt ?? "").Trim().ToLowerInvariant();
        return f is "jpg" or "jpeg" ? "jpeg" : f == "webp" ? "webp" : "png";
    }

    static string GuessMime(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "image/jpeg";
        if (bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return "image/png";
        if (bytes.Length >= 4 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46) return "image/webp";
        return "image/png";
    }

    static string GuessExtFromUrl(string url)
    {
        try
        {
            var path = new Uri(url).AbsolutePath;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return ext is ".jpg" or ".jpeg" ? "jpeg" : ext is ".webp" ? "webp" : "png";
        }
        catch { return "png"; }
    }
}
