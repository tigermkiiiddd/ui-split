using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using SpritePipeline.Core.Canvases;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Server;
using SpritePipeline.Core.UiSplit;
using UiSplitServer.Db;

namespace UiSplitServer;

/// <summary>
/// 拆链与草稿链的进程内装配（懒、单点）。StudioApp 的 ctor 只装配生成链（providers/tasks/assets），
/// 拆 UI 与草稿在第一次用到时装一次——草稿服务、版本保存器、拆 UI 服务彼此引用
/// （草稿写入观察者 ↔ 拆 UI 服务），必须单点成环装配。此后全部消费方经这里的实例走（§18 同一实现）。
///
/// **按 StudioApp 实例装配**：生产一个进程只有一个 StudioApp，口径与进程单例完全等价；
/// 测试里每个用例各起一个 app（各连自己的临时库），按 app 缓存才不会让后一个用例拿到前一个的库连接
/// （进程级 static 单例踩过：并发/串行的用例都读错库）。拆层作业与草稿的服务都持有 app 的 Db/Assets，
/// 必须与 app 同寿命。
/// </summary>
internal static class UiSplitRuntime
{
    sealed class Bound
    {
        public LayerDraftHistory History { get; } = new();
        public LayerDraftService Drafts { get; init; } = null!;
        public ScreenVersionSaver Saver { get; init; } = null!;
        public UiSplitService UiSplit { get; init; } = null!;
    }

    static readonly object Gate = new();
    static StudioApp? _app;
    static Bound? _bound;

    /// <summary>首次调用装配（幂等；换 app 实例则重新装配）。notifier 的 TaskSettled 订阅随构造挂上，只挂一次。</summary>
    public static void Ensure(StudioApp app)
    {
        lock (Gate)
        {
            if (ReferenceEquals(_app, app) && _bound != null) return;
            var history = new LayerDraftHistory();
            var drafts = new LayerDraftService(app.Db, history, app.Events,
                app.Assets.ResolveRootAbs(), app.Assets,
                new LayerDraftWriteRelay(() => _bound?.UiSplit));
            var saver = new ScreenVersionSaver(app.Db, drafts, app.Assets);
            var root = app.AppOptions.Root;
            var uiSplit = new UiSplitService(app.Db, app.Assets, app.Tasks, app.Config, app.Events,
                drafts, saver, viewMaxEdge: 2048,
                cropRestoreSource: () => UiSplitService.ReadRemoveSplitCropRestore(root, app.Config),
                fontRoot: root);
            // 任务终态联动（构造即订阅 TaskSettled；实例只为订阅而活，交给事件委托持有）。
            _ = new UiSplitTaskSettledNotifier(app.Tasks, app.Db, app.Events, () => _bound?.UiSplit);
            _bound = new Bound { Drafts = drafts, Saver = saver, UiSplit = uiSplit };
            _app = app;
            PipeLog.Info("UiSplit", "拆 UI / 草稿链装配完成（screen 身份，单点）");
        }
    }

    /// <summary>HTTP 路由里的服务取用：未装配（不可能，路由注册前必 Ensure）时抛错而非 null 静默。</summary>
    public static UiSplitService Service(StudioApp app)
    {
        Ensure(app);
        return _bound!.UiSplit;
    }

    public static LayerDraftService DraftService(StudioApp app)
    {
        Ensure(app);
        return _bound!.Drafts;
    }

    public static ScreenVersionSaver Saver(StudioApp app)
    {
        Ensure(app);
        return _bound!.Saver;
    }
}

public sealed partial class StudioApp
{
    /// <summary>
    /// 拆 UI 作业的 HTTP 面：前端面板的查询/审批/手操作 + agent 写工具的 HTTP 形态（ui_split_* 工具语义原样转 HTTP）。
    /// 人手路径 actor=user 不受「先看图」限制；agent 路径 actor 缺省 agent:builtin，强验证（采用前先看过）照常生效。
    /// 前端收到 SSE scope=uisplit 后失效回源拉这些路由（不轮询）。
    /// </summary>
    partial void RegisterUiSplitRoutes()
    {
        var svc = () => UiSplitRuntime.Service(this);

        // GET /api/ui-split/jobs?screenId= — 列作业（元信息）。
        Router.MapGet("/api/ui-split/jobs", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "screenId");
            if (string.IsNullOrEmpty(screenId))
                return Task.FromResult(JsonError(400, "screenId required"));
            if (RequireScreen(screenId) is { } jobsErr) return Task.FromResult(jobsErr);
            var list = svc().ListJobs(screenId);
            return Task.FromResult(Json(200, new
            {
                ok = true,
                jobs = list.Select(j => new
                {
                    jobId = j.JobId,
                    // 作业所在的 screen 版本：整 screen 列表下，卡片据此只认自己当前版本上的作业。
                    versionKey = j.VersionKey,
                    status = j.Status,
                    stage = svc().StageOf(j.ToJob()),
                    revision = j.Revision,
                    updatedAt = j.UpdatedAt,
                }),
            }));
        });

        // GET /api/ui-split/job?jobId=（&screenId= 可选）— 单作业完整查询（进度计数 + 元素真实状态 + 被谁挡着）。
        Router.MapGet("/api/ui-split/job", (req, ct) =>
        {
            var jobId = HttpServer.QueryParam(req.Query, "jobId");
            if (string.IsNullOrEmpty(jobId))
                return Task.FromResult(JsonError(400, "jobId required"));
            var (snap, snapErr) = ResolveJobForRequest(req, jobId, readOnly: true);
            if (snapErr != null) return Task.FromResult(snapErr);
            return Task.FromResult(Json(200, new { ok = true, job = svc().StatusPayload(snap!) }));
        });

        // GET /api/ui-split/rebuildPlan?jobId=&elementId= — 智能重建计划（只读）：重抠已采用元素时，
        // 它上方压着的已采用元素（移除链，按执行顺序）；空 = 不是智能重建（普通抠图）。
        Router.MapGet("/api/ui-split/rebuildPlan", (req, ct) =>
        {
            var jobId = HttpServer.QueryParam(req.Query, "jobId");
            var elementId = HttpServer.QueryParam(req.Query, "elementId");
            if (string.IsNullOrEmpty(jobId) || string.IsNullOrEmpty(elementId))
                return Task.FromResult(JsonError(400, "jobId and elementId required"));
            var (snap, resolveErr) = ResolveJobForRequest(req, jobId, readOnly: true);
            if (resolveErr != null) return Task.FromResult(resolveErr);
            try
            {
                var chain = svc().RebuildPlan(snap!, elementId);
                return Task.FromResult(Json(200, new
                {
                    ok = true, jobId, elementId,
                    chain = chain.Select(k => new { elementId = k.Id, name = k.Name, z = k.Z }).ToList(),
                }));
            }
            catch (InvalidOperationException ex)
            {
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        // POST /api/ui-split/stop?jobId=（&actor=，缺省 user）— 停止作业（保存草稿为新版本，作业标 stopped）。
        // 与 agent 的 ui_split_finish 同一条保存路径（ScreenVersionSaver）：两者都落版本，老规矩不变。
        Router.MapPost("/api/ui-split/stop", (req, ct) => PostWithSnap(req, snap =>
        {
            var result = svc().Stop(snap, ActorOf(req, "user"));
            return Json(200, new { ok = true, jobId = result.Job.JobId, status = result.Job.Status });
        }));

        // POST /api/ui-split/apply?jobId=&elementId=&seq= — 用户在「待审」里批准一次抠图结果
        //（与 agent 的 ui_split_apply 走同一个 Apply，规则唯一 §18；人手 actor 不受「先看图」限制）。
        Router.MapPost("/api/ui-split/apply", (req, ct) => PostReview(req, approve: true));

        // POST /api/ui-split/applyTask?jobId=&taskId= — 作业级底图修补尝试（jobAttempts）的采纳：整块换底图。
        Router.MapPost("/api/ui-split/applyTask", (req, ct) => ApplyTaskRoute(req));

        // POST /api/ui-split/reject?jobId=&elementId=&seq= — 用户驳回一次抠图结果（元素回到待做，等重抠）。
        Router.MapPost("/api/ui-split/reject", (req, ct) => PostReview(req, approve: false));

        // POST /api/ui-split/moveBox?jobId=&elementId=&x=&y=&w=&h= — 用户拖动 / 缩放元素框（新矩形，原图像素）。
        Router.MapPost("/api/ui-split/moveBox", (req, ct) =>
        {
            var jobId = HttpServer.QueryParam(req.Query, "jobId");
            var elementId = HttpServer.QueryParam(req.Query, "elementId");
            if (string.IsNullOrEmpty(jobId) || string.IsNullOrEmpty(elementId)
                || !int.TryParse(HttpServer.QueryParam(req.Query, "x"), out var x)
                || !int.TryParse(HttpServer.QueryParam(req.Query, "y"), out var y)
                || !int.TryParse(HttpServer.QueryParam(req.Query, "w"), out var w)
                || !int.TryParse(HttpServer.QueryParam(req.Query, "h"), out var h))
                return Task.FromResult(JsonError(400, "jobId, elementId, x, y, w and h required"));
            var (snap, moveErr) = ResolveJobForRequest(req, jobId);
            if (moveErr != null) return Task.FromResult(moveErr);
            try
            {
                svc().MoveBox(snap!, elementId, x, y, w, h, ActorOf(req, "user"));
                return Task.FromResult(Json(200, new { ok = true, jobId, elementId }));
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Warn("UiSplit", $"moveBox 被拒 job={jobId} element={elementId}: {ex.Message}");
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        // POST /api/ui-split/extract?jobId=&elementId=  body {prompt, removePrompt?, rebuildRemovals?:[{elementId,removePrompt?}]}
        // 用户手动对一个元素触发抠图（含重抠）。与 agent 的 ui_split_extract 走同一个 Extract（规则唯一 §18）。
        // 提示词只在 body 里（长文本与中文不进 URL）；移除提示词可空 = 纯移除。
        Router.MapPost("/api/ui-split/extract", (req, ct) => PostWithSnap(req, snap =>
        {
            var elementId = HttpServer.QueryParam(req.Query, "elementId");
            if (string.IsNullOrEmpty(elementId))
                return JsonError(400, "elementId required");
            var body = ParseBody(req.Body);
            var items = new[] { new UiSplitService.ExtractItem(elementId,
                StrOf(body, "prompt"), StrOf(body, "removePrompt")) };
            IReadOnlyList<UiSplitService.RebuildRemoval>? removals = null;
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("rebuildRemovals", out var rrEl) && rrEl.ValueKind == JsonValueKind.Array)
            {
                var list = new List<UiSplitService.RebuildRemoval>();
                foreach (var r in rrEl.EnumerateArray())
                    list.Add(new UiSplitService.RebuildRemoval(StrOf(r, "elementId") ?? "", StrOf(r, "removePrompt")));
                removals = list;
            }
            // 外扩倍数可省略（能力不支持或沿用模板默认）；区间校验在 Extract 内（与 agent 同一判定）。
            var subs = svc().Extract(snap, items, ActorOf(req, "user"),
                NumOf(body, "removeCropExpand"), NumOf(body, "cutoutCropExpand"), rebuildRemovals: removals);
            var sub = subs[0];
            return Json(200, new
            {
                ok = true, jobId = snap.Job.JobId, elementId, taskId = sub.TaskId, warning = sub.ErasureNote,
                // 智能重建已开始：taskId 是移除链第一步；x 的抠图由任务终态推进自动提交（进度看元素状态）。
                rebuildId = sub.RebuildId, rebuildSteps = sub.RebuildSteps,
            });
        }));

        // POST /api/ui-split/extractBatch?jobId=  body {items:[{elementId, prompt, removePrompt?}]}
        // 用户一键批量抠图：按层级从顶往下逐个元素调 Extract（规则与单个提交、agent 完全一致），
        // 每个元素独立判定，互不连累。返回 results:[{elementId, ok, taskId?, error?}]。
        Router.MapPost("/api/ui-split/extractBatch", (req, ct) => PostWithSnap(req, snap =>
        {
            var jobId = snap.Job.JobId;
            var body = ParseBody(req.Body);
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
                return JsonError(400, "items 必填（至少一个元素）");
            var items = new List<(string? ElementId, string? Prompt, string? RemovePrompt)>();
            foreach (var item in itemsEl.EnumerateArray())
                items.Add((StrOf(item, "elementId"), StrOf(item, "prompt"), StrOf(item, "removePrompt")));
            if (items.Count == 0)
                return JsonError(400, "items 必填（至少一个元素）");
            // 层级高的先提交（从顶往下）；元素不存在的排最后，由 Extract 报「元素不存在」。
            var zOf = snap.Job.Elements.ToDictionary(e => e.Id, e => e.Z);
            var ordered = items.OrderByDescending(i => zOf.TryGetValue(i.ElementId ?? "", out var z) ? z : int.MinValue).ToList();
            var results = new List<object>();
            foreach (var item in ordered)
            {
                try
                {
                    // 每个元素重取最新快照：前一个元素的尝试已落库。
                    var current = svc().Resolve(snap.Job.ScreenId, jobId);
                    var sub = svc().Extract(current,
                        new[] { new UiSplitService.ExtractItem(item.ElementId ?? "", item.Prompt, item.RemovePrompt) },
                        ActorOf(req, "user")).Single();
                    results.Add(new { elementId = item.ElementId, ok = true, taskId = sub.TaskId, warning = sub.ErasureNote });
                }
                catch (InvalidOperationException ex)
                {
                    PipeLog.Warn("UiSplit", $"extractBatch 元素被拒 job={jobId} element={item.ElementId}: {ex.Message}");
                    results.Add(new { elementId = item.ElementId, ok = false, error = ex.Message });
                }
            }
            return Json(200, new { ok = true, jobId, results });
        }));

        // ───── agent 写工具的 HTTP 形态（AgentTools.UiSplit 工具语义原样转 HTTP；actor 缺省 agent:builtin）─────

        // POST /api/ui-split/canvasSize  body {screenId, width, height, anchor?}
        // ui_split_canvas_size：改画布尺寸（宽高必须是 16 的倍数，非法即拒并回上下两个最近合法值）。
        Router.MapPost("/api/ui-split/canvasSize", (req, ct) =>
        {
            var body = ParseBody(req.Body);
            var screenId = StrOf(body, "screenId") ?? HttpServer.QueryParam(req.Query, "screenId");
            if (string.IsNullOrWhiteSpace(screenId))
                return Task.FromResult(JsonError(400, "screenId required"));
            if (RequireScreen(screenId) is { } canvasErr) return Task.FromResult(canvasErr);
            var width = IntOf(body, "width");
            var height = IntOf(body, "height");
            if (width == null || height == null)
                return Task.FromResult(JsonError(400, "width 与 height 必填（整数像素，且必须是 16 的正整数倍）"));
            try
            {
                var r = svc().ResizeCanvas(screenId!, width.Value, height.Value, StrOf(body, "anchor"),
                    ActorOf(req, "agent:builtin"));
                return Task.FromResult(Json(200, new
                {
                    ok = true, screenId, r.Width, r.Height, r.Scope, r.VersionKey,
                    offset = new { r.Dx, r.Dy },
                }));
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Warn("UiSplit", $"canvasSize 被拒 screen={screenId}: {ex.Message}");
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        // POST /api/ui-split/generate  body {screenId, providerId?, modelId?, seed?, count?}
        // ui_split_generate：按界面上当前的版面提交生图，返回 {taskId}。**只读版面、不写版面**；异步：返回即停手，不轮询。
        Router.MapPost("/api/ui-split/generate", (req, ct) =>
        {
            var body = ParseBody(req.Body);
            var screenId = StrOf(body, "screenId") ?? HttpServer.QueryParam(req.Query, "screenId");
            if (string.IsNullOrWhiteSpace(screenId))
                return Task.FromResult(JsonError(400, "screenId required"));
            if (RequireScreen(screenId) is { } genErr) return Task.FromResult(genErr);
            try
            {
                var r = svc().Generate(screenId!,
                    StrOf(body, "providerId"), StrOf(body, "modelId"),
                    IntOf(body, "seed"), IntOf(body, "count"), ActorOf(req, "agent:builtin"));
                return Task.FromResult(Json(200, new
                {
                    ok = true, screenId, taskId = r.TaskId,
                    model = new { providerId = r.ProviderId, modelId = r.ModelId },
                    canvas = new { w = r.CanvasW, h = r.CanvasH },
                    itemCount = r.ItemCount,
                }));
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Warn("UiSplit", $"generate 被拒 screen={screenId}: {ex.Message}");
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        // POST /api/ui-split/start  body {screenId, start?, costConfirmation, restart?, restartConfirmation?}
        // ui_split_start：给一个 screen 的当前版本开作业（已有进行中 = 原样返回；已停止 = 恢复；restart 需用户同意原话）。
        Router.MapPost("/api/ui-split/start", (req, ct) =>
        {
            var body = ParseBody(req.Body);
            var screenId = StrOf(body, "screenId") ?? HttpServer.QueryParam(req.Query, "screenId");
            var costConfirmation = StrOf(body, "costConfirmation");
            if (string.IsNullOrWhiteSpace(screenId))
                return Task.FromResult(JsonError(400, "screenId required"));
            if (string.IsNullOrWhiteSpace(costConfirmation))
                return Task.FromResult(JsonError(400, "costConfirmation required（开工前确认扣费口径）"));
            if (RequireScreen(screenId) is { } startErr) return Task.FromResult(startErr);
            var restart = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("restart", out var rs) && rs.ValueKind == JsonValueKind.True;
            try
            {
                var result = svc().Start(screenId,
                    StrOf(body, "start") ?? "existing",
                    costConfirmation,
                    ActorOf(req, "agent:builtin"),
                    restart,
                    StrOf(body, "restartConfirmation"));
                var note = restart
                    ? "已从头来：该版本草稿已丢弃，旧作业标为已丢弃（不保存、不出版本），新作业已开。下一步：view mode=source 看图 → plan 写清单。"
                    : result.Created
                        ? "作业已建。下一步：view mode=source 看图标元素 → plan 写清单。"
                        : result.Resumed
                            ? "这是之前停止的作业，已恢复进行中；先查 job 看进度接着做。"
                            : "该 screen 已有进行中的作业，直接接着做（没有新建）。";
                return Task.FromResult(Json(200, new
                {
                    ok = true,
                    jobId = result.Job.JobId,
                    screenId = result.Job.ScreenId,
                    created = result.Created,
                    resumed = result.Resumed,
                    source = new { result.Job.SourceVariantId, result.Job.SourceW, result.Job.SourceH },
                    costConfirmation = result.Job.CostConfirmation,
                    restartConfirmation = result.Job.RestartConfirmation,
                    note,
                }));
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Warn("UiSplit", $"start 被拒 screen={screenId}: {ex.Message}");
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        // POST /api/ui-split/plan?jobId=  body {add?:[…], update?:[…], remove?:[id…], stageDone?}
        // ui_split_plan：写入或调整元素清单（增/改/删名称、分类、bbox、层级、role、group、caption）。
        Router.MapPost("/api/ui-split/plan", (req, ct) => PostWithSnap(req, snap =>
        {
            var body = ParseBody(req.Body);
            var hasOps = body.ValueKind == JsonValueKind.Object
                         && (body.TryGetProperty("add", out _) || body.TryGetProperty("update", out _)
                             || body.TryGetProperty("remove", out _) || body.TryGetProperty("stageDone", out _));
            if (!hasOps)
                return JsonError(400, "add / update / remove / stageDone 至少给一个");
            var result = svc().Plan(snap, body, ActorOf(req, "agent:builtin"));
            // 改框作废：框/形状改过的元素，之前按旧框切出的抠图结果（含已采用的）全部失效，必须重抠——明说。
            var stale = UiSplitService.StaleSummary(result.Job);
            return Json(200, new
            {
                ok = true,
                jobId = result.Job.JobId,
                elements = result.Job.Elements.Select(e => new { e.Id, e.Name, e.Category, e.Bbox, e.Shape, e.Z, e.State }),
                stagesDeclared = result.Job.StagesDeclared,
                staleResults = stale,
            });
        }));

        // POST /api/ui-split/edit?jobId=  body {elementId? | bbox?, prompt?, steps?, seed?, shape?}
        // ui_split_edit：针对性处理（局部编辑任务角色）。prompt 空 = 移除。
        Router.MapPost("/api/ui-split/edit", (req, ct) => PostWithSnap(req, snap =>
        {
            var body = ParseBody(req.Body);
            var result = svc().Edit(snap,
                StrOf(body, "elementId"),
                body.ValueKind == JsonValueKind.Object && body.TryGetProperty("bbox", out _)
                    ? UiSplitService.ReadBboxOrThrow(body, "ui_split_edit 参数") : null,
                StrOf(body, "prompt"),
                IntOf(body, "steps"), (int?)NumOf(body, "seed"), ActorOf(req, "agent:builtin"), StrOf(body, "shape"));
            return Json(200, new
            {
                ok = true,
                jobId = snap.Job.JobId,
                taskId = result.TaskId,
                note = "已提交（异步）。完成后不会自动换底图：完成后 apply taskId=<该任务> 采用（只贴编辑范围那一块，不整张替换）；prompt 空 = 移除该区域。",
            });
        }));

        // POST /api/ui-split/abandon?jobId=  body {elementId, reason}
        // ui_split_abandon：放弃一个元素（记原因，不卡后面）。
        Router.MapPost("/api/ui-split/abandon", (req, ct) => PostWithSnap(req, snap =>
        {
            var body = ParseBody(req.Body);
            var elementId = StrOf(body, "elementId");
            var reason = StrOf(body, "reason");
            if (string.IsNullOrWhiteSpace(elementId) || string.IsNullOrWhiteSpace(reason))
                return JsonError(400, "elementId 与 reason 必填");
            var result = svc().Abandon(snap, elementId, reason, ActorOf(req, "agent:builtin"));
            return Json(200, new { ok = true, jobId = result.Job.JobId, elementId, note = "已放弃（已记录原因）。继续下一个元素；收工时如实汇报放弃清单。" });
        }));

        // POST /api/ui-split/discard?jobId=  body {elementId, taskId?}
        // ui_split_discard：清掉一个元素多余的待审候选（同用户驳回；元素状态与已采用结果不动）。
        Router.MapPost("/api/ui-split/discard", (req, ct) => PostWithSnap(req, snap =>
        {
            var body = ParseBody(req.Body);
            var elementId = StrOf(body, "elementId");
            if (string.IsNullOrWhiteSpace(elementId))
                return JsonError(400, "elementId required");
            var result = svc().DiscardCandidate(snap, elementId, StrOf(body, "taskId"), ActorOf(req, "agent:builtin"));
            return Json(200, new { ok = true, jobId = result.Job.JobId, elementId, note = "已清掉这次候选（标为已驳回，退出待审）；元素状态与已采用的结果没动。" });
        }));

        // POST /api/ui-split/text?jobId=  body {content, font?, fontSize, fill?, stroke?, glow?, shadow?, bold?, italic?,
        //   letterSpacing?, lineHeight?, hAlign?, vAlign?, opacity?, layerId?, elementId?, x?, y?, w?, h?, z?, name?}
        // ui_split_text：建或改文字图层（后端统一渲染位图）。旧的扁平颜色字段（color/strokeColor/strokeWidth）明确拒绝。
        Router.MapPost("/api/ui-split/text", (req, ct) => PostWithSnap(req, snap =>
        {
            var body = ParseBody(req.Body);
            var content = StrOf(body, "content");
            if (string.IsNullOrWhiteSpace(content))
                return JsonError(400, "content required");
            foreach (var legacy in new[] { "color", "strokeColor", "strokeWidth" })
            {
                if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty(legacy, out _))
                    return JsonError(400,
                        $"字段 {legacy} 已移除：颜色与描边改用 fill（纯色 {{type:\"solid\",color}} 或渐变 {{type:\"linear\",angle,stops}}）与 stroke（{{width, fill}}）");
            }
            var result = svc().UpsertText(snap, content,
                StrOf(body, "font"), NumOf(body, "fontSize"),
                TextEffect<TextRender.PaintSpec>(body, "fill"),
                TextEffect<TextRender.StrokeSpec>(body, "stroke"),
                TextEffect<TextRender.GlowSpec>(body, "glow"),
                TextEffect<TextRender.ShadowSpec>(body, "shadow"),
                body.ValueKind == JsonValueKind.Object && body.TryGetProperty("bold", out var b) && b.ValueKind == JsonValueKind.True,
                body.ValueKind == JsonValueKind.Object && body.TryGetProperty("italic", out var it) && it.ValueKind == JsonValueKind.True,
                NumOf(body, "letterSpacing"), NumOf(body, "lineHeight"),
                StrOf(body, "hAlign"), StrOf(body, "vAlign"), NumOf(body, "opacity"),
                StrOf(body, "layerId"), StrOf(body, "elementId"),
                IntOf(body, "x"), IntOf(body, "y"), IntOf(body, "w"), IntOf(body, "h"), IntOf(body, "z"),
                StrOf(body, "name"),
                ActorOf(req, "agent:builtin"));
            var fit = result.Fit;
            var overflow = new List<string>();
            if (fit.OverLeft > 0) overflow.Add($"左超 {fit.OverLeft}px");
            if (fit.OverRight > 0) overflow.Add($"右超 {fit.OverRight}px");
            if (fit.OverTop > 0) overflow.Add($"上超 {fit.OverTop}px");
            if (fit.OverBottom > 0) overflow.Add($"下超 {fit.OverBottom}px");
            return Json(200, new
            {
                ok = true,
                jobId = snap.Job.JobId,
                layerId = result.LayerId,
                variantId = result.VariantId,
                width = result.Width,
                height = result.Height,
                fit = new
                {
                    inkW = fit.InkW, inkH = fit.InkH, boxW = fit.BoxW, boxH = fit.BoxH,
                    overLeft = fit.OverLeft, overRight = fit.OverRight, overTop = fit.OverTop, overBottom = fit.OverBottom,
                },
                note = "文字图层已落（位图由后端渲染，agent 对比与人看到的必然同一张）；带 elementId 时该元素同时标为完成。" +
                       (overflow.Count > 0
                           ? $"墨迹超出文字框（{string.Join("，", overflow)}）：字号偏大或框偏小，按 inkW/inkH 与 boxW/boxH 调字号或框后重建。"
                           : "墨迹在文字框内。") +
                       "view mode=text layerId=<层id> 与原字并排比对，调属性重来。",
            });
        }));

        // POST /api/ui-split/finish?jobId= — ui_split_finish：收工（全部元素走完才能收），草稿保存为新版本一次。
        Router.MapPost("/api/ui-split/finish", (req, ct) => PostWithSnap(req, snap =>
        {
            var result = svc().Finish(snap, ActorOf(req, "agent:builtin"));
            return Json(200, new
            {
                ok = true,
                jobId = result.Job.JobId,
                summary = new
                {
                    done = result.Job.Elements.Where(e => e.State == UiSplitJob.StateDone)
                        .Select(e => new { e.Id, e.Name }),
                    abandoned = result.Job.Elements.Where(e => e.State == UiSplitJob.StateAbandoned)
                        .Select(e => new { e.Id, e.Name, reason = e.AbandonReason }),
                },
                committedVariantId = string.IsNullOrEmpty(result.Job.CommittedVariantId) ? null : result.Job.CommittedVariantId,
                note = string.IsNullOrEmpty(result.Job.CommittedVariantId)
                    ? "已收工。草稿无改动，未出新版本。"
                    : "已收工：整份草稿已保存为新版本（committedVariantId）。收工前确认看过 recompose 且背景纯净、图标无光晕——没看就补看。",
            });
        }));

        // GET /api/ui-split/view?jobId=&mode=&elementId=&batchId=&variantId=&layerId=&page=&index=
        // 看图：PNG 字节直出（ETag 协商缓存）。网格类模式一次多张，index 挑第几张（0 起，缺省 0）。
        // 透明相关先画棋盘格/灰度再出图（JPEG+alpha 不可用的既定口径，UiSplitViews 处理）；蒙版极性：透明=编辑区，不取反。
        Router.MapGet("/api/ui-split/view", (req, ct) =>
        {
            var jobId = HttpServer.QueryParam(req.Query, "jobId");
            var mode = HttpServer.QueryParam(req.Query, "mode");
            if (string.IsNullOrEmpty(jobId) || string.IsNullOrEmpty(mode))
                return Task.FromResult(JsonError(400, "jobId and mode required"));
            var (snap, viewErr) = ResolveJobForRequest(req, jobId, readOnly: true);
            if (viewErr != null) return Task.FromResult(viewErr);
            var actor = ActorOf(req, "agent:builtin");
            return Task.Run(() =>
            {
                try
                {
                    var args = ViewArgs(req, ParseBody(req.Body));
                    var batch = svc().View(snap, mode, args, actor);
                    if (batch.Images.Count == 0)
                        return JsonError(404, "没有可出的图");
                    var index = 0;
                    var idxStr = HttpServer.QueryParam(req.Query, "index");
                    if (!string.IsNullOrEmpty(idxStr)) int.TryParse(idxStr, out index);
                    index = Math.Clamp(index, 0, batch.Images.Count - 1);
                    var img = batch.Images[index];
                    req.Headers.TryGetValue("If-None-Match", out var ifNoneMatch);
                    var etag = "\"" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(img.Png))[..16] + "\"";
                    return new ApiResponse
                    {
                        Status = 200,
                        ContentType = "image/png",
                        BodyBytes = img.Png,
                        ETag = etag,
                        IfNoneMatch = ifNoneMatch,
                        Headers = new Dictionary<string, string>
                        {
                            ["Cache-Control"] = "no-store",
                            ["X-Sheet-Count"] = batch.Images.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["X-Remaining-Pages"] = batch.RemainingPages.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["X-View-Warning-Count"] = (batch.Warning?.Length ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        },
                    };
                }
                catch (InvalidOperationException ex)
                {
                    PipeLog.Warn("UiSplit", $"view 被拒 job={jobId} mode={mode}: {ex.Message}");
                    return JsonError(400, ex.Message);
                }
            });
        });
    }

    /// <summary>
    /// 作业定位（拆 UI 全部 POST/GET 路由的唯一入口）：
    /// screenId 给了就按 screen 定位，没给就扫全部界面；查无 = 404。
    /// </summary>
    (UiSplitSnapshot? Snap, ApiResponse? Error) ResolveJobForRequest(ApiRequest req, string jobId, bool readOnly = false)
    {
        var screenId = HttpServer.QueryParam(req.Query, "screenId");
        try
        {
            var snap = UiSplitRuntime.Service(this).Resolve(
                string.IsNullOrWhiteSpace(screenId) ? null : screenId, jobId);
            return (snap, null);
        }
        catch (InvalidOperationException ex)
        {
            return (null, JsonError(404, ex.Message));
        }
    }

    /// <summary>POST 类路由的共用壳：解析 jobId（screenId 可选）→ 取快照 → 执行 → 规则拒绝回 400。</summary>
    Task<ApiResponse> PostWithSnap(ApiRequest req, Func<UiSplitSnapshot, ApiResponse> run)
    {
        var jobId = HttpServer.QueryParam(req.Query, "jobId");
        if (string.IsNullOrEmpty(jobId))
            return Task.FromResult(JsonError(400,
                "jobId required。本路由作用于拆 UI 作业，作业要先开工：POST /api/ui-split/start 的返回里带 jobId；" +
                "已开工但手头没有时，GET /api/ui-split/jobs?screenId= 列出该界面的全部作业"));
        var (snap, err) = ResolveJobForRequest(req, jobId);
        if (err != null) return Task.FromResult(err);
        // 提交要读大图/渲染/落盘，放到线程池，不堵 HTTP 线程。
        return Task.Run(() =>
        {
            try
            {
                return run(snap!);
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Warn("UiSplit", $"POST /api/ui-split 被拒 job={jobId}: {ex.Message}");
                return JsonError(400, ex.Message);
            }
        });
    }

    /// <summary>待审审批共用：参数校验 → 找作业 → 采用/驳回；规则失败（改框作废、已处理等）如实回 400 + 原因。</summary>
    Task<ApiResponse> PostReview(ApiRequest req, bool approve)
    {
        var jobId = HttpServer.QueryParam(req.Query, "jobId");
        var elementId = HttpServer.QueryParam(req.Query, "elementId");
        if (string.IsNullOrEmpty(jobId) || string.IsNullOrEmpty(elementId)
            || !int.TryParse(HttpServer.QueryParam(req.Query, "seq"), out var seq))
            return Task.FromResult(JsonError(400, "jobId, elementId and seq required"));
        var (snap, resolveErr) = ResolveJobForRequest(req, jobId);
        if (resolveErr != null) return Task.FromResult(resolveErr);
        // 采用要读写大图，放到线程池，不堵 HTTP 线程。
        return Task.Run(() =>
        {
            try
            {
                if (approve)
                {
                    var r = UiSplitRuntime.Service(this).ApproveAttempt(snap!, elementId, seq, ActorOf(req, "user"));
                    return Json(200, new { ok = true, jobId, elementId, layerId = r.LayerId });
                }
                UiSplitRuntime.Service(this).RejectAttempt(snap!, elementId, seq, ActorOf(req, "user"));
                return Json(200, new { ok = true, jobId, elementId });
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Warn("UiSplit", $"{(approve ? "apply" : "reject")} 被拒 job={jobId} element={elementId} seq={seq}: {ex.Message}");
                return JsonError(400, ex.Message);
            }
        });
    }

    /// <summary>
    /// POST /api/ui-split/applyTask?jobId=&taskId= — **作业级底图修补尝试的采纳**（jobAttempts：
    /// 编辑器的局部移除/重抠走这条），按 taskId 走与 agent 的 ui_split_apply 同一个 Apply
    /// （整块换底图），规则唯一 §18。修复中断场景：agent 被打断后待审结果由人手补采纳。
    /// </summary>
    Task<ApiResponse> ApplyTaskRoute(ApiRequest req)
    {
        var jobId = HttpServer.QueryParam(req.Query, "jobId");
        var taskId = HttpServer.QueryParam(req.Query, "taskId");
        if (string.IsNullOrEmpty(jobId) || string.IsNullOrEmpty(taskId))
            return Task.FromResult(JsonError(400, "jobId and taskId required"));
        var (snap, resolveErr) = ResolveJobForRequest(req, jobId);
        if (resolveErr != null) return Task.FromResult(resolveErr);
        return Task.Run(() =>
        {
            try
            {
                var r = UiSplitRuntime.Service(this).Apply(snap!, null, taskId, null, ActorOf(req, "user"));
                Publish("uisplit", null, snap!.Job.ScreenId);
                PipeLog.Info("UiSplit", $"applyTask 采纳 taskId={taskId} job={jobId} bg={r.BackgroundVariantId}");
                return Json(200, new { ok = true, jobId, taskId, backgroundVariantId = r.BackgroundVariantId });
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Warn("UiSplit", $"applyTask 被拒 job={jobId} taskId={taskId}: {ex.Message}");
                return JsonError(400, ex.Message);
            }
        });
    }

    /// <summary>actor：query 优先，body 兜底；缺省给定值（人手路由 user、agent 工具路由 agent:builtin）。</summary>
    static string ActorOf(ApiRequest req, string fallback)
    {
        var a = HttpServer.QueryParam(req.Query, "actor");
        if (!string.IsNullOrWhiteSpace(a)) return a;
        var body = ParseBody(req.Body);
        return StrOf(body, "actor") ?? fallback;
    }

    /// <summary>看图参数：query 单值 + body 对象合并（body 优先；region 只在 body 里给 JSON 对象）。</summary>
    static JsonElement ViewArgs(ApiRequest req, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) body = JsonSerializer.SerializeToElement(new Dictionary<string, object?>());
        var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var key in new[] { "elementId", "variantId", "layerId", "page" })
        {
            var v = HttpServer.QueryParam(req.Query, key);
            if (!string.IsNullOrEmpty(v)) merged[key] = v;
        }
        foreach (var p in body.EnumerateObject())
            merged[p.Name] = JsonSerializer.Deserialize<JsonElement>(p.Value.GetRawText());
        if (!merged.ContainsKey("region"))
        {
            var region = HttpServer.QueryParam(req.Query, "region");
            if (!string.IsNullOrEmpty(region))
            {
                try { merged["region"] = JsonSerializer.Deserialize<JsonElement>(region); }
                catch (JsonException) { /* 坏 region 由 ReadRegionArg 统一报错（缺字段/坏 JSON 都如实回 400） */ }
            }
        }
        return JsonSerializer.SerializeToElement(merged);
    }

    /// <summary>文字效果对象（fill/stroke/glow/shadow）反序列化；缺省或 null = 不设。结构错误如实报出字段名。</summary>
    static T? TextEffect<T>(JsonElement args, string key) where T : class
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(v.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{key} 结构非法: {ex.Message}");
        }
    }

    static string? StrOf(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    static double? NumOf(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
            ? d : null;

    static int? IntOf(JsonElement el, string name)
        => NumOf(el, name) is { } d ? (int)Math.Round(d) : null;

    static List<string>? StrList(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var item in v.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                list.Add(item.GetString()!);
        return list;
    }
}
