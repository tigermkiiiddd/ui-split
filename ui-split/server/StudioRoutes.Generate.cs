using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Server;

namespace UiSplitServer;

/// <summary>
/// 普通生图提交（screen 身份）：POST /api/screen/generate — body {screenId, prompt, aspect?, size?,
/// providerId?, modelId?, count?, refVariantIds?} → TaskRegistry.Submit 异步出图，返回 {taskId}。
/// 模型解析走 ProviderModelResolver.ResolveRequired（providerId + modelId 必须显式；无角色、不猜缺省，AGENTS.md §18）；
/// 画幅/档位/参考图按 ImageGenerateRequest 原样下发，各 provider 内部按自身 capabilities 换算尺寸。
/// 生成完成后的版本落地（合成新版本）是后续工作：本路由只负责提交与 taskId 回执。
/// </summary>
public sealed partial class StudioApp
{
    partial void RegisterGenerateRoutes()
    {
        Router.MapPost("/api/screen/generate", async (req, ct) =>
        {
            var body = ParseBody(req.Body);
            var screenId = StrOfBody(body, "screenId") ?? HttpServer.QueryParam(req.Query, "screenId");
            var prompt = StrOfBody(body, "prompt");
            if (string.IsNullOrWhiteSpace(screenId) || string.IsNullOrWhiteSpace(prompt))
                return JsonError(400, "screenId 和 prompt 必填");
            // 存在性守卫（§18 唯一判定）：查无此界面 = 404。
            var ownerErr = RequireScreen(screenId);
            if (ownerErr != null) return ownerErr;

            var providerId = StrOfBody(body, "providerId");
            var modelId = StrOfBody(body, "modelId");
            var (provider, model, resolveErr) = Config.ResolveRequired(providerId, modelId, "image");
            if (provider == null || model == null)
                return JsonError(400, resolveErr ?? "没有可用的 image 模型");

            // 张数：1..capabilities.maxCandidates（模型声明上限；缺 1 张）。用户拍板，不静默加。
            var count = 1;
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("count", out var cEl) && cEl.ValueKind == JsonValueKind.Number && cEl.TryGetInt32(out var c))
                count = Math.Clamp(c, 1, Math.Max(1, model.Capabilities.MaxCandidates));

            // 参考图：refVariantIds → 资产字节（变体不存在/读不到如实 400，不静默丢参考）。
            var refIds = new List<string>();
            var refBytes = new List<byte[]>();
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("refVariantIds", out var refsEl) && refsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in refsEl.EnumerateArray())
                {
                    var rid = r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                    if (string.IsNullOrWhiteSpace(rid)) continue;
                    byte[]? bytes;
                    try
                    {
                        bytes = Assets.Load(VariantId.Parse(rid!));
                    }
                    catch (Exception ex)
                    {
                        return JsonError(400, $"参考图变体不合法: {rid}（{ex.Message}）");
                    }
                    if (bytes == null)
                        return JsonError(400, $"参考图变体不存在或不可读: {rid}");
                    refIds.Add(rid!);
                    refBytes.Add(bytes);
                }
            }
            if (refIds.Count > 0 && !model.Capabilities.MultiRef && refIds.Count > 1)
                return JsonError(400, $"模型 {model.Id} 未声明 multiRef，只收 1 张参考图（收到 {refIds.Count} 张）");

            // 任务式请求体（与 UiSplit 其它生图提交同一份）：一次性/任务式两条通道由 SubmitImageTaskWithRole 统一分派。
            var request = new ImageTaskRequest
            {
                Prompt = prompt!,
                Refs = refBytes.ToArray(),
                Model = model.Id,
                Aspect = StrOfBody(body, "aspect") ?? "1:1",
                Size = StrOfBody(body, "size") ?? "",
                NumImages = count > 1 ? count : null,
            };
            // 凭据解析唯一入口（与拆图链 / ui_split_generate 同一处 = UiSplitService.SecretFor）：bundle env（.env）。
            // 这里不再写 `?? ResolveSecret(...)`：那等于在路由层又造一条回落后备，两套规则并存必打架（§18）。
            string taskId;
            try
            {
                var secret = SpritePipeline.Core.UiSplit.UiSplitService.SecretFor(provider, Config);
                taskId = Tasks.SubmitImageTaskWithRole(provider, model, SpritePipeline.Core.UiSplit.UiSplitService.GenerateRole,
                    request, screenId!, screenId!, refIds.ToArray(), nodeParameters: null, secret: secret);
            }
            catch (InvalidOperationException ex)
            {
                // 输入可修的问题（如缺 API key）：400 如实说明，不当 500。
                PipeLog.Warn("Api", $"POST /api/screen/generate 被拒 screen={screenId}: {ex.Message}");
                return JsonError(400, ex.Message);
            }
            PipeLog.Info("Api", $"POST /api/screen/generate screen={screenId} task={taskId} model={provider.ProviderId}/{model.Id} refs={refIds.Count} count={count}");
            return Json(200, new { ok = true, taskId, providerId = provider.ProviderId, modelId = model.Id });
        });
    }
}
