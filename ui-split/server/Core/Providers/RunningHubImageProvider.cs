using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// RunningHub 任务式图生图 Provider。覆盖:
/// - dola-Seedream-5.0-pro（width/height 像素体）
/// - rhart-image-g-2（全能图片 G2 低价渠道；aspectRatio + resolution）
///
/// 厂商协议(标准模型 API,海外版 .ai):
/// - 提交:POST {baseUrl}/{modelId}/{text-to-image|image-to-image} → 返回 taskId
/// - 轮询:POST {baseUrl}/query body {taskId} → 状态 QUEUED/RUNNING/SUCCESS/FAILED
/// - 取结果:SUCCESS 时 results[0].url 下载字节(24h 有效)
///
/// t2i/i2i 分叉是 RunningHub 协议特性,封死在本 provider 里(按 Refs.Length 选 endpoint),
/// 不泄露给前端/HTTP 路由/通用 DTO。各型号 body 差异按 model.Id 分支,互不污染。
///
/// 测试用:构造函数可注入 HttpMessageHandler(stub HTTP)。
/// </summary>
public sealed class RunningHubImageProvider : IImageTaskProvider
{
    /// <summary>全能图片 G2 低价渠道版（文生图+图生图同一 model id）。</summary>
    public const string RhartImageG2ModelId = "rhart-image-g-2";

    readonly HttpClient _http;
    readonly IReferenceImagePreprocessor? _imagePreprocessor;

    /// <summary>生产构造:后端宿主注入图片缩小能力。</summary>
    public RunningHubImageProvider(IReferenceImagePreprocessor imagePreprocessor)
        : this(HttpProxyHandlerFactory.CreateHandler(), imagePreprocessor) { }

    /// <summary>测试构造:注入 HttpMessageHandler(stub)。</summary>
    internal RunningHubImageProvider(HttpMessageHandler handler)
        : this(handler, null) { }

    internal RunningHubImageProvider(HttpMessageHandler handler, IReferenceImagePreprocessor? imagePreprocessor)
    {
        _http = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        _imagePreprocessor = imagePreprocessor;
    }

    public string Adapter => "runninghub_image_task";

    /// <summary>G2 低价渠道走 aspectRatio/resolution；Seedream 等走 width/height。</summary>
    internal static bool UsesAspectResolutionBody(string modelId) =>
        string.Equals(modelId, RhartImageG2ModelId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// H3-Image 系列（MiniMax-H3-Image / 极速版）走「prompt + size(宽x高 或 auto)」口径：
    /// size 是字符串（auto 或 "2720x1536"），总像素 655360–2000000；另有 n / outputFormat /
    /// outputCompression / watermark。与 Seedream 的 width/height 整数体、G2 的 aspectRatio+resolution
    /// 都不一样，是第三种体，单独一支。
    /// <para>判据单源：image 类型的模型没有 videoMode 概念，用 promptDialect 声明为 h3image
    /// （该字段本来就属 image 能力，且已进 GET /api/providers 投影）。</para>
    /// </summary>
    internal static bool UsesSizeStringBody(ProviderModel model) =>
        string.Equals(model.Capabilities.PromptDialect?.Trim(), "h3image", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// H3-Image 系端点路径：model id 是端点公共前缀（如 "minimax/h3-image"），
    /// 有参考图 → /image-edit，无参考 → /text-to-image。
    /// 注意「极速版」与常规版是不同的前缀（h3-image-highspeed vs h3-image），由 model id 承载，不在代码里判断。
    /// </summary>
    internal static string ResolveSizeStringPath(ProviderModel model, bool hasRefs)
    {
        var id = (model.Id ?? "").Trim().Trim('/');
        if (string.IsNullOrEmpty(id))
            throw new InvalidOperationException("模型 id 为空");
        if (id.EndsWith("/text-to-image", StringComparison.OrdinalIgnoreCase)
            || id.EndsWith("/image-edit", StringComparison.OrdinalIgnoreCase))
            return id;
        return id + (hasRefs ? "/image-edit" : "/text-to-image");
    }

    /// <summary>H3-Image 的 size 体：prompt + size + n + 输出选项。size 允许 auto（厂商按默认 4K 定宽高）。</summary>
    static Dictionary<string, object?> BuildSizeStringBody(ImageTaskRequest request, ProviderModel model)
    {
        var caps = model.Capabilities;
        // 显式 W/H 优先 → 落 "WxH"；否则按尺寸档位换算；都没有 → auto（厂商定 4K）。
        string size;
        if (request.Width is > 0 && request.Height is > 0)
        {
            size = $"{request.Width}x{request.Height}";
        }
        else if (!string.IsNullOrWhiteSpace(request.Size) && !string.Equals(request.Size.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
        {
            var (w, h) = ResolveDimensions(request.Aspect, request.Size, null, null, model);
            size = $"{w}x{h}";
        }
        else if (!string.IsNullOrWhiteSpace(request.Aspect))
        {
            // 只给了比例、没给档位：按模型声明的最低档换算（保持画幅可控），无档位声明则 auto。
            var tier = caps.SizeOptions.Length > 0 ? caps.SizeOptions[0] : "";
            if (string.IsNullOrEmpty(tier)) size = "auto";
            else
            {
                var (w, h) = ResolveDimensions(request.Aspect, tier, null, null, model);
                size = $"{w}x{h}";
            }
        }
        else
        {
            size = "auto";
        }

        var body = new Dictionary<string, object?>
        {
            ["prompt"] = request.Prompt,
            ["size"] = size,
            ["n"] = Math.Max(1, request.NumImages ?? 1),
            ["outputFormat"] = string.IsNullOrEmpty(request.OutputFormat) ? "jpeg" : request.OutputFormat,
        };
        AddBackground(body, request, model);
        return body;
    }

    public async Task<string> SubmitAsync(
        ImageTaskRequest request, Provider provider, ProviderModel model, ProviderSecret secret, CancellationToken ct = default)
    {
        if (request.Refs.Length > model.Capabilities.MaxRefs)
            throw new InvalidOperationException($"参考图 {request.Refs.Length} 张超过上限 {model.Capabilities.MaxRefs}");

        var baseUrl = provider.BaseUrl.TrimEnd('/');
        // H3-Image 系列端点自带后缀（text-to-image / image-edit），不像 Seedream 那样只拼
        // text-to-image|image-to-image；model id 已含完整路径时按 Refs 是否为空补端点名。
        var usesSizeString = UsesSizeStringBody(model);
        var url = usesSizeString
            ? $"{baseUrl}/{ResolveSizeStringPath(model, hasRefs: request.Refs.Length > 0)}"
            : $"{baseUrl}/{request.Model}/{(request.Refs.Length == 0 ? "text-to-image" : "image-to-image")}";

        var body = usesSizeString
            ? BuildSizeStringBody(request, model)
            : UsesAspectResolutionBody(request.Model)
                ? BuildAspectResolutionBody(request, model)
                : BuildPixelBody(request, model);

        var refsInlined = false;
        if (request.Refs.Length > 0)
        {
            var (urls, inlined) = await RunningHubReferenceTransport.ResolveImageUrlsAsync(
                request.Refs, model, _imagePreprocessor, baseUrl, secret.ApiKey, _http, ct);
            body["imageUrls"] = urls;
            refsInlined = inlined;
        }

        if (body.TryGetValue("width", out var wv) && body.TryGetValue("height", out var hv))
            PipeLog.Info("RunningHub", $"尺寸解析 model={request.Model} {wv}x{hv} aspect={request.Aspect} tier={request.Size} explicit={request.Width?.ToString() ?? "-"}x{request.Height?.ToString() ?? "-"}");
        else
            PipeLog.Info("RunningHub", $"尺寸解析 model={request.Model} aspect={body.GetValueOrDefault("aspectRatio")} resolution={body.GetValueOrDefault("resolution")} explicit={request.Width?.ToString() ?? "-"}x{request.Height?.ToString() ?? "-"}(忽略:该模型只吃 aspectRatio/resolution)");

        string respText;
        try
        {
            respText = await SendSubmitAsync(url, JsonSerializer.Serialize(body), secret.ApiKey, request.Model, ct);
        }
        catch (SubmitTransportException first) when (refsInlined
            && model.Capabilities.ReferenceImageTransport is { SupportsUpload: true })
        {
            // 内联 base64 提交被远端掐断：最可能是 RH 拒收大 payload。自动降级为上传 URL 重试一次。
            PipeLog.Error("RunningHub",
                $"提交传输失败（内联 base64 {first.BodyBytes} bytes），自动改用上传 URL 重试: {first.Reason}");
            var (uploadedUrls, _) = await RunningHubReferenceTransport.ResolveImageUrlsAsync(
                request.Refs, model, _imagePreprocessor, baseUrl, secret.ApiKey, _http, ct, forceUpload: true);
            body["imageUrls"] = uploadedUrls;
            refsInlined = false;
            try
            {
                respText = await SendSubmitAsync(url, JsonSerializer.Serialize(body), secret.ApiKey, request.Model, ct);
            }
            catch (SubmitTransportException second)
            {
                throw BuildTransportError(second, inlined: false, request.Refs.Length, retriedWithUpload: true);
            }
        }
        catch (SubmitTransportException ex)
        {
            throw BuildTransportError(ex, refsInlined, request.Refs.Length, retriedWithUpload: false);
        }
        using var doc = JsonDocument.Parse(respText);
        var errCode = doc.RootElement.TryGetProperty("errorCode", out var ec) ? ec.GetString() : null;
        if (!string.IsNullOrEmpty(errCode))
        {
            PipeLog.Error("RunningHub", $"提交失败 errorCode={errCode}: {PipeLog.Trunc(respText, 500)}");
            throw new InvalidOperationException(RunningHubError.Describe("RunningHub 提交失败", respText));
        }

        if (!doc.RootElement.TryGetProperty("taskId", out var taskIdEl) || string.IsNullOrEmpty(taskIdEl.GetString()))
            throw new InvalidOperationException(RunningHubError.WithRaw("RunningHub 响应无 taskId", respText));
        return taskIdEl.GetString()!;
    }

    /// <summary>提交传输层异常（连接中断/远端提前关流）——带本次请求事实，供精准报错用。</summary>
    sealed class SubmitTransportException : Exception
    {
        internal SubmitTransportException(HttpRequestException inner, long elapsedMs, int bodyBytes)
            : base(inner.Message, inner)
        {
            ElapsedMs = elapsedMs;
            BodyBytes = bodyBytes;
        }
        internal long ElapsedMs { get; }
        internal int BodyBytes { get; }
        internal string Reason => InnerException?.InnerException?.Message ?? InnerException?.Message ?? Message;
    }

    async Task<string> SendSubmitAsync(string url, string json, string apiKey, string modelId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        PipeLog.Info("RunningHub", $"提交开始 POST {req.RequestUri!.AbsolutePath} model={modelId} bodyBytes={Encoding.UTF8.GetByteCount(json)}");
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            var respText = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                PipeLog.Error("RunningHub", $"提交失败 HTTP {(int)resp.StatusCode} {sw.ElapsedMilliseconds}ms: {PipeLog.Trunc(respText, 500)}");
                throw new InvalidOperationException(
                    RunningHubError.Describe("RunningHub 提交失败", respText, (int)resp.StatusCode));
            }
            PipeLog.Info("RunningHub", $"提交结束 HTTP {(int)resp.StatusCode} {sw.ElapsedMilliseconds}ms");
            return respText;
        }
        catch (HttpRequestException ex)
        {
            PipeLog.Error("RunningHub", $"提交传输异常 {sw.ElapsedMilliseconds}ms: {ex.InnerException?.Message ?? ex.Message}");
            throw new SubmitTransportException(ex, sw.ElapsedMilliseconds, Encoding.UTF8.GetByteCount(json));
        }
    }

    /// <summary>传输失败的精准报错：带本次请求事实（耗时/请求体/参考图传输方式），按事实给指向性判断。</summary>
    static InvalidOperationException BuildTransportError(
        SubmitTransportException ex, bool inlined, int refCount, bool retriedWithUpload)
    {
        var bodyMb = ex.BodyBytes / 1024.0 / 1024.0;
        var refsDesc = refCount == 0 ? "无参考图"
            : inlined ? $"含 {refCount} 张内联 base64 参考图"
            : $"{refCount} 张参考图走公网 URL（请求体本身很小）";
        string verdict;
        if (retriedWithUpload)
            verdict = "已自动改用上传 URL 重试一次仍被掐断——基本排除内联参考图过大，指向 RunningHub 服务端异常或线路不通，请稍后重试";
        else if (inlined && bodyMb >= 1.0)
            verdict = "最可能是 RunningHub 拒收过大的内联 base64 参考图";
        else if (inlined)
            verdict = "内联参考图体积不大，更像网络瞬断或服务端短暂异常，可直接重试";
        else
            verdict = "参考图未内联，指向网络瞬断或 RunningHub 服务端异常，可直接重试";
        return new InvalidOperationException(
            $"RunningHub 提交传输失败：发送约 {ex.ElapsedMs / 1000.0:F1}s 后远端强制关闭连接"
            + $"（请求体 {bodyMb:F1}MB，{refsDesc}）。{verdict}。详情: {ex.Reason}", ex.InnerException);
    }

    /// <summary>dola-Seedream：显式像素 + outputFormat。请求带显式 W/H 时优先（用户任意尺寸输入）。</summary>
    static Dictionary<string, object?> BuildPixelBody(ImageTaskRequest request, ProviderModel model)
    {
        var (width, height) = ResolveDimensions(request.Aspect, request.Size, request.Width, request.Height, model);
        var body = new Dictionary<string, object?>
        {
            ["prompt"] = request.Prompt,
            ["width"] = width,
            ["height"] = height,
            ["outputFormat"] = string.IsNullOrEmpty(request.OutputFormat) ? "png" : request.OutputFormat,
        };
        AddBackground(body, request, model);
        return body;
    }

    /// <summary>
    /// 写 `background` 参数（transparent / opaque / auto）。
    ///
    /// **必须按模型声明门控**（§16 能力-实现强一致）：厂商文档写明透明背景只能配 png，
    /// 且不是所有模型都吃这个字段。调用方给了 <see cref="ImageTaskRequest.BackgroundMode"/>
    /// 但模型没声明对应能力时报错，**不静默丢掉**——静默丢掉的后果正是我们踩过的：
    /// 切片重绘/整图提取要求透明底，模型收到请求却按默认不透明出图（返回 RGB 无 alpha），
    /// 切出来的素材全是白底，而链路上一路「成功」。
    /// </summary>
    static void AddBackground(Dictionary<string, object?> body, ImageTaskRequest request, ProviderModel model)
    {
        var want = (request.BackgroundMode ?? "").Trim().ToLowerInvariant();
        if (want.Length == 0) return;

        var declared = model.Capabilities.BackgroundOptions ?? System.Array.Empty<string>();
        var supported = System.Array.Exists(declared,
            o => string.Equals(o, want, StringComparison.OrdinalIgnoreCase));
        if (!supported)
            throw new InvalidOperationException(
                $"模型 '{model.Id}' 未声明 background='{want}'（已声明：{string.Join("/", declared)}），" +
                "无法按透明底出图。请在 providers.json 补声明，或换支持透明的模型。");

        // 透明必须配 png（厂商文档硬约束，Atlas / RunningHub / fal 口径一致）
        if (want == "transparent" &&
            !string.Equals(body.GetValueOrDefault("outputFormat") as string, "png", StringComparison.OrdinalIgnoreCase))
            body["outputFormat"] = "png";

        body["background"] = want;
    }

    /// <summary>rhart-image-g-2：厂商枚举 aspectRatio + resolution（1k/2k/4k）。</summary>
    static Dictionary<string, object?> BuildAspectResolutionBody(ImageTaskRequest request, ProviderModel model)
    {
        var aspect = string.IsNullOrWhiteSpace(request.Aspect) ? "1:1" : request.Aspect.Trim();
        var resolution = string.IsNullOrWhiteSpace(request.Size) ? "1k" : request.Size.Trim().ToLowerInvariant();
        if (resolution is not ("1k" or "2k" or "4k"))
            resolution = "1k";
        var body = new Dictionary<string, object?>
        {
            ["prompt"] = request.Prompt,
            ["aspectRatio"] = aspect,
            ["resolution"] = resolution,
        };
        AddBackground(body, request, model);
        return body;
    }

    /// <summary>把 aspect("1:1"/"16:9"/...)+ size 档换算成像素。
    /// 档位表 / 面积钳 / 边长钳**读模型 capabilities 声明**（sizeTierValues/sizeMinArea/sizeMaxArea/sizeMinEdge），
    /// 不在 provider 里另存一份——5.0-pro 的 1k/2k/4k 与 5.5 的 1k/1.5k/2k 档位不同，写死一张表就会把 1.5k
    /// 静默换成 2k（§16 声明-实现一致）。未声明的字段退回 dola 工作流的厂商实测硬约束。
    /// 比例本身宽松(21:9/2:1/1:2 等均可),超上限等比缩小、低于下限等比抬升;
    /// 边长对齐 8 的倍数(latent 安全粒度),单边下限 240(文档范围)。换算走 ImageSizeMapper 统一基建。</summary>
    internal const int MinPixelArea = 921_600;
    internal const int MaxPixelArea = 4_624_220;

    /// <summary>dola 族厂商实测硬约束（模型未声明时用）。</summary>
    static readonly ImageSizeMapper.Policy DolaSeedreamPolicy = new(
        Multiple: 8,
        TierAreas: null,
        TierLongEdges: new Dictionary<string, int> { ["1k"] = 1024, ["2k"] = 2048, ["4k"] = 4096, ["8k"] = 8192 },
        MinArea: MinPixelArea, MaxArea: MaxPixelArea,
        MinEdge: 240, MaxEdge: null,
        Fallback: (2048, 2048));

    /// <summary>按模型声明组装换算策略：声明了 sizeTierValues 就用它，其余字段逐项回退到 dola 实测约束。</summary>
    internal static ImageSizeMapper.Policy PolicyFor(ProviderModel? model)
    {
        var caps = model?.Capabilities;
        if (caps?.SizeTierValues is not { Count: > 0 } tiers)
            return DolaSeedreamPolicy;

        // longEdge 档（dola 族口径）：档位值是长边像素。area 档暂不支持（dola 族全是 longEdge），显式报错不猜。
        var mode = caps.SizeTierMode?.Trim().ToLowerInvariant();
        if (mode is not ("" or "longedge"))
            throw new InvalidOperationException(
                $"模型 '{model!.Id}' 的 sizeTierMode='{caps.SizeTierMode}' 未被 RunningHub 图生图通道支持（只支持 longEdge）");

        var longEdges = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (label, value) in tiers)
            longEdges[label] = (int)value;

        return DolaSeedreamPolicy with
        {
            TierLongEdges = longEdges,
            MinArea = caps.SizeMinArea ?? MinPixelArea,
            MaxArea = caps.SizeMaxArea ?? MaxPixelArea,
            MinEdge = caps.SizeMinEdge ?? 240,
            MaxEdge = caps.SizeMaxEdge,
            Multiple = caps.SizeMultiple > 0 ? caps.SizeMultiple : 8,
        };
    }

    internal static (int width, int height) ResolveDimensions(
        string aspect, string size, int? width = null, int? height = null, ProviderModel? model = null) =>
        ImageSizeMapper.Map(width, height, aspect, size, PolicyFor(model));

    public async Task<ImageTaskPollResult> PollAsync(
        string providerTaskId, Provider provider, ProviderModel model, ProviderSecret secret, CancellationToken ct = default)
    {
        var baseUrl = provider.BaseUrl.TrimEnd('/');
        var url = $"{baseUrl}/query";

        var bodyObj = new { taskId = providerTaskId };

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret.ApiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(bodyObj), Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            // 轮询每 2s 一次,成功不记日志(防刷爆),失败才记。
            PipeLog.Error("RunningHub", $"轮询失败 HTTP {(int)resp.StatusCode}: {PipeLog.Trunc(text, 500)}");
            throw new InvalidOperationException($"RunningHub 轮询失败 HTTP {(int)resp.StatusCode}: {text}");
        }

        using var doc = JsonDocument.Parse(text);
        var status = doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";

        switch (status.ToUpperInvariant())
        {
            // 厂商排队/生成分开上报:TaskRegistry 据此把任务相位同步成 Pending(排队中)/Running(生成中)。
            case "QUEUED":
                return ImageTaskPollResult.PendingLike(VideoPollStatus.Pending);
            case "RUNNING":
                return ImageTaskPollResult.PendingLike(VideoPollStatus.Running);

            case "SUCCESS":
            {
                var (costAmount, costUnit) = RunningHubCost.TryRead(doc.RootElement);
                if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
                    return ImageTaskPollResult.Fail(
                        RunningHubError.WithRaw("RunningHub SUCCESS 但 results 为空", text), costAmount, costUnit);
                var first = results[0];
                if (!first.TryGetProperty("url", out var urlEl) || string.IsNullOrEmpty(urlEl.GetString()))
                    return ImageTaskPollResult.Fail("RunningHub SUCCESS 但 results[0].url 为空", costAmount, costUnit);
                var outputType = first.TryGetProperty("outputType", out var ot) && !string.IsNullOrEmpty(ot.GetString())
                    ? ot.GetString()!.ToLowerInvariant() : "png";
                // 字节不在这里下:把下载回调交给 TaskRegistry,由它把任务置「下载中」后再取。
                var resultUrl = urlEl.GetString()!;
                return ImageTaskPollResult.Ok((dlCt, progress) => ProductDownloader.DownloadAsync(_http, resultUrl, dlCt, progress), outputType, costAmount, costUnit);
            }

            case "FAILED":
            default:
            {
                var (costAmount, costUnit) = RunningHubCost.TryRead(doc.RootElement);
                var err = doc.RootElement.TryGetProperty("errorMessage", out var em) && !string.IsNullOrEmpty(em.GetString())
                    ? em.GetString() : RunningHubError.Snip(text);
                return ImageTaskPollResult.Fail($"RunningHub 任务 {status}: {err}", costAmount, costUnit);
            }
        }
    }
}
