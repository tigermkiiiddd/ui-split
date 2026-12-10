using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using SkiaSharp;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Server;
using UiSplitServer.Db;

namespace UiSplitServer;

/// <summary>
/// 导入与资产直出路由：导入 UI 图（screen 的源版本）、变体字节直出（前端 img/编辑器图层加载）。
/// </summary>
public sealed partial class StudioApp
{
    partial void RegisterImportRoutes()
    {
        // POST /api/screen/import?screenId= — 二进制体（octet-stream）+ X-File-Name 原始文件名。
        // 导入 = 用户自己的内容原样入库（不清洗不改写，§20 只搬运），落成 screen 的源版本并指向它。
        Router.MapPost("/api/screen/import", (req, _) => Task.FromResult(ImportScreen(req)));

        // GET /api/asset?variantId= — 变体字节直出（ETag 协商缓存；素材内容不可变，ETag=variantId）。
        Router.MapGet("/api/asset", (req, ct) => Task.FromResult(ServeAsset(req)));
    }

    private ApiResponse ImportScreen(ApiRequest req)
    {
        var screenId = HttpServer.QueryParam(req.Query, "screenId");
        if (string.IsNullOrWhiteSpace(screenId)) return JsonError(400, "缺少 screenId");
        // 存在性守卫（§18 唯一判定）：查无此界面 = 404。
        var ownerErr = RequireScreen(screenId);
        if (ownerErr != null) return ownerErr;
        if (req.RawBodyTooLarge) return JsonError(413, "图片超过上传上限");
        if (req.RawBody == null || req.RawBody.Length == 0)
            return JsonError(400, "缺少二进制图片体（Content-Type: application/octet-stream）");

        // 文件名只取扩展名判断格式（客户端 URL 编码后放在 X-File-Name，路由不解码到路径）。
        req.Headers.TryGetValue("X-File-Name", out var fileNameRaw);
        var ext = Path.GetExtension(Uri.UnescapeDataString(fileNameRaw ?? "")).ToLowerInvariant() switch
        {
            ".png" => "png",
            ".jpg" or ".jpeg" => "jpg",
            ".webp" => "webp",
            var e => e.TrimStart('.'),
        };
        if (ext.Length == 0) ext = "png";

        // 解码校验 + 取尺寸；不可解码的图拒收（出错处如实报错，§20）。
        // SkiaSharp 对不可解码字节会抛（SKCodec 建不出来 → ArgumentNullException），不是返回 null——
        // 就地收口成「无法解码」400，不把坏体漏成 500。
        SKBitmap? bitmap;
        try
        {
            bitmap = SKBitmap.Decode(req.RawBody);
        }
        catch (Exception)
        {
            bitmap = null; // 不可解码：走下方统一 400
        }
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            return JsonError(400, "图片无法解码（仅支持 PNG/JPEG/WebP）");

        var variant = _assets.Save(
            screenId, contentId: screenId,
            taskId: $"import_{DateTime.UtcNow:yyyyMMddHHmmssfff}",
            variantIndex: 0, req.RawBody, ext);

        // 源版本：layer_doc 为空（纯图版本；草稿 open 时才种图层文档）。
        var versionKey = "v" + DateTime.UtcNow.Ticks.ToString();
        _db.SaveVersion(new StudioDb.VersionRow(
            screenId, versionKey, variant.ToString(), LayerDoc: null, bitmap.Width, bitmap.Height,
            DateTime.UtcNow.ToString("o")));
        _db.SetCurrentVersion(screenId, versionKey, DateTime.UtcNow.ToString("o"));
        Publish("screens", screenId);
        PipeLog.Info("Import", $"screen={screenId} 导入 {bitmap.Width}x{bitmap.Height} {ext} bytes={req.RawBody.Length} variant={variant}");

        return Json(200, new
        {
            screenId,
            versionKey,
            variantId = variant.ToString(),
            width = bitmap.Width,
            height = bitmap.Height,
        });
    }

    private ApiResponse ServeAsset(ApiRequest req)
    {
        var variantId = HttpServer.QueryParam(req.Query, "variantId");
        if (string.IsNullOrWhiteSpace(variantId)) return JsonError(400, "缺少 variantId");
        var row = _db.GetVariant(variantId);
        if (row == null) return JsonError(404, "variant 不存在");
        // 资产随其 screen 归属：screen 已删 = 资产一并不可达，按「不存在」回 404。
        var ownerErr = RequireScreen(row.ScreenId);
        if (ownerErr != null) return ownerErr;
        var abs = Path.Combine(_options.DataRoot, "assets", row.RelPath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(abs))
        {
            PipeLog.Warn("Asset", $"variant 索引存在但文件缺失: {variantId} rel={row.RelPath}");
            return JsonError(404, "asset 文件缺失");
        }
        var contentType = row.Media switch
        {
            "images" => Path.GetExtension(abs).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                _ => "application/octet-stream",
            },
            _ => "application/octet-stream",
        };
        // 变体内容不可变（同 id 永远同字节）：ETag 直接用 variantId，If-None-Match 命中回 304。
        return new ApiResponse
        {
            Status = 200,
            ContentType = contentType,
            FileBodyPath = abs,
            ETag = variantId,
            IfNoneMatch = req.Headers.TryGetValue("If-None-Match", out var inm) ? inm : null,
        };
    }
}
