using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 自托管 GPU 推理服务（remove_split 的远端承载，创空间 GPU 层 / 本地 GPU 容器都指它）。
/// 服务端契约见 ui-split/gpu-server/app.py（FastAPI）；工作流语义见 gpu-server/engine.py
/// （与魔搭拆图引擎 ModelScopeSplit 是同一合同的另两实现）。
///
/// 协议：POST {baseUrl}/remove_split 提交（base64 PNG 双图 + 提示词 + 采样参数）→ {taskId}；
/// GET {baseUrl}/task/{taskId} 轮询 → running / succeeded(backgroundPng+cutoutPng+cropRect) / failed。
/// 双产物顺序与本地链一致：图 0 = 修复背景（源图尺寸），图 1 = 透明抠图 PNG（cropRect 尺寸），
/// CropRect 直接落 GenerateRecord.Crop*（TaskRegistry 通用通道，与 ExtractCropRect 同口径）。
///
/// 鉴权可选：provider 配了 keyEnvVar 才带 X-Api-Key 头（创空间同源访问可以不配）。
/// </summary>
public sealed class SelfHostedImageTaskProvider : IImageTaskProvider
{
    readonly HttpClient _http;

    // UseProxy=false：服务常在 loopback（127.0.0.1）——系统代理劫持 loopback 会回 502（ComfyUI 同口径）。
    public SelfHostedImageTaskProvider()
        : this(new HttpClientHandler { UseProxy = false }) { }

    internal SelfHostedImageTaskProvider(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public string Adapter => "selfhost_image";

    // camelCase：服务端契约（gpu-server/app.py 的 pydantic 模型）按小驼峰读字段
    // （匿名对象里 Seed/Steps 等投影出来是 PascalCase，不统一命名策略会发成 "Seed"）。
    static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public async Task<string> SubmitAsync(
        ImageTaskRequest request, Provider provider, ProviderModel model, ProviderSecret secret, CancellationToken ct = default)
    {
        if (request.Refs.Length != 1)
            throw new InvalidOperationException(
                $"自托管 remove_split 的输入=恰 1 张编辑源图（当前 {request.Refs.Length} 张）");
        if (request.Mask == null || request.Mask.Length == 0)
            throw new InvalidOperationException("自托管 remove_split 需要遮罩层（透明=编辑区）——请先画 mask");

        var body = new
        {
            image = ToDataUri(request.Refs[0]),
            mask = ToDataUri(request.Mask),
            removePrompt = request.Prompt ?? "",
            cutoutPrompt = request.CutoutPrompt ?? "",
            request.Seed,
            request.Steps,
            removeCropExpand = request.RemoveCropExpand,
            cutoutCropExpand = request.CutoutCropExpand,
            colorRestore = request.ColorRestore,
            maskFill = request.MaskFill,
            // 采样长边：声明旋钮透传（缺省 2560=工作流模板长边滑块默认值；服务端再封顶 1024 采样）。
            maxSampleEdge = request.MaxSampleEdge ?? 2560,
        };
        var json = JsonSerializer.Serialize(body, JsonOpts);
        PipeLog.Info("SelfHost", $"提交开始 POST /remove_split model={model.Id} refs=1 mask=有 " +
            $"seed={request.Seed?.ToString() ?? "默认"} steps={request.Steps?.ToString() ?? "默认"} " +
            $"cropExpand=移除:{request.RemoveCropExpand?.ToString() ?? "模板"}/抠图:{request.CutoutCropExpand?.ToString() ?? "模板"} " +
            $"bodyBytes={Encoding.UTF8.GetByteCount(json)}");
        using var req = NewRequest(provider, secret, HttpMethod.Post, provider.BaseUrl.TrimEnd('/') + "/remove_split");
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            PipeLog.Error("SelfHost", $"提交失败 HTTP {(int)resp.StatusCode}: {PipeLog.Trunc(text, 500)}");
            throw new InvalidOperationException($"自托管推理提交失败 HTTP {(int)resp.StatusCode}: {ExtractError(text)}");
        }
        try
        {
            using var doc = JsonDocument.Parse(text);
            var taskId = doc.RootElement.TryGetProperty("taskId", out var idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(taskId))
                throw new InvalidOperationException("提交响应无 taskId: " + text);
            PipeLog.Info("SelfHost", $"提交完成 taskId={taskId}");
            return taskId!;
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("提交响应不是 JSON: " + PipeLog.Trunc(text, 300));
        }
    }

    public async Task<ImageTaskPollResult> PollAsync(
        string providerTaskId, Provider provider, ProviderModel model, ProviderSecret secret, CancellationToken ct = default)
    {
        var url = provider.BaseUrl.TrimEnd('/') + "/task/" + Uri.EscapeDataString(providerTaskId);
        using var req = NewRequest(provider, secret, HttpMethod.Get, url);
        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // 服务重启丢内存履历：按失败如实终态（不轮询空转、不伪装）。
            PipeLog.Error("SelfHost", $"任务 {providerTaskId} 不存在（服务可能已重启）");
            return ImageTaskPollResult.Fail($"自托管任务 {providerTaskId} 不存在（GPU 服务可能已重启丢履历）");
        }
        if (!resp.IsSuccessStatusCode)
        {
            PipeLog.Error("SelfHost", $"轮询失败 {providerTaskId} HTTP {(int)resp.StatusCode}: {PipeLog.Trunc(text, 500)}");
            throw new InvalidOperationException($"自托管推理轮询失败 HTTP {(int)resp.StatusCode}: {ExtractError(text)}");
        }

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var status = root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        switch (status)
        {
            case "running":
                return ImageTaskPollResult.PendingLike(VideoPollStatus.Running);
            case "failed":
            {
                var error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
                    ? e.GetString() : "服务端失败（无 error 明细）";
                PipeLog.Error("SelfHost", $"任务 {providerTaskId} 失败: {PipeLog.Trunc(error ?? "", 300)}");
                return ImageTaskPollResult.Fail("自托管推理失败: " + error);
            }
            case "succeeded":
            {
                var background = ReadDataUri(root, "backgroundPng")
                    ?? throw new InvalidOperationException("任务成功但响应无 backgroundPng: " + PipeLog.Trunc(text, 200));
                var cutout = ReadDataUri(root, "cutoutPng")
                    ?? throw new InvalidOperationException("任务成功但响应无 cutoutPng: " + PipeLog.Trunc(text, 200));
                var crop = ReadRect(root, "cropRect");
                var removeCrop = ReadRect(root, "removeCropRect");
                PipeLog.Info("SelfHost", $"任务 {providerTaskId} 完成 crop={crop?.x},{crop?.y},{crop?.w},{crop?.h}");
                var result = ImageTaskPollResult.OkMany(async (_, progress) =>
                {
                    if (progress != null) progress(background.Length, background.Length);
                    return new[] { background, cutout };   // 顺序=variant 顺序：0 背景、1 抠图（与本地链一致）
                }, "png");
                if (crop is { } rect)
                    result.CropRect = (rect.x, rect.y, rect.w, rect.h);
                if (removeCrop is { } rRect)
                    result.RemoveCropRect = (rRect.x, rRect.y, rRect.w, rRect.h);
                return result;
            }
            default:
                return ImageTaskPollResult.Fail($"自托管任务未知状态 '{status}': {PipeLog.Trunc(text, 200)}");
        }
    }

    static HttpRequestMessage NewRequest(Provider provider, ProviderSecret? secret, HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        // keyEnvVar 配了才带鉴权头（创空间同源/内网可不配）；key 本身只进头，永不进日志。
        var key = secret?.ApiKey;
        if (!string.IsNullOrEmpty(key))
            req.Headers.TryAddWithoutValidation("X-Api-Key", key);
        if (provider.ExtraHeaders != null)
            foreach (var (k, v) in provider.ExtraHeaders)
                req.Headers.TryAddWithoutValidation(k, v);
        return req;
    }

    static string ToDataUri(byte[] png) => "data:image/png;base64," + Convert.ToBase64String(png);

    static byte[]? ReadDataUri(JsonElement root, string field)
    {
        if (!root.TryGetProperty(field, out var el) || el.ValueKind != JsonValueKind.String) return null;
        var s = el.GetString();
        if (string.IsNullOrEmpty(s)) return null;
        var payload = s.StartsWith("data:") ? s[(s.IndexOf(',') + 1)..] : s;
        return Convert.FromBase64String(payload);
    }

    static (int x, int y, int w, int h)? ReadRect(JsonElement root, string field)
    {
        if (!root.TryGetProperty(field, out var el) || el.ValueKind != JsonValueKind.Object) return null;
        return (el.GetProperty("x").GetInt32(), el.GetProperty("y").GetInt32(),
                el.GetProperty("w").GetInt32(), el.GetProperty("h").GetInt32());
    }

    /// <summary>错误体提炼：{detail}/{error} 字符串优先，认不出原文返回。</summary>
    internal static string ExtractError(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String)
                return d.GetString() ?? text;
            if (root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
                return e.GetString() ?? text;
        }
        catch (JsonException) { }
        return text;
    }
}
