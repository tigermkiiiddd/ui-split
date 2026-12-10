using System;
using System.Text.Json;
using System.Threading.Tasks;
using SpritePipeline.Core.Server;
using UiSplitServer.Db;

namespace UiSplitServer;

/// <summary>
/// 界面库路由（screens CRUD），本地单用户版（2026-12-10 拆除登录/租户维度）：无归属维度，
/// screenId 是聚合根。按 id 读/改/删查不到一律 404（与「确实不存在」同一出口）。
/// </summary>
public sealed partial class StudioApp
{
    partial void RegisterScreenRoutes()
    {
        Router.MapGet("/api/screens", (req, _) =>
            Task.FromResult(Json(200, Db.ListScreens())));

        Router.MapPost("/api/screens", (req, _) =>
        {
            var body = ParseBody(req.Body);
            var name = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("name", out var n)
                       && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(name))
                return Task.FromResult(JsonError(400, "缺少 name"));
            return Task.FromResult(Json(200, CreateScreenFor(name!)));
        });

        Router.MapGet("/api/screen", (req, _) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "screenId");
            var err = RequireScreen(screenId);
            if (err != null) return Task.FromResult(err);
            var screen = Db.GetScreen(screenId!);
            if (screen == null) return Task.FromResult(JsonError(404, "screen 不存在"));
            var versions = Db.ListVersions(screenId!);
            return Task.FromResult(Json(200, new { screen, versions }));
        });

        Router.MapPost("/api/screen/rename", (req, _) =>
        {
            var body = ParseBody(req.Body);
            var screenId = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("screenId", out var s)
                ? s.GetString() : null;
            var name = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("name", out var n)
                ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(screenId) || string.IsNullOrWhiteSpace(name))
                return Task.FromResult(JsonError(400, "缺少 screenId 或 name"));
            if (!Db.RenameScreen(screenId!, name!.Trim(), DateTime.UtcNow.ToString("o")))
                return Task.FromResult(JsonError(404, "screen 不存在"));
            Publish("screens", screenId);
            return Task.FromResult(Json(200, new { ok = true }));
        });

        Router.MapPost("/api/screen/layout", (req, _) =>
        {
            var body = ParseBody(req.Body);
            var screenId = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("screenId", out var s)
                ? s.GetString() : null;
            // 唯一形状：强类型 MossLayoutDoc（ScreenLayout.ProblemOf → Read 规范化并自动补齐缺省 id → Serialize 落库）。
            var layout = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("layout", out var l)
                         && l.ValueKind == JsonValueKind.Object ? l.GetRawText() : null;
            if (string.IsNullOrWhiteSpace(screenId) || layout == null)
                return Task.FromResult(JsonError(400, "缺少 screenId 或 layout(JSON 对象)"));
            var problem = SpritePipeline.Core.UiSplit.ScreenLayout.ProblemOf(System.Text.Json.Nodes.JsonNode.Parse(layout));
            if (problem != null)
                return Task.FromResult(JsonError(400, "layout 不是 MOSS 版面结构：" + problem));
            string normalized;
            try
            {
                var doc = SpritePipeline.Core.UiSplit.ScreenLayout.Read(layout);
                normalized = SpritePipeline.Core.UiSplit.ScreenLayout.Serialize(doc);
            }
            catch (InvalidOperationException ex)
            {
                return Task.FromResult(JsonError(400, "layout 不是 MOSS 版面结构：" + ex.Message));
            }
            if (!Db.SetScreenLayout(screenId!, normalized, DateTime.UtcNow.ToString("o")))
                return Task.FromResult(JsonError(404, "screen 不存在"));
            Publish("screens", screenId);
            return Task.FromResult(Json(200, new { ok = true }));
        });

        Router.MapDelete("/api/screen", (req, _) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "screenId");
            if (string.IsNullOrWhiteSpace(screenId) || !Db.DeleteScreen(screenId))
                return Task.FromResult(JsonError(404, "screen 不存在"));
            Publish("screens", screenId);
            return Task.FromResult(Json(200, new { ok = true }));
        });
    }

    /// <summary>新建界面的唯一入口（POST /api/screens 与 agent 的 ui_split_new_screen 共用，§18）。</summary>
    internal StudioDb.ScreenRow CreateScreenFor(string name)
    {
        var screenId = $"scr_{Guid.NewGuid().ToString("N")[..8]}";
        var row = Db.CreateScreen(screenId, name.Trim(), DateTime.UtcNow.ToString("o"));
        Publish("screens", screenId);
        return row;
    }

    /// <summary>
    /// screen 级路由的存在性守卫（§18 唯一判定，所有资产、任务、草稿、拆层、编辑器、生图、工程文件路由共用）：
    /// 缺 screenId = 400；查无此界面 = 404。
    /// </summary>
    internal ApiResponse? RequireScreen(string? screenId)
    {
        if (string.IsNullOrWhiteSpace(screenId))
            return JsonError(400, "缺少 screenId");
        if (Db.GetScreen(screenId) == null)
            return JsonError(404, "screen 不存在");
        return null;
    }
}
