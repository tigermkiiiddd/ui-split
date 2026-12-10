using System;
using System.Text.Json;
using System.Threading.Tasks;
using SpritePipeline.Core.Canvases;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Project;
using SpritePipeline.Core.Server;
using UiSplitServer.Db;

namespace UiSplitServer;

/// <summary>
/// 素材包路由（导出给游戏工程用）。业务全在 <see cref="AssetPackageService"/>，这里只做参数解析与 HTTP 出口。
///
/// 两种形态（同一打包实现）：
/// - <c>GET /api/screen/export-package?screenId=&amp;versionKey=</c> — 只出 PNG + index.json；
/// - <c>POST /api/screen/export-package?screenId=&amp;versionKey=</c> + octet-stream 体 + <c>X-File-Name</c> —
///   前端 ag-psd 生成的 PSD 随请求上传，一并进包（PSD 在浏览器里生成的原因见 AssetPackageService 类注释）。
/// 下载口径同 /api/project-file：zip 字节 + Content-Disposition filename*。
/// </summary>
public sealed partial class StudioApp
{
    AssetPackageService? _assetPackages;

    AssetPackageService AssetPackages()
    {
        if (_assetPackages != null) return _assetPackages;
        UiSplitRuntime.Ensure(this);
        _assetPackages = new AssetPackageService(_db, UiSplitRuntime.DraftService(this));
        return _assetPackages;
    }

    partial void RegisterAssetPackageRoutes()
    {
        Router.MapGet("/api/screen/export-package", (req, _) => Task.FromResult(ExportPackage(req, psdBody: null)));
        Router.MapPost("/api/screen/export-package", (req, _) => Task.FromResult(ExportPackage(req, psdBody: req)));
    }

    ApiResponse ExportPackage(ApiRequest req, ApiRequest? psdBody)
    {
        var screenId = HttpServer.QueryParam(req.Query, "screenId");
        var versionKey = HttpServer.QueryParam(req.Query, "versionKey");
        if (string.IsNullOrWhiteSpace(screenId)) return JsonError(400, "缺少 screenId");
        if (string.IsNullOrWhiteSpace(versionKey)) return JsonError(400, "缺少 versionKey（版本身份，见 screen 的 versions）");
        var ownerErr = RequireScreen(screenId);
        if (ownerErr != null) return ownerErr;

        byte[]? psd = null;
        string? psdName = null;
        if (psdBody != null)
        {
            if (psdBody.RawBodyTooLarge) return JsonError(413, "PSD 超过上传上限");
            psd = psdBody.RawBody is { Length: > 0 } raw ? raw : null;
            if (psdBody.Headers.TryGetValue("X-File-Name", out var encoded) && !string.IsNullOrWhiteSpace(encoded))
                psdName = Uri.UnescapeDataString(encoded);
        }

        try
        {
            var result = AssetPackages().Export(screenId, versionKey, psd, psdName);
            return new ApiResponse
            {
                Status = 200,
                ContentType = "application/zip",
                BodyBytes = result.ZipBytes,
                Headers = new()
                {
                    ["Content-Disposition"] = ContentDispositionOf(result.FileName),
                    ["X-Package-Layers"] = result.LayerCount.ToString(),
                    ["X-Package-Pngs"] = result.PngCount.ToString(),
                    ["X-Package-Has-Psd"] = result.HasPsd ? "1" : "0",
                },
            };
        }
        catch (ProjectFileRefusedException ex)
        {
            return JsonError(ex.Status, ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        {
            return JsonError(400, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            PipeLog.Warn("AssetPackage", $"导出被拒 screen={screenId} version={versionKey}: {ex.Message}");
            return JsonError(400, ex.Message);
        }
    }
}
