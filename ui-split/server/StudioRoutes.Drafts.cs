using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using SpritePipeline.Core.Canvases;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Media;
using SpritePipeline.Core.Server;

namespace UiSplitServer;

/// <summary>
/// 版本草稿路由（施工方案 §3.2）。业务全在 <see cref="LayerDraftService"/>，这里只做参数解析与 HTTP 出口。
/// 键参数统一走 query：screenId / versionKey；写操作的载荷走 body。
/// 丢弃草稿的唯一入口是 UiSplitService.DiscardDraft（挂在草稿上的拆 UI 作业同时作废）；
/// 「保存」走 <see cref="ScreenVersionSaver"/>（与收工/停止同一实现，§18）。
/// </summary>
public sealed partial class StudioApp
{
    partial void RegisterDraftRoutes()
    {
        var drafts = () => UiSplitRuntime.DraftService(this);

        ApiResponse DraftResultResponse(LayerDraftResult result)
        {
            var svc = drafts();
            return result.Outcome switch
            {
                LayerDraftOutcome.Ok => Json(200, new { changed = true, draft = ToDraftDto(svc, result.Draft!) }),
                LayerDraftOutcome.NoChange => Json(200, new { changed = false, draft = ToDraftDto(svc, result.Draft!) }),
                LayerDraftOutcome.Conflict => JsonError(409, "草稿版本冲突，请重取后重试"),
                _ => JsonError(404, "该版本没有草稿"),
            };
        }

        bool TryReadDraftKey(ApiRequest req, out LayerDraftKey? key, out string? error)
        {
            var screenId = HttpServer.QueryParam(req.Query, "screenId");
            var versionKey = HttpServer.QueryParam(req.Query, "versionKey");
            if (string.IsNullOrWhiteSpace(screenId)) { key = null; error = "screenId required"; return false; }
            if (string.IsNullOrWhiteSpace(versionKey)) { key = null; error = "versionKey required（版本身份，见 screen 的 versions）"; return false; }
            key = new LayerDraftKey(screenId, versionKey);
            error = null;
            return true;
        }

        /// <summary>
        /// 草稿键 + 存在性一趟读完：参数缺失 → 400，查无此界面 → 404。
        /// 草稿键的 screen 是聚合根，草稿/像素块/作业全都随它归属，所以只在这一处判。
        /// </summary>
        ApiResponse? DraftKeyGuard(ApiRequest req, LayerDraftKey key)
            => RequireScreen(key.ScreenId);

        ApiResponse? DraftKeyReadGuard(ApiRequest req, LayerDraftKey key)
            => RequireScreen(key.ScreenId);

        Router.MapGet("/api/layer-draft", (req, ct) =>
        {
            var svc = drafts();
            if (!TryReadDraftKey(req, out var key, out var err)) return Task.FromResult(JsonError(400, err!));
            if (DraftKeyReadGuard(req, key!) is { } guardErr) return Task.FromResult(guardErr);
            try
            {
                var draft = svc.Get(key!);
                // 会话状态与草稿同次返回（原样 JSON，不是字符串套壳）；没有草稿则 session 为 null。
                var sessionText = draft == null ? null : svc.GetSession(key!);
                using var sessionDoc = sessionText == null ? null : JsonDocument.Parse(sessionText);
                return Task.FromResult(Json(200, new
                {
                    draft = draft == null ? null : ToDraftDto(svc, draft),
                    session = sessionDoc?.RootElement.Clone(),
                }));
            }
            catch (ArgumentException ex)
            {
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        Router.MapPost("/api/layer-draft/open", (req, ct) =>
        {
            var svc = drafts();
            if (!TryReadDraftKey(req, out var key, out var err)) return Task.FromResult(JsonError(400, err!));
            if (DraftKeyReadGuard(req, key!) is { } guardErr) return Task.FromResult(guardErr);
            try
            {
                // 种子由后端按该版本条目的 layerDoc 取（图层属于版本），请求体不再承载文档。
                var draft = svc.Open(key!);
                return Task.FromResult(Json(200, new { draft = ToDraftDto(svc, draft) }));
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                return Task.FromResult(JsonError(400, ex.Message));
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Warn("LayerDraft", $"open failed: {ex.Message}");
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        Router.MapPost("/api/layer-draft/step", (req, ct) =>
        {
            var svc = drafts();
            if (!TryReadDraftKey(req, out var key, out var err)) return Task.FromResult(JsonError(400, err!));
            if (DraftKeyGuard(req, key!) is { } guardErr) return Task.FromResult(guardErr);
            try
            {
                var body = ParseBody(req.Body);
                if (body.ValueKind != JsonValueKind.Object) throw new ArgumentException("body required");
                if (!body.TryGetProperty("docAfter", out var docEl) || docEl.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("docAfter 必须是图层文档 JSON 对象");
                long expectedRevision = body.TryGetProperty("expectedRevision", out var revEl) && revEl.ValueKind == JsonValueKind.Number
                    ? revEl.GetInt64() : 0;
                var result = svc.PushStep(key!, expectedRevision, StrOf(body, "actor") ?? "", StrOf(body, "label") ?? "", docEl.GetRawText());
                return Task.FromResult(DraftResultResponse(result));
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        // 会话状态（参考线、参考图叠图等）：不进操作栈、不改 revision。body = { session: <JSON> | null }。
        Router.MapPost("/api/layer-draft/session", (req, ct) =>
        {
            var svc = drafts();
            if (!TryReadDraftKey(req, out var key, out var err)) return Task.FromResult(JsonError(400, err!));
            if (DraftKeyGuard(req, key!) is { } guardErr) return Task.FromResult(guardErr);
            try
            {
                var body = ParseBody(req.Body);
                if (body.ValueKind != JsonValueKind.Object) throw new ArgumentException("body required");
                var text = !body.TryGetProperty("session", out var ses) || ses.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                    ? null
                    : ses.GetRawText();
                return Task.FromResult(svc.SetSession(key!, text)
                    ? Json(200, new { ok = true })
                    : JsonError(404, "该版本没有草稿"));
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        Router.MapPost("/api/layer-draft/undo", (req, ct) => Task.FromResult(MoveResponse(req, undo: true)));
        Router.MapPost("/api/layer-draft/redo", (req, ct) => Task.FromResult(MoveResponse(req, undo: false)));

        // 视图标记（显隐 / 锁定 / 蒙版开关）：无损操作，不进操作栈。body = { layers: { "<layerId>": { visible?, locked?, maskDisabled? } } }
        Router.MapPost("/api/layer-draft/view", (req, ct) =>
        {
            var svc = drafts();
            if (!TryReadDraftKey(req, out var key, out var err)) return Task.FromResult(JsonError(400, err!));
            if (DraftKeyGuard(req, key!) is { } guardErr) return Task.FromResult(guardErr);
            try
            {
                var body = ParseBody(req.Body);
                if (body.ValueKind != JsonValueKind.Object) throw new ArgumentException("body required");
                if (!body.TryGetProperty("layers", out var layersEl) || layersEl.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("layers 为空（至少给一个图层的显隐/锁定/蒙版开关）");
                if (!layersEl.EnumerateObject().Any())
                    throw new ArgumentException("layers 为空（至少给一个图层的显隐/锁定/蒙版开关）");
                var patch = new Dictionary<string, LayerDocOps.ViewFlagsPatch>(StringComparer.Ordinal);
                foreach (var kv in layersEl.EnumerateObject())
                {
                    bool? visible = kv.Value.TryGetProperty("visible", out var vi) && vi.ValueKind is JsonValueKind.True or JsonValueKind.False ? vi.GetBoolean() : null;
                    bool? locked = kv.Value.TryGetProperty("locked", out var lo) && lo.ValueKind is JsonValueKind.True or JsonValueKind.False ? lo.GetBoolean() : null;
                    bool? maskDisabled = kv.Value.TryGetProperty("maskDisabled", out var ma) && ma.ValueKind is JsonValueKind.True or JsonValueKind.False ? ma.GetBoolean() : null;
                    patch[kv.Name] = new LayerDocOps.ViewFlagsPatch(visible, locked, maskDisabled);
                }
                var result = svc.SetViewFlags(key!, patch);
                return Task.FromResult(DraftResultResponse(result));
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException)
            {
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        // POST /api/layer-draft/blob  body {pngBase64} — 写一个草稿像素块（内容寻址，同字节同 hash）。
        Router.MapPost("/api/layer-draft/blob", (req, ct) =>
        {
            var svc = drafts();
            var screenId = HttpServer.QueryParam(req.Query, "screenId");
            if (RequireScreen(screenId) is { } blobPutErr) return Task.FromResult(blobPutErr);
            try
            {
                var body = ParseBody(req.Body);
                var pngBase64 = StrOf(body, "pngBase64");
                if (string.IsNullOrEmpty(pngBase64)) throw new ArgumentException("pngBase64 required");
                var bytes = Convert.FromBase64String(pngBase64);
                var hash = svc.PutBlob(screenId, bytes);
                return Task.FromResult(Json(200, new { hash, @ref = LayerDraftService.BlobRefPrefix + hash }));
            }
            catch (FormatException)
            {
                return Task.FromResult(JsonError(400, "pngBase64 不是合法 base64"));
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                return Task.FromResult(JsonError(400, ex.Message));
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Warn("LayerDraft", $"blob put failed: {ex.Message}");
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        Router.MapGet("/api/layer-draft/blob", (req, ct) =>
        {
            var svc = drafts();
            var screenId = HttpServer.QueryParam(req.Query, "screenId");
            var hash = HttpServer.QueryParam(req.Query, "hash");
            if (RequireScreen(screenId) is { } blobGetErr) return Task.FromResult(blobGetErr);
            try
            {
                var bytes = svc.GetBlob(screenId, hash);
                if (bytes == null) return Task.FromResult(JsonError(404, "草稿像素块不存在"));
                return Task.FromResult(new ApiResponse { Status = 200, ContentType = "image/png", BodyBytes = bytes });
            }
            catch (ArgumentException ex)
            {
                return Task.FromResult(JsonError(400, ex.Message));
            }
            catch (InvalidOperationException ex)
            {
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        // POST /api/layer-draft/save?screenId=&versionKey=  body {compositePngBase64?} — 保存草稿为新版本。
        // 与拆 UI 收工/停止（UiSplitService.CommitDraft）同一实现 ScreenVersionSaver（§18）；NoChange 不报错。
        Router.MapPost("/api/layer-draft/save", (req, ct) =>
        {
            if (!TryReadDraftKey(req, out var key, out var err)) return Task.FromResult(JsonError(400, err!));
            if (DraftKeyGuard(req, key!) is { } guardErr) return Task.FromResult(guardErr);
            UiSplitRuntime.Ensure(this);
            var saver = UiSplitRuntime.Saver(this);
            return Task.Run(() =>
            {
                try
                {
                    var body = ParseBody(req.Body);
                    byte[]? compositePng = null;
                    var png = StrOf(body, "compositePngBase64");
                    if (!string.IsNullOrEmpty(png)) compositePng = Convert.FromBase64String(png);
                    var result = saver.Save(key!.ScreenId, key.VersionKey, compositePng);
                    return result.NoChange
                        ? Json(200, new { noChange = true })
                        : Json(200, new
                        {
                            noChange = false,
                            versionKey = result.VersionKey,
                            variantId = result.VariantId,
                            registeredLayers = result.RegisteredLayers,
                            reusedLayers = result.ReusedLayers,
                            newFiles = result.NewFiles,
                            draftDeleted = result.DraftDeleted,
                            // 草稿文档原文（doc 是 JSON 字符串时前端不便用）不发——前端按新版本重开草稿回源。
                        });
                }
                catch (ScreenVersionSaveException ex)
                {
                    return Json(ex.Status, new { error = ex.Message });
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JsonException)
                {
                    PipeLog.Warn("VersionSave", $"save 被拒 screen={key!.ScreenId} version={key.VersionKey}: {ex.Message}");
                    return JsonError(400, ex.Message);
                }
            });
        });

        Router.MapDelete("/api/layer-draft", (req, ct) =>
        {
            if (!TryReadDraftKey(req, out var key, out var err)) return Task.FromResult(JsonError(400, err!));
            if (DraftKeyGuard(req, key!) is { } guardErr) return Task.FromResult(guardErr);
            try
            {
                var deleted = UiSplitRuntime.Service(this).DiscardDraft(
                    key!.ScreenId, key, ActorOf(req, "user"), "用户在编辑器丢弃草稿");
                return Task.FromResult(Json(200, new { deleted }));
            }
            catch (ArgumentException ex)
            {
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });
    }

    ApiResponse MoveResponse(ApiRequest req, bool undo)
    {
        if (!TryReadDraftKeyStatic(req, out var key, out var err)) return JsonError(400, err!);
        if (RequireScreen(key!.ScreenId) is { } guardErr) return guardErr;
        try
        {
            var svc = UiSplitRuntime.DraftService(this);
            var result = undo ? svc.Undo(key!) : svc.Redo(key!);
            return result.Outcome switch
            {
                LayerDraftOutcome.Ok => Json(200, new { changed = true, draft = ToDraftDto(svc, result.Draft!) }),
                LayerDraftOutcome.NoChange => Json(200, new { changed = false, draft = ToDraftDto(svc, result.Draft!) }),
                LayerDraftOutcome.Conflict => JsonError(409, "草稿版本冲突，请重取后重试"),
                _ => JsonError(404, "该版本没有草稿"),
            };
        }
        catch (ArgumentException ex)
        {
            return JsonError(400, ex.Message);
        }
    }

    static bool TryReadDraftKeyStatic(ApiRequest req, out LayerDraftKey? key, out string? error)
    {
        var screenId = HttpServer.QueryParam(req.Query, "screenId");
        var versionKey = HttpServer.QueryParam(req.Query, "versionKey");
        if (string.IsNullOrWhiteSpace(screenId)) { key = null; error = "screenId required"; return false; }
        if (string.IsNullOrWhiteSpace(versionKey)) { key = null; error = "versionKey required（版本身份，见 screen 的 versions）"; return false; }
        key = new LayerDraftKey(screenId, versionKey);
        error = null;
        return true;
    }

    /// <summary>
    /// 草稿对外 DTO：doc 以原始 JSON 对象下发（不是转义字符串），前端直接用。
    /// 撤销历史只下发步数 stepCount，不下发步内容（每步带整份 docBefore/docAfter，海量步会撑爆响应）。
    /// hasChanges 来自 <see cref="LayerDraftService.HasChanges"/>（唯一判定，这里不另写）。
    /// </summary>
    static object ToDraftDto(LayerDraftService svc, LayerDraft d) => new
    {
        screenId = d.Key.ScreenId,
        versionKey = d.Key.VersionKey,
        revision = d.Revision,
        cursor = d.Cursor,
        updatedAt = d.UpdatedAt,
        doc = JsonSerializer.Deserialize<JsonElement>(d.Doc),
        stepCount = d.Steps.Count,
        hasChanges = svc.HasChanges(d),
    };
}
