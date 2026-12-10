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
/// 工程文件路由（下载 / 导入）。业务全在 <see cref="ProjectFileService"/>，这里只做参数解析与 HTTP 出口；
/// 上传/下载口径照 /api/screen/import 与 /api/asset：请求体 octet-stream + X-File-Name，响应 zip 字节 + Content-Disposition。
/// </summary>
public sealed partial class StudioApp
{
    /// <summary>工程文件服务（惰性单例：依赖草稿服务，草稿服务由 UiSplitRuntime 单点装配）。</summary>
    ProjectFileService? _projectFiles;
    DemoProjectService? _demoProjects;

    ProjectFileService ProjectFiles()
    {
        if (_projectFiles != null) return _projectFiles;
        UiSplitRuntime.Ensure(this);
        var drafts = UiSplitRuntime.DraftService(this);
        _projectFiles = new ProjectFileService(_db, _assets, drafts, _tasks);
        return _projectFiles;
    }

    DemoProjectService DemoProjects()
        => _demoProjects ??= new DemoProjectService(_options.Root, _db, ProjectFiles());

    partial void RegisterProjectFileRoutes()
    {
        // GET /api/project-file?screenId=&versionKey= — 下载工程 zip（Content-Disposition attachment）。
        Router.MapGet("/api/project-file", (req, _) => Task.FromResult(DownloadProjectFile(req)));

        // POST /api/project-file/import — 上传工程 zip（octet-stream + X-File-Name）。
        Router.MapPost("/api/project-file/import", (req, _) => Task.FromResult(ImportProjectFile(req)));

        // POST /api/demo/load — 加载内置演示项目（克隆全新身份，可编辑/重抠/对话/导出）。
        Router.MapPost("/api/demo/load", (req, _) => Task.FromResult(LoadDemoProject(req)));

        // GET /api/project-file/jobs?screenId=&versionKey= — 当前版本拆 UI 作业原文 + 其引用资产（本地快照只读它）。
        Router.MapGet("/api/project-file/jobs", (req, _) => Task.FromResult(RestoreRoute(req, () =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "screenId");
            var versionKey = HttpServer.QueryParam(req.Query, "versionKey");
            if (string.IsNullOrWhiteSpace(screenId) || string.IsNullOrWhiteSpace(versionKey))
                return JsonError(400, "缺少 screenId / versionKey");
            return new ApiResponse
            {
                Status = 200,
                ContentType = "application/json",
                BodyBytes = ProjectFiles().JobsJson(screenId, versionKey),
            };
        })));

        // 增量恢复（浏览器 IndexedDB → 后端）：check 只读报缺件 → asset/composite 上传缺的字节 → commit 补缺的元数据件。
        Router.MapPost("/api/restore/check", (req, _) => Task.FromResult(RestoreRoute(req,
            () => Json(200, ProjectFiles().Check(req.Body)))));
        Router.MapPost("/api/restore/asset", (req, _) => Task.FromResult(RestoreRoute(req, () =>
        {
            if (req.RawBodyTooLarge) return JsonError(413, "资产超过上传上限");
            var screenId = HttpServer.QueryParam(req.Query, "screenId");
            var reference = HttpServer.QueryParam(req.Query, "ref");
            var sha256 = HttpServer.QueryParam(req.Query, "sha256");
            var kind = HttpServer.QueryParam(req.Query, "kind") ?? "output";
            if (string.IsNullOrWhiteSpace(screenId) || string.IsNullOrWhiteSpace(reference) || string.IsNullOrWhiteSpace(sha256))
                return JsonError(400, "缺少 screenId / ref / sha256");
            if (req.RawBody == null || req.RawBody.Length == 0) return JsonError(400, "缺少资产字节（octet-stream）");
            ProjectFiles().RestoreAssetBytes(screenId, reference, req.RawBody, sha256, kind);
            return Json(200, new { @ref = reference });
        })));
        Router.MapPost("/api/restore/composite", (req, _) => Task.FromResult(RestoreRoute(req, () =>
        {
            if (req.RawBodyTooLarge) return JsonError(413, "代表图超过上传上限");
            var screenId = HttpServer.QueryParam(req.Query, "screenId");
            var sha256 = HttpServer.QueryParam(req.Query, "sha256");
            if (string.IsNullOrWhiteSpace(screenId) || string.IsNullOrWhiteSpace(sha256))
                return JsonError(400, "缺少 screenId / sha256");
            if (req.RawBody == null || req.RawBody.Length == 0) return JsonError(400, "缺少代表图字节（octet-stream）");
            var variantId = ProjectFiles().RestoreCompositeBytes(screenId, req.RawBody, sha256);
            return Json(200, new { variantId });
        })));
        // 会话原文（sessions.json 整份，前端不解析）按界面幂等落库；界面须已由 commit 建好。
        Router.MapPost("/api/restore/sessions", (req, _) => Task.FromResult(RestoreRoute(req, () =>
        {
            if (req.RawBodyTooLarge) return JsonError(413, "会话超过上传上限");
            var screenId = HttpServer.QueryParam(req.Query, "screenId");
            if (string.IsNullOrWhiteSpace(screenId)) return JsonError(400, "缺少 screenId");
            if (req.RawBody == null || req.RawBody.Length == 0) return JsonError(400, "缺少会话字节（octet-stream）");
            var (restored, skipped) = ProjectFiles().RestoreSessions(screenId, req.RawBody);
            return Json(200, new { restored, skipped });
        })));
        Router.MapPost("/api/restore/commit", (req, _) => Task.FromResult(RestoreRoute(req, () =>
        {
            var result = ProjectFiles().Commit(req.Body);
            Publish("screens", result.ScreenId);
            Publish("drafts", result.ScreenId);
            return Json(200, result);
        })));
    }

    /// <summary>增量恢复路由的统一出口：业务调用 + 工程文件拒收按其 HTTP 状态回。</summary>
    static ApiResponse RestoreRoute(ApiRequest req, Func<ApiResponse> handle)
    {
        try
        {
            return handle();
        }
        catch (ProjectFileRefusedException ex)
        {
            return JsonError(ex.Status, ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException)
        {
            PipeLog.Warn("ProjectFile", $"增量恢复被拒: {ex.Message}");
            return JsonError(400, ex.Message);
        }
    }

    ApiResponse DownloadProjectFile(ApiRequest req)
    {
        var screenId = HttpServer.QueryParam(req.Query, "screenId");
        var versionKey = HttpServer.QueryParam(req.Query, "versionKey");
        if (string.IsNullOrWhiteSpace(screenId)) return JsonError(400, "缺少 screenId");
        // versionKey 为空 = 无版本界面的导出（服务端按界面是否有版本裁决，有版本却缺身份照样拒收）。
        var ownerErr = RequireScreen(screenId);
        if (ownerErr != null) return ownerErr;
        try
        {
            var result = ProjectFiles().Export(screenId, versionKey);
            return new ApiResponse
            {
                Status = 200,
                ContentType = "application/zip",
                BodyBytes = result.ZipBytes,
                Headers = new()
                {
                    // 文件名含中文：RFC 5987 的 filename*（UTF-8 百分号编码）+ ASCII 兜底 filename。
                    ["Content-Disposition"] = ContentDispositionOf(result.FileName),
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
            PipeLog.Warn("ProjectFile", $"导出被拒 screen={screenId} version={versionKey}: {ex.Message}");
            return JsonError(400, ex.Message);
        }
    }

    ApiResponse ImportProjectFile(ApiRequest req)
    {
        if (req.RawBodyTooLarge) return JsonError(413, "工程文件超过上传上限");
        if (req.RawBody == null || req.RawBody.Length == 0)
            return JsonError(400, "缺少工程文件字节（Content-Type: application/octet-stream）");
        try
        {
            var result = ProjectFiles().Import(req.RawBody);
            Publish("screens", result.ScreenId);
            Publish("drafts", result.ScreenId);
            return Json(200, result);
        }
        catch (ProjectFileRefusedException ex)
        {
            return JsonError(ex.Status, ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException)
        {
            PipeLog.Warn("ProjectFile", $"导入失败: {ex.Message}");
            return JsonError(400, ex.Message);
        }
    }

    ApiResponse LoadDemoProject(ApiRequest req)
    {
        try
        {
            var res = DemoProjects().Load();
            Publish("screens", res.ScreenId);
            Publish("drafts", res.ScreenId);
            return Json(200, res);
        }
        catch (ProjectFileRefusedException ex)
        {
            return JsonError(ex.Status, ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException or System.IO.IOException)
        {
            PipeLog.Warn("DemoProject", $"加载演示项目失败: {ex.Message}");
            return JsonError(500, $"加载演示项目失败: {ex.Message}");
        }
    }

    /// <summary>
    /// Content-Disposition：ASCII 兜底 filename（非 ASCII 换下划线）+ filename* UTF-8 百分号编码。
    /// </summary>
    static string ContentDispositionOf(string fileName)
    {
        var ascii = new System.Text.StringBuilder(fileName.Length);
        foreach (var c in fileName) ascii.Append(c < 128 ? c : '_');
        return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
    }
}
