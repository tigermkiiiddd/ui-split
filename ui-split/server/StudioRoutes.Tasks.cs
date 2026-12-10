using System;
using System.Linq;
using System.Threading.Tasks;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Server;
using UiSplitServer.Db;

namespace UiSplitServer;

/// <summary>
/// 任务与资产路由：生成记录查询（含分页）、取消、变体字节直出、providers 脱敏只读清单。
/// 生成类提交不在这批路由里（拆 UI / 草稿链经 UiSplitService 内部提交；普通生图后续需要时另开）。
/// </summary>
public sealed partial class StudioApp
{
    partial void RegisterTaskRoutes()
    {
        // GET /api/tasks?taskId=... — 单任务查询（状态 + 记录）。归属校验按任务记录挂的 screen 走（与列表同一把尺）。
        Router.MapGet("/api/tasks", (req, ct) =>
        {
            var taskId = HttpServer.QueryParam(req.Query, "taskId");
            if (string.IsNullOrEmpty(taskId)) return Task.FromResult(JsonError(400, "taskId required"));
            var task = Tasks.Get(taskId);
            if (task == null) return Task.FromResult(JsonError(404, "not found"));
            // 任务随其 screen 归属：screen 已删 = 任务一并不可达，按「不存在」回 404。
            var ownerErr = RequireScreen(task.Record?.ScreenId);
            if (ownerErr != null) return Task.FromResult(ownerErr);
            return Task.FromResult(Json(200, new
            {
                taskId = task.TaskId,
                status = task.Status.ToString().ToLowerInvariant(),
                error = task.Error,
                record = task.Record,
            }));
        });

        // GET /api/tasks/list?screenId=...&offset=&limit= — 生成记录（持久化履历，新→旧；重启不丢）。
        // 无分页参数 = 全量数组；带 offset/limit = 真分页对象 {items,hasMore}。
        Router.MapGet("/api/tasks/list", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "screenId");
            if (string.IsNullOrEmpty(screenId)) return Task.FromResult(JsonError(400, "screenId required"));
            var ownerErr = RequireScreen(screenId);
            if (ownerErr != null) return Task.FromResult(ownerErr);
            var offsetStr = HttpServer.QueryParam(req.Query, "offset");
            var limitStr = HttpServer.QueryParam(req.Query, "limit");
            if (!string.IsNullOrEmpty(offsetStr) || !string.IsNullOrEmpty(limitStr))
            {
                int.TryParse(offsetStr, out var offset);
                int.TryParse(limitStr, out var limit);
                if (limit <= 0) limit = 50;
                var hasMore = Tasks.List(screenId, offset, limit, out var page);
                return Task.FromResult(Json(200, new { items = page, hasMore, offset, limit }));
            }
            return Task.FromResult(Json(200, Tasks.List(screenId)));
        });

        // GET /api/tasks/active?screenId=... — 只列还在跑的记录（pending/running/downloading，新→旧）。
        // 供外部脚本/agent 查进度：要知道「还剩哪些在跑」不必整份拉 tasks/list 再筛。
        Router.MapGet("/api/tasks/active", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "screenId");
            if (string.IsNullOrEmpty(screenId)) return Task.FromResult(JsonError(400, "screenId required"));
            var ownerErr = RequireScreen(screenId);
            if (ownerErr != null) return Task.FromResult(ownerErr);
            return Task.FromResult(Json(200, Tasks.ListActive(screenId)));
        });

        // POST /api/tasks/cancel?taskId=... — 取消一个在跑的任务（终态落记录）。
        // 归属校验按任务记录挂的 screen 走（与列表同一把尺），别人的任务 = 不存在。
        Router.MapPost("/api/tasks/cancel", (req, ct) =>
        {
            var taskId = HttpServer.QueryParam(req.Query, "taskId");
            if (string.IsNullOrEmpty(taskId)) return Task.FromResult(JsonError(400, "taskId required"));
            var task = Tasks.Get(taskId!);
            if (task == null) return Task.FromResult(JsonError(404, "not found"));
            var ownerErr = RequireScreen(task.Record?.ScreenId);
            if (ownerErr != null) return Task.FromResult(ownerErr);
            var ok = Tasks.Cancel(taskId!);
            PipeLog.Info("Api", $"POST /api/tasks/cancel taskId={taskId} → {(ok ? "已下发取消" : "任务不存在")}");
            return Task.FromResult(Json(200, new { ok }));
        });

        // GET /api/gen?id=<variantId> — 变体字节直出（老形状）：草稿图层文档里持久化的 url 就是这个形态
        //（LayerDraftService.ResourceUrlOf / UiSplitService.GenUrl），必须能出图，否则图层与看图全断。
        // GET /api/asset?variantId= 的兄弟实现归 StudioRoutes.Assets.cs（导入路由一侧），不在这里重复注册。
        Router.MapGet("/api/gen", (req, ct) => ServeVariant(
            HttpServer.QueryParam(req.Query, "id"), req));

        // GET /api/providers — 脱敏只读清单：key 永不出（只有 hasKey 布尔），capabilities 原样下发（声明数据，无秘密）。
        // hasKey = .env 里有对应 keyEnvVar（本地单用户：键只来自运营者自己的 .env）。
        Router.MapGet("/api/providers", (req, ct) =>
        {
            var effectiveDefaults = EffectiveDefaults();
            var view = new
            {
                // 任务角色 → 解析出的模型（同一条解析规则）：前端按它找模型能力，不自己挑（§18）。
                resolvedRoles = Config.ResolvedRolesOf().ToDictionary(
                    kv => kv.Key, kv => new { providerId = kv.Value.ProviderId, modelId = kv.Value.ModelId }),
                providers = Config.Providers.Select(p => new
                {
                    providerId = p.ProviderId,
                    displayName = p.DisplayName,
                    baseUrl = p.BaseUrl,
                    // slbBaseUrl / proxy 原样回显：设置页保存整份回传，缺了会把已配值冲成空（回传即所存）。
                    slbBaseUrl = p.SlbBaseUrl,
                    proxy = p.Proxy,
                    keyEnvVar = p.KeyEnvVar,
                    // key 只暴露「有没有」（.env），值永不下发：
                    hasKey = !string.IsNullOrEmpty(p.KeyEnvVar)
                             && Config.Env.TryGetValue(p.KeyEnvVar, out var v) && !string.IsNullOrEmpty(v),
                    models = p.Models.Select(m => new
                    {
                        id = m.Id,
                        displayName = m.DisplayName,
                        type = m.Type,
                        adapter = m.Adapter,
                        capabilities = m.Capabilities,
                    }),
                }),
                adapters = new
                {
                    image = Providers.ImageAdapters,
                    imageTask = Providers.ImageTaskAdapters,
                    // text adapter（内置拆层 agent / 提示词辅助）；video/audio ui-split 未装配，恒空数组。
                    text = Providers.TextAdapters,
                    video = System.Array.Empty<string>(),
                    audio = System.Array.Empty<string>(),
                },
                // 平台托管声明：**恒 false**（本地单用户版，2026-12-10）——网页访问者就是运营者本人，
                // provider 配置走原仓库形态的写入口（PUT /api/admin/providers / provider-key，热生效）。
                // 声明（这里）与实现（StudioRoutes.Settings.cs 的写路由）必须一致：
                // 不能让界面显示可编辑按钮、点保存才发现被拒。
                configManaged = false,
                // 功能型默认模型：**生效值**（内存覆盖层 > user_prefs.json 基线）。null = 未指定（相关功能报错要求先选，无兜底）。
                defaults = effectiveDefaults == null ? null : new
                {
                    text = effectiveDefaults.Text == null ? null : new
                    {
                        providerId = effectiveDefaults.Text.ProviderId,
                        modelId = effectiveDefaults.Text.ModelId,
                    },
                },
            };
            return Task.FromResult(Json(200, view));
        });

        // GET /api/user-prefs — 生效的默认文本模型（设置页读取；与 PUT 同一份来源）。
        Router.MapGet("/api/user-prefs", (req, ct) =>
        {
            var d = EffectiveDefaults();
            return Task.FromResult(Json(200, new
            {
                defaults = d == null ? null : new
                {
                    text = d.Text == null ? null : new { providerId = d.Text.ProviderId, modelId = d.Text.ModelId },
                },
            }));
        });
    }

    /// <summary>变体字节直出的共用实现（/api/asset 与 /api/gen 别名同一条路，§18）。</summary>
    Task<ApiResponse> ServeVariant(string idStr, ApiRequest req)
    {
        if (string.IsNullOrEmpty(idStr))
            return Task.FromResult(new ApiResponse { Status = 400, BodyText = "variantId required" });
        try
        {
            var id = VariantId.Parse(idStr);
            // 存在性守卫：variantId 首段即 screenId（见 VariantId），screen 已删 = 资产不可达 404。
            // /api/asset 的兄弟实现走同一处判据（StudioRoutes.Assets.cs），两条出图出口一条规则。
            var ownerErr = RequireScreen(id.ScreenId);
            if (ownerErr != null) return Task.FromResult(ownerErr);
            req.Headers.TryGetValue("If-None-Match", out var ifNoneMatch);
            var abs = Assets.PathOf(id);
            if (abs != null)
                return Task.FromResult(new ApiResponse { Status = 200, ContentType = ContentTypeOf(id.Ext), FileBodyPath = abs });
            var bytes = Assets.Load(id);
            if (bytes == null) return Task.FromResult(new ApiResponse { Status = 404, BodyText = "not found" });
            var etag = "\"" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16] + "\"";
            return Task.FromResult(new ApiResponse
            {
                Status = 200,
                ContentType = ContentTypeOf(id.Ext),
                BodyBytes = bytes,
                ETag = etag,
                IfNoneMatch = ifNoneMatch,
                Headers = new() { ["Cache-Control"] = "public, max-age=31536000, immutable" },
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(new ApiResponse { Status = 400, BodyText = ex.Message });
        }
    }

    /// <summary>扩展名 → content-type（ui-split 只产图片；未知扩展按 octet-stream）。</summary>
    static string ContentTypeOf(string ext) => ext.ToLowerInvariant() switch
    {
        "png" => "image/png",
        "jpg" or "jpeg" => "image/jpeg",
        "webp" => "image/webp",
        "gif" => "image/gif",
        _ => "application/octet-stream",
    };
}
