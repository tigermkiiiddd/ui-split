using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 本地 ComfyUI 图生图 / 拆图任务 Provider（adapter="comfyui_image"，免鉴权）。
///
/// 面向自建干净工作流模板（<c>config/comfyui_workflows/{model.Id}.json</c>）：
/// - 节点定位认 <c>_meta.title</c> / <c>class_type</c>（不依赖脆弱魔法数字 ID）；
/// - 预处理与后处理全部由自建节点 <c>SpriteSplitPrepare</c> / <c>SpriteSplitFinishRemove</c> /
///   <c>SpriteSplitFinishCutout</c> 承载，零第三方孤海裁剪黑盒依赖；
/// - <c>SubmitAsync</c>：POST /upload/image 上传源图与遮罩 → 注入提示词/种子/步数/外扩/色彩还原/遮罩填充/长边 → POST /prompt；
/// - <c>PollAsync</c>：GET /history/{prompt_id} → 解析状态、下载 save_remove / save_cutout 产物并提取
///   <c>RemoveCropRect</c> 与 <c>CropRect</c>。
/// </summary>
public sealed class ComfyUiImageTaskProvider : IImageTaskProvider, IKeylessProvider
{
    public const string AdapterId = "comfyui_image";
    public const string DefaultBaseUrl = "http://127.0.0.1:8188";

    readonly string _repoRoot;
    readonly HttpClient _http;

    // UseProxy=false：本地 ComfyUI 常在 127.0.0.1，系统代理劫持 loopback 会回 502。
    public ComfyUiImageTaskProvider(string repoRoot)
        : this(repoRoot, new HttpClientHandler { UseProxy = false }) { }

    internal ComfyUiImageTaskProvider(string repoRoot, HttpMessageHandler handler)
    {
        _repoRoot = repoRoot ?? "";
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public string Adapter => AdapterId;

    public async Task<string> SubmitAsync(
        ImageTaskRequest request,
        Provider provider,
        ProviderModel model,
        ProviderSecret secret,
        CancellationToken ct = default)
    {
        var baseUrl = ResolveBaseUrl(provider);
        var templatePath = ResolveWorkflowPath(model.Id);
        var workflow = ComfyUiShared.LoadWorkflowTemplate(templatePath);

        // 模板驱动：带 source_image（LoadImage）节点的 = 拆图/局部编辑（需恰 1 张源图 + 遮罩）；
        // 不带的 = 纯文生图（ui_generate）：无源图无遮罩，纯 prompt 出图。
        var hasSource = FindNode(workflow, "LoadImage", "source_image") != null;
        string? sourceName = null;
        string? maskName = null;
        if (hasSource)
        {
            if (request.Refs is not { Length: 1 } || request.Refs[0] is not { Length: > 0 })
                throw new InvalidOperationException(
                    $"本地 ComfyUI 拆图/局部编辑需要恰 1 张编辑源图（当前 {request.Refs?.Length ?? 0} 张）");
            if (request.Mask is not { Length: > 0 })
                throw new InvalidOperationException("本地 ComfyUI 拆图/局部编辑需要遮罩层（透明=编辑区）——请先提供 mask");

            // 1. 上传源图与遮罩（input 目录，内容寻址 + overwrite=true）。
            sourceName = await UploadImageAsync(baseUrl, request.Refs[0], "src", ct);
            maskName = await UploadImageAsync(baseUrl, request.Mask, "mask", ct);
        }

        // 2. 按 _meta.title / class_type 精准注入参数。
        InjectWorkflowInputs(workflow, request, sourceName, maskName, _repoRoot);

        // 3. POST /prompt 下发执行。
        var bodyJson = JsonSerializer.Serialize(new { prompt = workflow, client_id = "ui-split" });
        PipeLog.Info("ComfyUI",
            $"提交开始 POST /prompt model={model.Id} baseUrl={baseUrl} src={sourceName} mask={maskName} " +
            $"seed={request.Seed?.ToString(CultureInfo.InvariantCulture) ?? "随机"} " +
            $"steps={request.Steps?.ToString(CultureInfo.InvariantCulture) ?? "模板"} " +
            $"cropExpand=移除:{request.RemoveCropExpand?.ToString(CultureInfo.InvariantCulture) ?? "模板"}/" +
            $"抠图:{request.CutoutCropExpand?.ToString(CultureInfo.InvariantCulture) ?? "模板"}");

        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/prompt")
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json"),
        };
        using var resp = await _http.SendAsync(req, ct);
        var respText = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            PipeLog.Error("ComfyUI", $"提交失败 HTTP {(int)resp.StatusCode}: {PipeLog.Trunc(respText, 600)}");
            throw new InvalidOperationException($"ComfyUI 提交失败 HTTP {(int)resp.StatusCode}: {PipeLog.Trunc(respText, 400)}");
        }

        string? promptId;
        try
        {
            using var doc = JsonDocument.Parse(respText);
            promptId = doc.RootElement.TryGetProperty("prompt_id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString()
                : null;
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("ComfyUI 提交响应不是合法 JSON: " + PipeLog.Trunc(respText, 300));
        }

        if (string.IsNullOrWhiteSpace(promptId))
            throw new InvalidOperationException("ComfyUI 响应无 prompt_id: " + PipeLog.Trunc(respText, 300));

        PipeLog.Info("ComfyUI", $"提交完成 model={model.Id} prompt_id={promptId}");
        return promptId!;
    }

    public async Task<ImageTaskPollResult> PollAsync(
        string providerTaskId,
        Provider provider,
        ProviderModel model,
        ProviderSecret secret,
        CancellationToken ct = default)
    {
        var baseUrl = ResolveBaseUrl(provider);
        var url = $"{baseUrl}/history/{Uri.EscapeDataString(providerTaskId)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            PipeLog.Error("ComfyUI", $"轮询失败 {providerTaskId} HTTP {(int)resp.StatusCode}: {PipeLog.Trunc(text, 500)}");
            throw new InvalidOperationException($"ComfyUI 轮询失败 HTTP {(int)resp.StatusCode}: {PipeLog.Trunc(text, 400)}");
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("ComfyUI /history 响应不是合法 JSON: " + PipeLog.Trunc(text, 300));
        }

        if (root is not JsonObject rootObj || rootObj[providerTaskId] is not JsonObject entry)
            return ImageTaskPollResult.PendingLike(VideoPollStatus.Running);

        var status = entry["status"];
        if (status != null)
        {
            var statusStr = status["status_str"]?.GetValue<string>() ?? "";
            var completed = status["completed"]?.GetValue<bool>() ?? false;

            if (string.Equals(statusStr, "error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(statusStr, "interrupted", StringComparison.OrdinalIgnoreCase))
            {
                var detail = FormatStatusError(status);
                PipeLog.Error("ComfyUI", $"任务失败 {providerTaskId}: {PipeLog.Trunc(detail, 400)}");
                return ImageTaskPollResult.Fail($"ComfyUI 执行失败: {PipeLog.Trunc(detail, 500)}");
            }

            if (!completed && !string.Equals(statusStr, "success", StringComparison.OrdinalIgnoreCase))
                return ImageTaskPollResult.PendingLike(VideoPollStatus.Running);
        }
        else if (entry["outputs"] == null)
        {
            return ImageTaskPollResult.PendingLike(VideoPollStatus.Running);
        }

        if (entry["outputs"] is not JsonObject outputs)
            return ImageTaskPollResult.Fail("ComfyUI 执行完成但响应无 outputs");

        // 若 /history 携带了 prompt[2]（执行时的工作流图），据此反查实际节点 id；
        // 否则按语义节点 id（save_remove / save_cutout / remove_finish / cutout_finish）直取。
        var executedWorkflow = entry["prompt"] is JsonArray promptArr && promptArr.Count > 2
            ? promptArr[2] as JsonObject
            : null;

        var saveRemoveId = ResolveOutputNodeId(executedWorkflow, outputs, "SaveImage", "save_remove");
        var saveCutoutId = ResolveOutputNodeId(executedWorkflow, outputs, "SaveImage", "save_cutout");
        var saveGenerateId = ResolveOutputNodeId(executedWorkflow, outputs, "SaveImage", "save_generate");
        // 文生图模板兜底：moss-image-t2i（原样拷自主项目）的 SaveImage title 是「保存图像」，
        // 不是语义 id——拆图两节点都缺席时，取执行图里**唯一的** SaveImage 节点。
        if (saveRemoveId == null && saveCutoutId == null && saveGenerateId == null && executedWorkflow != null)
        {
            var saveNodes = executedWorkflow.Where(kv =>
                    kv.Value is JsonObject obj && obj["class_type"]?.GetValue<string>() == "SaveImage")
                .Select(kv => kv.Key).ToList();
            if (saveNodes.Count == 1) saveGenerateId = saveNodes[0];
        }
        var removeFinishId = ResolveOutputNodeId(executedWorkflow, outputs, "SpriteSplitFinishRemove", "remove_finish");
        var cutoutFinishId = ResolveOutputNodeId(executedWorkflow, outputs, "SpriteSplitFinishCutout", "cutout_finish");

        // 文生图（ui_generate）模板：单产物，无贴回/裁剪上下文。
        if (saveRemoveId == null && saveGenerateId != null)
        {
            var genImg = ExtractFirstImage(outputs[saveGenerateId]);
            if (genImg == null)
                return ImageTaskPollResult.Fail($"ComfyUI 完成但未找到文生图输出图像（outputs 键: {string.Join(",", outputs.Select(kv => kv.Key))}）");
            var genUrl = BuildViewUrl(baseUrl, genImg.Value);
            PipeLog.Info("ComfyUI", $"文生图完成 {providerTaskId} save={genImg.Value.Filename}");
            return ImageTaskPollResult.OkMany(async (dlCt, progress) =>
            {
                var bytes = await ProductDownloader.DownloadAsync(_http, genUrl, dlCt, progress);
                return new[] { bytes };
            }, "png");
        }

        var removeImg = saveRemoveId != null ? ExtractFirstImage(outputs[saveRemoveId]) : null;
        if (removeImg == null)
            return ImageTaskPollResult.Fail($"ComfyUI 完成但未找到 save_remove 输出图像（outputs 键: {string.Join(",", outputs.Select(kv => kv.Key))}）");

        var expectsDual = executedWorkflow != null && FindNode(executedWorkflow, "SaveImage", "save_cutout") != null;
        var cutoutImg = saveCutoutId != null ? ExtractFirstImage(outputs[saveCutoutId]) : null;
        if (expectsDual && cutoutImg == null)
            return ImageTaskPollResult.Fail($"ComfyUI 双链任务完成但未找到 save_cutout 输出图像（outputs 键: {string.Join(",", outputs.Select(kv => kv.Key))}）");

        var removeCropRect = removeFinishId != null ? ExtractCropRect(outputs[removeFinishId]) : null;
        var cutoutCropRect = cutoutFinishId != null ? ExtractCropRect(outputs[cutoutFinishId]) : null;

        var removeUrl = BuildViewUrl(baseUrl, removeImg.Value);

        if (cutoutImg != null)
        {
            var cutoutUrl = BuildViewUrl(baseUrl, cutoutImg.Value);
            PipeLog.Info("ComfyUI",
                $"双链完成 {providerTaskId} remove={removeImg.Value.Filename} cutout={cutoutImg.Value.Filename} " +
                $"removeCrop={FormatRect(removeCropRect)} cutoutCrop={FormatRect(cutoutCropRect)}");
            var res = ImageTaskPollResult.OkMany(async (dlCt, progress) =>
            {
                var bgBytes = await ProductDownloader.DownloadAsync(_http, removeUrl, dlCt, progress);
                var cutoutBytes = await ProductDownloader.DownloadAsync(_http, cutoutUrl, dlCt, progress);
                return new[] { bgBytes, cutoutBytes };
            }, "png");
            res.RemoveCropRect = removeCropRect;
            res.CropRect = cutoutCropRect;
            return res;
        }
        else
        {
            PipeLog.Info("ComfyUI",
                $"单链完成 {providerTaskId} remove={removeImg.Value.Filename} removeCrop={FormatRect(removeCropRect)}");
            var res = ImageTaskPollResult.OkMany(async (dlCt, progress) =>
            {
                var bgBytes = await ProductDownloader.DownloadAsync(_http, removeUrl, dlCt, progress);
                return new[] { bgBytes };
            }, "png");
            res.RemoveCropRect = removeCropRect;
            res.CropRect = removeCropRect;
            return res;
        }
    }

    // ── 工作流解析与参数注入 ──────────────────────────────────────────────────

    internal string ResolveWorkflowPath(string modelId)
    {
        var direct = Path.Combine(_repoRoot, "config", "comfyui_workflows", modelId + ".json");
        if (File.Exists(direct)) return direct;

        var nested = Path.Combine(_repoRoot, "ui-split", "config", "comfyui_workflows", modelId + ".json");
        if (File.Exists(nested)) return nested;

        throw new InvalidOperationException(
            $"ComfyUI 工作流模板不存在（已检查 {direct} 与 {nested}）");
    }

    internal static void InjectWorkflowInputs(
        JsonObject workflow,
        ImageTaskRequest request,
        string? sourceImageName,
        string? maskImageName,
        string fontRoot)
    {
        // 源图/遮罩注入：模板带对应 LoadImage 节点才注入（文生图模板没有这两个节点）。
        var sourceNode = FindNode(workflow, "LoadImage", "source_image");
        if (sourceNode != null)
        {
            if (string.IsNullOrEmpty(sourceImageName))
                throw new InvalidOperationException("ComfyUI 工作流模板需要源图，但本次提交没有源图");
            RequireInputs(sourceNode.Value)["image"] = sourceImageName;
        }

        var maskNode = FindNode(workflow, "LoadImage", "mask_image");
        if (maskNode != null)
        {
            if (string.IsNullOrEmpty(maskImageName))
                throw new InvalidOperationException("ComfyUI 工作流模板需要遮罩，但本次提交没有遮罩");
            RequireInputs(maskNode.Value)["image"] = maskImageName;
        }

        // 提示词注入：拆图/局部编辑模板 = TextEncodeQwenImage21[remove_prompt]
        //（空提示词用移除缺省串）；文生图模板（moss-image-t2i）= CLIPTextEncode[Positive]。
        var removePromptNode = FindNode(workflow, "TextEncodeQwenImage21", "remove_prompt");
        var positiveClip = FindNode(workflow, "CLIPTextEncode", "Positive");
        if (removePromptNode != null)
        {
            var removePrompt = string.IsNullOrWhiteSpace(request.Prompt)
                ? ComfyUiShared.RemovePromptDefault
                : request.Prompt.Trim();
            RequireInputs(removePromptNode.Value)["prompt"] = removePrompt;
        }
        else if (positiveClip != null)
        {
            // ui_generate（带版面）：与云端 MOSS 同一条单点翻译（§20）——版面机械编译为
            // MOSS 协议 JSON 作为 prompt 文本，本地 MOSS 模型按 JSON 里的 bbox/文字渲染出图。
            // 没有版面（普通文生图）= caption 原样。
            var promptText = request.Prompt?.Trim() ?? "";
            if (request.Layout != null)
            {
                var root = string.IsNullOrEmpty(fontRoot) ? null : MossLayoutPresetCatalog.Get(fontRoot);
                promptText = MossLayoutTranslator.ToModelJson(
                    request.Layout, root, request.Layout.Width, request.Layout.Height);
            }
            RequireInputs(positiveClip.Value)["text"] = promptText;
        }
        else
        {
            throw new InvalidOperationException("ComfyUI 工作流模板缺少提示词节点（remove_prompt / Positive）");
        }

        // 负向提示词（文生图模板 CLIPTextEncode[Negative]）：请求无负向字段，保留模板写死的缺省串。
        // 抠图链提示词（仅双链模板存在 cutout_prompt 节点）。
        var cutoutPromptNode = FindNode(workflow, "TextEncodeQwenImage21", "cutout_prompt");
        if (cutoutPromptNode != null)
            RequireInputs(cutoutPromptNode.Value)["prompt"] = ComfyUiShared.RequireCutoutPrompt(request.CutoutPrompt);

        // 文生图模板：latent 尺寸 = 画布尺寸。两种承载（互斥存在）：
        // - TextEncodeQwenImage21GH 的 latent_width/height（required INT；拆图模板这里是
        //   GetImageSize 的引用数组——引用形态跳过，不破坏）；
        // - moss-image-t2i 的 EmptyFlux2LatentImage（width/height）。
        if (request.Width is { } width && request.Height is { } height)
        {
            var ghInputs = removePromptNode != null ? RequireInputs(removePromptNode.Value) : null;
            if (ghInputs != null && ghInputs["latent_width"] is not System.Text.Json.Nodes.JsonArray)
            {
                ghInputs["latent_width"] = width;
                ghInputs["latent_height"] = height;
            }
            var latentNode = ComfyUiShared.FindNode(workflow, "EmptyFlux2LatentImage");
            if (latentNode != null)
            {
                var li = RequireInputs(latentNode.Value.Value);
                li["width"] = width;
                li["height"] = height;
            }
        }

        // 种子（随机或指定）：KSampler（moss t2i）与 RandomNoise（拆图 turbo 系）两种承载都注入。
        var seed = request.Seed ?? Random.Shared.Next(0, int.MaxValue);
        var noiseNode = FindNode(workflow, "RandomNoise", "random_noise")
            ?? ComfyUiShared.FindNode(workflow, "RandomNoise");
        if (noiseNode != null)
            RequireInputs(noiseNode.Value.Value)["noise_seed"] = seed;
        var ksampler = ComfyUiShared.FindNode(workflow, "KSampler");
        if (ksampler != null)
            RequireInputs(ksampler.Value.Value)["seed"] = seed;

        // 步数（ManualSigmas 按模板曲线重采样）。
        if (request.Steps is > 0)
        {
            var sigmasNode = FindNode(workflow, "ManualSigmas", "manual_sigmas")
                ?? ComfyUiShared.FindNode(workflow, "ManualSigmas");
            if (sigmasNode != null)
            {
                var sigmasInputs = RequireInputs(sigmasNode.Value.Value);
                sigmasInputs["sigmas"] = ResampleSigmas(sigmasInputs["sigmas"]?.GetValue<string>(), request.Steps.Value);
            }
        }

        // 移除链预处理（SpriteSplitPrepare: remove_prepare）。
        var removePrepare = FindNode(workflow, "SpriteSplitPrepare", "remove_prepare");
        if (removePrepare != null)
        {
            var inputs = RequireInputs(removePrepare.Value.Value);
            if (request.RemoveCropExpand is { } re) inputs["crop_expand"] = re;
            if (request.MaskFill is { } mf) inputs["mask_fill"] = mf;
            if (request.MaxSampleEdge is > 0) inputs["max_sample_edge"] = request.MaxSampleEdge.Value;
        }

        // 抠图链预处理（SpriteSplitPrepare: cutout_prepare，仅双链模板存在）。
        var cutoutPrepare = FindNode(workflow, "SpriteSplitPrepare", "cutout_prepare");
        if (cutoutPrepare != null)
        {
            var inputs = RequireInputs(cutoutPrepare.Value.Value);
            if (request.CutoutCropExpand is { } ce) inputs["crop_expand"] = ce;
            if (request.MaskFill is { } mf) inputs["mask_fill"] = mf;
            if (request.MaxSampleEdge is > 0) inputs["max_sample_edge"] = request.MaxSampleEdge.Value;
        }

        // 移除链后处理（SpriteSplitFinishRemove: remove_finish）。
        var removeFinish = FindNode(workflow, "SpriteSplitFinishRemove", "remove_finish")
            ?? ComfyUiShared.FindNode(workflow, "SpriteSplitFinishRemove");
        if (removeFinish != null && request.ColorRestore is { } cr)
            RequireInputs(removeFinish.Value.Value)["color_restore"] = cr;

        // 抠图链后处理（SpriteSplitFinishCutout: cutout_finish，仅双链模板存在）。
        var cutoutFinish = FindNode(workflow, "SpriteSplitFinishCutout", "cutout_finish")
            ?? ComfyUiShared.FindNode(workflow, "SpriteSplitFinishCutout");
        if (cutoutFinish != null && request.CutoutColorRestore is { } ccr)
            RequireInputs(cutoutFinish.Value.Value)["color_restore"] = ccr;
    }

    /// <summary>按 class_type + (_meta.title 或节点 key) 定位节点。</summary>
    internal static KeyValuePair<string, JsonObject>? FindNode(JsonObject workflow, string classType, string title)
    {
        foreach (var (id, n) in workflow)
        {
            if (n is not JsonObject obj) continue;
            if (!string.Equals(obj["class_type"]?.GetValue<string>(), classType, StringComparison.Ordinal))
                continue;
            var metaTitle = obj["_meta"]?["title"]?.GetValue<string>();
            if (string.Equals(metaTitle, title, StringComparison.Ordinal)
                || string.Equals(id, title, StringComparison.Ordinal))
                return new KeyValuePair<string, JsonObject>(id!, obj);
        }
        return null;
    }

    static string? ResolveOutputNodeId(JsonObject? executedWorkflow, JsonObject outputs, string classType, string title)
    {
        if (executedWorkflow != null)
        {
            var hit = FindNode(executedWorkflow, classType, title)
                ?? (classType is "SpriteSplitFinishRemove" or "SpriteSplitFinishCutout"
                    ? ComfyUiShared.FindNode(executedWorkflow, classType)
                    : null);
            if (hit != null && outputs.ContainsKey(hit.Value.Key))
                return hit.Value.Key;
        }
        return outputs.ContainsKey(title) ? title : null;
    }

    static JsonObject RequireInputs(JsonObject node)
    {
        if (node["inputs"] is JsonObject inputs) return inputs;
        var created = new JsonObject();
        node["inputs"] = created;
        return created;
    }

    static JsonObject RequireInputs(KeyValuePair<string, JsonObject> pair) => RequireInputs(pair.Value);

    /// <summary>把模板的 sigma 序列线性重采样成 steps+1 个点；步数一致时原样保留模板串。</summary>
    internal static string ResampleSigmas(string? template, int steps)
    {
        if (steps < 1) steps = 1;
        var src = (template ?? "1, 0")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN)
            .Where(v => !double.IsNaN(v))
            .ToArray();
        if (src.Length < 2) return template ?? "1, 0";
        if (src.Length == steps + 1) return template!;

        var dst = new double[steps + 1];
        for (var i = 0; i <= steps; i++)
        {
            var t = (double)i / steps * (src.Length - 1);
            var lo = (int)Math.Floor(t);
            var hi = Math.Min(lo + 1, src.Length - 1);
            dst[i] = src[lo] + (src[hi] - src[lo]) * (t - lo);
        }
        return string.Join(", ", dst.Select(v => v.ToString("0.######", CultureInfo.InvariantCulture)));
    }

    // ── HTTP 上传 / 输出提取 ─────────────────────────────────────────────────

    async Task<string> UploadImageAsync(string baseUrl, byte[] pngBytes, string prefix, CancellationToken ct)
    {
        var hash = Convert.ToHexString(SHA256.HashData(pngBytes))[..16].ToLowerInvariant();
        var fileName = $"{prefix}_{hash}.png";

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(pngBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(fileContent, "image", fileName);
        form.Add(new StringContent("input"), "type");
        form.Add(new StringContent("true"), "overwrite");

        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/upload/image")
        {
            Content = form,
        };
        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            PipeLog.Error("ComfyUI", $"上传图像失败 ({prefix}) HTTP {(int)resp.StatusCode}: {PipeLog.Trunc(text, 400)}");
            throw new InvalidOperationException($"ComfyUI 上传图像失败 HTTP {(int)resp.StatusCode}: {PipeLog.Trunc(text, 300)}");
        }

        try
        {
            var node = JsonNode.Parse(text)?.AsObject();
            var name = node?["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException("ComfyUI 上传响应缺少 name: " + PipeLog.Trunc(text, 300));
            var subfolder = node?["subfolder"]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(subfolder) ? name! : $"{subfolder.TrimEnd('/')}/{name}";
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("ComfyUI 上传响应不是合法 JSON: " + PipeLog.Trunc(text, 300));
        }
    }

    readonly record struct OutputImageRef(string Filename, string Subfolder, string Type);

    static OutputImageRef? ExtractFirstImage(JsonNode? nodeOutput)
    {
        if (nodeOutput is not JsonObject obj || obj["images"] is not JsonArray arr) return null;
        foreach (var itemNode in arr)
        {
            if (itemNode is not JsonObject item) continue;
            var filename = item["filename"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(filename)) continue;
            var subfolder = item["subfolder"]?.GetValue<string>() ?? "";
            var type = item["type"]?.GetValue<string>() ?? "output";
            return new OutputImageRef(filename!, subfolder, type);
        }
        return null;
    }

    /// <summary>
    /// 从输出节点的 <c>crop_rect</c> 字段解析裁剪框 [x, y, w, h]（兼容 [[x, y, w, h]] 单层包装）。
    /// </summary>
    internal static (int x, int y, int w, int h)? ExtractCropRect(JsonNode? nodeOutput)
    {
        if (nodeOutput is not JsonObject obj || obj["crop_rect"] is not JsonArray arr) return null;
        if (arr.Count == 1 && arr[0] is JsonArray inner) arr = inner;
        if (arr.Count < 4) return null;
        if (TryReadInt(arr[0], out var x)
            && TryReadInt(arr[1], out var y)
            && TryReadInt(arr[2], out var w)
            && TryReadInt(arr[3], out var h))
            return (x, y, w, h);
        return null;
    }

    static bool TryReadInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<int>(out value)) return true;
        if (v.TryGetValue<long>(out var l)) { value = (int)l; return true; }
        if (v.TryGetValue<double>(out var d)) { value = (int)Math.Round(d); return true; }
        return false;
    }

    static string BuildViewUrl(string baseUrl, OutputImageRef img) =>
        $"{baseUrl}/view?filename={Uri.EscapeDataString(img.Filename)}" +
        $"&subfolder={Uri.EscapeDataString(img.Subfolder)}" +
        $"&type={Uri.EscapeDataString(img.Type)}";

    static string ResolveBaseUrl(Provider provider) =>
        string.IsNullOrWhiteSpace(provider.BaseUrl)
            ? DefaultBaseUrl
            : provider.BaseUrl.TrimEnd('/');

    static string FormatStatusError(JsonNode status)
    {
        if (status["messages"] is JsonArray messages && messages.Count > 0)
        {
            foreach (var msg in messages.Reverse())
            {
                if (msg is not JsonArray pair || pair.Count < 2) continue;
                var kind = pair[0]?.GetValue<string>() ?? "";
                if (kind is "execution_error" or "execution_interrupted")
                {
                    if (pair[1] is JsonObject detail)
                    {
                        var nodeType = detail["node_type"]?.GetValue<string>();
                        var nodeId = detail["node_id"]?.GetValue<string>();
                        var excMsg = detail["exception_message"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(excMsg))
                        {
                            var where = !string.IsNullOrWhiteSpace(nodeType)
                                ? $"{nodeType}({nodeId})"
                                : nodeId ?? "";
                            return string.IsNullOrWhiteSpace(where) ? excMsg! : $"[{where}] {excMsg}";
                        }
                    }
                    return pair[1]?.ToJsonString() ?? kind;
                }
            }
            return messages.ToJsonString();
        }
        return status.ToJsonString();
    }

    static string FormatRect((int x, int y, int w, int h)? r)
        => r is { } v ? $"({v.x},{v.y},{v.w}x{v.h})" : "无";
}
